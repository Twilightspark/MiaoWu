#include "contracts/action.h"
#include "contracts/model_share.h"
#include "sdk/plugin_host.h"

#include <QCoreApplication>
#include <QDeadlineTimer>
#include <QTimer>
#include <QUuid>
#include <map>
#include <vector>

namespace {
using namespace mw::action;
using namespace mw::core;
using namespace mw::sdk;

struct Target {
    QString scope, client, resource, revision, sha;
    QString connection, routeRevision;
};

struct Key {
    QString op, subject, hash;
    QString action = operation;
    JsonValue lookup() const { return object({{"operationId",str(op)}}); }
    JsonValue record(const QString &stage,const QString &outcome) const
    {
        return object({{"operationId",str(op)},{"subject",str(subject)},{"argsDigest",str(hash)},
                       {"action",str(action)},{"stage",str(stage)},{"outcome",str(outcome)}});
    }
};

JsonValue state(const Key &key,const QString &phase)
{
    return object({{"operationId",str(key.op)},{"argsDigest",str(key.hash)},{"state",str(phase)}});
}

struct History {
    bool valid = false;
    QString subject, hash, stage, outcome, action;
};

History readHistory(const Result<JsonValue> &result)
{
    const auto *data = std::get_if<JsonValue>(&result);
    const auto *events = data ? field(*data,"events") : nullptr;
    if (!events || !events->array())
        return {};
    if (events->array()->empty())
        return {true,{},{},{},{}};
    const auto &event = events->array()->back();
    const auto subject = string(event,"subject"), hash = string(event,"argsDigest"),
               stage = string(event,"stage"), outcome = string(event,"outcome");
    if (!id(subject) || !digest(hash) || !id(stage) || outcome.isEmpty())
        return {};
    const auto actionName = string(event,"action");
    if (actionName != operation && actionName != mw::share::actionName)
        return {};
    return {true,subject,hash,stage,outcome,actionName};
}

bool recorded(const Result<JsonValue> &result,bool requireNew = false)
{
    const auto *data = std::get_if<JsonValue>(&result);
    const auto *created = data ? field(*data,"created") : nullptr;
    return data && exact(*data,2) && !string(*data,"seq").isEmpty() &&
        created && created->boolean() && (!requireNew || *created->boolean());
}

class Manager final : public Plugin {
    struct Work {
        Key key;
        InvokeContext invoke;
        Responder reply;
        QDeadlineTimer deadline;
        unsigned authority;
        QString phase = "requested";
        bool stopped = false;
        bool sent = false;
        quint64 cancellableCall = 0;
        JsonValue snapshot;
        QString session, turn, modelCall, answer;
        std::optional<mw::share::Approval> share;
        int line = 0;
        bool limit = false;
    };
    using Active = std::shared_ptr<Work>;
    struct Cached {
        QString hash;
        JsonValue snapshot;
        QDeadlineTimer expiry;
        QString session, turn, modelCall;
        bool shared = false;
    };
public:
    explicit Manager(Target target) : target_(std::move(target)) {}

    Result<void> activate(Context &context) override
    {
        context_ = &context;
        QStringList methods{"submit","get","cancel"};
        if (!target_.connection.isEmpty())
            methods << "share";
        for (const auto &method : methods) {
            auto registration = context.provide(dispatchService,method,
                [this,method](InvokeContext &invoke,const JsonValue &args,Responder &reply) {
                    if (invoke.scope != target_.scope || invoke.caller != target_.client) {
                        reply.error(ErrorCode::Denied,"Action caller not authorized");
                        return;
                    }
                    if (method == "submit")
                        submit(invoke,args,reply);
                    else if (method == "share")
                        share(invoke,args,reply);
                    else
                        inspect(method,args,reply);
                });
            if (auto *error = std::get_if<Error>(&registration))
                return *error;
            handles_.push_back(std::get<Handle>(std::move(registration)));
        }
        auto lost = context.onDisconnect([this] { clear(); });
        if (auto *error = std::get_if<Error>(&lost))
            return *error;
        handles_.push_back(std::get<Handle>(std::move(lost)));
        handles_.push_back(context.watch("snapshot",[this](bool available) { binding(bound_,available); }));
        if (!target_.connection.isEmpty())
            handles_.push_back(context.watch("resume",[this](bool available) { binding(resumeBound_,available); }));
        return std::monostate{};
    }

    void deactivate(StopReason) override { clear(); handles_.clear(); context_ = nullptr; }

private:
    void binding(bool &binding,bool available)
    {
        binding = available;
        if (available)
            return;
        cache_.clear();
        ++authority_;
        if (target_.connection.isEmpty())
            return;
        for (const auto &work : active_.values()) {
            const auto current = calls_.find(work->cancellableCall);
            if (current != calls_.end())
                current->second.cancel();
        }
    }

