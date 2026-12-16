#if defined(MW_ANTHROPIC_MESSAGES)
#include "plugins/model/anthropic_messages.h"
#elif defined(MW_OPENAI_RESPONSES)
#include "plugins/model/responses.h"
#else
#include "plugins/model/chat_completions.h"
#endif
#include <QCryptographicHash>
#include <QFile>
#include <QFileInfo>
#include "sdk/plugin_host.h"
#include <QCoreApplication>
#include <QDeadlineTimer>
#include <QMap>
#include <QTimer>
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
#elif defined(MW_OPENAI_RESPONSES)
using Stream = Responses;
constexpr bool allowGoSession = false, sendStore = true;
constexpr auto historyKey = "input";
constexpr auto missingTerminal = "Responses stream did not complete";
#else
using Stream = ChatCompletions;
constexpr bool allowGoSession = true, sendStore = true;
constexpr auto historyKey = "messages";
constexpr auto missingTerminal = "Chat Completions stream did not complete";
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
    if (!exact(*value,session ? 4 : 3) || !connection || !id(*connection) || !revision || !id(*revision) ||
        !model || model->isEmpty() || model->size() > 128 || (session && (!allowGoSession || !id(*session))))
        return {};
    return Config{*connection,*revision,*model,session ? *session : QString{}};
}

class Provider final : public Plugin {
    struct Pending {
        InvokeContext invoke;
        Responder reply;
        QDeadlineTimer deadline;
        std::optional<Request> child;
        Stream stream;
    };
public:
    explicit Provider(Config config) : config_(std::move(config))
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
        auto method = context.provide("model.chat@1","generate",
            [this,&context](InvokeContext &invoke,const JsonValue &body,Responder &reply) {
                generate(context,invoke,body,reply);
            },true);
        if (const auto *error = std::get_if<Error>(&method))
            return *error;
        handles_.push_back(std::get<Handle>(std::move(method)));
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

        const auto requestId = invoke.id;
        auto call = std::make_shared<Pending>(Pending{invoke,reply,deadline,{},{}});
        pending_.insert(requestId,call);
        auto result = context.call("transport","request",JsonValue(std::move(request)),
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
        else if (!call->stream.complete())
            call->reply.error(ErrorCode::Protocol,missingTerminal);
        else
            call->reply.result(JsonValue(JsonValue::Object{{"finish",JsonValue(QStringLiteral("stop"))}}));
    }

    Config config_;
    QTimer monitor_;
    QMap<QString,std::shared_ptr<Pending>> pending_;
    std::vector<Handle> handles_;
};
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args = app.arguments().mid(1);
    QString path,digest;
    for (const auto &arg : args) {
        if (arg.startsWith("--config=") && path.isEmpty())
            path = arg.mid(9);
        else if (arg.startsWith("--config-sha256=") && digest.isEmpty())
            digest = arg.mid(16);
        else
            return 2;
    }
    const auto config = args.size() == 2 ? configuration(path,digest.toLatin1()) : std::nullopt;
    if (!config)
        return 2;
    Provider provider(*config);
    return runPlugin(provider,{{"model.chat@1"},{"transport"},{},{}});
}
