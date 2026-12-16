#include "plugins/model/stream_contract.h"
#include "plugins/storage/session/session_log.h"
#include "sdk/plugin_host.h"
#include <QCoreApplication>
#include <QCryptographicHash>
#include <QDeadlineTimer>
#include <QDir>
#include <QMap>
#include <functional>
#include <vector>

namespace {
using namespace mw::core;
using namespace mw::model;
using namespace mw::sdk;
using mw::storage::session::SessionLog;

JsonValue object(JsonValue::Object data = {}) { return JsonValue(std::move(data)); }
JsonValue str(QString value) { return JsonValue(std::move(value)); }

class Manager final : public Plugin {
    struct Operation {
        InvokeContext invoke;
        Responder reply;
        QDeadlineTimer deadline;
        QString id, text, digest;
        std::optional<Request> request;
    };
    using Work = std::shared_ptr<Operation>;
    using Done = std::function<void(const Work &,Result<JsonValue>)>;
public:
    Manager(QString workspace,QString root) : workspace_(std::move(workspace)), ledger_(std::move(root)) {}

    Result<void> activate(Context &context) override
    {
        auto opened=ledger_.open();
        if (auto *error=std::get_if<Error>(&opened))
            return *error;
        context_=&context;
        auto run=context.provide("tool.dispatch@1","run",[this](InvokeContext &invoke,const JsonValue &params,Responder &reply){
            start(invoke,params,reply);
        });
        auto lost=context.onDisconnect([this] { active_.clear(); });
        for (auto *handle : {&run,&lost}) {
            if (auto *error=std::get_if<Error>(handle))
                return *error;
            handles_.push_back(std::get<Handle>(std::move(*handle)));
        }
        return std::monostate{};
    }

    void deactivate(StopReason) override
    {
        active_.clear();
        handles_.clear();
        context_=nullptr;
        ledger_.close();
    }

private:
    QString fingerprint(const Work &op) const { return op->invoke.caller+" "+op->digest; }
    JsonValue response(const Work &op) const { return object({{"text",str(op->text)}}); }
    bool open(const Work &op) const { return !op->invoke.cancelled() && !op->deadline.hasExpired(); }