    void clear()
    {
        bound_ = resumeBound_ = false;
        ++authority_;
        active_.clear();
        calls_.clear();
        cache_.clear();
    }

    bool authorized(const Active &work) const
    {
        return bound_ && (!work->share || resumeBound_) && authority_ == work->authority && !work->stopped &&
               !work->invoke.cancelled() && !work->deadline.hasExpired();
    }

    quint64 call(const QString &alias,const QString &method,JsonValue data,ReplyHandler done,
                int timeout = 5000,const QString &parent = {})
    {
        const auto number = ++sequence_;
        auto response = [this,number,done](Result<JsonValue> value) {
            if (calls_.erase(number))
                done(std::move(value));
        };
        auto submitted = context_->call(alias,method,std::move(data),response,timeout,parent);
        if (auto *error = std::get_if<Error>(&submitted)) {
            done(*error);
            return 0;
        }
        calls_.emplace(number,std::get<Request>(std::move(submitted)));
        return number;
    }

    void record(const QString &alias,const Key &key,const QString &phase,const QString &outcome,ReplyHandler done)
    {
        call(alias,"record",key.record(phase,outcome),std::move(done));
    }

    void fail(const Active &work,ErrorCode code,const QString &message)
    {
        active_.remove(work->key.op);
        work->reply.error(code,message);
    }

    void unknown(const Active &work)
    {
        fail(work,ErrorCode::UnknownOutcome,"Action requires reconciliation");
    }

    void finish(const Active &work,const QString &phase)
    {
        active_.remove(work->key.op);
        auto result = *state(work->key,phase).object();
        if (phase == "completed" && work->share && authorized(work))
            result.emplace("text",str(work->answer));
        if (phase == "failed" && work->limit)
            result.emplace("reason",str("proposalLimit"));
        work->reply.result(object(std::move(result)));
    }

    void submit(const InvokeContext &invoke,const JsonValue &params,const Responder &reply)
    {
        const auto op = string(params,"operationId"), session = string(params,"sessionId"),
                   turn = string(params,"turnId"), step = string(params,"stepId");
        const auto *args = field(params,"args");
        const auto resource = args ? string(*args,"resourceId") : QString{};
        const auto sha = args ? string(*args,"sha256") : QString{};
        const auto modelCall = string(params,"callId");
        const bool project = !target_.connection.isEmpty();
        if (!exact(params,project ? 7 : 6) || (project && !mw::model::vendorCallId(modelCall)) ||
            !id(op) || !id(session) || !id(turn) || !id(step) ||
            string(params,"action") != operation || !args || !exact(*args,2) || !id(resource) || !digest(sha)) {
            reply.error(ErrorCode::Invalid,"Invalid snapshot operation");
            return;
        }
        QStringList identity{"snapshot.read@1",invoke.scope,invoke.caller,op,session,turn,step,resource,target_.revision,sha,"local"};
        if (project)
            identity << modelCall;
        const Key key{op,invoke.caller,fingerprint(identity)};
        if (auto live = active_.value(op)) {
            if (live->key.hash != key.hash)
                reply.error(ErrorCode::Conflict,"Action parameters changed");
            else
                reply.result(state(key,live->phase));
            return;
        }
        if (active_.size() >= 16) {
            reply.error(ErrorCode::Busy,"Action capacity reached");
            return;
        }
        const auto work = std::make_shared<Work>(Work{key,invoke,reply,QDeadlineTimer(invoke.timeoutMs),authority_});
        work->session = session;
        work->turn = turn;
        work->modelCall = modelCall;
        active_.insert(op,work);
        call("ledger","lookup",key.lookup(),[this,work,resource,sha](Result<JsonValue> prior) {
            const auto history = readHistory(prior);
            if (!history.valid) {
                fail(work,ErrorCode::Unavailable,"Action ledger unavailable");
                return;
            }
            if (!history.stage.isEmpty()) {
                active_.remove(work->key.op);
                if (history.subject != work->key.subject || history.hash != work->key.hash)
                    work->reply.error(ErrorCode::Conflict,"Action parameters changed");
                else
                    resolve(work->key,history,work->reply,false);
                return;
            }
            if (resource != target_.resource || !authorized(work)) {
                fail(work,ErrorCode::Denied,"Snapshot target or authorization unavailable");
                return;
            }
            if (sha != target_.sha) {
                fail(work,ErrorCode::Conflict,"Snapshot version changed");
                return;
            }
            begin(work);
        });
    }

