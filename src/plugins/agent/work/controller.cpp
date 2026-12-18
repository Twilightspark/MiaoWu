#include "controller.h"
#include "contracts/task.h"
#include "plugins/model/plan_contract.h"
#include "plugins/model/stream_contract.h"
#include <QMap>
#include <QTimer>
#include <vector>

namespace mw::work {
using namespace action;
using namespace task;
using namespace core;
using namespace sdk;

namespace {
const auto invalid = Error{ErrorCode::Invalid,"Invalid work control request"};
const auto protocol = Error{ErrorCode::Protocol,"Invalid task or session receipt"};

void reply(const Responder &output,const Result<JsonValue> &result)
{
    if (const auto *failure = std::get_if<Error>(&result))
        output.error(failure->code,failure->message);
    else
        output.result(std::get<JsonValue>(result));
}

JsonValue publicView(const JsonValue &state)
{
    auto fields = *state.object();
    fields.erase("lease");
    return object(std::move(fields));
}

bool view(const JsonValue &state)
{
    return state.object() && id(string(state,"taskId")) && id(string(state,"sessionId")) && cursor(state,"revision") &&
        number(state,"step",0,stepCount) && number(state,"attempts",0,maximumAttempts) && id(string(state,"state"));
}
}

struct Controller::Runtime {
    struct Start {
        JsonValue request,state;
        QString goal, session, turn, after = "0", lastKind, lastTurn, userSeq, endSeq;
        std::vector<Responder> waiters;
    };
    struct Run {
        JsonValue state;
        QString lease;
        quint64 operation = 0;
    };
    using StartPtr = std::shared_ptr<Start>;
    using RunPtr = std::shared_ptr<Run>;

    Context &context;
    QString workspace,client,resource,digest;
    std::function<bool(const QString &)> chatting;
    QMap<QString,StartPtr> starts;
    QMap<QString,RunPtr> running;
    QSet<QString> acquiring;
    QList<JsonValue> queued;
    std::map<quint64,Request> calls;
    std::vector<Handle> handles;
    std::shared_ptr<int> alive = std::make_shared<int>(0);
    quint64 epoch = 0, serial = 0;
    bool ready = false;
    const bool localModel;

    Runtime(Context &ctx,QString scope,QString owner,std::function<bool(const QString &)> busy,
            QString taskResource,QString taskDigest,bool local)
        : context(ctx),workspace(std::move(scope)),client(std::move(owner)),
          resource(std::move(taskResource)),digest(std::move(taskDigest)),chatting(std::move(busy)),localModel(local) {}

    ~Runtime() { alive.reset(); reset(); }

    void reset()
    {
        ready = false;
        ++epoch;
        starts.clear();
        running.clear();
        acquiring.clear();
        queued.clear();
        calls.clear();
    }

    quint64 call(const QString &alias,const QString &method,JsonValue args,ReplyHandler done,int timeout = 7000,
                 ChunkHandler chunks = {})
    {
        const auto id = ++serial;
        auto result = context.call(alias,method,std::move(args),
            [this,id,current = epoch,live = std::weak_ptr<int>(alive),done](Result<JsonValue> outcome) {
            if (!live.expired() && current == epoch && calls.erase(id))
                done(std::move(outcome));
            },timeout,{},std::move(chunks));
        if (const auto *error = std::get_if<Error>(&result)) {
            done(*error);
            return 0;
        }
        calls.emplace(id,std::get<Request>(std::move(result)));
        return id;
    }

    void recoverJournal()
    {
        call("taskWrite","recover",object(),[this](Result<JsonValue> result) {
            const auto *error = std::get_if<Error>(&result);
            if (!error) {
                ready = true;
                return;
            }
            // A startup peer may see the binding before demand activation is available.
            if (error->code == ErrorCode::Unavailable || error->code == ErrorCode::Busy)
                QTimer::singleShot(500,[this,current = epoch,live = std::weak_ptr<int>(alive)] {
                    if (!live.expired() && epoch == current && !ready)
                        recoverJournal();
                });
        });
    }

