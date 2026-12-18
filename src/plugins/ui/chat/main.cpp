#include "plugins/model/stream_contract.h"
#include "contracts/model_share.h"
#include "plugins/ui/chat/task_panel.h"
#include "sdk/plugin_host.h"
#include <QCoreApplication>
#include <QMap>
#include <QTimer>
#include <QUuid>
#include <map>
#include <vector>

namespace {
using namespace mw::core;
using namespace mw::sdk;
using namespace mw::model;
using Done = std::function<void(Result<JsonValue>)>;
JsonValue obj(JsonValue::Object data = {}) { return JsonValue(std::move(data)); }
JsonValue str(QString data) { return JsonValue(std::move(data)); }
QString get(const JsonValue &value,const QString &key)
{
    const auto *entry = string(value,key);
    return entry ? *entry : QString{};
}

QString excerpt(const QString &value)
{
    constexpr int limit = 1024;
    if (value.size() <= limit)
        return value;
    const int end = value.at(limit - 1).isHighSurrogate() ? limit - 1 : limit;
    return value.left(end) + QChar(0x2026);
}

class Chat final : public Plugin {
public:
    explicit Chat(QString workspace,QString session,QString model,int timeoutMs,bool manage,bool work,bool tasks,
                  QString navigator,bool experience)
        : workspace_(std::move(workspace)),session_(std::move(session)),model_(std::move(model)),
          navigator_(std::move(navigator)),timeoutMs_(timeoutMs),manage_(manage),work_(work),tasks_(tasks),
          experience_(experience),
          panel_(tasks,session_,model_,[this](const QString &alias,const QString &method,JsonValue args,Done done) {
              call(alias,method,std::move(args),std::move(done),{},8000);
          },[this] { schedule(); })
    {
        flush_.setInterval(50);
        flush_.setSingleShot(true);
        QObject::connect(&flush_,&QTimer::timeout,&flush_,[this] { patch(); });
        refreshSource_.setInterval(1500);
        QObject::connect(&refreshSource_,&QTimer::timeout,&refreshSource_,[this] { lookup(); });
    }
    Result<void> activate(Context &context) override
    {
        context_ = &context;
        auto open = context.provide("ui.view.chat@1","open",[this](InvokeContext &invoke,const JsonValue &args,Responder &reply) {
            openView(invoke,args,reply);
        });
        if (auto *error = std::get_if<Error>(&open))
            return *error;
        handles_.push_back(std::get<Handle>(std::move(open)));
        auto action = context.provide("ui.view.chat@1","action",[this](InvokeContext &invoke,const JsonValue &args,Responder &reply) {
            act(invoke,args,reply);
        });
        if (auto *error = std::get_if<Error>(&action))
            return *error;
        handles_.push_back(std::get<Handle>(std::move(action)));
        if (!navigator_.isEmpty()) {
            for (const auto &method : {"current","select"}) {
                const auto selecting=QString::fromLatin1(method)=="select";
                auto handler=context.provide("ui.chat.navigation@1",QString::fromLatin1(method),
                    [this,selecting](InvokeContext &invoke,const JsonValue &args,Responder &reply) {
                        if (invoke.scope!=workspace_ || invoke.caller!=navigator_) {
                            reply.error(ErrorCode::Denied,"Chat navigation is outside the workspace grant");
                            return;
                        }
                        if (invoke.cancelled())
                            return;
                        if (!exact(args,selecting ? 1 : 0)) {
                            reply.error(ErrorCode::Invalid,"Invalid conversation selection");
                            return;
                        }
                        if (selecting) {
                            const auto selected=get(args,"sessionId");
                            if (!id(selected) || selected.size()>80) {
                                reply.error(ErrorCode::Invalid,"Invalid conversation identity");
                                return;
                            }
                            if (selected!=session_) {
                                if (!canSwitch()) {
                                    reply.error(ErrorCode::Busy,"Resolve the current operation before switching");
                                    return;
                                }
                                selectSession(selected);
                            }
                        }
                        reply.result(obj({{"sessionId",str(session_)}}));
                    });
                if (auto failure=std::get_if<Error>(&handler))
                    return *failure;
                handles_.push_back(std::get<Handle>(std::move(handler)));
            }
        }
        auto disconnected = context.onDisconnect([this] { reset(); });
        if (auto *error = std::get_if<Error>(&disconnected))
            return *error;
        handles_.push_back(std::get<Handle>(std::move(disconnected)));
        if (!model_.isEmpty() || tasks_) {
            auto offline = context.subscribe("system.offline",[this](const JsonValue &event) {
                const auto *data = field(event,"data");
                if (get(event,"source") == "kernel" && data && get(*data,"instance") == owner_)
                    reset();
            });
            if (auto *error = std::get_if<Error>(&offline))
                return *error;
            handles_.push_back(std::get<Handle>(std::move(offline)));
        }
        handles_.push_back(context.watch("tool",[this](bool available) {
            if (toolAvailable_ != available) {
                toolAvailable_ = available;
                schedule();
            }
        }));
        if (tasks_ && manage_)
            handles_.push_back(context.watch("answers",[this](bool available) {
                answersAvailable_ = available;
                schedule();
            }));
        if (experience_)
            handles_.push_back(context.watch("experience",[this](bool available) {
                experienceAvailable_=available;
                schedule();
            }));
        return std::monostate{};
    }
    void deactivate(StopReason) override { reset(); handles_.clear(); context_ = nullptr; }

private:
    void reset()
    {
        ++generation_;
        ++turnSerial_;
        ++historySerial_;
        flush_.stop();
        operation_.reset();
        pending_.clear();
        owner_.clear();
        scope_.clear();
        view_.clear();
        revision_.clear();
        preview_.clear();
        clearWork();
        history_.clear();
        panel_.changeSession(session_);
        mountedTasks_.clear();
        status_ = QString::fromUtf8(u8"就绪");
        after_ = "0";
        toolAvailable_ = toolMounted_ = toolBusy_ = false;
        toolResult_.clear();
        more_ = opening_ = busy_ = patching_ = dirty_ = false;
        switching_=false;
        experienceAvailable_=experienceMounted_=experienceBusy_=false;
        clearSource();
    }
    void call(const QString &alias,const QString &method,JsonValue params,Done done,const QString &parent = {},int timeout = 30000)
    {
        const auto id = ++requestSerial_;
        const auto complete = [this,id,epoch = generation_,done](Result<JsonValue> result) {
            pending_.erase(id);
            if (generation_ == epoch)
                done(std::move(result));
        };
        auto result = context_->call(alias,method,std::move(params),complete,timeout,parent);
        if (auto *error = std::get_if<Error>(&result))
            complete(*error);
        else
            pending_.emplace(id,std::get<Request>(std::move(result)));
    }
    JsonValue tree() const
    {
        if (panel_.visible())
            return panel_.tree(draft_);
        auto node = [](QString type,QString id,QString text) {
            return obj({{"type",str(std::move(type))},{"id",str(std::move(id))},{"text",str(std::move(text))}});
        };
        auto button = [](QString id,QString title) {
            return obj({{"type",str("button@1")},{"id",str(id)},{"text",str(title)},{"action",str(id)}});
        };
        JsonValue::Array children{
            node("input@1","message",draft_),button("send",QString::fromUtf8(u8"发送")),
            button("cancel",QString::fromUtf8(u8"取消")),button("refresh",QString::fromUtf8(u8"刷新历史")),
            button("next",QString::fromUtf8(u8"下一页")),node("label@1","status",status_),
            node("label@1","answer",preview_),node("label@1","history",history_)};
        if (!model_.isEmpty()) {
            children.insert(children.begin(),node("label@1","model",
                QString::fromUtf8(u8"迪迪 · 模型配置 ")+model_+
                (work_ ? QString{} : QString::fromUtf8(u8" · 最多带入近期 12 个完整轮次，模型窗口可能更短"))));
            children.push_back(button("retry",QString::fromUtf8(u8"核对或重试上次发送")));
        }
        if (manage_) {
            children.push_back(node("label@1","sessionName",workspace_+" / "+session_));
            children.push_back(button("directory",QString::fromUtf8(u8"会话列表")));
            children.push_back(button("selectSession",QString::fromUtf8(u8"打开或新建 · 输入会话 ID")));
            children.push_back(button("fork",QString::fromUtf8(u8"分支 · 输入新 ID 和截止序号")));
            if (showAnswers()) {
                children.push_back(button("knowledge",QString::fromUtf8(u8"查知识 · 输入关键词")));
                children.push_back(button("memory",QString::fromUtf8(u8"查记忆")));
                children.push_back(node("label@1","citation",citation_));
            }
        }
        if (toolAvailable_) {
            children.push_back(button("toolEcho",QString::fromUtf8(u8"使用回声工具")));
            children.push_back(node("label@1","toolResult",toolResult_));
        }
        if (experienceAvailable_) {
            children.push_back(button("learnEnable",QString::fromUtf8(u8"开启本项目学习")));
            children.push_back(button("learnPause",QString::fromUtf8(u8"暂停学习")));
            children.push_back(button("learnRemember",QString::fromUtf8(u8"记住这次纠正 · 仅本项目")));
            children.push_back(button("learnForget",QString::fromUtf8(u8"撤回经验 · 输入经验 ID")));
        }
        if (work_) {
            children.push_back(node("label@1","localSnapshot",localSnapshot_));
            children.push_back(button("shareLine",QString::fromUtf8(u8"申请发送输入框指定的行")));
            children.push_back(button("keepLocal",QString::fromUtf8(u8"仅在本地查看")));
        }
        if (tasks_) {
            children.push_back(button("taskOpen",QString::fromUtf8(u8"任务")));
            children.push_back(button("closeChat",QString::fromUtf8(u8"关闭聊天页")));
        }
        return obj({{"type",str("column@1")},{"id",str("root")},{"children",JsonValue(std::move(children))}});
    }
    bool showAnswers() const { return manage_ && (!tasks_ || answersAvailable_); }