    void share(const InvokeContext &invoke,const JsonValue &params,const Responder &reply)
    {
        const auto read = string(params,"readId"), session = string(params,"sessionId"),
                   turn = string(params,"turnId"), callId = string(params,"callId");
        const auto *lineValue = field(params,"line");
        const auto line = lineValue ? lineValue->boundedInteger(1,4096) : std::nullopt;
        if (!exact(params,5) || !id(read) || !id(session) || !id(turn) || !mw::model::vendorCallId(callId) || !line) {
            reply.error(ErrorCode::Invalid,"Invalid model share selection");
            return;
        }
        auto source = cache_.find(read);
        if (!bound_ || !resumeBound_ || source == cache_.end() || source->shared || source->expiry.hasExpired() ||
            source->session != session || source->turn != turn || source->modelCall != callId ||
            !validSnapshot(source->snapshot,read,target_.resource,target_.sha)) {
            reply.error(ErrorCode::Denied,"Model share requires the current completed read");
            return;
        }
        auto lines = string(source->snapshot,"text").split('\n');
        if (*line > lines.size() || active_.size() >= 16) {
            reply.error(ErrorCode::Invalid,"Model share line unavailable");
            return;
        }
        auto selected = lines.at(*line-1);
        if (selected.endsWith('\r'))
            selected.chop(1);
        const auto payload = mw::share::linePayload(*line,selected);
        if (!payload) {
            reply.error(ErrorCode::Invalid,"Model share line cannot be sent");
            return;
        }
        const auto op = "share-"+QUuid::createUuid().toString(QUuid::WithoutBraces);
        mw::share::Approval share{op,read,session,turn,callId,target_.resource,target_.sha,
                                  target_.connection,target_.routeRevision,*payload};
        const Key key{op,invoke.caller,share.digest(invoke.scope,invoke.caller),mw::share::actionName};
        const auto work = std::make_shared<Work>(Work{key,invoke,reply,QDeadlineTimer(invoke.timeoutMs),authority_});
        work->share = std::move(share);
        work->line = *line;
        source->shared = true;
        active_.insert(op,work);
        begin(work);
    }

    void begin(const Active &work)
    {
        record("ledger",work->key,"requested","pending",[this,work](Result<JsonValue> intent) {
            if (!recorded(intent,true)) {
                fail(work,ErrorCode::Unavailable,"Cannot reserve action intent");
                return;
            }
            record("audit",work->key,"requested","pending",[this,work](Result<JsonValue> audit) {
                if (!recorded(audit)) {
                    fail(work,ErrorCode::Unavailable,"Action audit unavailable");
                    return;
                }
                if (!authorized(work))
                    stopBeforeDispatch(work,true);
                else
                    approve(work);
            });
        });
    }

    void approve(const Active &work)
    {
        work->phase = "waitingApproval";
        const auto challenge = "c" + QUuid::createUuid().toString(QUuid::Id128);
        auto display = object({{"resourceId",str(target_.resource)},{"revision",str(target_.revision)},
                               {"sha256",str(target_.sha)},{"destination",str("local")}});
        if (const auto &share = work->share)
            display = object({{"resourceId",str(share->resource)},{"revision",str(target_.revision)},
                {"sha256",str(share->resultSha)},{"destination",str(share->connection)},{"routeRevision",str(share->revision)},
                {"line",JsonValue::fromInteger(work->line)},{"payload",str(share->payload)},{"payloadSha256",str(share->payloadSha())},
                {"sessionId",str(share->session)},{"turnId",str(share->turn)},{"callId",str(share->call)},{"readId",str(share->read)}});
        work->cancellableCall = call("approval","confirm",object({{"operationId",str(work->key.op)},
            {"subject",str(work->key.subject)},{"action",str(work->key.action)},{"argsDigest",str(work->key.hash)},
            {"display",std::move(display)},{"challenge",str(challenge)}}),[this,work,challenge](Result<JsonValue> approved) {
                work->cancellableCall = 0;
                const auto *data = std::get_if<JsonValue>(&approved);
                const auto *choice = data ? field(*data,"approved") : nullptr;
                const bool matches = data && exact(*data,3) && choice && choice->boolean() && *choice->boolean() &&
                    string(*data,"challenge") == challenge && string(*data,"argsDigest") == work->key.hash;
                if (!matches || !authorized(work)) {
                    stopBeforeDispatch(work,!authorized(work));
                    return;
                }
                reserve(work);
            }, qMax(1,int(work->deadline.remainingTime())),work->invoke.id);
    }

