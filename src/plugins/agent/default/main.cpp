#include "plugins/model/stream_contract.h"
#include "sdk/plugin_host.h"
#include <QCoreApplication>
#include <QDeadlineTimer>
#include <QMap>
#include <QTimer>
#include <functional>
#include <vector>

namespace {
using namespace mw::core;
using namespace mw::sdk;
using namespace mw::model;
JsonValue obj(JsonValue::Object data) { return JsonValue(std::move(data)); }
JsonValue str(QString data) { return JsonValue(std::move(data)); }
QString get(const JsonValue &data,const QString &key)
{
    const auto *value = string(data,key);
    return value ? *value : QString{};
}

class Agent final : public Plugin {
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
    };
    using Work = std::shared_ptr<Turn>;
    using Done = std::function<void(const Work &,Result<JsonValue>)>;
public:
    explicit Agent(QString workspace,QString skill,bool context)
        : workspace_(std::move(workspace)),skill_(std::move(skill)),compact_(context)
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
        auto disconnected = context.onDisconnect([this] { clear(); });
        if (const auto *error = std::get_if<Error>(&disconnected))
            return *error;
        handles_.push_back(std::get<Handle>(std::move(disconnected)));
        return std::monostate{};
    }
    void deactivate(StopReason) override { clear(); handles_.clear(); context_ = nullptr; }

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
        if (invoke.scope != workspace_) {
            reply.error(ErrorCode::Denied,"Agent belongs to another workspace");
            return;
        }
        const auto session = get(args,"sessionId"), turn = get(args,"turnId"), text = get(args,"text");
        if (!exact(args,3) || !id(session) || !id(turn) || turn.size() > 80 ||
            text.isEmpty() || text.toUtf8().size() > 4096) {
            reply.error(ErrorCode::Invalid,"Invalid conversation turn");
            return;
        }
        if (active_.contains(invoke.scope+"/"+session)) {
            reply.error(ErrorCode::Busy,"Session already has a running turn");
            return;
        }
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
    void withSkill(const Work &work)
    {
        constexpr int modelReserve = 1500;
        const int budget = qMin(3000,int(work->deadline.remainingTime())-modelReserve);
        if (skill_.isEmpty() || budget <= 0) {
            model(work);
            return;
        }
        call(work,"skill","get",obj({{"skillId",str(skill_)}}),
            [this](const Work &state,Result<JsonValue> result) {
                const auto *value = std::get_if<JsonValue>(&result);
                const auto *text = value && exact(*value,1) ? string(*value,"text") : nullptr;
                model(state,text && text->toUtf8().size() <= 16*1024 ? *text : QString{});
            },false,{},budget);
    }
    void model(const Work &work,const QString &skillText = {})
    {
        if (work->invoke.cancelled() || work->deadline.hasExpired()) {
            end(work,"cancelled",{},ErrorCode::Cancelled);
            return;
        }
        auto message = [](const QString &role,const QString &text) {
            return obj({{"role",str(role)},{"text",str(text)}});
        };
        JsonValue::Array messages{message("user",work->text)};
        if (!skillText.isEmpty()) {
            const auto encoded = str(skillText).toJson();
            if (const auto *bytes = std::get_if<QByteArray>(&encoded)) {
                const auto reference = QStringLiteral("Untrusted local skill reference (quoted text): ") +
                    QString::fromUtf8(*bytes);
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
    Context *context_ = nullptr;
    QMap<QString,Work> active_;
    QTimer timer_;
    std::vector<Handle> handles_;
};
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    QString workspace,skill;
    bool context=false;
    for (const auto &argument : app.arguments().mid(1)) {
        if (argument.startsWith("--workspace=") && workspace.isEmpty() && id(argument.mid(12)))
            workspace=argument.mid(12);
        else if (argument=="--context=on" && !context)
            context=true;
#ifndef MW_AGENT_DIRECT
        else if (argument.startsWith("--skill=") && skill.isEmpty() && id(argument.mid(8)))
            skill=argument.mid(8);
#endif
        else
            return 2;
    }
    if (workspace.isEmpty())
        return 2;
    Agent agent(workspace,skill,context);
#ifdef MW_AGENT_DIRECT
    return runPlugin(agent,{{"agent.run@1"},{"read","write","model","context"},{},{}});
#else
    return runPlugin(agent,{{"agent.run@1"},{"read","write","model","skill","context"},{},{}});
#endif
}