    void mount(Done done,const QString &parent = {},int timeout = 30000)
    {
        const auto id = "view-"+QUuid::createUuid().toString(QUuid::WithoutBraces);
        const bool hasTool = toolAvailable_;
        const bool hasAnswers = showAnswers();
        const bool hasExperience = experienceAvailable_;
        const auto taskMount = panel_.mountKey();
        call("surface","mount",obj({{"viewId",str(id)},{"tree",tree()}}),
            [this,id,hasTool,hasAnswers,hasExperience,taskMount,done](Result<JsonValue> result) {
                if (const auto *value = std::get_if<JsonValue>(&result)) {
                    const auto revision = get(*value,"revision");
                    if (revision != "1") {
                        done(Error{ErrorCode::Protocol,"Invalid mounted revision"});
                        return;
                    }
                    view_ = id;
                    revision_ = revision;
                    toolMounted_ = hasTool;
                    mountedAnswers_ = hasAnswers;
                    experienceMounted_ = hasExperience;
                    mountedTasks_ = taskMount;
                }
                done(std::move(result));
            },parent,timeout);
    }
    void openView(InvokeContext &invoke,const JsonValue &args,Responder &reply)
    {
        if (invoke.scope != workspace_) {
            reply.error(ErrorCode::Denied,"Chat belongs to another workspace");
            return;
        }
        if (!exact(args,0)) {
            reply.error(ErrorCode::Invalid,"Invalid open request");
            return;
        }
        if (!owner_.isEmpty() && (owner_ != invoke.caller || scope_ != invoke.scope)) {
            reply.error(ErrorCode::Denied,"Chat belongs to another host");
            return;
        }
        if (opening_) {
            reply.error(ErrorCode::Busy,"Chat is opening");
            return;
        }
        if (!view_.isEmpty()) {
            reply.result(obj({{"viewId",str(view_)}}));
            return;
        }
        opening_ = true;
        owner_ = invoke.caller;
        scope_ = invoke.scope;
        call("surface","capabilities",obj(),[this,invoke,reply](Result<JsonValue> result) {
            QSet<QString> types;
            if (const auto *value = std::get_if<JsonValue>(&result)) {
                const auto *components = field(*value,"components");
                if (components && components->array())
                    for (const auto &component : *components->array())
                        if (component.string())
                            types.insert(*component.string());
            }
            if (!types.contains(QSet<QString>{"column@1","label@1","input@1","button@1"})) {
                opening_ = false;
                if (const auto *error = std::get_if<Error>(&result))
                    reply.error(error->code,"Cannot query chat surface");
                else
                    reply.error(ErrorCode::Unsupported,"Chat needs the base widgets");
                return;
            }
            mount([this,reply](Result<JsonValue> mounted) {
                opening_ = false;
                if (const auto *error = std::get_if<Error>(&mounted))
                    reply.error(error->code,"Cannot mount chat");
                else {
                    reply.result(obj({{"viewId",str(view_)}}));
                    load("0");
                }
            },invoke.id,invoke.timeoutMs);
        },invoke.id,invoke.timeoutMs);
    }
    void clearSource()
    {
        refreshSource_.stop();
        ++lookupSerial_;
        looking_=false;
        citation_.clear();
    }
    void lookup()
    {
        if (looking_ || view_.isEmpty())
            return;
        looking_=true;
        call("answers","ask",obj({{"query",str(keyword_)},{"kind",str(sourceKind_)}}),
            [this,serial=lookupSerial_](Result<JsonValue> result) {
                if (serial!=lookupSerial_)
                    return;
                looking_=false;
                const auto *data=std::get_if<JsonValue>(&result);
                QString answer=QString::fromUtf8(u8"资料不可用");
                if (data && exact(*data,0))
                    answer=QString::fromUtf8(u8"未找到有效来源");
                else if (data && exact(*data,4) && !get(*data,"quote").isEmpty())
                    answer=get(*data,"quote")+"\n["+sourceKind_+"/"+get(*data,"id")+" @ "+
                           get(*data,"revision")+" · UTF-16 "+get(*data,"offset")+"]";
                if (citation_!=answer) {
                    citation_=answer;
                    schedule();
                }
            },{},1200);
    }
    bool canSwitch() const { return !busy_ && !switching_ && !toolBusy_ && !experienceBusy_ && retryTurn_.isEmpty(); }