    void stopBeforeDispatch(const Active &work,bool cancelled)
    {
        const QString phase = cancelled ? "cancelled" : "denied";
        const QString outcome = cancelled ? "CANCELLED" : "DENIED";
        record("audit",work->key,phase,outcome,[this,work,phase,outcome](Result<JsonValue>) {
            record("ledger",work->key,phase,outcome,[this,work,phase](Result<JsonValue> status) {
                if (recorded(status))
                    finish(work,phase);
                else
                    fail(work,ErrorCode::Unavailable,"Cannot record stopped action");
            });
        });
    }

    void reserve(const Active &work)
    {
        record("audit",work->key,"approved","pending",[this,work](Result<JsonValue> approval) {
            if (!recorded(approval)) {
                fail(work,ErrorCode::Unavailable,"Cannot audit action approval");
                return;
            }
            if (!authorized(work)) {
                stopBeforeDispatch(work,true);
                return;
            }
            record("ledger",work->key,"dispatching","pending",[this,work](Result<JsonValue> reserved) {
                if (!recorded(reserved,true)) {
                    unknown(work);
                    return;
                }
                if (!authorized(work)) {
                    stopBeforeDispatch(work,true);
                    return;
                }
                execute(work);
            });
        });
    }

    void execute(const Active &work)
    {
        if (work->share) {
            sendToModel(work);
            return;
        }
        work->sent = true;
        work->phase = "dispatching";
        work->cancellableCall = call("snapshot","read",object({{"operationId",str(work->key.op)},{"resourceId",str(target_.resource)},
                                       {"sha256",str(target_.sha)}}),[this,work](Result<JsonValue> result) {
            work->cancellableCall = 0;
            QString outcome;
            if (auto *data = std::get_if<JsonValue>(&result)) {
                if (validSnapshot(*data,work->key.op,target_.resource,target_.sha)) {
                    outcome = target_.sha;
                    if (authorized(work))
                        work->snapshot = std::move(*data);
                }
            } else {
                outcome = QString::fromLatin1(errorCodeName(std::get<Error>(result).code));
            }
            if (!observedOutcome(outcome)) {
                unknown(work);
                return;
            }
            record("ledger",work->key,"observed",outcome,[this,work,outcome](Result<JsonValue> saved) {
                if (!recorded(saved)) {
                    unknown(work);
                    return;
                }
                terminal(work->key,outcome,[this,work](const QString &phase) {
                    if (phase.isEmpty()) {
                        unknown(work);
                        return;
                    }
                    if (phase == "completed" && work->snapshot.object() && authorized(work)) {
                        if (cache_.size() >= 32)
                            cache_.erase(cache_.begin());
                        cache_.insert(work->key.op,Cached{work->key.hash,work->snapshot,QDeadlineTimer(120000),
                                                        work->session,work->turn,work->modelCall});
                    }
                    finish(work,phase);
                });
            });
        },qMin(5000,qMax(1,int(work->deadline.remainingTime()))),work->invoke.id);
    }

    void sendToModel(const Active &work)
    {
        const auto &share = *work->share;
        const auto read = cache_.constFind(share.read);
        if (read == cache_.cend() || read->expiry.hasExpired() ||
            !validSnapshot(read->snapshot,share.read,share.resource,share.resultSha)) {
            stopBeforeDispatch(work,true);
            return;
        }
        work->sent = true;
        work->phase = "dispatching";
        work->cancellableCall = call("resume","resume",share.request(target_.scope,target_.client),[this,work](Result<JsonValue> reply) {
            work->cancellableCall = 0;
            const auto *answer = std::get_if<JsonValue>(&reply);
            const auto text = answer ? string(*answer,"text") : QString{};
            QString outcome;
            if (answer && exact(*answer,2) && string(*answer,"kind") == "answer" &&
                !text.isEmpty() && text.toUtf8().size() <= mw::model::textLimit) {
                work->answer = text;
                outcome = work->share->payloadSha();
            } else if (const auto *error = std::get_if<Error>(&reply); error && error->code == ErrorCode::Unsupported) {
                work->limit = true;
                outcome = "INVALID";
            } else {
                unknown(work);
                return;
            }
            record("ledger",work->key,"observed",outcome,[this,work,outcome](Result<JsonValue> saved) {
                if (!recorded(saved)) {
                    unknown(work);
                    return;
                }
                terminal(work->key,outcome,[this,work](const QString &phase) {
                    if (phase.isEmpty())
                        unknown(work);
                    else
                        finish(work,phase);
                });
            });
        },qMax(1,int(work->deadline.remainingTime())),work->invoke.id);
    }

