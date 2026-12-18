#include "contracts/task.h"
#include "plugins/model/plan_contract.h"
#include "plugins/storage/session/session_log.h"
#include "sdk/plugin_host.h"
#include <QCoreApplication>
#include <QDeadlineTimer>
#include <QTimer>

namespace {
using namespace mw::action;
using namespace mw::core;
using namespace mw::sdk;
using namespace mw::task;
using mw::storage::session::SessionLog;

const QString journalId = QStringLiteral("task-journal");
constexpr int journalLimit = 32768;
constexpr int taskLimit = 1024;

struct State {
    QString id, session, turn, goal, parent, receipt, phase = "queued", reason, operation, summary;
    QString lease;
    QString readId, resource, readState;
    QDeadlineTimer deadline;
    int revision = 0, step = 0, attempts = 0;
    bool stopRequested = false;
    QVector<int> events;

    JsonValue view() const
    {
        return object({{"taskId",str(id)},{"sessionId",str(session)},{"turnId",str(turn)},{"goalRef",str(goal)},
            {"parentId",str(parent)},{"receiptSeq",str(receipt)},{"state",str(phase)},{"reason",str(reason)},
            {"revision",str(QString::number(revision))},{"step",JsonValue::fromInteger(step)},
            {"attempts",JsonValue::fromInteger(attempts)},{"operationId",str(operation)},{"summary",str(summary)},
            {"remainingMs",JsonValue::fromInteger(stepMs*(maximumAttempts-attempts))},
            {"readId",str(readId)},{"resourceId",str(resource)},{"readState",str(readState)}});
    }
};

bool evolve(State &task,const QString &type,const JsonValue &payload)
{
    const auto operationId = string(payload,"operationId");
    if (type == "accepted") {
        const auto receipt = string(payload,"receiptSeq");
        quint64 seq = 0;
        if (!exact(payload,1) || !SessionLog::validSequence(receipt,&seq) || !seq ||
            !task.receipt.isEmpty() || (task.phase != "queued" && task.phase != "paused"))
            return false;
        task.receipt = receipt;
    } else if (type == "dispatch") {
        if (!exact(payload,1) || !id(operationId) || task.phase != "running" || !task.operation.isEmpty() ||
            task.step >= stepCount || task.attempts >= maximumAttempts)
            return false;
        task.operation = operationId;
        ++task.attempts;
    } else if (type == "result") {
        const auto summary = string(payload,"summary");
        if (!exact(payload,2) || !text(summary,maximumSummaryBytes) || task.phase != "running" ||
            task.operation.isEmpty() || task.operation != operationId || task.step >= stepCount)
            return false;
        ++task.step;
        task.summary = summary;
        task.operation.clear();
    } else if (type == "approval") {
        const auto read = string(payload,"readId"), resource = string(payload,"resourceId"),
                   callId = string(payload,"callId");
        if (!exact(payload,4) || task.phase != "running" || task.step != stepCount-1 ||
            task.operation.isEmpty() || task.operation != operationId || !id(read) || read == operationId ||
            !id(resource) || !mw::model::vendorCallId(callId))
            return false;
        task.operation = read;
        task.readId = read;
        task.resource = resource;
        task.readState = "pending";
        task.phase = "waitingApproval";
    } else if (type == "readOutcome") {
        const auto outcome = string(payload,"outcome");
        const bool completed = outcome == "completed";
        if (!exact(payload,2) || (task.phase != "waitingApproval" && task.phase != "needsReview" && task.phase != "stopping") ||
            task.readId.isEmpty() || task.operation != task.readId || operationId != task.readId ||
            (!completed && outcome != "notStarted" && outcome != "cancelled" && outcome != "denied" && outcome != "failed"))
            return false;
        const bool continueNow = task.phase == "waitingApproval" && completed;
        task.readState = outcome;
        task.operation.clear();
        if (completed) {
            ++task.step;
            task.summary = QString::fromUtf8(u8"已完成本地快照读取。");
        }
        task.phase = task.stopRequested ? "cancelled" : continueNow ? "running" : "paused";
        task.reason = task.stopRequested ? "userStop" : !completed ? "readNotCompleted" : QString{};
        if (!continueNow)
            task.lease.clear();
    } else if (type == "unconfirmed") {
        const bool waiting = task.phase == "waitingApproval";
        if (!exact(payload,1) || (task.phase != "running" && !waiting) ||
            task.operation.isEmpty() || task.operation != operationId)
            return false;
        task.phase = "needsReview";
        task.reason = "unconfirmedDispatch";
        task.lease.clear();
    } else if (type == "pause" || type == "failure") {
        const auto reason = string(payload,"reason");
        if (!exact(payload,2) || !id(reason) || task.phase != "running" || task.operation != operationId ||
            (type == "failure" && task.operation.isEmpty()))
            return false;
        task.reason = reason;
        task.operation.clear();
        task.lease.clear();
        task.phase = type == "pause" ? "paused" : "failed";
    } else {
        if (!exact(payload,0))
            return false;
        if (type == "lease") {
            if ((task.phase != "queued" && task.phase != "paused") || task.receipt.isEmpty() ||
                !task.operation.isEmpty() || (task.attempts >= maximumAttempts && task.step != stepCount))
                return false;
            task.phase = "running";
            task.reason.clear();
        } else if (type == "finish") {
            if (task.phase != "running" || task.step != stepCount || !task.operation.isEmpty())
                return false;
            task.phase = "succeeded";
            task.lease.clear();
        } else if (type == "stop") {
            if (terminal(task.phase) || task.phase == "needsReview" || task.phase == "stopping")
                return false;
            task.phase = "stopping";
            task.lease.clear();
            task.stopRequested = true;
        } else if (type == "settle" || type == "recover") {
            const bool stopping = task.phase == "stopping";
            if (!stopping && (type == "settle" || (task.phase != "running" && task.phase != "queued" &&
                                                    task.phase != "waitingApproval")))
                return false;
            task.lease.clear();
            task.phase = task.operation.isEmpty() ? (stopping ? "cancelled" : "paused") : "needsReview";
            task.reason = !task.operation.isEmpty() ? "unconfirmedDispatch" : stopping ? "userStop" : "recovered";
        } else {
            return false;
        }
    }
    return true;
}

class Store final : public Plugin {
    struct Event {
        JsonValue data;
        QString taskId;
    };
public:
    Store(QString root,QString scope,QString writer,QString reader)
        : log_(std::move(root)),scope_(std::move(scope)),writer_(std::move(writer)),reader_(std::move(reader))
    {
        timer_.setInterval(100);
        QObject::connect(&timer_,&QTimer::timeout,&timer_,[this] {
            if (uncertain_)
                return;
            for (const auto &key : tasks_.keys()) {
                const auto &task = tasks_[key];
                if ((task.phase == "running" || task.phase == "waitingApproval") &&
                    !task.lease.isEmpty() && task.deadline.hasExpired()) {
                    if (std::holds_alternative<Error>(commit(task,"recover",fresh("ev"),object())))
                        uncertain_ = true;
                }
            }
        });
    }
    Result<void> prepare()
    {
        auto opened = log_.open();
        if (const auto *error = std::get_if<Error>(&opened))
            return *error;
        auto loaded = load();
        if (const auto *error = std::get_if<Error>(&loaded))
            return *error;
        auto recovered = recover();
        if (const auto *error = std::get_if<Error>(&recovered))
            return *error;
        return std::monostate{};
    }
    Result<void> activate(Context &context) override
    {
        if (const auto started=prepare(); std::holds_alternative<Error>(started))
            return std::get<Error>(started);
        for (const QString method : {"create","append","recover","retry","get","list","events"}) {
            const auto read = method == "get" || method == "list" || method == "events";
            auto response = context.provide(read ? readService : storeService,method,
                [this,read,method](InvokeContext &call,const JsonValue &input,Responder &reply) {
                    if (call.scope != scope_ || (call.caller != writer_ && (!read || call.caller != reader_))) {
                        reply.error(ErrorCode::Denied,"Task caller is outside the project grant");
                        return;
                    }
                    if (uncertain_) {
                        reply.error(ErrorCode::UnknownOutcome,"Task journal requires reopening");
                        return;
                    }
                    const auto result = read ? query(method,input) : write(method,input);
                    if (const auto *error = std::get_if<Error>(&result))
                        reply.error(error->code,error->message);
                    else
                        reply.result(std::get<JsonValue>(result));
                });
            if (const auto *error = std::get_if<Error>(&response))
                return *error;
            handles_.push_back(std::get<Handle>(std::move(response)));
        }
        auto lost = context.onDisconnect([this] {
            for (auto &task : tasks_)
                task.lease.clear();
        });
        if (const auto *error = std::get_if<Error>(&lost))
            return *error;
        handles_.push_back(std::get<Handle>(std::move(lost)));
        timer_.start();
        return std::monostate{};
    }
    void deactivate(StopReason) override { timer_.stop(); handles_.clear(); log_.close(); }

private:
    Error corrupt() const { return {ErrorCode::UnknownOutcome,"Invalid task journal"}; }