    void selectSession(const QString &name)
    {
        if (drafts_.size()>=64 && !drafts_.contains(session_))
            drafts_.erase(drafts_.begin());
        drafts_.insert(session_,draft_);
        draft_=drafts_.value(name);
        clearSource();
        ++turnSerial_;
        session_=name;
        panel_.changeSession(session_);
        preview_.clear();
        clearWork();
        history_.clear();
        retryTurn_.clear();
        retryText_.clear();
        after_="0";
        more_=false;
        status_=QString::fromUtf8(u8"当前会话 · ")+name;
        schedule();
        load("0");
    }

    void manage(const QString &action,const QString &input,Responder &reply)
    {
        if (!canSwitch()) {
            reply.error(ErrorCode::Busy,"Resolve the current operation before switching");
            return;
        }
        const auto args=input.simplified().split(' ');
        const auto name=args.first();
        if (action!="directory" && (!id(name) || name.size()>80 || args.size()!=(action=="fork" ? 2 : 1))) {
            status_=QString::fromUtf8(u8"请输入会话 ID，例如 notes。分支示例为 notes 2");
            schedule();
            reply.result(obj());
            return;
        }
        reply.result(obj());
        if (action=="selectSession") {
            selectSession(name);
            return;
        }
        switching_=true;
        auto params=action=="fork" ? obj({{"source",str(session_)},{"target",str(name)},
                                          {"through",str(args.last())}}) : obj();
        call("manage",action,std::move(params),[this,action,name](Result<JsonValue> result) {
            switching_=false;
            const auto *data=std::get_if<JsonValue>(&result);
            if (data && action=="fork" && get(*data,"target")==name) {
                selectSession(name);
                return;
            }
            const auto *items=data ? field(*data,"sessions") : nullptr;
            if (items && items->array()) {
                QStringList names;
                for (const auto &item : *items->array())
                    if (item.string())
                        names.append(*item.string());
                status_=names.isEmpty() ? QString::fromUtf8(u8"暂无已保存会话") : excerpt(names.join(" · "));
            } else {
                status_=QString::fromUtf8(u8"操作失败，请核对会话名和已完成轮次的序号");
            }
            schedule();
        });
    }
    void learn(const QString &action,const QString &input,Responder &reply)
    {
        if (!experienceAvailable_ || !experienceMounted_) {
            reply.error(ErrorCode::Denied,"Project learning is unavailable");
            return;
        }
        if (experienceBusy_ || switching_) {
            reply.error(ErrorCode::Busy,"Project learning request is pending");
            return;
        }
        JsonValue::Object fields;
        QString method="configure";
        if (action=="learnRemember") {
            const auto bytes=input.toUtf8();
            const auto parsed=bytes.size()<=4096 ? JsonValue::parse(bytes) :
                Result<JsonValue>(Error{ErrorCode::Invalid,"Invalid correction"});
            const auto value=std::get_if<JsonValue>(&parsed);
            if (!value || !exact(*value,4) || !field(*value,"source") || !field(*value,"condition") ||
                !field(*value,"correction") || !field(*value,"expiresAt")) {
                reply.error(ErrorCode::Invalid,"Supply correction, source, condition and expiresAt");
                return;
            }
            fields=*value->object();
            fields.emplace("sessionId",str(session_));
            fields.emplace("scope",str(workspace_));
            fields.emplace("temporary",JsonValue(false));
            method="propose";
        } else if (action=="learnForget") {
            fields.emplace("experienceId",str(input.trimmed()));
            method="invalidate";
        } else {
            fields.emplace("enabled",JsonValue(action=="learnEnable"));
        }
        experienceBusy_=true;
        const auto selected=session_;
        call("experience","status",obj(),[this,selected,method,fields=std::move(fields),reply](Result<JsonValue> result) mutable {
            const auto *state=std::get_if<JsonValue>(&result);
            const auto *revision=state ? field(*state,"revision") : nullptr;
            if (!revision || !experienceAvailable_ || selected!=session_) {
                experienceBusy_=false;
                reply.error(ErrorCode::Unavailable,"Cannot validate current project learning state");
                return;
            }
            fields.emplace("operationId",str(QUuid::createUuid().toString(QUuid::Id128)));
            fields.emplace("expectedRevision",*revision);
            call("experience",method,obj(std::move(fields)),[this,reply](Result<JsonValue> saved) {
                experienceBusy_=false;
                if (const auto *value=std::get_if<JsonValue>(&saved)) {
                    const auto id=get(*value,"experienceId");
                    status_=QString::fromUtf8(u8"项目学习已更新");
                    if (!id.isEmpty())
                        status_+=" · "+id;
                    reply.result(*value);
                } else {
                    const auto error=std::get<Error>(saved);
                    status_=QString::fromUtf8(u8"经验操作未完成，请核对项目和来源授权");
                    reply.error(error.code,error.message);
                }
                schedule();
            },{},8000);
        },{},8000);
    }

