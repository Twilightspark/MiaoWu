#if defined(MW_ANTHROPIC_MESSAGES)
#include "plugins/model/anthropic_messages.h"
#elif defined(MW_OPENAI_RESPONSES)
#include "plugins/model/responses.h"
#endif
#include "plugins/model/chat_completions.h"
#include "contracts/model_share.h"
#include <QCryptographicHash>
#include <QFile>
#include <QFileInfo>
#include "sdk/plugin_host.h"
#include <QCoreApplication>
#include <QDeadlineTimer>
#include <QMap>
#include <QTimer>
#include <tuple>
#include <vector>

namespace {
using namespace mw::core;
using namespace mw::sdk;
using namespace mw::model;

#if defined(MW_ANTHROPIC_MESSAGES)
using Stream = AnthropicMessages;
constexpr bool allowGoSession = false, sendStore = false;
constexpr auto historyKey = "messages";
constexpr auto missingTerminal = "Messages stream did not complete";
constexpr bool allowPlan = false;
#elif defined(MW_OPENAI_RESPONSES)
using Stream = Responses;
constexpr bool allowGoSession = false, sendStore = true;
constexpr auto historyKey = "input";
constexpr auto missingTerminal = "Responses stream did not complete";
constexpr bool allowPlan = false;
#else
using Stream = ChatCompletions;
constexpr bool allowGoSession = true, sendStore = true;
constexpr auto historyKey = "messages";
constexpr auto missingTerminal = "Chat Completions stream did not complete";
constexpr bool allowPlan = true;
#endif

bool validChat(const JsonValue &value)
{
    const auto *turn = string(value,"turnId");
    const auto *messages = field(value,"messages");
    if (!exact(value,2) || !turn || !id(*turn) || turn->size() > 80 ||
        !messages || !messages->array() || messages->array()->empty() || messages->array()->size() > 128)
        return false;
    for (const auto &message : *messages->array()) {
        const auto *role = string(message,"role");
        if (!exact(message,2) || !role || (*role != "user" && *role != "assistant") || !string(message,"text"))
            return false;
    }
    const auto bytes = value.toJson();
    const auto *json = std::get_if<QByteArray>(&bytes);
    return json && json->size() <= bodyLimit;
}

struct Config {
    QString connection, revision, model, session;
    QString scope, manager, coordinator;
};

std::optional<Config> configuration(const QString &path,const QByteArray &digest)
{
    const QFileInfo info(path);
    QFile file(path);
    if (!info.isAbsolute() || info.isSymLink() || !info.isFile() || !file.open(QIODevice::ReadOnly))
        return {};
    const auto data = file.read(8193);
    if (data.size() > 8192 || !file.atEnd() ||
        QCryptographicHash::hash(data,QCryptographicHash::Sha256).toHex() != digest)
        return {};
    const auto parsed = JsonValue::parse(data);
    const auto *value = std::get_if<JsonValue>(&parsed);
    if (!value)
        return {};
    const auto *connection = string(*value,"connection");
    const auto *revision = string(*value,"revision");
    const auto *model = string(*value,"model");
    const auto *session = string(*value,"goSession");
    const auto *share = field(*value,"share");
    if (!exact(*value,3+bool(session)+bool(share)) || !connection || !id(*connection) || !revision || !id(*revision) ||
        !model || model->isEmpty() || model->size() > 128 || (session && (!allowGoSession || !id(*session))))
        return {};
    Config config{*connection,*revision,*model,session ? *session : QString{},{},{},{}};
    if (share) {
        const auto *scope = string(*share,"scope"), *manager = string(*share,"manager"),
                   *coordinator = string(*share,"coordinator");
        if (!allowPlan || session || !exact(*share,3) || !scope || !id(*scope) ||
            !manager || !id(*manager) || !coordinator || !id(*coordinator) || *manager == *coordinator)
            return {};
        config.scope = *scope;
        config.manager = *manager;
        config.coordinator = *coordinator;
    }
    return config;
}

class Provider final : public Plugin {
    using TurnKey = std::tuple<QString,QString,QString>;
    struct Turn {
        QString step;
        QByteArray inputSha;
        QDeadlineTimer expiry;
        std::optional<PlanProposal> proposal;
        JsonValue input;
    };
    struct Pending {
        InvokeContext invoke;
        Responder reply;
        QDeadlineTimer deadline;
        std::optional<Request> child;
        Stream stream;
        std::optional<TurnKey> turn;
        std::optional<ChatCompletions> plan;
        bool resume = false;
    };
public:
    Provider(Config config, bool planning) : config_(std::move(config)), planning_(planning)
    {
        monitor_.setInterval(25);
        QObject::connect(&monitor_,&QTimer::timeout,&monitor_,[this] {
            for (const auto &id : pending_.keys()) {
                const auto call = pending_.value(id);
                if (call->invoke.cancelled())
                    abandon(id);
                else if (call->deadline.hasExpired())
                    fail(id,ErrorCode::Timeout,"Model deadline exceeded");
            }
        });
    }

