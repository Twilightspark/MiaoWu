#include "sdk/plugin_host.h"
#include "contracts/ui/surface_contract.h"

#include <QCoreApplication>
#include <QUuid>
#include <QTimer>
#include <QElapsedTimer>
#include <map>

namespace {
using namespace mw::core;
using namespace mw::sdk;
using mw::ui::field;

JsonValue object(JsonValue::Object data = {}) { return JsonValue(std::move(data)); }

QString text(const JsonValue &value,const QString &key)
{
    const auto *entry = field(value,key);
    return entry && entry->string() ? *entry->string() : QString();
}

class Page final : public Plugin {
    using Callback = std::function<void(Result<JsonValue>)>;
public:
    explicit Page(bool watchHost) : watchHost_(watchHost) {}

    Result<void> activate(Context &context) override
    {
        context_ = &context;
        auto open = context.provide("ui.view.demo@1","open",[this](InvokeContext &ctx,const JsonValue &value,Responder &reply) {
            if (!value.object() || !value.object()->empty()) {
                reply.error(ErrorCode::Invalid,QStringLiteral("Expected empty page open parameters"));
                return;
            }
            if (!owner_.isEmpty() && (owner_ != ctx.caller || scope_ != ctx.scope)) {
                reply.error(ErrorCode::Denied,QStringLiteral("Page has a different host"));
                return;
            }
            if (!view_.isEmpty()) {
                reply.result(object({{"viewId",JsonValue(view_)}}));
                return;
            }
            if (opening_) {
                reply.error(ErrorCode::Busy,QStringLiteral("Page is opening"));
                return;
            }
            owner_ = ctx.caller;
            scope_ = ctx.scope;
            opening_ = true;
            call("surface","capabilities",object(),ctx.id,ctx.timeoutMs,
                 [this, reply, ctx](Result<JsonValue> result) {
                if (const auto *error = std::get_if<Error>(&result)) {
                    opening_ = false;
                    reply.error(error->code,error->message);
                    return;
                }
                const auto *components = field(std::get<JsonValue>(result),"components");
                QSet<QString> names;
                if (components && components->array())
                    for (const auto &item : *components->array())
                        if (item.string())
                            names.insert(*item.string());
                QSet<QString> missing{"column@1","input@1","button@1","label@1"};
                missing.subtract(names);
                if (!missing.isEmpty()) {
                    opening_ = false;
                    auto required = missing.values();
                    required.sort();
                    reply.error(ErrorCode::Unsupported,QStringLiteral("Missing desktop components: ")+required.join(", "));
                    return;
                }
                panel_ = names.contains("panel@1");
                mount(ctx,[this,reply](Result<JsonValue> mounted) {
                    opening_ = false;
                    if (const auto *error = std::get_if<Error>(&mounted))
                        reply.error(error->code,error->message);
                    else
                        reply.result(object({{"viewId",JsonValue(view_)}}));
                });
            });
        });
        if (const auto *error = std::get_if<Error>(&open))
            return *error;
        handles_.push_back(std::get<Handle>(std::move(open)));

        auto action = context.provide("ui.view.demo@1","action",
            [this](InvokeContext &ctx,const JsonValue &args,Responder &reply) { act(ctx,args,reply); });
        if (const auto *error = std::get_if<Error>(&action))
            return *error;
        handles_.push_back(std::get<Handle>(std::move(action)));
        if (watchHost_) {
            auto offline = context.subscribe("system.offline",[this](const JsonValue &event) {
                const auto *data = field(event,"data");
                if (!owner_.isEmpty() && text(event,"source") == "kernel" && data &&
                    text(*data,"instance") == owner_)
                    forgetHost();
            });
            if (const auto *error = std::get_if<Error>(&offline))
                return *error;
            handles_.push_back(std::get<Handle>(std::move(offline)));
        }
        auto disconnected = context.onDisconnect([this] { forgetHost(); });
        if (const auto *error = std::get_if<Error>(&disconnected))
            return *error;
        handles_.push_back(std::get<Handle>(std::move(disconnected)));
        return std::monostate{};
    }
    void deactivate(StopReason) override
    {
        pending_.clear();
        handles_.clear();
        context_ = nullptr;
    }

private:
    void forgetHost()
    {
        ++generation_;
        pending_.clear();
        view_.clear();
        revision_.clear();
        owner_.clear();
        scope_.clear();
        opening_ = sending_ = false;
    }

    void call(const QString &alias,const QString &method,JsonValue args,const QString &parent,int timeout,
              Callback callback)
    {
        const auto serial = ++serial_;
        auto completion = [this,generation = generation_,serial,callback = std::move(callback)]
                          (Result<JsonValue> result) {
            pending_.erase(serial);
            if (generation == generation_)
                callback(std::move(result));
        };
        auto result = context_->call(alias,method,std::move(args),completion,timeout,parent);
        if (auto *request = std::get_if<Request>(&result))
            pending_.emplace(serial,std::move(*request));
        else
            completion(std::get<Error>(result));
    }

    JsonValue tree() const
    {
        const auto label = object({{"type",JsonValue(QStringLiteral("label@1"))},{"id",JsonValue(QStringLiteral("answer"))},
            {"text",JsonValue(answer_)}});
        const auto input = object({{"type",JsonValue(QStringLiteral("input@1"))},{"id",JsonValue(QStringLiteral("message"))},
            {"text",JsonValue(draft_)}});
        const auto button = object({{"type",JsonValue(QStringLiteral("button@1"))},{"id",JsonValue(QStringLiteral("send"))},
            {"text",JsonValue(QString::fromUtf8(u8"发送"))},{"action",JsonValue(QStringLiteral("send"))}});
        return object({{"type",JsonValue(panel_ ? QStringLiteral("panel@1") : QStringLiteral("column@1"))},{"id",JsonValue(QStringLiteral("root"))},
            {"children",JsonValue(JsonValue::Array{input,button,label})}});
    }