    bool apply(const JsonValue &event)
    {
        const auto eventId = string(event,"eventId"), taskId = string(event,"taskId"), type = string(event,"type");
        const auto session = string(event,"sessionId");
        const auto revision = cursor(event,"revision");
        const auto *payload = field(event,"payload");
        if (!exact(event,7) || !SessionLog::validId(eventId) || !id(taskId) || !id(session) || !revision || !payload ||
            string(event,"source") != (type == "recover" ? QStringLiteral("storage") : writer_) ||
            !payload->object() || seen_.contains(eventId))
            return false;
        auto existing = tasks_.find(taskId);
        if (type == "create") {
            const auto turn = string(*payload,"turnId"), goal = string(*payload,"goalRef"),
                       parent = string(*payload,"parentId"), receipt = string(*payload,"receiptSeq");
            if (!exact(*payload,4) || !id(turn) || !id(goal) || *revision != 1 || existing != tasks_.end())
                return false;
            auto original = tasks_.constFind(parent);
            if (parent.isEmpty() ? (!receipt.isEmpty() || originalTurns_.contains(session+"/"+turn)) :
                (original == tasks_.cend() || original->phase != "failed" || original->session != session ||
                 original->turn != turn || original->goal != goal || original->receipt != receipt || attempts_.contains(parent)))
                return false;
            State entry;
            entry.id = taskId;
            entry.session = session;
            entry.turn = turn;
            entry.goal = goal;
            entry.parent = parent;
            entry.receipt = receipt;
            existing = tasks_.insert(taskId,std::move(entry));
            bySession_[session].append(taskId);
            if (parent.isEmpty())
                originalTurns_.insert(session+"/"+turn,taskId);
            else
                attempts_.insert(parent,taskId);
        } else {
            if (existing == tasks_.end() || existing->session != session || *revision != existing->revision+1 ||
                !evolve(*existing,type,*payload))
                return false;
        }
        existing->revision = *revision;
        existing->events.append(events_.size());
        seen_.insert(eventId,events_.size());
        events_.append(Event{event,taskId});
        return true;
    }