    Result<void> activate(Context &context) override
    {
        auto method = planning_
            ? context.provide(planService,"step",[this,&context](InvokeContext &invoke,const JsonValue &body,Responder &reply) {
                  step(context,invoke,body,reply);
              })
            : context.provide("model.chat@1","generate",
              [this,&context](InvokeContext &invoke,const JsonValue &body,Responder &reply) {
                  generate(context,invoke,body,reply);
              },true);
        if (const auto *error = std::get_if<Error>(&method))
            return *error;
        handles_.push_back(std::get<Handle>(std::move(method)));
        if (!config_.manager.isEmpty()) {
            auto protectedResume = context.provide(mw::share::resumeService,"resume",
                [this,&context](InvokeContext &invoke,const JsonValue &body,Responder &reply) { resume(context,invoke,body,reply); });
            if (const auto *error = std::get_if<Error>(&protectedResume))
                return *error;
            handles_.push_back(std::get<Handle>(std::move(protectedResume)));
        }
        auto disconnected = context.onDisconnect([this] { clear(); });
        if (const auto *error = std::get_if<Error>(&disconnected))
            return *error;
        handles_.push_back(std::get<Handle>(std::move(disconnected)));
        return std::monostate{};
    }
    void deactivate(StopReason) override { clear(); handles_.clear(); }

private:
    void clear()
    {
        for (const auto &id : pending_.keys())
            abandon(id);
        turns_.clear();
    }
    std::shared_ptr<Pending> take(const QString &id)
    {
        auto call = pending_.take(id);
        if (pending_.isEmpty())
            monitor_.stop();
        return call;
    }
    void abandon(const QString &id)
    {
        if (auto call = take(id); call && call->child)
            call->child->cancel();
    }
    void fail(const QString &id,ErrorCode code,const QString &message)
    {
        if (auto call = take(id)) {
            call->reply.error(code,message);
            if (call->child)
                call->child->cancel();
        }
    }
    void generate(Context &context,InvokeContext &invoke,const JsonValue &body,Responder &reply)
    {
        const QDeadlineTimer deadline(invoke.timeoutMs);
        if (!validChat(body)) {
            reply.error(ErrorCode::Invalid,"Invalid model request");
            return;
        }
        if (deadline.hasExpired()) {
            reply.error(ErrorCode::Timeout,"Model deadline exceeded");
            return;
        }
        if (pending_.size() >= 8) {
            reply.error(ErrorCode::Busy,"Model adapter capacity reached");
            return;
        }
        JsonValue::Array history;
        for (const auto &message : *field(body,"messages")->array())
            history.emplace_back(JsonValue::Object{{"role",*field(message,"role")},
                                                   {"content",*field(message,"text")}});
        JsonValue::Object outgoing{{"model",JsonValue(config_.model)},{"stream",JsonValue(true)},
                                   {historyKey,JsonValue(std::move(history))}};
        if (sendStore && config_.session.isEmpty())
            outgoing.emplace("store",JsonValue(false));
        JsonValue::Object request{{"connection",JsonValue(config_.connection)},
                                  {"revision",JsonValue(config_.revision)},{"body",JsonValue(std::move(outgoing))}};
        if (!config_.session.isEmpty())
            request.emplace("session",JsonValue(config_.session));

        submit(context,JsonValue(std::move(request)),Pending{invoke,reply,deadline,{},{},{},{}});
    }
    void step(Context &context,InvokeContext &invoke,const JsonValue &body,Responder &reply)
    {
        const QDeadlineTimer deadline(invoke.timeoutMs);
        const auto *turn = string(body,"turnId");
        const auto *stepId = string(body,"stepId");
        const auto *messages = field(body,"messages");
        const auto *tools = field(body,"tools");
        const auto *previous = field(body,"previous");
        if (!config_.manager.isEmpty() &&
            (invoke.scope != config_.scope || invoke.caller != config_.coordinator || previous)) {
            reply.error(ErrorCode::Denied,"Model step outside project grant");
            return;
        }
        auto input = messages && tools ? parsePlanInput(*messages,*tools) : std::nullopt;
        const auto *previousStep = previous ? string(*previous,"stepId") : nullptr;
        const auto *previousCall = previous ? string(*previous,"callId") : nullptr;
        if (!exact(body,previous ? 5 : 4) || !turn || !id(*turn) || !stepId || !id(*stepId) || !input ||
            (previous && (!exact(*previous,2) || !previousStep || !id(*previousStep) || *stepId == *previousStep ||
                          !previousCall || !vendorCallId(*previousCall)))) {
            reply.error(ErrorCode::Invalid,"Invalid model step");
            return;
        }
        if (deadline.hasExpired()) {
            reply.error(ErrorCode::Timeout,"Model deadline exceeded");
            return;
        }
        if (pending_.size() >= 8) {
            reply.error(ErrorCode::Busy,"Model adapter capacity reached");
            return;
        }
        for (auto it = turns_.begin(); it != turns_.end();) {
            if (it->expiry.hasExpired())
                it = turns_.erase(it);
            else
                ++it;
        }
        const TurnKey key{invoke.scope,invoke.caller,*turn};
        JsonValue::Object outgoing{{"messages",*messages},{"tools",*tools}};
        const auto encoded = JsonValue(outgoing).toJson();
        const auto *bytes = std::get_if<QByteArray>(&encoded);
        if (!bytes || bytes->size() > bodyLimit) {
            reply.error(ErrorCode::Invalid,"Invalid model step size");
            return;
        }
        const auto sha = QCryptographicHash::hash(*bytes,QCryptographicHash::Sha256);
        const auto active = turns_.find(key);
        if (previous) {
            if (active == turns_.end() || !active->proposal || active->step != *previousStep ||
                active->proposal->callId != *previousCall || active->inputSha != sha) {
                reply.error(ErrorCode::Denied,"Model continuation does not match a pending proposal");
                return;
            }
            outgoing.emplace("previous",JsonValue(JsonValue::Object{
                {"callId",JsonValue(active->proposal->callId)},{"resourceId",JsonValue(active->proposal->resource)}}));
            active->proposal.reset();
            input->resources.clear();
        } else {
            if (active != turns_.end() || turns_.size() >= 128) {
                reply.error(ErrorCode::Busy,"Model turn already used or adapter capacity reached");
                return;
            }
            turns_.insert(key,Turn{*stepId,sha,QDeadlineTimer(5*60*1000),{},
                                   config_.manager.isEmpty() ? JsonValue{} : JsonValue(outgoing)});
        }
        outgoing.emplace("model",JsonValue(config_.model));
        JsonValue::Object request{{"connection",JsonValue(config_.connection)},
                                  {"revision",JsonValue(config_.revision)},{"body",JsonValue(std::move(outgoing))}};
        submit(context,JsonValue(std::move(request)),
               Pending{invoke,reply,deadline,{},{},key,ChatCompletions(std::move(input->resources))});
    }
    void resume(Context &context,const InvokeContext &invoke,const JsonValue &body,const Responder &reply)
    {
        if (invoke.caller != config_.manager || invoke.scope != config_.scope) {
            reply.error(ErrorCode::Denied,"Model resume caller outside project grant");
            return;
        }
        const auto grant = mw::share::approved(body,invoke.scope,config_.coordinator);
        if (!grant || grant->connection != config_.connection || grant->revision != config_.revision) {
            reply.error(ErrorCode::Denied,"Model resume approval does not match connection");
            return;
        }
        const QDeadlineTimer deadline(invoke.timeoutMs);
        const TurnKey key{invoke.scope,config_.coordinator,grant->turn};
        auto turn = turns_.find(key);
        if (turn == turns_.end() || turn->expiry.hasExpired() || !turn->proposal ||
            turn->proposal->callId != grant->call || turn->proposal->resource != grant->resource || !turn->input.object()) {
            reply.error(ErrorCode::Denied,"Model resume does not match an unused proposal");
            return;
        }
        if (deadline.hasExpired() || pending_.size() >= 8) {
            reply.error(ErrorCode::Busy,"Model resume unavailable");
            return;
        }
        auto outgoing = *turn->input.object();
        turn->proposal.reset();
        turn->input = JsonValue{};
        outgoing.emplace("model",JsonValue(config_.model));
        outgoing.emplace("previous",JsonValue(JsonValue::Object{{"callId",JsonValue(grant->call)},
            {"resourceId",JsonValue(grant->resource)},{"payload",JsonValue(grant->payload)},
            {"payloadSha256",JsonValue(grant->payloadSha())}}));
        submit(context,JsonValue(JsonValue::Object{{"connection",JsonValue(config_.connection)},
                    {"revision",JsonValue(config_.revision)},{"body",JsonValue(std::move(outgoing))}}),
               Pending{invoke,reply,deadline,{},{},key,ChatCompletions(QSet<QString>{}),true});
    }
    void submit(Context &context,JsonValue request,Pending pending)
    {
        const auto requestId = pending.invoke.id;
        const auto deadline = pending.deadline;
        auto call = std::make_shared<Pending>(std::move(pending));
        pending_.insert(requestId,call);
        auto result = context.call("transport",call->resume ? "resume" : "request",std::move(request),
            [this,requestId](Result<JsonValue> done) { completed(requestId,done); },
            int(deadline.remainingTime()),requestId,
            [this,requestId](quint64,const JsonValue &value) { receive(requestId,value); });
        if (auto *error = std::get_if<Error>(&result)) {
            fail(requestId,error->code,"Model transport unavailable");
            return;
        }
        call->child.emplace(std::get<Request>(std::move(result)));
        if (!monitor_.isActive())
            monitor_.start();
    }
    void receive(const QString &id,const JsonValue &value)
    {
        const auto call = pending_.value(id);
        if (!call || call->invoke.cancelled())
            return;
        if (call->deadline.hasExpired()) {
            fail(id,ErrorCode::Timeout,"Model deadline exceeded");
            return;
        }
        QString text;
        if (call->plan) {
            if (!call->plan->consume(value,text))
                fail(id,call->resume && call->plan->attemptedTool() ? ErrorCode::Unsupported : ErrorCode::Protocol,
                     call->plan->error());
            return;
        }
        if (!call->stream.consume(value,text))
            fail(id,ErrorCode::Protocol,call->stream.error());
        else if (!text.isEmpty() && !call->reply.chunk(JsonValue(JsonValue::Object{{"text",JsonValue(text)}})))
            fail(id,ErrorCode::Unsupported,"Model stream unavailable");
    }
    void completed(const QString &id,const Result<JsonValue> &done)
    {
        const auto call = take(id);
        if (!call || call->invoke.cancelled())
            return;
        if (const auto *error = std::get_if<Error>(&done)) {
            call->reply.error(error->code,"Model transport failed");
            return;
        }
        const auto &value = std::get<JsonValue>(done);
        const auto *status = field(value,"status");
        if (call->deadline.hasExpired())
            call->reply.error(ErrorCode::Timeout,"Model deadline exceeded");
        else if (!exact(value,1) || !status || !status->boundedInteger(200,200))
            call->reply.error(ErrorCode::Protocol,"Invalid transport status");
        else if (call->plan)
            completePlan(*call);
        else if (!call->stream.complete())
            call->reply.error(ErrorCode::Protocol,missingTerminal);
        else
            call->reply.result(JsonValue(JsonValue::Object{{"finish",JsonValue(QStringLiteral("stop"))}}));
    }