    void dispatchControl(const QString &method,const InvokeContext &invoke,const JsonValue &params,
                         const Responder &out,int remaining)
    {
        if (invoke.cancelled())
            return;
        if (ready) {
            if (method == "start")
                begin(params,out);
            else
                control(method,params,out);
            return;
        }
        if (remaining <= 0) {
            out.error(ErrorCode::Unavailable,"Task journal is recovering");
            return;
        }
        // A fast desktop can submit before the first successful recovery.
        QTimer::singleShot(100,[this,current = epoch,live = std::weak_ptr<int>(alive),
                                method,invoke,params,out,remaining] {
            if (live.expired() || current != epoch) {
                out.error(ErrorCode::Unavailable,"Task binding changed");
                return;
            }
            dispatchControl(method,invoke,params,out,remaining-1);
        });
    }

    Result<void> activate()
    {
        for (const QString method : {"start","stop","resume"}) {
            auto registration = context.provide(controlService,method,[this,method](InvokeContext &invoke,const JsonValue &params,Responder &out) {
                if (invoke.scope != workspace || invoke.caller != client) {
                    out.error(ErrorCode::Denied,"Work control is outside the project grant");
                    return;
                }
                dispatchControl(method,invoke,params,out,qMin(20,invoke.timeoutMs/100));
            });
            if (const auto *error = std::get_if<Error>(&registration))
                return *error;
            handles.push_back(std::get<Handle>(std::move(registration)));
        }
        auto disconnected = context.onDisconnect([this] { reset(); });
        if (const auto *error = std::get_if<Error>(&disconnected))
            return *error;
        handles.push_back(std::get<Handle>(std::move(disconnected)));
        handles.push_back(context.watch("taskWrite",[this](bool bound) {
            reset();
            if (bound)
                recoverJournal();
        }));
        return std::monostate{};
    }

    void goal(const QString &session,const QString &ref,ReplyHandler done)
    {
        call("read","lookup",object({{"sessionId",str(session)},{"operationId",str(ref)}}),
            [session,ref,done](Result<JsonValue> result) {
                if (const auto *error = std::get_if<Error>(&result)) {
                    done(*error);
                    return;
                }
                const auto *event = field(std::get<JsonValue>(result),"event");
                if (!event || string(*event,"sessionId") != session || string(*event,"operationId") != ref ||
                    string(*event,"kind") != "user" || !text(string(*event,"text"),4096))
                    done(Error{ErrorCode::Denied,"Task goal is not a saved user request in this session"});
                else
                    done(*event);
            });
    }

    void completeStart(const StartPtr &start,Result<JsonValue> result)
    {
        starts.remove(start->session);
        for (const auto &output : start->waiters)
            reply(output,result);
        if (const auto *value = std::get_if<JsonValue>(&result); value && string(*value,"state") == "queued")
            enqueue(*value);
    }

    void begin(const JsonValue &input,const Responder &out)
    {
        if (!startInput(input)) {
            reply(out,invalid);
            return;
        }
        const auto session = string(input,"sessionId"), turn = string(input,"turnId");
        if (const auto existing = starts.value(session)) {
            if (existing->turn == turn && string(existing->request,"goalRef") == string(input,"goalRef") &&
                existing->waiters.size() < 16)
                existing->waiters.push_back(out);
            else
                out.error(ErrorCode::Busy,"Session is accepting another task");
            return;
        }
        if (chatting(session) || starts.size() >= 8) {
            out.error(ErrorCode::Busy,"Session already has a pending write");
            return;
        }
        auto start = std::make_shared<Start>();
        start->request = input;
        start->session = session;
        start->turn = turn;
        start->waiters.push_back(out);
        starts.insert(session,start);
        goal(session,string(input,"goalRef"),[this,start](Result<JsonValue> found) {
            if (const auto *error = std::get_if<Error>(&found)) {
                completeStart(start,*error);
                return;
            }
            const auto &event = std::get<JsonValue>(found);
            if (string(event,"turnId") == start->turn) {
                completeStart(start,Error{ErrorCode::Conflict,"Use a new conversation turn for task acceptance"});
                return;
            }
            start->goal = string(event,"text");
            call("taskWrite","create",start->request,[this,start](Result<JsonValue> created) {
                const auto *state = std::get_if<JsonValue>(&created);
                if (!state || !view(*state)) {
                    completeStart(start,state ? Result<JsonValue>(protocol) : created);
                    return;
                }
                if (!string(*state,"receiptSeq").isEmpty()) {
                    completeStart(start,*state);
                    return;
                }
                start->state = *state;
                history(start);
            });
        });
    }

    QString acceptance(const Start &start) const
    {
        return QString::fromUtf8(u8"已受理任务 %1。进度与结果可按任务号查询。").arg(string(start.state,"taskId"));
    }