    void fail(const Work &op,ErrorCode code,const QString &message)
    {
        active_.remove(op->id);
        op->reply.error(code,message);
    }
    void complete(const Work &op)
    {
        active_.remove(op->id);
        op->reply.result(response(op));
    }
    Result<QString> mark(const Work &op,const QString &phase,const QString &expected)
    {
        return ledger_.append(workspace_,{op->id,phase,expected,"tool","user",fingerprint(op)});
    }
    void call(const Work &op,const QString &alias,const QString &method,JsonValue args,Done next,bool detached=false)
    {
        const int remaining=detached ? 5000 : int(op->deadline.remainingTime());
        if (!detached && (remaining<=0 || op->invoke.cancelled())) {
            next(op,Error{remaining<=0 ? ErrorCode::Timeout : ErrorCode::Cancelled,"Tool request ended"});
            return;
        }
        auto finish=[weak=std::weak_ptr<Operation>(op),next](Result<JsonValue> result) {
            if (auto current=weak.lock()) {
                current->request.reset();
                next(current,std::move(result));
            }
        };
        auto call=context_->call(alias,method,std::move(args),finish,remaining,detached ? QString{} : op->invoke.id);
        if (auto *error=std::get_if<Error>(&call))
            finish(*error);
        else
            op->request.emplace(std::get<Request>(std::move(call)));
    }
    void audit(const Work &op,const QString &stage,Done next,bool detached=false)
    {
        call(op,"audit","record",object({{"operationId",str(op->id)},{"caller",str(op->invoke.caller)},
            {"scope",str(workspace_)},{"tool",str("echo")},{"argsDigest",str(op->digest)},{"stage",str(stage)}}),
            std::move(next),detached);
    }
    static bool recorded(const Result<JsonValue> &result)
    {
        const auto *value=std::get_if<JsonValue>(&result);
        return value && exact(*value,0);
    }
    void start(InvokeContext &invoke,const JsonValue &params,Responder &reply)
    {
        if (invoke.scope!=workspace_) {
            reply.error(ErrorCode::Denied,"Tool manager belongs to another workspace");
            return;
        }
        const auto *operation=string(params,"operationId"), *tool=string(params,"tool");
        const auto *args=field(params,"args");
        const auto *text=args ? string(*args,"text") : nullptr;
        if (!exact(params,3) || !operation || !id(*operation) || !tool || *tool!="echo" ||
            !args || !exact(*args,1) || !text || text->toUtf8().size()>4096) {
            reply.error(ErrorCode::Invalid,"Invalid echo request");
            return;
        }
        if (active_.contains(*operation)) {
            reply.error(ErrorCode::Busy,"Tool operation already in progress");
            return;
        }
        auto op=std::make_shared<Operation>(Operation{invoke,reply,QDeadlineTimer(invoke.timeoutMs),*operation,*text,
            QString::fromLatin1(QCryptographicHash::hash(text->toUtf8(),QCryptographicHash::Sha256).toHex()),{}});
        auto prior=ledger_.list(workspace_,op->id,"0",3);
        const auto *page=std::get_if<JsonValue>(&prior);
        const auto *events=page ? field(*page,"events") : nullptr;
        if (!events || !events->array() || events->array()->size()>2) {
            reply.error(ErrorCode::Unavailable,"Cannot verify tool operation ledger");
            return;
        }
        if (!events->array()->empty()) {
            for (const auto &event : *events->array()) {
                const auto *stored=string(event,"text");
                if (!stored || *stored!=fingerprint(op)) {
                    reply.error(ErrorCode::Conflict,"Tool operation identity or parameters changed");
                    return;
                }
            }
            const auto *first=string(events->array()->front(),"operationId");
            const auto *last=string(events->array()->back(),"operationId");
            if (first && last && *first=="reserved" && *last=="completed" && events->array()->size()==2)
                reply.result(response(op));
            else if (first && *first=="denied" && events->array()->size()==1)
                reply.error(ErrorCode::Denied,"Tool operation was denied");
            else
                reply.error(ErrorCode::UnknownOutcome,"Tool operation requires reconciliation");
            return;
        }
        active_.insert(op->id,op);
        audit(op,"requested",[this](const Work &work,Result<JsonValue> result) {
            if (!recorded(result)) {
                fail(work,ErrorCode::Unavailable,"Tool audit unavailable");
                return;
            }
            approve(work);
        });
    }
    void approve(const Work &op)
    {
        call(op,"approval","confirm",object({{"operationId",str(op->id)},{"caller",str(op->invoke.caller)},
            {"tool",str("echo")},{"args",response(op)}}),[this](const Work &work,Result<JsonValue> result) {
            const auto *value=std::get_if<JsonValue>(&result);
            const auto *choice=value ? field(*value,"approved") : nullptr;
            if (!open(work) || !value || !exact(*value,1) || !choice || !choice->boolean() || !*choice->boolean()) {
                audit(work,"denied",[this](const Work &denied,Result<JsonValue> final) {
                    if (recorded(final))
                        mark(denied,"denied","0");
                    fail(denied,ErrorCode::Denied,"Tool approval denied");
                },true);
                return;
            }
            // Reserve durably before recording approval or dispatching. Any interruption after this
            // point makes the operation ineligible for redispatch, including after process restart.
            if (std::holds_alternative<Error>(mark(work,"reserved","0"))) {
                fail(work,ErrorCode::Unavailable,"Cannot reserve tool operation");
                return;
            }
            audit(work,"approved",[this](const Work &approved,Result<JsonValue> ack) {
                if (!recorded(ack) || !open(approved)) {
                    fail(approved,ErrorCode::UnknownOutcome,"Tool operation requires reconciliation");
                    return;
                }
                execute(approved);
            });
        });
    }
    void execute(const Work &op)
    {
        call(op,"executor","run",object({{"operationId",str(op->id)},{"text",str(op->text)}}),
            [this](const Work &work,Result<JsonValue> result) {
                const auto *value=std::get_if<JsonValue>(&result);
                const auto *text=value ? string(*value,"text") : nullptr;
                const bool verified=value && exact(*value,1) && text && *text==work->text;
                audit(work,verified ? "completed" : "failed",[this,verified](const Work &ended,Result<JsonValue> ack) {
                    if (!recorded(ack) || !verified || std::holds_alternative<Error>(mark(ended,"completed","1")))
                        fail(ended,ErrorCode::UnknownOutcome,"Tool result requires reconciliation");
                    else
                        complete(ended);
                },true);
            });
    }

    QString workspace_;
    SessionLog ledger_;
    Context *context_=nullptr;
    QMap<QString,Work> active_;
    std::vector<Handle> handles_;
};
}
int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args=app.arguments();
    if (args.size()!=3 || !args.at(1).startsWith("--workspace=") || !id(args.at(1).mid(12)) ||
        !args.at(2).startsWith("--tool-root=") || !QDir::isAbsolutePath(args.at(2).mid(12)))
        return 2;
    Manager manager(args.at(1).mid(12),args.at(2).mid(12));
    return runPlugin(manager,{{"tool.dispatch@1"},{"audit","approval","executor"},{},{}});
}