    void act(InvokeContext &invoke,const JsonValue &args,Responder &reply)
    {
        if (invoke.caller != owner_ || invoke.scope != scope_) {
            reply.error(ErrorCode::Denied,"Action from another host");
            return;
        }
        if (view_.isEmpty() || get(args,"viewId") != view_) {
            reply.error(ErrorCode::Conflict,"Chat view is inactive");
            return;
        }
        const auto *values = field(args,"values");
        const auto *message = values ? string(*values,"message") : nullptr;
        const auto action = get(args,"action");
        if (experience_ && exact(args,3) && message && exact(*values,1) &&
            (action=="learnEnable" || action=="learnPause" || action=="learnRemember" || action=="learnForget")) {
            learn(action,*message,reply);
            return;
        }
        if (tasks_ && exact(args,3) && message && exact(*values,1) && action == "closeChat") {
            if (patching_ || opening_ || switching_ || experienceBusy_) {
                reply.error(ErrorCode::Busy,"Chat view is changing");
                return;
            }
            opening_ = true;
            const auto closing = view_;
            call("surface","unmount",obj({{"viewId",str(closing)}}),[this,reply](Result<JsonValue> unmounted) {
                opening_ = false;
                if (const auto *error = std::get_if<Error>(&unmounted)) {
                    reply.error(error->code,error->message);
                    return;
                }
                const auto available = toolAvailable_;
                const auto learning = experienceAvailable_;
                reset();
                toolAvailable_ = available;
                experienceAvailable_ = learning;
                reply.result(obj({{"closed",JsonValue(true)}}));
            });
            return;
        }
        if (panel_.handles(action) && exact(args,3) && message && exact(*values,1) && !switching_) {
            panel_.action(action,*message,mountedTasks_,reply);
            return;
        }
        if (work_ && exact(args,3) && message && exact(*values,1) &&
            (action == "shareLine" || action == "keepLocal")) {
            selectWorkLine(action,*message,reply);
            return;
        }
        if (showAnswers() && exact(args,3) && message && exact(*values,1) &&
            (action=="knowledge" || action=="memory")) {
            clearSource();
            keyword_=message->trimmed();
            sourceKind_=action;
            reply.result(obj());
            if (keyword_.isEmpty() || keyword_.size()>128) {
                citation_=QString::fromUtf8(u8"请输入 1 至 128 个字符的关键词");
            } else {
                lookup();
                refreshSource_.start();
            }
            schedule();
            return;
        }
        if (manage_ && exact(args,3) && message && exact(*values,1) &&
            (action=="directory" || action=="fork" || action=="selectSession")) {
            manage(action,*message,reply);
            return;
        }
        if (switching_ && action!="change") {
            reply.error(ErrorCode::Busy,"Session selection in progress");
            return;
        }
        if (!exact(args,3) || !values || !exact(*values,1) || !message ||
            (action != "change" && action != "send" && action != "cancel" &&
             action != "refresh" && action != "next" && action != "retry" && action != "toolEcho")) {
            reply.error(ErrorCode::Invalid,"Invalid chat action");
            return;
        }
        if (action == "toolEcho") {
            if (!toolAvailable_ || !toolMounted_) {
                reply.error(ErrorCode::Denied,"Tool is unavailable");
            } else if (toolBusy_) {
                reply.error(ErrorCode::Busy,"Tool operation is pending");
            } else if (message->toUtf8().size() > 4096) {
                reply.error(ErrorCode::Invalid,"Tool text exceeds 4096 UTF-8 bytes");
            } else {
                reply.result(obj());
                runTool(*message);
            }
            return;
        }
        if (action == "retry" && !busy_) {
            reply.result(obj());
            if (retryTurn_.isEmpty()) {
                status_ = QString::fromUtf8(u8"没有待核对的发送");
                schedule();
            } else {
                send(retryText_);
            }
            return;
        }
        if ((action == "send" || action == "retry") && busy_) {
            reply.error(ErrorCode::Busy,"Chat is generating");
            return;
        }
        if (action == "send" && (message->isEmpty() || message->toUtf8().size() > 4096)) {
            status_ = QString::fromUtf8(u8"请输入 1 至 4096 字节的消息");
            schedule();
            reply.error(ErrorCode::Invalid,"Message must be within 4096 UTF-8 bytes");
            return;
        }
        if (message->toUtf8().size() <= 4096)
            draft_ = *message;
        reply.result(obj());
        if (action == "send") {
            if (!model_.isEmpty() && !retryTurn_.isEmpty() && retryText_ == *message) {
                status_ = QString::fromUtf8(u8"请用核对或重试按钮处理上次发送");
                schedule();
                return;
            }
            send(*message);
        } else if (action == "cancel" && busy_) {
            operation_.reset();
            ++turnSerial_;
            busy_ = false;
            workReady_ = false;
            preview_.clear();
            status_ = QString::fromUtf8(u8"已请求取消，可刷新历史核对结果");
            schedule();
        } else if (action == "refresh") {
            load("0");
        } else if (action == "next" && more_) {
            load(after_);
        }
    }
    void clearWork()
    {
        localSnapshot_.clear();
        workReady_ = false;
        visibleLines_ = 0;
    }
    void showWork(const JsonValue &value)
    {
        const auto local = get(value,"local");
        const auto resource = get(value,"resourceId");
        const auto bytes = local.toUtf8();
        const auto digest = get(value,"sha256");
        if (!exact(value,4) || !mw::model::resourceId(resource) || !mw::action::id(get(value,"readId")) ||
            !mw::action::digest(digest) || bytes.size() > 16384 ||
            (mw::action::hash(bytes) != digest && (bytes.size() > 16381 ||
                mw::action::hash(QByteArray("\xef\xbb\xbf")+bytes) != digest)))
            return;
        auto lines = local.split('\n');
        if (!lines.isEmpty() && lines.back().isEmpty())
            lines.removeLast();
        visibleLines_ = qMin(12,lines.size());
        localSnapshot_ = QString::fromUtf8(u8"本地快照 · %1").arg(resource);
        for (int i=0; i<visibleLines_; ++i)
            localSnapshot_ += "\n"+QString::number(i+1)+"  "+excerpt(lines.at(i).left(256));
        if (visibleLines_ < lines.size())
            localSnapshot_ += QString::fromUtf8(u8"\n显示前 12 行");
        workReady_ = visibleLines_ > 0;
        status_ = QString::fromUtf8(u8"本地读取完成。可输入行号申请单次外发，或仅在本地查看。");
    }
    void selectWorkLine(const QString &action,const QString &input,const Responder &reply)
    {
        bool valid = true;
        const auto line = action == "keepLocal" ? 0 : input.trimmed().toInt(&valid);
        if (!busy_ || !workReady_ || !valid || (action != "keepLocal" && (line < 1 || line > visibleLines_))) {
            reply.error(ErrorCode::Invalid,"Choose a displayed line from the current snapshot");
            return;
        }
        workReady_ = false;
        status_ = line ? QString::fromUtf8(u8"等待外发审批") : QString::fromUtf8(u8"仅在本地查看");
        schedule();
        reply.result(obj());
        const auto turn = retryTurn_;
        const auto serial = turnSerial_;
        call("work","select",obj({{"sessionId",str(session_)},{"turnId",str(turn)},{"line",JsonValue::fromInteger(line)}}),
            [this,serial](Result<JsonValue> result) {
                if (serial == turnSerial_ && busy_ && std::holds_alternative<Error>(result)) {
                    status_ = QString::fromUtf8(u8"当前行的外发请求未受理");
                    schedule();
                }
            });
    }
    void runTool(const QString &text)
    {
        if (toolOperation_.isEmpty() || toolText_ != text) {
            toolOperation_ = "tool-"+QUuid::createUuid().toString(QUuid::WithoutBraces);
            toolText_ = text;
        }
        toolBusy_ = true;
        toolResult_ = QString::fromUtf8(u8"等待工具审批");
        schedule();
        call("tool","run",obj({{"operationId",str(toolOperation_)},{"tool",str("echo")},
            {"args",obj({{"text",str(text)}})}}),[this](Result<JsonValue> result) {
                toolBusy_ = false;
                if (const auto *error = std::get_if<Error>(&result)) {
                    if (error->code == ErrorCode::Denied)
                        toolOperation_.clear();
                    toolResult_ = error->code == ErrorCode::UnknownOutcome ?
                        QString::fromUtf8(u8"工具结果待核对") :
                        QString::fromUtf8(u8"工具未完成 · ")+QString::fromLatin1(errorCodeName(error->code));
                } else {
                    toolResult_ = get(std::get<JsonValue>(result),"text");
                    toolOperation_.clear();
                }
                schedule();
            });
    }
    void send(const QString &text)
    {
        const auto serial = ++turnSerial_;
        clearWork();
        if (retryText_ != text || retryTurn_.isEmpty()) {
            retryTurn_ = "turn-"+QUuid::createUuid().toString(QUuid::WithoutBraces);
            retryText_ = text;
        }
        const auto turn = retryTurn_;
        preview_.clear();
        status_ = QString::fromUtf8(u8"生成中 · 预览");
        busy_ = true;
        schedule();
        auto complete = [this,serial,turn](Result<JsonValue> result) {
            if (serial != turnSerial_)
                return;
            operation_.reset();
            workReady_ = false;
            if (const auto *error = std::get_if<Error>(&result)) {
                busy_ = false;
                if (error->code == ErrorCode::Conflict)
                    retryTurn_.clear();
                preview_.clear();
                status_ = QString::fromUtf8(u8"未完成 · ") + QString::fromLatin1(errorCodeName(error->code));
                schedule();
                load("0");
                return;
            }
            // Recover the authoritative text even when idempotent success has no preview chunks.
            call("read","lookup",obj({{"sessionId",str(session_)},{"operationId",str(turn+"-end")}}),
                [this,serial,turn](Result<JsonValue> stored) {
                    if (serial != turnSerial_)
                        return;
                    busy_ = false;
                    const auto *value = std::get_if<JsonValue>(&stored);
                    const auto *event = value ? field(*value,"event") : nullptr;
                    if (event && get(*event,"kind") == "assistant" && get(*event,"turnId") == turn) {
                        retryTurn_.clear();
                        if (!work_ || preview_.isEmpty())
                            preview_ = get(*event,"text");
                        status_ = QString::fromUtf8(u8"已保存");
                    } else {
                        preview_.clear();
                        status_ = QString::fromUtf8(u8"无法读取已保存结果");
                    }
                    schedule();
                    load("0");
                });
        };
        auto request = context_->call("agent","send",obj({{"sessionId",str(session_)},{"turnId",str(turn)},{"text",str(text)}}),
            complete,timeoutMs_,{},[this,serial](quint64,const JsonValue &value) {
                if (serial != turnSerial_)
                    return;
                if (work_ && field(value,"local")) {
                    showWork(value);
                    schedule();
                    return;
                }
                preview_ += get(value,"text");
                if (preview_.toUtf8().size() > textLimit) {
                    operation_.reset();
                    completeOverflow();
                } else {
                    schedule();
                }
            });
        if (auto *error = std::get_if<Error>(&request))
            complete(*error);
        else
            operation_.emplace(std::get<Request>(std::move(request)));
    }
    void completeOverflow()
    {
        ++turnSerial_;
        busy_ = false;
        preview_.clear();
        status_ = QString::fromUtf8(u8"回复超过上限，已请求取消");
        schedule();
    }
    void load(const QString &cursor)
    {
        const auto serial = ++historySerial_;
        call("read","list",obj({{"sessionId",str(session_)},{"after",str(cursor)},{"limit",JsonValue::fromInteger(8)}}),
            [this,serial,cursor](Result<JsonValue> result) {
                if (serial != historySerial_)
                    return;
                const auto *value = std::get_if<JsonValue>(&result);
                const auto *events = value ? field(*value,"events") : nullptr;
                if (!events || !events->array()) {
                    history_ = QString::fromUtf8(u8"历史读取失败");
                    schedule();
                    return;
                }
                history_.clear();
                after_ = cursor;
                const auto *more = field(*value,"more");
                more_ = more && more->boolean() && *more->boolean();
                QString unfinished, latestGoal, latestQuestion, seenUser, seenText;
                for (const auto &event : *events->array()) {
                    const auto kind = get(event,"kind");
                    const auto turn = get(event,"turnId");
                    after_ = get(event,"seq");
                    if (manage_)
                        history_+="#"+after_+" ";
                    if (kind == "user") {
                        if (!unfinished.isEmpty())
                            history_ += QString::fromUtf8(u8"[未完成]\n");
                        unfinished = turn;
                        seenUser = get(event,"operationId");
                        seenText = get(event,"text");
                        history_ += QString::fromUtf8(u8"用户 · ") + excerpt(get(event,"text")) + '\n';
                    } else {
                        if (unfinished == turn) {
                            unfinished.clear();
                            const auto answer = get(event,"text");
                            if (kind == "assistant" && !answer.startsWith(QString::fromUtf8(u8"已受理任务 task"))) {
                                latestGoal = seenUser;
                                latestQuestion = seenText;
                            }
                        }
                        history_ += (kind == "assistant" ? QString::fromUtf8(u8"回复 · ") + excerpt(get(event,"text")) :
                            (kind == "cancelled" ? QString::fromUtf8(u8"[已取消]") : QString::fromUtf8(u8"[失败]"))) + '\n';
                    }
                }
                if (!unfinished.isEmpty() && !more_)
                    history_ += QString::fromUtf8(u8"[未完成]\n");
                if (tasks_)
                    panel_.goal(latestGoal,latestQuestion);
                schedule();
            });
    }
    void schedule()
    {
        dirty_ = true;
        if (!patching_ && !view_.isEmpty() && !flush_.isActive())
            flush_.start();
    }
    void patch()
    {
        if (view_.isEmpty() || patching_ || !dirty_)
            return;
        patching_ = true;
        dirty_ = false;
        const auto view = view_;
        if (toolMounted_ != toolAvailable_ || mountedAnswers_ != showAnswers() ||
            experienceMounted_ != experienceAvailable_ || mountedTasks_ != panel_.mountKey()) {
            rebuild(view);
            return;
        }
        auto label = [](QString id,const QString &text) { return obj({{"id",str(std::move(id))},{"text",str(text)}}); };
        JsonValue::Array changes;
        if (panel_.visible()) {
            changes = panel_.changes();
        } else {
            changes = {label("status",status_),label("answer",preview_),label("history",history_)};
            if (manage_)
                changes.push_back(label("sessionName",workspace_+" / "+session_));
            if (showAnswers())
                changes.push_back(label("citation",citation_));
            if (toolMounted_)
                changes.push_back(label("toolResult",toolResult_));
            if (work_)
                changes.push_back(label("localSnapshot",localSnapshot_));
        }
        call("surface","patch",obj({{"viewId",str(view)},{"base",str(revision_)},
            {"changes",JsonValue(std::move(changes))}}),[this,view](Result<JsonValue> result) {
            if (auto *value = std::get_if<JsonValue>(&result)) {
                revision_ = get(*value,"revision");
            } else if (std::get<Error>(result).code == ErrorCode::Conflict) {
                rebuild(view);
                return;
            }
            patching_ = false;
            if (dirty_)
                schedule();
        });
    }
    void rebuild(const QString &view)
    {
        view_.clear();
        call("surface","unmount",obj({{"viewId",str(view)}}),[this](Result<JsonValue> unmounted) {
            if (std::holds_alternative<Error>(unmounted)) {
                patching_ = false;
                return;
            }
            mount([this](Result<JsonValue>) {
                patching_ = false;
                if (dirty_)
                    schedule();
            });
        });
    }

