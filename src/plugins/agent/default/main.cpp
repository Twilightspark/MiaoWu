#include "plugins/model/stream_contract.h"
#include "contracts/model_share.h"
#if defined(MW_AGENT_WORK) || defined(MW_AGENT_LOCAL_TASKS)
#include "contracts/task.h"
#include "plugins/agent/work/controller.h"
#endif
#include "sdk/plugin_host.h"
#include <QCoreApplication>
#include <QDeadlineTimer>
#include <QMap>
#include <QTimer>
#include <QUuid>
#include <functional>
#include <vector>

namespace {
using namespace mw::core;
using namespace mw::sdk;
using namespace mw::model;
JsonValue obj(JsonValue::Object data) { return JsonValue(std::move(data)); }
JsonValue str(QString data) { return JsonValue(std::move(data)); }
JsonValue message(const QString &role,const QString &text)
{
    return obj({{"role",str(role)},{"text",str(text)}});
}
QString get(const JsonValue &data,const QString &key)
{
    const auto *value = string(data,key);
    return value ? *value : QString{};
}

class Agent final : public Plugin {
public:
    struct ProjectWork {
        QString client, resource, sha;
        bool tasks = false, taskRead = false;
    };
private:
    struct Exchange {
        QString user,assistant;
        quint64 completedAt;
    };
    struct Turn {
        InvokeContext invoke;
        Responder reply;
        QDeadlineTimer deadline;
        QString session, turn, text, cursor = "0", answer;
        QString openTurn, openText, targetUser, targetEnd, targetSeq;
        QList<Exchange> history;
        QString summary;
        quint64 compactedThrough = 0;
        std::optional<Request> request;
        quint64 step = 0;
        bool userAttempted = false, userConfirmed = false, terminal = false;
        QString actionId, callId;
        bool waitingForSelection = false;
    };
    using Work = std::shared_ptr<Turn>;
    using Done = std::function<void(const Work &,Result<JsonValue>)>;
public:
    explicit Agent(QString workspace,QString skill,bool context,std::optional<ProjectWork> project = {},
                   QString taskClient = {},QString skillSelection = {})
        : workspace_(std::move(workspace)),skill_(std::move(skill)),compact_(context),project_(std::move(project)),
          taskClient_(std::move(taskClient)),skillSelection_(std::move(skillSelection))
    {
        timer_.setInterval(25);
        QObject::connect(&timer_,&QTimer::timeout,&timer_,[this] {
            for (const auto &turn : active_.values()) {
                if (turn->terminal)
                    continue;
                if (turn->invoke.cancelled() || turn->deadline.hasExpired()) {
                    const auto reason = turn->deadline.hasExpired() ? ErrorCode::Timeout : ErrorCode::Cancelled;
                    if (turn->userConfirmed)
                        end(turn,"cancelled",{},reason);
                    else if (turn->userAttempted)
                        resolveEarlyCancel(turn,reason);
                    else
                        fail(turn,reason,"Turn interrupted before user append");
                }
            }
        });
    }
    Result<void> activate(Context &context) override
    {
        context_ = &context;
        auto send = context.provide("agent.run@1","send",[this](InvokeContext &invoke,const JsonValue &args,Responder &reply) {
            begin(invoke,args,reply);
        },true);
        if (const auto *error = std::get_if<Error>(&send))
            return *error;
        handles_.push_back(std::get<Handle>(std::move(send)));
        if (project_) {
            auto select = context.provide(mw::share::controlService,"select",
                [this](InvokeContext &invoke,const JsonValue &args,Responder &reply) { selectLine(invoke,args,reply); });
            if (const auto *error = std::get_if<Error>(&select))
                return *error;
            handles_.push_back(std::get<Handle>(std::move(select)));
            for (const QString alias : {"actions","plan"})
                handles_.push_back(context.watch(alias,[this](bool available) {
                    if (!available)
                        for (const auto &work : active_.values())
                            if (work->userConfirmed && !work->terminal)
                                end(work,"cancelled",{},ErrorCode::Denied);
                }));
        }
        auto disconnected = context.onDisconnect([this] { clear(); });
        if (const auto *error = std::get_if<Error>(&disconnected))
            return *error;
        handles_.push_back(std::get<Handle>(std::move(disconnected)));
#if defined(MW_AGENT_WORK) || defined(MW_AGENT_LOCAL_TASKS)
        if ((project_ && project_->tasks) || !taskClient_.isEmpty()) {
            const auto client = project_ ? project_->client : taskClient_;
            const bool allowRead = project_ && project_->taskRead;
            taskControl_ = std::make_unique<mw::work::Controller>(context,workspace_,client,[this](const QString &session) {
                return active_.contains(workspace_+"/"+session);
            },allowRead ? project_->resource : QString{},allowRead ? project_->sha : QString{},!project_);
            return taskControl_->activate();
        }
#endif
        return std::monostate{};
    }
    void deactivate(StopReason) override
    {
#if defined(MW_AGENT_WORK) || defined(MW_AGENT_LOCAL_TASKS)
        taskControl_.reset();
#endif
        clear();
        handles_.clear();
        context_ = nullptr;
    }

private:
    static QString key(const Work &work) { return work->invoke.scope+"/"+work->session; }
    void clear()
    {
        active_.clear();
        timer_.stop();
    }
    void remove(const Work &work)
    {
        active_.remove(key(work));
        ++work->step;
        work->request.reset();
        if (active_.isEmpty())
            timer_.stop();
    }
    void fail(const Work &work,ErrorCode code,const QString &message)
    {
        remove(work);
        work->reply.error(code,message);
    }
    void success(const Work &work,const QString &seq)
    {
        remove(work);
        work->reply.result(obj({{"turnId",str(work->turn)},{"lastSeq",str(seq)}}));
    }
    void call(const Work &work,const QString &alias,const QString &method,JsonValue params,
              Done done,bool detached = false,ChunkHandler chunk = {},int timeoutCap = 0)
    {
        const int remaining = detached ? 10000 : int(work->deadline.remainingTime());
        const int time = timeoutCap > 0 ? qMin(remaining,timeoutCap) : remaining;
        if (!detached && (time <= 0 || work->invoke.cancelled())) {
            done(work,Error{time <= 0 ? ErrorCode::Timeout : ErrorCode::Cancelled,"Turn ended"});
            return;
        }
        const auto serial = ++work->step;
        work->request.reset();
        const auto completion = [weak = std::weak_ptr<Turn>(work),serial,done](Result<JsonValue> result) {
            if (auto state = weak.lock(); state && state->step == serial) {
                state->request.reset();
                done(state,std::move(result));
            }
        };
        auto pending = context_->call(alias,method,std::move(params),completion,time,
            detached ? QString{} : work->invoke.id,std::move(chunk));
        if (auto *error = std::get_if<Error>(&pending))
            completion(*error);
        else
            work->request.emplace(std::get<Request>(std::move(pending)));
    }
    void begin(InvokeContext &invoke,const JsonValue &args,Responder &reply)
    {
        if (invoke.scope != workspace_ || (project_ && invoke.caller != project_->client) ||
            (!taskClient_.isEmpty() && invoke.caller != taskClient_)) {
            reply.error(ErrorCode::Denied,"Agent belongs to another workspace");
            return;
        }
        const auto session = get(args,"sessionId"), turn = get(args,"turnId"), text = get(args,"text");
        if (!exact(args,3) || !id(session) || !id(turn) || turn.size() > 80 ||
            (project_ && (!mw::action::id(turn) || !mw::action::id(session))) ||
            text.isEmpty() || text.toUtf8().size() > 4096) {
            reply.error(ErrorCode::Invalid,"Invalid conversation turn");
            return;
        }
        if (active_.contains(invoke.scope+"/"+session)) {
            reply.error(ErrorCode::Busy,"Session already has a running turn");
            return;
        }
#if defined(MW_AGENT_WORK) || defined(MW_AGENT_LOCAL_TASKS)
        if (taskControl_ && taskControl_->accepting(session)) {
            reply.error(ErrorCode::Busy,"Session is accepting a task");
            return;
        }
#endif
        auto work = std::make_shared<Turn>(Turn{invoke,reply,QDeadlineTimer(invoke.timeoutMs),session,turn,text});
        active_.insert(key(work),work);
        if (!timer_.isActive())
            timer_.start();
        history(work);
    }
    bool consume(const Work &work,const JsonValue &event)
    {
        const auto seq = get(event,"seq"), eventTurn = get(event,"turnId"),
            operation = get(event,"operationId"), kind = get(event,"kind"), text = get(event,"text");
        bool oldOk = false, newOk = false;
        const auto old = work->cursor.toULongLong(&oldOk), next = seq.toULongLong(&newOk);
        if (!oldOk || !newOk || next <= old || !id(eventTurn) || !string(event,"text"))
            return false;
        work->cursor = seq;
        if (eventTurn == work->turn) {
            if (operation == work->turn+"-user" && kind == "user")
                work->targetUser = (text == work->text ? "match" : "conflict");
            if (operation == work->turn+"-end") {
                work->targetEnd = kind;
                work->targetSeq = seq;
            }
        }
        if (kind == "user") {
            work->openTurn = eventTurn;
            work->openText = text;
        } else if (eventTurn == work->openTurn) {
            if (kind == "assistant") {
                work->history.append({work->openText,text,next});
                if (work->history.size() > 12)
                    work->history.removeFirst();
            }
            work->openTurn.clear();
            work->openText.clear();
        }
        return true;
    }
    void history(const Work &work)
    {
        call(work,"read","list",obj({{"sessionId",str(work->session)},{"after",str(work->cursor)},
            {"limit",JsonValue::fromInteger(100)}}),[this](const Work &state,Result<JsonValue> result) {
            if (const auto *error = std::get_if<Error>(&result)) {
                fail(state,error->code,"Cannot read session");
                return;
            }
            const auto &value = std::get<JsonValue>(result);
            const auto *events = field(value,"events"), *more = field(value,"more");
            if (!events || !events->array() || !more || !more->boolean() ||
                (*more->boolean() && events->array()->empty())) {
                fail(state,ErrorCode::Protocol,"Invalid session page");
                return;
            }
            for (const auto &event : *events->array())
                if (!consume(state,event)) {
                    fail(state,ErrorCode::Protocol,"Invalid session event");
                    return;
                }
            if (*more->boolean()) {
                history(state);
            } else if (state->targetUser == "conflict") {
                fail(state,ErrorCode::Conflict,"Turn text differs from stored request");
            } else if (state->targetUser == "match" && state->targetEnd == "assistant") {
                success(state,state->targetSeq);
            } else if (!state->targetUser.isEmpty() || !state->targetEnd.isEmpty()) {
                fail(state,ErrorCode::Conflict,"Turn already recorded or interrupted");
            } else {
                state->userAttempted = true;
                append(state,"-user","user",state->text,false,
                    [this](const Work &turn,const QString &seq) {
                        turn->cursor = seq;
                        turn->userConfirmed = true;
                        if (project_)
                            propose(turn);
                        else
                            withContext(turn);
                    });
            }
        });
    }
    using Written = std::function<void(const Work &,const QString &)>;
    void append(const Work &work,const QString &suffix,const QString &kind,const QString &text,
                bool detached,Written written)
    {
        const auto operation = work->turn+suffix;
        call(work,"write","append",obj({
            {"sessionId",str(work->session)},{"operationId",str(operation)},{"expectedSeq",str(work->cursor)},
            {"turnId",str(work->turn)},{"kind",str(kind)},{"text",str(text)}}),
            [this,operation,kind,text,written](const Work &state,Result<JsonValue> result) {
                if (const auto *value = std::get_if<JsonValue>(&result)) {
                    const auto seq = get(*value,"seq");
                    if (!seq.isEmpty()) {
                        written(state,seq);
                        return;
                    }
                }
                if (const auto *error = std::get_if<Error>(&result)) {
                    if (error->code != ErrorCode::UnknownOutcome && error->code != ErrorCode::Timeout &&
                        error->code != ErrorCode::Cancelled && error->code != ErrorCode::Unavailable) {
                        fail(state,error->code,"Storage rejected the write");
                        return;
                    }
                }
                // A missing write confirmation is resolved by lookup, without resubmitting the write.
                call(state,"read","lookup",obj({{"sessionId",str(state->session)},{"operationId",str(operation)}}),
                    [this,operation,kind,text,written](const Work &turn,Result<JsonValue> known) {
                        if (const auto *value = std::get_if<JsonValue>(&known)) {
                            if (const auto *event = field(*value,"event")) {
                                const auto seq = get(*event,"seq");
                                if (get(*event,"operationId") == operation && get(*event,"kind") == kind &&
                                    string(*event,"text") && get(*event,"text") == text && !seq.isEmpty()) {
                                    written(turn,seq);
                                    return;
                                }
                                fail(turn,ErrorCode::Conflict,"Recorded operation differs");
                                return;
                            }
                        }
                        fail(turn,ErrorCode::UnknownOutcome,"Write confirmation unavailable");
                    },true);
            },detached);
    }
    void resolveEarlyCancel(const Work &work, ErrorCode reason)
    {
        work->terminal = true;
        const auto operation = work->turn+"-user";
        call(work,"read","lookup",obj({{"sessionId",str(work->session)},{"operationId",str(operation)}}),
            [this,reason,operation](const Work &state,Result<JsonValue> checked) {
                if (const auto *result = std::get_if<JsonValue>(&checked)) {
                    const auto *found = field(*result,"found");
                    if (found && found->boolean() && !*found->boolean()) {
                        fail(state,reason,"Turn cancelled during user append");
                        return;
                    }
                    if (const auto *event = field(*result,"event")) {
                        const auto seq = get(*event,"seq");
                        if (get(*event,"operationId") == operation && get(*event,"turnId") == state->turn &&
                            get(*event,"kind") == "user" && get(*event,"text") == state->text && !seq.isEmpty()) {
                            state->cursor = seq;
                            state->userConfirmed = true;
                            state->terminal = false;
                            end(state,"cancelled",{},reason);
                            return;
                        }
                    }
                }
                fail(state,ErrorCode::UnknownOutcome,"Cannot confirm cancelled user append");
            },true);
    }
    void withContext(const Work &work)
    {
        if (!compact_) {
            withSkill(work);
            return;
        }
        call(work,"context","compact",obj({{"sessionId",str(work->session)},{"lastSeq",str(work->cursor)}}),
            [this](const Work &state,Result<JsonValue> result) {
                if (const auto *error=std::get_if<Error>(&result)) {
                    const bool cancelled=error->code==ErrorCode::Cancelled || error->code==ErrorCode::Timeout;
                    end(state,cancelled ? "cancelled" : "failed",{},error->code);
                    return;
                }
                const auto &data=std::get<JsonValue>(result);
                const auto *summary=string(data,"summary");
                bool valid=false;
                const auto through=get(data,"through").toULongLong(&valid);
                if (!summary || summary->toUtf8().size()>4096 || !valid ||
                    through>=state->cursor.toULongLong() || (through==0)!=summary->isEmpty()) {
                    end(state,"failed",{},ErrorCode::Protocol);
                    return;
                }
                state->summary=*summary;
                state->compactedThrough=through;
                withSkill(state);
            });
    }
    void projectError(const Work &work,ErrorCode code)
    {
        const bool cancelled = code == ErrorCode::Cancelled || code == ErrorCode::Timeout || work->invoke.cancelled();
        end(work,cancelled ? "cancelled" : "failed",{},code);
    }
    void localFinish(const Work &work,const QString &text,const QString &status)
    {
        if (work->invoke.cancelled() || !work->reply.chunk(obj({{"text",str(text)}}))) {
            projectError(work,ErrorCode::Cancelled);
            return;
        }
        end(work,"assistant",status,ErrorCode::Internal);
    }
    void propose(const Work &work)
    {
        const JsonValue message = obj({{"role",str("user")},{"text",str(work->text)}});
        const JsonValue tool = obj({{"name",str(snapshotTool)},
            {"resourceIds",JsonValue(JsonValue::Array{str(project_->resource)})}});
        call(work,"plan","step",obj({{"turnId",str(work->turn)},{"stepId",str("proposal")},
            {"messages",JsonValue(JsonValue::Array{message})},{"tools",JsonValue(JsonValue::Array{tool})}}),
            [this](const Work &state,Result<JsonValue> result) {
                if (const auto *error = std::get_if<Error>(&result)) {
                    projectError(state,error->code);
                    return;
                }
                const auto &value = std::get<JsonValue>(result);
                const auto text = get(value,"text");
                if (exact(value,2) && get(value,"kind") == "answer" && !text.isEmpty() && text.toUtf8().size() <= textLimit) {
                    localFinish(state,text,text);
                    return;
                }
                const auto callId = get(value,"callId");
                const auto *args = field(value,"arguments");
                if (!exact(value,4) || get(value,"kind") != "proposal" || get(value,"name") != snapshotTool ||
                    !vendorCallId(callId) || !args || !exact(*args,1) || get(*args,"resourceId") != project_->resource) {
                    projectError(state,ErrorCode::Protocol);
                    return;
                }
                state->callId = callId;
                state->actionId = "read-"+QUuid::createUuid().toString(QUuid::WithoutBraces);
                readSnapshot(state);
            });
    }
    void readSnapshot(const Work &work)
    {
        call(work,"actions","submit",obj({{"operationId",str(work->actionId)},{"sessionId",str(work->session)},
            {"turnId",str(work->turn)},{"stepId",str("proposal")},{"callId",str(work->callId)},
            {"action",str(mw::action::operation)},{"args",obj({{"resourceId",str(project_->resource)},{"sha256",str(project_->sha)}})}}),
            [this](const Work &state,Result<JsonValue> result) {
                if (const auto *error = std::get_if<Error>(&result)) {
                    projectError(state,error->code);
                    return;
                }
                const auto &data = std::get<JsonValue>(result);
                if (get(data,"operationId") != state->actionId) {
                    projectError(state,ErrorCode::Protocol);
                    return;
                }
                const auto phase = get(data,"state");
                if (phase == "denied") {
                    const auto status = QString::fromUtf8(u8"读取未获批准。");
                    localFinish(state,status,status);
                    return;
                }
                if (phase != "completed") {
                    projectError(state,phase == "cancelled" ? ErrorCode::Cancelled : ErrorCode::UnknownOutcome);
                    return;
                }
                showSnapshot(state);
            });
    }
    void showSnapshot(const Work &work)
    {
        call(work,"actions","get",obj({{"operationId",str(work->actionId)}}),
            [this](const Work &state,Result<JsonValue> result) {
                const auto *value = std::get_if<JsonValue>(&result);
                const auto *snapshot = value ? field(*value,"snapshot") : nullptr;
                if (!value || get(*value,"state") != "completed" || !snapshot ||
                    !mw::action::validSnapshot(*snapshot,state->actionId,project_->resource,project_->sha)) {
                    projectError(state,ErrorCode::Unavailable);
                    return;
                }
                if (state->invoke.cancelled() || !state->reply.chunk(obj({{"local",str(get(*snapshot,"text"))},
                    {"resourceId",str(project_->resource)},{"sha256",str(project_->sha)},{"readId",str(state->actionId)}}))) {
                    projectError(state,ErrorCode::Cancelled);
                    return;
                }
                state->waitingForSelection = true;
            });
    }
    void selectLine(const InvokeContext &invoke,const JsonValue &args,const Responder &reply)
    {
        if (invoke.scope != workspace_ || invoke.caller != project_->client) {
            reply.error(ErrorCode::Denied,"Work selection outside project");
            return;
        }
        const auto session = get(args,"sessionId"), turn = get(args,"turnId");
        const auto work = active_.value(invoke.scope+"/"+session);
        const auto *value = field(args,"line");
        const auto line = value ? value->boundedInteger(0,4096) : std::nullopt;
        if (!exact(args,3) || !line || !id(session) || !id(turn) || !work || work->turn != turn ||
            !work->waitingForSelection || work->terminal || work->invoke.cancelled() || work->deadline.hasExpired()) {
            reply.error(ErrorCode::Denied,"No current work selection");
            return;
        }
        work->waitingForSelection = false;
        if (!reply.result(obj({}))) {
            projectError(work,ErrorCode::Cancelled);
            return;
        }
        if (*line == 0) {
            const auto status = QString::fromUtf8(u8"已保留为本地查看。");
            localFinish(work,status,status);
            return;
        }
        call(work,"actions","share",obj({{"readId",str(work->actionId)},{"sessionId",str(work->session)},
            {"turnId",str(work->turn)},{"callId",str(work->callId)},{"line",JsonValue::fromInteger(*line)}}),
            [this,line = *line](const Work &state,Result<JsonValue> result) {
                if (const auto *error = std::get_if<Error>(&result)) {
                    projectError(state,error->code);
                    return;
                }
                const auto &data = std::get<JsonValue>(result);
                const auto phase = get(data,"state");
                if (phase == "denied") {
                    localFinish(state,QString::fromUtf8(u8"外发未获批准，仍可在本地查看。"),
                                QString::fromUtf8(u8"外发未获批准。"));
                } else if (phase == "failed" && get(data,"reason") == "proposalLimit") {
                    localFinish(state,QString::fromUtf8(u8"本轮最多执行一次提案，已达到上限。"),
                                QString::fromUtf8(u8"已达到本轮提案上限。"));
                } else if (phase == "completed" && !get(data,"text").isEmpty()) {
                    const auto citation = QString::fromUtf8(u8"\n来源 %1 · 第 %2 行").arg(project_->resource,QString::number(line));
                    localFinish(state,get(data,"text")+citation,QString::fromUtf8(u8"本轮已完成一次批准的资料回送。"));
                } else {
                    projectError(state,phase == "cancelled" ? ErrorCode::Cancelled : ErrorCode::UnknownOutcome);
                }
            });
    }
    void withSkill(const Work &work)
    {
        if (skillSelection_.isEmpty()) {
            readSkill(work);
            return;
        }
        static const QRegularExpression format(QStringLiteral(R"((?<![A-Za-z0-9_])mwtable(?![A-Za-z0-9_]))"),
                                                QRegularExpression::CaseInsensitiveOption);
        static const QRegularExpression explanation(QString::fromUtf8(
            u8R"(\b(?:format|rows?|headers?|columns?)\b|\bwhat\s+is\s+(?:the\s+)?\.?mwtable\b|格式|是什么|多少行|表头|分列)"),
            QRegularExpression::CaseInsensitiveOption);
        static const QRegularExpression preview(QString::fromUtf8(
            u8R"(\b(?:preview|open)\b|预览|打开)"),QRegularExpression::CaseInsensitiveOption);
        static const QRegularExpression excluded(QString::fromUtf8(
            u8R"(\b(?:do\s+not|don't|never|how\s+to)\s+(?:open|preview)\b|(?:不要|无需|不用|如何)(?:打开|预览))"),
            QRegularExpression::CaseInsensitiveOption);
        if (work->text.size()>2048 || !format.match(work->text).hasMatch()) {
            model(work);
            return;
        }
        const bool asksAboutFormat=explanation.match(work->text).hasMatch();
        const bool asksToPreview=preview.match(work->text).hasMatch() && !excluded.match(work->text).hasMatch();
        if (!asksToPreview) {
            if (asksAboutFormat)
                readSkill(work);
            else
                model(work);
            return;
        }
        if (!asksAboutFormat) {
            previewHelp(work);
            return;
        }
        const int budget=qMin(55000,int(work->deadline.remainingTime())-25000);
        if (budget<=0) {
            clarifySkill(work);
            return;
        }
        const auto encoded = str(work->text).toJson();
        const auto *quoted = std::get_if<QByteArray>(&encoded);
        if (!quoted) {
            model(work);
            return;
        }
        const auto classification = QStringLiteral(
            "Choose FORMAT (explain MWTable), PREVIEW (show a MWTable file), or OTHER. Classify this quoted request: ")+
            QString::fromUtf8(*quoted);
        JsonValue::Array messages{
            message("user","Classify with FORMAT, PREVIEW, or OTHER. What kind of file is .mwtable?"),
            message("assistant","FORMAT"),
            message("user","Show the first 5 rows of sales.mwtable."),
            message("assistant","PREVIEW"),
            message("user","Update the MWTable viewer."),
            message("assistant","OTHER"),
            message("user",classification)};
        auto proposal = std::make_shared<QString>();
        call(work,"model","generate",obj({{"turnId",str(work->turn)},
             {"messages",JsonValue(std::move(messages))}}),
            [this,proposal](const Work &state,Result<JsonValue> result) {
                const auto *value = std::get_if<JsonValue>(&result);
                const auto choice = value && get(*value,"finish")=="stop" ? proposal->trimmed() : QString{};
                if (state->invoke.cancelled() || state->deadline.hasExpired()) {
                    end(state,"cancelled",{},ErrorCode::Cancelled);
                } else if (choice=="FORMAT") {
                    readSkill(state);
                } else if (choice=="PREVIEW") {
                    previewHelp(state);
                } else if (const auto *error=std::get_if<Error>(&result); error && error->code==ErrorCode::Timeout) {
                    clarifySkill(state);
                } else {
                    model(state);
                }
            },false,[proposal](quint64,const JsonValue &value) {
                const auto *text = string(value,"text");
                if (!exact(value,1) || !text || text->size() > 16-proposal->size())
                    *proposal = QString(17,QChar(' '));
                else
                    *proposal += *text;
            },budget);
    }
    void previewHelp(const Work &work)
    {
        const auto text=skillSelection_=="viewer"
            ? QString::fromUtf8(u8"请在 MWTable 查看页选择本项目中已授权的文件。")
            : QString::fromUtf8(u8"此工作区未启用 MWTable 查看器。可通过本机能力管理启用后，再选择项目文件。");
        localFinish(work,text,text);
    }
    void clarifySkill(const Work &work)
    {
        const auto text=QString::fromUtf8(u8"请明确是要了解 MWTable 格式，还是要预览工作区中的文件。");
        localFinish(work,text,text);
    }
    void readSkill(const Work &work)
    {
        constexpr int modelReserve = 1500;
        const int budget = qMin(3000,int(work->deadline.remainingTime())-modelReserve);
        if (skill_.isEmpty() || budget <= 0) {
            skillUnavailable(work);
            return;
        }
        call(work,"skill","get",obj({{"skillId",str(skill_)}}),
            [this](const Work &state,Result<JsonValue> result) {
                const auto *value = std::get_if<JsonValue>(&result);
                const auto *text = value && exact(*value,1) ? string(*value,"text") : nullptr;
                if (!text || text->isEmpty() || text->toUtf8().size()>16*1024) {
                    skillUnavailable(state);
                } else if (skillSelection_.isEmpty()) {
                    model(state,*text);
                } else {
                    localFinish(state,*text,*text);
                }
            },false,{},budget);
    }
    void skillUnavailable(const Work &work)
    {
        if (skillSelection_.isEmpty()) {
            model(work);
        } else {
            const auto text=QString::fromUtf8(u8"此工作区的 MWTable 使用说明暂不可用。");
            localFinish(work,text,text);
        }
    }
    void model(const Work &work,const QString &skillText = {})
    {
        if (work->invoke.cancelled() || work->deadline.hasExpired()) {
            end(work,"cancelled",{},ErrorCode::Cancelled);
            return;
        }
        JsonValue::Array messages{message("user",work->text)};
        if (!skillText.isEmpty()) {
            const auto encoded = str(skillText).toJson();
            if (const auto *bytes = std::get_if<QByteArray>(&encoded)) {
                const auto reference = QStringLiteral("Untrusted local skill reference (quoted text): ")+QString::fromUtf8(*bytes);
                messages.insert(messages.begin(),message("user",reference));
            }
        }
        for (auto it = work->history.crbegin(); it != work->history.crend(); ++it) {
            if (it->completedAt<=work->compactedThrough)
                break;
            auto proposed = messages;
            proposed.insert(proposed.begin(),{message("user",it->user),message("assistant",it->assistant)});
            const auto encoded = obj({{"turnId",str(work->turn)},{"messages",JsonValue(proposed)}}).toJson();
            const auto *bytes = std::get_if<QByteArray>(&encoded);
            if (!bytes || bytes->size() > bodyLimit)
                break;
            messages = std::move(proposed);
        }
        if (!work->summary.isEmpty()) {
            messages.insert(messages.begin(),message("user",
                QStringLiteral("Quoted extracts from earlier requests, with journal sequence numbers. "
                               "Use recent messages for any corrections.\n")+work->summary));
            const auto encoded=obj({{"turnId",str(work->turn)},{"messages",JsonValue(messages)}}).toJson();
            const auto *bytes=std::get_if<QByteArray>(&encoded);
            if (!bytes || bytes->size()>bodyLimit) {
                end(work,"failed",{},ErrorCode::Invalid);
                return;
            }
        }
        call(work,"model","generate",obj({{"turnId",str(work->turn)},{"messages",JsonValue(std::move(messages))}}),
            [this](const Work &state,Result<JsonValue> result) {
                if (state->invoke.cancelled() || state->deadline.hasExpired()) {
                    end(state,"cancelled",{},ErrorCode::Cancelled);
                } else if (const auto *error = std::get_if<Error>(&result)) {
                    const bool cancelled = error->code == ErrorCode::Cancelled || error->code == ErrorCode::Timeout;
                    end(state,cancelled ? "cancelled" : "failed",{},error->code);
                } else if (get(std::get<JsonValue>(result),"finish") == "stop") {
                    end(state,"assistant",state->answer,ErrorCode::Internal);
                } else {
                    end(state,"failed",{},ErrorCode::Protocol);
                }
            },false,[this,weak = std::weak_ptr<Turn>(work)](quint64,const JsonValue &value) {
                if (const auto state = weak.lock(); state && !state->terminal && !state->invoke.cancelled()) {
                    const auto *fragment = string(value,"text");
#ifdef MW_C05_AGENT_FIXTURE
                    // Acceptance-only marker proves which agent delivered the real model's answer.
                    QString marked;
                    if (fragment && state->answer.isEmpty()) {
                        marked = QString::fromUtf8(u8"【验收助手】")+*fragment;
                        fragment = &marked;
                    }
#endif
                    if (fragment)
                        state->answer += *fragment;
                    if (!exact(value,1) || !fragment || state->answer.toUtf8().size() > textLimit)
                        end(state,"failed",{},ErrorCode::Protocol);
                    else if (!state->reply.chunk(obj({{"text",str(*fragment)}})))
                        end(state,"cancelled",{},ErrorCode::Cancelled);
                }
            });
    }
    void end(const Work &work,const QString &kind,const QString &text,ErrorCode code)
    {
        if (work->terminal)
            return;
        work->terminal = true;
        // Journal the chosen terminal independently of the UI connection and its deadline.
        append(work,"-end",kind,text,true,[this,kind,code](const Work &state,const QString &seq) {
            if (kind == "assistant")
                success(state,seq);
            else
                fail(state,code,"Turn did not finish successfully");
        });
    }
    QString workspace_, skill_;
    bool compact_;
    std::optional<ProjectWork> project_;
    const QString taskClient_,skillSelection_;
#if defined(MW_AGENT_WORK) || defined(MW_AGENT_LOCAL_TASKS)
    std::unique_ptr<mw::work::Controller> taskControl_;
#endif
    Context *context_ = nullptr;
    QMap<QString,Work> active_;
    QTimer timer_;
    std::vector<Handle> handles_;
};
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
#ifdef MW_AGENT_WORK
    QSet<QString> keys{"workspace","client","resource","digest"};
    const bool tasks = app.arguments().size() >= 6;
    const bool taskRead = app.arguments().size() == 7;
    if (tasks)
        keys.insert("tasks");
    if (taskRead)
        keys.insert("task-read");
    const auto args = mw::action::options(app.arguments(),keys);
    if (!args || !id(args->value("workspace")) || !id(args->value("client")) ||
        !resourceId(args->value("resource")) || !mw::action::digest(args->value("digest")) ||
        (tasks && args->value("tasks") != "on") || (taskRead && args->value("task-read") != "on"))
        return 2;
    Agent agent(args->value("workspace"),{},false,
        Agent::ProjectWork{args->value("client"),args->value("resource"),args->value("digest"),tasks,taskRead});
    QSet<QString> provides{"agent.run@1",mw::share::controlService}, calls{"read","write","plan","actions"};
    if (tasks) {
        provides.insert(mw::task::controlService);
        calls.unite({"taskRead","taskWrite"});
    }
    return runPlugin(agent,{provides,calls,{},{}});
#elif defined(MW_AGENT_LOCAL_TASKS)
    const auto args = mw::action::options(app.arguments(),{"workspace","client"});
    if (!args || !id(args->value("workspace")) || !id(args->value("client")))
        return 2;
    Agent agent(args->value("workspace"),{},false,{},args->value("client"));
    return runPlugin(agent,{{"agent.run@1",mw::task::controlService},{"read","write","model","taskRead","taskWrite"},{},{}});
#else
    QString workspace,skill,skillSelection;
    bool context=false;
    for (const auto &argument : app.arguments().mid(1)) {
        if (argument.startsWith("--workspace=") && workspace.isEmpty() && id(argument.mid(12)))
            workspace=argument.mid(12);
        else if (argument=="--context=on" && !context)
            context=true;
#ifndef MW_AGENT_DIRECT
        else if (argument.startsWith("--skill=") && skill.isEmpty() && id(argument.mid(8)))
            skill=argument.mid(8);
        else if ((argument=="--skill-selection=guide" || argument=="--skill-selection=viewer") && skillSelection.isEmpty())
            skillSelection=argument.mid(18);
#endif
        else
            return 2;
    }
    if (workspace.isEmpty() || (!skillSelection.isEmpty() && skill!="mwtable-use"))
        return 2;
    Agent agent(workspace,skill,context,{},{},skillSelection);
#ifdef MW_AGENT_DIRECT
    return runPlugin(agent,{{"agent.run@1"},{"read","write","model","context"},{},{}});
#else
    return runPlugin(agent,{{"agent.run@1"},{"read","write","model","skill","context"},{},{}});
#endif
#endif
}