    void history(const StartPtr &start)
    {
        call("read","list",object({{"sessionId",str(start->session)},{"after",str(start->after)},
                                   {"limit",JsonValue::fromInteger(100)}}),[this,start](Result<JsonValue> result) {
            const auto *value = std::get_if<JsonValue>(&result);
            const auto *events = value ? field(*value,"events") : nullptr, *more = value ? field(*value,"more") : nullptr;
            if (!events || !events->array() || !more || !more->boolean() || (*more->boolean() && events->array()->empty())) {
                completeStart(start,value ? Result<JsonValue>(protocol) : result);
                return;
            }
            for (const auto &row : *events->array()) {
                start->lastTurn = string(row,"turnId");
                start->lastKind = string(row,"kind");
                start->after = string(row,"seq");
                if (start->lastTurn != start->turn)
                    continue;
                const auto operation = string(row,"operationId");
                if (operation == start->turn+"-user" && start->lastKind == "user" && string(row,"text") == start->goal)
                    start->userSeq = start->after;
                else if (!start->userSeq.isEmpty() && operation == start->turn+"-end" && start->lastKind == "assistant" &&
                         string(row,"text") == acceptance(*start))
                    start->endSeq = start->after;
                else {
                    completeStart(start,Error{ErrorCode::Conflict,"Task turn already has a different event"});
                    return;
                }
            }
            if (*more->boolean())
                history(start);
            else if (!start->endSeq.isEmpty())
                saveReceipt(start,start->endSeq);
            else if ((start->lastKind == "user" && start->lastTurn != start->turn) ||
                     (!start->userSeq.isEmpty() && start->userSeq != start->after))
                completeStart(start,Error{ErrorCode::Conflict,"Task turn cannot attach after a different unfinished turn"});
            else
                writeTurn(start,start->userSeq.isEmpty());
        });
    }

    void writeTurn(const StartPtr &start,bool user)
    {
        const auto kind = user ? "user" : "assistant";
        const auto eventId = start->turn+(user ? "-user" : "-end");
        const auto text = user ? start->goal : acceptance(*start);
        call("write","append",object({{"sessionId",str(start->session)},{"expectedSeq",str(start->after)},
            {"operationId",str(eventId)},{"turnId",str(start->turn)},{"kind",str(kind)},{"text",str(text)}}),
            [this,start,user](Result<JsonValue> result) {
                const auto *value = std::get_if<JsonValue>(&result);
                const auto seq = value ? string(*value,"seq") : QString{};
                if (seq.isEmpty()) {
                    // The next explicit start reconciles the turn's durable, deterministic event IDs.
                    completeStart(start,value ? Result<JsonValue>(protocol) : result);
                    return;
                }
                start->after = seq;
                if (user)
                    writeTurn(start,false);
                else
                    saveReceipt(start,seq);
            });
    }

    void saveReceipt(const StartPtr &start,const QString &seq)
    {
        append(start->state,"accepted",fresh("ev"),object({{"receiptSeq",str(seq)}}),{},
               [this,start](Result<JsonValue> result) { completeStart(start,std::move(result)); });
    }

    JsonValue::Object identity(const JsonValue &state,const QString &eventId) const
    {
        return {{"taskId",str(string(state,"taskId"))},{"sessionId",str(string(state,"sessionId"))},
            {"expectedRevision",str(string(state,"revision"))},{"eventId",str(eventId)}};
    }

    void append(const JsonValue &state,const QString &type,const QString &eventId,const JsonValue &payload,
                const QString &lease,ReplyHandler done)
    {
        auto args = identity(state,eventId);
        args.emplace("type",str(type));
        args.emplace("payload",payload);
        if (!lease.isEmpty())
            args.emplace("lease",str(lease));
        call("taskWrite","append",object(std::move(args)),std::move(done));
    }