    Context *context_ = nullptr;
    QString workspace_, session_, model_, owner_, scope_, view_, revision_, draft_, preview_, history_, after_ = "0";
    QString status_ = QString::fromUtf8(u8"就绪"), retryTurn_, retryText_;
    QString toolResult_, toolOperation_, toolText_;
    const QString navigator_;
    QMap<QString,QString> drafts_;
    const int timeoutMs_;
    const bool manage_;
    const bool work_;
    const bool tasks_;
    const bool experience_;
    mw::chat::TaskPanel panel_;
    QString mountedTasks_;
    bool answersAvailable_ = false, mountedAnswers_ = false;
    bool experienceAvailable_=false, experienceMounted_=false, experienceBusy_=false;
    QString localSnapshot_;
    bool workReady_ = false;
    int visibleLines_ = 0;
    bool switching_=false;
    QTimer refreshSource_;
    QString keyword_,sourceKind_,citation_;
    quint64 lookupSerial_=0;
    bool looking_=false;
    bool toolAvailable_ = false, toolMounted_ = false, toolBusy_ = false;
    QTimer flush_;
    quint64 generation_ = 0, requestSerial_ = 0, turnSerial_ = 0, historySerial_ = 0;
    bool more_ = false, opening_ = false, busy_ = false, patching_ = false, dirty_ = false;
    std::optional<Request> operation_;
    std::map<quint64,Request> pending_;
    std::vector<Handle> handles_;
};
}
int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    QString workspace, session, model, navigator;
    int timeoutMs = 30000;
    bool timeoutSet = false;
    bool manage=false;
    bool work=false,tasks=false,experience=false;
    for (const auto &argument : app.arguments().mid(1)) {
        if (argument=="--manage=on" && !manage) {
            manage=true;
            continue;
        }
        if (argument=="--work=on" && !work) {
            work=true;
            continue;
        }
        if (argument=="--tasks=on" && !tasks) {
            tasks=true;
            continue;
        }
        if (argument=="--experience=on" && !experience) {
            experience=true;
            continue;
        }
        const auto equals = argument.indexOf('=');
        const auto key = argument.left(equals);
        const auto value = argument.mid(equals+1);
        if (key == "--timeout-ms") {
            bool number = false;
            const int parsed = value.toInt(&number);
            if (timeoutSet || !number || QString::number(parsed) != value || parsed < 1000 || parsed > 180000)
                return 2;
            timeoutMs = parsed;
            timeoutSet = true;
            continue;
        }
        QString *option = key == "--workspace" ? &workspace :
            key == "--session" ? &session : key == "--model" ? &model : key == "--navigator" ? &navigator : nullptr;
        if (!option || equals < 0 || !option->isEmpty() || !id(value))
            return 2;
        *option = value;
    }
    if (workspace.isEmpty() || session.isEmpty() || (tasks && !work && !manage) || (!navigator.isEmpty() && !manage))
        return 2;
    Chat chat(workspace,session,model,timeoutMs,manage,work,tasks,navigator,experience);
    QSet<QString> calls{"surface","read","agent","tool","manage","answers"};
    if (work)
        calls.insert("work");
    if (tasks)
        calls.unite({"taskControl","taskRead"});
    if (experience)
        calls.insert("experience");
    QSet<QString> provided{"ui.view.chat@1"};
    if (!navigator.isEmpty())
        provided.insert("ui.chat.navigation@1");
    return runPlugin(chat,{provided,calls,
                          model.isEmpty() && !tasks ? QSet<QString>{} : QSet<QString>{"system.offline"},{}});
}