    void mount(const InvokeContext &ctx,Callback done)
    {
        const auto id = QStringLiteral("view-")+QUuid::createUuid().toString(QUuid::WithoutBraces);
        call("surface","mount",object({{"viewId",JsonValue(id)},{"tree",tree()}}),ctx.id,ctx.timeoutMs,
             [this,id,done = std::move(done)](Result<JsonValue> result) {
            if (const auto *value = std::get_if<JsonValue>(&result)) {
                const auto revision = text(*value,"revision");
                if (revision != "1") {
                    done(Error{ErrorCode::Protocol,QStringLiteral("Unexpected initial view revision")});
                    return;
                }
                view_ = id;
                revision_ = revision;
            }
            done(std::move(result));
        });
    }

    void act(const InvokeContext &ctx,const JsonValue &args,Responder reply)
    {
        if (ctx.caller != owner_ || ctx.scope != scope_) {
            reply.error(ErrorCode::Denied,QStringLiteral("Action from another host"));
            return;
        }
        if (view_.isEmpty() || text(args,"viewId") != view_) {
            reply.error(ErrorCode::Conflict,QStringLiteral("View no longer active"));
            return;
        }
        const auto *values = field(args,"values");
        const auto *message = values ? field(*values,"message") : nullptr;
        const auto name = text(args,"action");
        if (!args.object() || args.object()->size() != 3 || !message || !message->string() ||
            (name != "change" && name != "send")) {
            reply.error(ErrorCode::Invalid,QStringLiteral("Invalid page action"));
            return;
        }
        const auto &input = *message->string();
        const bool valid = input.toUtf8().size() <= 4096;
        if (valid)
            draft_ = input;
        if (name == "change") {
            reply.result(object());
            return;
        }
        if (sending_) {
            reply.error(ErrorCode::Busy,QStringLiteral("Echo in progress"));
            return;
        }
        sending_ = true;
        if (!valid) {
            answer_ = QString::fromUtf8(u8"消息超过 4096 字节");
            patch(ctx,reply);
            return;
        }
        QElapsedTimer elapsed;
        elapsed.start();
        echo(ctx,reply,input,elapsed,0);
    }

    void echo(InvokeContext ctx,Responder reply,QString input,QElapsedTimer elapsed,int attempt)
    {
        const auto left = ctx.timeoutMs - elapsed.elapsed();
        if (ctx.cancelled() || left <= 0) {
            sending_ = false;
            return;
        }
        call("echo","echo",object({{"text",JsonValue(input)}}),ctx.id,int(left),
             [this,ctx,reply,input,elapsed,attempt](Result<JsonValue> result) {
            // Only the pure echo read can retry. Never replay an action across a disconnect.
            const auto *error = std::get_if<Error>(&result);
            const int delay = 150 << attempt;
            if (error && (error->code == ErrorCode::Unavailable || error->code == ErrorCode::Busy)
                && attempt < 3 && !ctx.cancelled() && elapsed.elapsed()+delay < qMin(10000,ctx.timeoutMs)) {
                QTimer::singleShot(delay,&retryOwner_,[this,ctx,reply,input,elapsed,attempt,generation=generation_] {
                    if (generation == generation_ && context_)
                        echo(ctx,reply,input,elapsed,attempt+1);
                });
                return;
            }
            if (const auto *value = std::get_if<JsonValue>(&result))
                answer_ = text(*value,"text");
            else
                answer_ = QString::fromUtf8(u8"回声失败 ") + QString::fromLatin1(errorCodeName(error->code));
            patch(ctx,reply);
        });
    }

    void patch(const InvokeContext &ctx,Responder reply)
    {
        auto change = object({{"id",JsonValue(QStringLiteral("answer"))},{"text",JsonValue(answer_)}});
        const auto done = [this,reply](Result<JsonValue> result) {
            sending_ = false;
            if (const auto *error = std::get_if<Error>(&result))
                reply.error(error->code,error->message);
            else
                reply.result(object());
        };
        const auto old = view_;
        call("surface","patch",object({{"viewId",JsonValue(old)},{"base",JsonValue(revision_)},
            {"changes",JsonValue(JsonValue::Array{change})}}),ctx.id,ctx.timeoutMs,
             [this,ctx,old,done](Result<JsonValue> result) {
            if (const auto *value = std::get_if<JsonValue>(&result)) {
                revision_ = text(*value,"revision");
                done(std::move(result));
            } else if (std::get<Error>(result).code == ErrorCode::Conflict) {
                view_.clear();
                call("surface","unmount",object({{"viewId",JsonValue(old)}}),ctx.id,ctx.timeoutMs,
                     [this,ctx,done](Result<JsonValue> removed) {
                    if (std::holds_alternative<Error>(removed))
                        done(std::move(removed));
                    else
                        mount(ctx,done);
                });
            } else {
                done(std::move(result));
            }
        });
    }

    QObject retryOwner_;
    Context *context_ = nullptr;
    std::vector<Handle> handles_;
    std::map<quint64,Request> pending_;
    quint64 generation_ = 0, serial_ = 0;
    QString owner_, scope_, view_, revision_, draft_;
    QString answer_ = QString::fromUtf8(u8"等待输入");
    const bool watchHost_;
    bool panel_ = false, opening_ = false, sending_ = false;
};
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const bool watchHost = app.arguments().contains(QStringLiteral("--watch-host"));
    Page page(watchHost);
    return mw::sdk::runPlugin(page,{{"ui.view.demo@1"},{"surface","echo"},
        watchHost ? QSet<QString>{"system.offline"} : QSet<QString>{}});
}