    void control(const QString &method,const JsonValue &params,const Responder &out)
    {
        const auto session = string(params,"sessionId"), key = string(params,"taskId"), req = string(params,"requestId");
        const auto revision = cursor(params,"expectedRevision");
        if (!exact(params,4) || !id(session) || !id(key) || !id(req) || !revision || *revision < 1) {
            reply(out,invalid);
            return;
        }
        const auto event = "cmd"+fingerprint({session,req});
        call("taskRead","get",object({{"sessionId",str(session)},{"taskId",str(key)}}),
             [this,method,event,revision,key,out](Result<JsonValue> result) {
            const auto *state = std::get_if<JsonValue>(&result);
            if (!state || !view(*state)) {
                reply(out,state ? Result<JsonValue>(protocol) : result);
                return;
            }
            const auto phase = string(*state,"state");
            if (method == "stop") {
                auto fields = *state->object();
                fields["revision"] = str(QString::number(*revision));
                append(object(std::move(fields)),"stop",event,object(),{},[this,key,out](Result<JsonValue> stopped) {
                    const auto *value = std::get_if<JsonValue>(&stopped);
                    if (!value || string(*value,"state") != "stopping") {
                        reply(out,stopped);
                        return;
                    }
                    const auto job = running.take(key);
                    if (job) {
                        const auto pending = calls.find(job->operation);
                        if (pending != calls.end())
                            pending->second.cancel();
                    }
                    const auto read = pendingRead(*value);
                    if (read.isEmpty()) {
                        settleStop(*value,out);
                    } else {
                        call("actions","cancel",object({{"operationId",str(read)}}),
                            [this,state = *value,out](Result<JsonValue>) { reconcile(state,out,4); });
                    }
                });
                return;
            }
            if (cursor(*state,"revision") != revision) {
                out.error(ErrorCode::Conflict,"Task revision changed");
                return;
            }
            if (phase == "needsReview" && !pendingRead(*state).isEmpty())
                reconcile(*state,out,0);
            else if (phase == "failed")
                call("taskWrite","retry",object(identity(*state,event)),[this,out](Result<JsonValue> child) {
                    if (const auto *value = std::get_if<JsonValue>(&child); value && view(*value))
                        acquire(*value,fresh("ev"),[out](Result<JsonValue> resumed) { reply(out,resumed); });
                    else
                        reply(out,child);
                });
            else
                acquire(*state,event,[out](Result<JsonValue> resumed) { reply(out,resumed); });
        });
    }

    static QString pendingRead(const JsonValue &state)
    {
        const auto read = string(state,"readId");
        return id(read) && read == string(state,"operationId") ? read : QString{};
    }

    static QString readOutcome(const Result<JsonValue> &value,const QString &operation)
    {
        if (const auto *result = std::get_if<JsonValue>(&value)) {
            const auto state = string(*result,"state");
            if (string(*result,"operationId") == operation && action::digest(string(*result,"argsDigest")) &&
                (state == "completed" || state == "cancelled" || state == "denied" || state == "failed"))
                return state;
        }
        return {};
    }

    void settleStop(const JsonValue &state,const Responder &out)
    {
        append(state,"settle",fresh("ev"),object(),{},
               [this,out](Result<JsonValue> final) { reply(out,final); pump(); });
    }

    void reconcile(const JsonValue &state,const Responder &out,int retries)
    {
        const auto operation = pendingRead(state);
        call("actions","get",object({{"operationId",str(operation)}}),
            [this,state,out,retries,operation](Result<JsonValue> result) {
                auto outcome = readOutcome(result,operation);
                if (const auto *error = std::get_if<Error>(&result); error && error->code == ErrorCode::NotFound)
                    outcome = "notStarted";
                if (!outcome.isEmpty()) {
                    append(state,"readOutcome",fresh("ev"),object({{"operationId",str(operation)},{"outcome",str(outcome)}}),{},
                           [this,out](Result<JsonValue> saved) { reply(out,saved); pump(); });
                } else if (retries > 0) {
                    QTimer::singleShot(100,[this,live = std::weak_ptr<int>(alive),current = epoch,state,out,retries] {
                        if (!live.expired() && current == epoch)
                            reconcile(state,out,retries-1);
                    });
                } else if (string(state,"state") == "stopping") {
                    settleStop(state,out);
                } else {
                    out.error(ErrorCode::Conflict,"Snapshot outcome still requires reconciliation");
                }
            });
    }

    void enqueue(const JsonValue &state)
    {
        const auto key = string(state,"taskId");
        if (running.contains(key) || acquiring.contains(key))
            return;
        for (const auto &item : queued)
            if (string(item,"taskId") == key)
                return;
        queued.append(state);
        pump();
    }

    void pump()
    {
        while (!queued.isEmpty() && acquiring.size()+running.size() < 4)
            acquire(queued.takeFirst(),fresh("ev"),{});
    }