    Result<void> load()
    {
        QString position = "0";
        while (true) {
            const auto result = log_.list(scope_,journalId,position,100);
            if (const auto *error = std::get_if<Error>(&result))
                return *error;
            const auto &page = std::get<JsonValue>(result);
            const auto *values = field(page,"events"), *more = field(page,"more");
            if (!values || !values->array() || !more || !more->boolean() || events_.size() > journalLimit)
                return corrupt();
            for (const auto &record : *values->array()) {
                const auto decoded = JsonValue::parse(string(record,"text").toUtf8());
                const auto *entry = std::get_if<JsonValue>(&decoded);
                if (!entry || string(record,"operationId") != string(*entry,"eventId") || !apply(*entry))
                    return corrupt();
                position = string(record,"seq");
            }
            if (!*more->boolean())
                return std::monostate{};
            if (values->array()->empty())
                return corrupt();
        }
    }

    Result<JsonValue> commit(const State &task,const QString &type,const QString &eventId,const JsonValue &payload)
    {
        if (uncertain_)
            return corrupt();
        if (events_.size() >= journalLimit)
            return Error{ErrorCode::Busy,"Task journal capacity reached"};
        const auto event = object({{"eventId",str(eventId)},{"taskId",str(task.id)},{"sessionId",str(task.session)},
            {"revision",str(QString::number(task.revision+1))},{"type",str(type)},
            {"source",str(type == "recover" ? QStringLiteral("storage") : writer_)},{"payload",payload}});
        const auto encoded = event.toJson();
        const auto *bytes = std::get_if<QByteArray>(&encoded);
        if (!bytes)
            return corrupt();
        const auto stored = log_.append(scope_,{journalId,eventId,QString::number(events_.size()),"task","user",QString::fromUtf8(*bytes)});
        if (const auto *error = std::get_if<Error>(&stored)) {
            uncertain_ = true;
            return *error;
        }
        const auto id = task.id;
        if (!apply(event)) {
            uncertain_ = true;
            return corrupt();
        }
        return tasks_[id].view();
    }