    void completePlan(const Pending &call)
    {
        const auto &stream = *call.plan;
        auto turn = turns_.find(*call.turn);
        if (!stream.complete() || turn == turns_.end() || turn->expiry.hasExpired()) {
            call.reply.error(ErrorCode::Protocol,"Model step did not complete");
            return;
        }
        if (const auto &proposal = stream.proposal()) {
            const JsonValue args(JsonValue::Object{{"resourceId",JsonValue(proposal->resource)}});
            if (call.reply.result(JsonValue(JsonValue::Object{{"kind",JsonValue(QStringLiteral("proposal"))},
                    {"callId",JsonValue(proposal->callId)},{"name",JsonValue(snapshotTool)},{"arguments",args}}))) {
                turn->proposal = *proposal;
                turn->expiry.setRemainingTime(5*60*1000);
            }
        } else {
            call.reply.result(JsonValue(JsonValue::Object{{"kind",JsonValue(QStringLiteral("answer"))},
                                                          {"text",JsonValue(stream.answer())}}));
        }
    }

    Config config_;
    bool planning_;
    QTimer monitor_;
    QMap<QString,std::shared_ptr<Pending>> pending_;
    QMap<TurnKey,Turn> turns_;
    std::vector<Handle> handles_;
};
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args = app.arguments().mid(1);
    QString path,digest;
    bool planning = false;
    for (const auto &arg : args) {
        if (arg.startsWith("--config=") && path.isEmpty())
            path = arg.mid(9);
        else if (arg.startsWith("--config-sha256=") && digest.isEmpty())
            digest = arg.mid(16);
        else if ((arg == "--plan" || arg == "--plan=on") && allowPlan && !planning)
            planning = true;
        else
            return 2;
    }
    const auto config = args.size() == (planning ? 3 : 2) ? configuration(path,digest.toLatin1()) : std::nullopt;
    if (!config || (planning && !config->session.isEmpty()) || (!planning && !config->manager.isEmpty()))
        return 2;
    Provider provider(*config,planning);
    QSet<QString> provides{planning ? planService : QStringLiteral("model.chat@1")};
    if (!config->manager.isEmpty())
        provides.insert(mw::share::resumeService);
    return runPlugin(provider,{provides,{"transport"},{},{}});
}
