#include "plugins/model/stream_contract.h"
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

bool validChat(const JsonValue &value)
{
    const auto *turn = string(value,"turnId");
    const auto *messages = field(value,"messages");
    if (!exact(value,2) || !turn || !id(*turn) || turn->size() > 80 ||
        !messages || !messages->array() || messages->array()->empty())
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

class Provider final : public Plugin {
    struct Pending {
        InvokeContext invoke;
        Responder reply;
        QDeadlineTimer deadline;
        std::optional<Request> child;
        int textBytes = 0;
        bool finish = false;
    };
public:
    explicit Provider(QString profile) : profile_(std::move(profile))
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
        const auto requestId = invoke.id;
        auto call = std::make_shared<Pending>(Pending{invoke,reply,deadline,{}});
        pending_.insert(requestId,call);
        auto result = context.call("transport","request",JsonValue(JsonValue::Object{
            {"profile",JsonValue(profile_)},{"body",body}}),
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
        const auto *line = string(value,"text");
        if (!exact(value,1) || !line || call->finish) {
            fail(id,ErrorCode::Protocol,"Invalid model stream");
            return;
        }
        const auto bytes = line->toUtf8();
        const auto decoded = JsonValue::parse(bytes);
        const auto *item = std::get_if<JsonValue>(&decoded);
        if (bytes.size() > lineLimit || !item || !exact(*item,1)) {
            fail(id,ErrorCode::Protocol,"Invalid model stream");
            return;
        }
        if (const auto *text = string(*item,"text")) {
            call->textBytes += text->toUtf8().size();
            if (call->textBytes > textLimit) {
                fail(id,ErrorCode::Protocol,"Model response exceeds text limit");
            } else if (!call->reply.chunk(*item)) {
                fail(id,ErrorCode::Unsupported,"Model stream unavailable");
            }
        } else if (const auto *finish = string(*item,"finish"); finish && *finish == "stop") {
            call->finish = true;
        } else {
            fail(id,ErrorCode::Protocol,"Invalid model stream");
        }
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
        const auto code = status ? status->boundedInteger(100,599) : std::nullopt;
        if (!exact(value,1) || !code)
            call->reply.error(ErrorCode::Protocol,"Invalid transport status");
        else if (*code < 200 || *code >= 300)
            call->reply.error(ErrorCode::Unavailable,"Model endpoint rejected request");
        else if (!call->finish)
            call->reply.error(ErrorCode::Protocol,"Model stream missing finish");
        else
            call->reply.result(JsonValue(JsonValue::Object{{"finish",JsonValue(QStringLiteral("stop"))}}));
    }

    QString profile_;
    QTimer monitor_;
    QMap<QString,std::shared_ptr<Pending>> pending_;
    std::vector<Handle> handles_;
};
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args = app.arguments();
    if (args.size() != 2 || !args.at(1).startsWith("--profile=") || !id(args.at(1).mid(10)))
        return 2;
    Provider provider(args.at(1).mid(10));
    return runPlugin(provider,{{"model.chat@1"},{"transport"},{},{}});
}