    Result<JsonValue> recover()
    {
        for (const auto &key : tasks_.keys()) {
            const auto &task = tasks_[key];
            if (task.phase == "running" || task.phase == "stopping" || task.phase == "queued" || task.phase == "waitingApproval") {
                const auto result = commit(task,"recover",fresh("ev"),object());
                if (const auto *error = std::get_if<Error>(&result))
                    return *error;
            }
        }
        return object();
    }

    Result<JsonValue> create(const JsonValue &input)
    {
        if (!startInput(input))
            return Error{ErrorCode::Invalid,"Invalid task start"};
        const auto session = string(input,"sessionId"), turn = string(input,"turnId"), goal = string(input,"goalRef");
        const auto eventId = "rq"+fingerprint({session,string(input,"requestId")});
        const auto previous = seen_.constFind(eventId);
        const auto original = originalTurns_.value(session+"/"+turn);
        if ((previous != seen_.cend() && (original.isEmpty() || events_.at(*previous).taskId != original ||
                                        string(events_.at(*previous).data,"type") != "create")) ||
            (!original.isEmpty() && tasks_[original].goal != goal))
            return Error{ErrorCode::Conflict,"Task start identity changed"};
        if (!original.isEmpty())
            return tasks_[original].view();
        return newTask(session,turn,goal,eventId,{},{});
    }

    Result<JsonValue> newTask(const QString &session,const QString &turn,const QString &goal,const QString &event,
                              const QString &parent,const QString &receipt)
    {
        if (tasks_.size() >= taskLimit)
            return Error{ErrorCode::Busy,"Task count limit reached"};
        State state;
        state.id = fresh("task");
        state.session = session;
        return commit(state,"create",event,object({{"turnId",str(turn)},{"goalRef",str(goal)},
                                                   {"parentId",str(parent)},{"receiptSeq",str(receipt)}}));
    }

    Result<JsonValue> write(const QString &method,const JsonValue &input)
    {
        if (method == "create")
            return create(input);
        if (method == "recover")
            return exact(input,0) ? recover() : Result<JsonValue>(Error{ErrorCode::Invalid,"Invalid task recovery"});
        const auto key = string(input,"taskId"), session = string(input,"sessionId"), eventId = string(input,"eventId");
        const auto revision = cursor(input,"expectedRevision");
        const auto entry = tasks_.find(key);
        if (!id(key) || !id(session) || !SessionLog::validId(eventId) || !revision)
            return Error{ErrorCode::Invalid,"Invalid task update"};
        if (entry == tasks_.end() || entry->session != session)
            return Error{ErrorCode::NotFound,"Task not found in this session"};
        if (method == "retry") {
            if (!exact(input,4) || entry->phase != "failed")
                return Error{ErrorCode::Conflict,"Only a failed task can start a linked attempt"};
            const auto child = attempts_.value(key);
            const auto prior = seen_.constFind(eventId);
            if (prior != seen_.cend() && (child.isEmpty() || events_.at(*prior).taskId != child))
                return Error{ErrorCode::Conflict,"Task event ID already used"};
            if (!child.isEmpty())
                return tasks_[child].view();
            if (*revision != entry->revision)
                return Error{ErrorCode::Conflict,"Task revision changed"};
            return newTask(session,entry->turn,entry->goal,eventId,key,entry->receipt);
        }
        const auto type = string(input,"type"), lease = string(input,"lease");
        const auto *payload = field(input,"payload");
        const bool leased = type == "dispatch" || type == "result" || type == "pause" ||
                            type == "failure" || type == "unconfirmed" || type == "finish" ||
                            type == "approval" || (type == "readOutcome" && entry->phase == "waitingApproval");
        if (!payload || !exact(input,leased ? 7 : 6) ||
            (type != "accepted" && type != "lease" && type != "stop" && type != "settle" && type != "readOutcome" && !leased))
            return Error{ErrorCode::Invalid,"Invalid task event"};
        const auto previous = seen_.constFind(eventId);
        if (previous != seen_.cend()) {
            const auto &old = events_.at(*previous).data;
            const auto oldRevision = cursor(old,"revision");
            const auto oldPayload = field(old,"payload")->toJson(), newPayload = payload->toJson();
            const auto *previousBytes = std::get_if<QByteArray>(&oldPayload);
            const auto *currentBytes = std::get_if<QByteArray>(&newPayload);
            if (type == "lease" || events_.at(*previous).taskId != key || string(old,"type") != type ||
                !oldRevision || *oldRevision-1 != *revision || !previousBytes || !currentBytes || *previousBytes != *currentBytes)
                return Error{ErrorCode::Conflict,"Task event differs from its prior use"};
            return entry->view();
        }
        if (leased && (lease.isEmpty() || entry->lease != lease || entry->deadline.hasExpired()))
            return Error{ErrorCode::Denied,"Task execution lease is stale"};
        if (*revision != entry->revision)
            return Error{ErrorCode::Conflict,"Task revision changed"};
        auto next = *entry;
        if (!evolve(next,type,*payload))
            return Error{ErrorCode::Conflict,"Task state does not allow this event"};
        const auto result = commit(*entry,type,eventId,*payload);
        if (type != "lease" || std::holds_alternative<Error>(result))
            return result;
        auto &changed = tasks_[key];
        changed.lease = fresh("lease");
        changed.deadline = QDeadlineTimer(stepMs*maximumAttempts+15000);
        auto output = *changed.view().object();
        output.emplace("lease",str(changed.lease));
        return object(std::move(output));
    }