    void acquire(const JsonValue &state,const QString &event,ReplyHandler done)
    {
        const auto key = string(state,"taskId");
        if (acquiring.contains(key) || running.contains(key) || acquiring.size()+running.size() >= 4) {
            if (done)
                done(Error{ErrorCode::Busy,"Task scheduler is at capacity"});
            return;
        }
        acquiring.insert(key);
        append(state,"lease",event,object(),{},[this,key,done](Result<JsonValue> result) {
            acquiring.remove(key);
            const auto *value = std::get_if<JsonValue>(&result);
            if (!value || !view(*value) || !id(string(*value,"lease"))) {
                if (done)
                    done(value ? Result<JsonValue>(protocol) : result);
                pump();
                return;
            }
            auto job = std::make_shared<Run>(Run{publicView(*value),string(*value,"lease")});
            running.insert(key,job);
            if (done)
                done(job->state);
            advance(key,job);
        });
    }

    bool current(const QString &key,const RunPtr &job) const { return running.value(key) == job; }

    void update(const QString &key,const RunPtr &job,const QString &type,const JsonValue &body,
                std::function<void()> next = {})
    {
        append(job->state,type,fresh("ev"),body,job->lease,[this,key,job,next](Result<JsonValue> result) {
            if (!current(key,job))
                return;
            const auto *value = std::get_if<JsonValue>(&result);
            if (!value || !view(*value) || !next) {
                running.remove(key);
                pump();
                return;
            }
            job->state = *value;
            next();
        });
    }

    void pause(const QString &key,const RunPtr &job,const QString &reason,bool failed = false)
    {
        update(key,job,failed ? "failure" : "pause",object({{"reason",str(reason)},
            {"operationId",str(string(job->state,"operationId"))}}));
    }

    void advance(const QString &key,const RunPtr &job)
    {
        const auto step = number(job->state,"step",0,stepCount);
        if (*step == stepCount) {
            update(key,job,"finish",object());
            return;
        }
        if (*number(job->state,"attempts",0,maximumAttempts) == maximumAttempts) {
            pause(key,job,"budgetExhausted");
            return;
        }
        const auto session = string(job->state,"sessionId"), ref = string(job->state,"goalRef");
        goal(session,ref,[this,key,job,step](Result<JsonValue> found) {
            if (!current(key,job))
                return;
            const auto *event = std::get_if<JsonValue>(&found);
            if (!event) {
                pause(key,job,"goalUnavailable");
                return;
            }
            const auto operation = fresh("model");
            const auto question = string(*event,"text");
            update(key,job,"dispatch",object({{"operationId",str(operation)}}),[this,key,job,step,operation,question] {
                model(key,job,*step,operation,question);
            });
        });
    }