    void terminal(const Key &key,const QString &outcome,std::function<void(QString)> done)
    {
        const QString phase = digest(outcome) ? "completed" : "failed";
        record("audit",key,phase,outcome,[this,key,phase,outcome,done](Result<JsonValue> audited) {
            if (!recorded(audited)) {
                done({});
                return;
            }
            record("ledger",key,phase,outcome,[phase,done](Result<JsonValue> saved) {
                done(recorded(saved) ? phase : QString{});
            });
        });
    }

    void inspect(const QString &method,const JsonValue &args,const Responder &reply)
    {
        const auto op = string(args,"operationId");
        if (!exact(args,1) || !id(op)) {
            reply.error(ErrorCode::Invalid,"Invalid action operation ID");
            return;
        }
        if (auto work = active_.value(op)) {
            inspectActive(method,work,reply);
            return;
        }
        call("ledger","lookup",Key{op,target_.client,{}}.lookup(),[this,reply,op,method](Result<JsonValue> prior) {
            const auto history = readHistory(prior);
            if (!history.valid)
                reply.error(ErrorCode::Unavailable,"Action ledger unavailable");
            else if (history.stage.isEmpty())
                reply.error(ErrorCode::NotFound,"Action operation not found");
            else if (history.subject != target_.client)
                reply.error(ErrorCode::Denied,"Action lookup not authorized");
            else if (auto live = active_.value(op))
                inspectActive(method,live,reply);
            else
                resolve(Key{op,history.subject,history.hash,history.action},history,reply,
                        method == "get" && history.action == operation);
        });
    }

    void inspectActive(const QString &method,const Active &work,const Responder &reply)
    {
        if (method != "cancel") {
            reply.result(state(work->key,work->phase));
            return;
        }
        work->stopped = true;
        const auto current = calls_.find(work->cancellableCall);
        if (current != calls_.end())
            current->second.cancel();
        reply.result(state(work->key,work->sent ? "needsReview" : "cancelling"));
    }

    void resolve(const Key &key,const History &history,const Responder &reply,bool includeResult)
    {
        if (history.stage == "observed") {
            terminal(key,history.outcome,[key,reply](const QString &phase) {
                auto values = *state(key,phase.isEmpty() ? "needsReview" : phase).object();
                if (phase == "completed")
                    values.emplace("resultExpired",JsonValue(true));
                reply.result(object(std::move(values)));
            });
            return;
        }
        if (history.stage == "requested") {
            // A prior manager left no dispatch reservation. A new explicit operation can be approved.
            record("audit",key,"cancelled","CANCELLED",[this,key,reply](Result<JsonValue>) {
                record("ledger",key,"cancelled","CANCELLED",[key,reply](Result<JsonValue> saved) {
                    reply.result(state(key,recorded(saved) ? "cancelled" : "needsReview"));
                });
            });
            return;
        }
        auto values = *state(key,history.stage == "dispatching" ? "needsReview" : history.stage).object();
        if (history.stage == "completed" && includeResult) {
            const auto cached = cache_.constFind(key.op);
            if (bound_ && cached != cache_.cend() && cached->hash == key.hash && !cached->expiry.hasExpired())
                values.emplace("snapshot",cached->snapshot);
            else
                values.emplace("resultExpired",JsonValue(true));
        }
        reply.result(object(std::move(values)));
    }

    Target target_;
    Context *context_ = nullptr;
    unsigned authority_ = 0;
    bool bound_ = false, resumeBound_ = false;
    quint64 sequence_ = 0;
    std::vector<Handle> handles_;
    std::map<quint64,Request> calls_;
    QMap<QString,Active> active_;
    QMap<QString,Cached> cache_;
};
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    QSet<QString> keys{"workspace","client","resource","revision","digest"};
    const bool sharing = app.arguments().size() == 8;
    if (sharing)
        keys.unite({"connection","route-revision"});
    const auto args = options(app.arguments(),keys);
    if (!args || !id(args->value("workspace")) || !id(args->value("client")) || !id(args->value("resource")) ||
        !id(args->value("revision")) || !digest(args->value("digest")) ||
        (sharing && (!id(args->value("connection")) || !id(args->value("route-revision")))))
        return 2;
    Manager manager({args->value("workspace"),args->value("client"),args->value("resource"),
                     args->value("revision"),args->value("digest"),args->value("connection"),args->value("route-revision")});
    QSet<QString> calls{"ledger","audit","approval","snapshot"};
    if (sharing)
        calls.insert("resume");
    return runPlugin(manager,{{dispatchService},calls,{},{}});
}