    Result<JsonValue> query(const QString &method,const JsonValue &input) const
    {
        const auto session = string(input,"sessionId"), idValue = string(input,"taskId");
        if (!id(session) || (method != "list" && !id(idValue)))
            return Error{ErrorCode::Invalid,"Invalid task query"};
        if (method == "get") {
            if (!exact(input,2))
                return Error{ErrorCode::Invalid,"Invalid task query"};
            const auto match = tasks_.constFind(idValue);
            if (match == tasks_.end() || match->session != session)
                return Error{ErrorCode::NotFound,"Task not found in this session"};
            return match->view();
        }
        const auto limit = number(input,"limit",1,50), after = cursor(input,"after");
        const bool listing = method == "list";
        if (!exact(input,listing ? 3 : 4) || !limit || !after)
            return Error{ErrorCode::Invalid,"Invalid task page"};
        JsonValue::Array page;
        auto position = *after;
        int total = 0;
        if (listing) {
            const auto tasks = bySession_.value(session);
            total = tasks.size();
            while (position < total && int(page.size()) < *limit)
                page.push_back(tasks_.value(tasks.at(position++)).view());
        } else {
            const auto match = tasks_.constFind(idValue);
            if (match == tasks_.end() || match->session != session)
                return Error{ErrorCode::NotFound,"Task not found in this session"};
            total = match->events.size();
            while (position < total && int(page.size()) < *limit)
                page.push_back(events_.at(match->events.at(position++)).data);
        }
        if (position > total)
            return Error{ErrorCode::Invalid,"Task cursor exceeds the journal"};
        return object({{"items",JsonValue(std::move(page))},{"next",str(QString::number(position))},
                       {"more",JsonValue(position < total)}});
    }

    SessionLog log_;
    QString scope_,writer_,reader_;
    QTimer timer_;
    bool uncertain_ = false;
    QMap<QString,State> tasks_;
    QMap<QString,QVector<QString>> bySession_;
    QMap<QString,QString> originalTurns_,attempts_;
    QMap<QString,int> seen_;
    QVector<Event> events_;
    std::vector<Handle> handles_;
};
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    auto command=app.arguments();
    const bool restoring=command.size()>1 && command[1]=="--prepare-restore";
    if (restoring)
        command.removeAt(1);
    const auto args = options(command,{"root","workspace","writer","reader"});
    if (!args || !id(args->value("workspace")) || !id(args->value("writer")) || !id(args->value("reader")))
        return 2;
    Store store(args->value("root"),args->value("workspace"),args->value("writer"),args->value("reader"));
    if (restoring)
        return std::holds_alternative<std::monostate>(store.prepare()) ? 0 : 3;
    return runPlugin(store,{{storeService,readService},{},{},{}});
}