    void model(const QString &key,const RunPtr &job,int step,const QString &operation,const QString &goalText)
    {
        const auto previous = string(job->state,"summary");
        const auto instruction = step == 0 ? QStringLiteral("Give a short plan for this user request.\n") :
            QStringLiteral("Answer the user request using this prior plan as context.\n")+previous+"\n";
        const auto message = object({{"role",str("user")},{"text",str(instruction+goalText)}});
        auto completed = [this,key,job,operation,previous,step](Result<JsonValue> result) {
            job->operation = 0;
            if (!current(key,job))
                return;
            if (const auto *error = std::get_if<Error>(&result)) {
                if (error->code == ErrorCode::UnknownOutcome || error->code == ErrorCode::Cancelled)
                    update(key,job,"unconfirmed",object({{"operationId",str(operation)}}));
                else if (error->code == ErrorCode::Timeout)
                    pause(key,job,"modelTimeout");
                else if (error->code == ErrorCode::Protocol || error->code == ErrorCode::Invalid)
                    pause(key,job,"modelProtocol",true);
                else
                    pause(key,job,"modelUnavailable");
                return;
            }
            const auto &value = std::get<JsonValue>(result);
            if (string(value,"kind") == "proposal" && step == stepCount-1 && !resource.isEmpty()) {
                proposeRead(key,job,operation,value);
                return;
            }
            if (!exact(value,2) || string(value,"kind") != "answer" || !field(value,"text") || !field(value,"text")->string()) {
                pause(key,job,"modelProtocol",true);
                return;
            }
            auto summary = string(value,"text").trimmed().left(256);
            if (!summary.isEmpty() && summary.at(summary.size()-1).isHighSurrogate())
                summary.chop(1);
            if (!text(summary,maximumSummaryBytes) || summary.simplified() == previous.simplified()) {
                pause(key,job,"noProgress");
                return;
            }
            update(key,job,"result",object({{"operationId",str(operation)},{"summary",str(summary)}}),
                   [this,key,job] { advance(key,job); });
        };
        const auto messages = JsonValue(JsonValue::Array{message});
        if (localModel) {
            struct Stream { QString text; int bytes = 0; bool invalid = false; };
            auto output = std::make_shared<Stream>();
            auto request = object({{"turnId",str(operation)},{"messages",messages}});
            job->operation = call("model","generate",std::move(request),
                [output,completed](Result<JsonValue> result) {
                    if (const auto *response = std::get_if<JsonValue>(&result)) {
                        if (output->invalid || string(*response,"finish") != "stop")
                            completed(protocol);
                        else
                            completed(object({{"kind",str("answer")},{"text",str(output->text)}}));
                    } else {
                        completed(std::move(result));
                    }
                },stepMs,[output](quint64,const JsonValue &chunk) {
                    const auto *fieldValue = field(chunk,"text");
                    const auto *fragment = fieldValue ? fieldValue->string() : nullptr;
                    if (!exact(chunk,1) || !fragment || output->invalid) {
                        output->invalid = true;
                        return;
                    }
                    output->bytes += fragment->toUtf8().size();
                    if (output->bytes > mw::model::textLimit)
                        output->invalid = true;
                    else
                        output->text += *fragment;
                });
            return;
        }
        JsonValue::Array tools;
        if (step == stepCount-1 && !resource.isEmpty())
            tools.push_back(object({{"name",str(mw::model::snapshotTool)},
                                    {"resourceIds",JsonValue(JsonValue::Array{str(resource)})}}));
        auto request = object({{"turnId",str(operation)},{"stepId",str(step == 0 ? "plan" : "answer")},
                               {"messages",messages},{"tools",JsonValue(std::move(tools))}});
        job->operation = call("plan","step",std::move(request),std::move(completed),stepMs);
    }

    void proposeRead(const QString &key,const RunPtr &job,const QString &operation,const JsonValue &proposal)
    {
        const auto *args = field(proposal,"arguments");
        const auto callId = string(proposal,"callId");
        if (!exact(proposal,4) || string(proposal,"name") != mw::model::snapshotTool || !mw::model::vendorCallId(callId) ||
            !args || !exact(*args,1) || string(*args,"resourceId") != resource) {
            pause(key,job,"modelProtocol",true);
            return;
        }
        const auto read = fresh("read");
        update(key,job,"approval",object({{"operationId",str(operation)},{"readId",str(read)},
                                        {"resourceId",str(resource)},{"callId",str(callId)}}),
               [this,key,job,read,callId] { requestRead(key,job,read,callId); });
    }

    void requestRead(const QString &key,const RunPtr &job,const QString &read,const QString &callId)
    {
        auto request = object({{"operationId",str(read)},{"sessionId",str(string(job->state,"sessionId"))},
            {"turnId",str(string(job->state,"turnId"))},{"stepId",str("taskRead")},{"callId",str(callId)},
            {"action",str(action::operation)},{"args",object({{"resourceId",str(resource)},{"sha256",str(digest)}})}});
        job->operation = call("actions","submit",std::move(request),[this,key,job,read](Result<JsonValue> result) {
            job->operation = 0;
            if (!current(key,job))
                return;
            const auto outcome = readOutcome(result,read);
            const auto payload = object({{"operationId",str(read)},{"outcome",str(outcome)}});
            if (outcome.isEmpty())
                update(key,job,"unconfirmed",object({{"operationId",str(read)}}));
            else if (outcome == "completed")
                update(key,job,"readOutcome",payload,[this,key,job] { advance(key,job); });
            else
                update(key,job,"readOutcome",payload);
        },22000);
    }
};

Controller::Controller(Context &context,QString workspace,QString client,std::function<bool(const QString &)> chatting,
                       QString taskResource,QString taskDigest,bool localModel)
    : runtime_(std::make_unique<Runtime>(context,std::move(workspace),std::move(client),std::move(chatting),
                                           std::move(taskResource),std::move(taskDigest),localModel)) {}
Controller::~Controller() = default;
Result<void> Controller::activate() { return runtime_->activate(); }
bool Controller::accepting(const QString &session) const { return runtime_->starts.contains(session); }
}
