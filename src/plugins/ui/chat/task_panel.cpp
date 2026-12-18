#include "task_panel.h"

namespace mw::chat {
using namespace action;
using namespace core;
using namespace sdk;
namespace {
const auto conflict = Error{ErrorCode::Conflict,"Task controls changed or are outside this view"};

QString zh(const char *text) { return QString::fromUtf8(text); }

QString phase(const QString &state)
{
    static const QMap<QString,QString> names = {
        {"queued",zh(u8"排队")},{"running",zh(u8"运行中")},{"waitingApproval",zh(u8"等待读取审批或执行")},
        {"paused",zh(u8"已暂停")},{"stopping",zh(u8"停止中")},{"needsReview",zh(u8"待核对")},
        {"succeeded",zh(u8"已完成")},{"failed",zh(u8"失败")},{"cancelled",zh(u8"已取消")}};
    return names.value(state,zh(u8"待刷新"));
}

QString reason(const QString &code)
{
    static const QMap<QString,QString> names = {
        {"userStop",zh(u8"用户已停止")},{"recovered",zh(u8"重启后暂停")},
        {"unconfirmedDispatch",zh(u8"派发结果待核对")},{"modelTimeout",zh(u8"模型超时")},
        {"modelUnavailable",zh(u8"模型不可用")},{"modelProtocol",zh(u8"模型返回不符合协议")},
        {"goalUnavailable",zh(u8"原提问不可用")},{"budgetExhausted",zh(u8"模型调用预算已用尽")},
        {"noProgress",zh(u8"模型未提供新结果")},{"readNotCompleted",zh(u8"本地读取未完成")}};
    return names.value(code);
}

QString eventTitle(const QString &type)
{
    static const QMap<QString,QString> names = {
        {"create",zh(u8"建立任务")},{"accepted",zh(u8"会话受理")},{"lease",zh(u8"开始执行")},
        {"dispatch",zh(u8"预约模型调用")},{"result",zh(u8"确认模型结果")},{"approval",zh(u8"提议本地读取")},
        {"readOutcome",zh(u8"核对读取结果")},{"pause",zh(u8"暂停")},{"failure",zh(u8"失败")},
        {"unconfirmed",zh(u8"待核对")},{"recover",zh(u8"恢复时核对")},{"stop",zh(u8"申请停止")},
        {"settle",zh(u8"核对停止结果")},{"finish",zh(u8"完成")}};
    return names.value(type,type);
}

JsonValue node(const QString &type,const QString &id,const QString &text)
{
    return object({{"type",str(type)},{"id",str(id)},{"text",str(text)}});
}

JsonValue button(const QString &id,const QString &text)
{
    return object({{"type",str("button@1")},{"id",str(id)},{"text",str(text)},{"action",str(id)}});
}

bool matching(const JsonValue &item,const QString &session)
{
    return string(item,"sessionId") == session && id(string(item,"taskId")) &&
        task::cursor(item,"revision") && task::number(item,"step",0,task::stepCount);
}
}

TaskPanel::TaskPanel(bool enabled,QString session,QString model,Call call,Changed changed)
    : enabled_(enabled),session_(std::move(session)),model_(std::move(model)),call_(std::move(call)),changed_(std::move(changed))
{
    poll_.setInterval(650);
    QObject::connect(&poll_,&QTimer::timeout,&poll_,[this] { list(); inspect(); });
}

QString TaskPanel::ticket(const QString &method) const
{
    const auto state = string(current_,"state");
    if (method == "Stop" && !(state == "queued" || state == "running" || state == "waitingApproval" || state == "paused"))
        return {};
    if (method == "Resume" && !(state == "paused" || state == "failed" ||
        (state == "needsReview" && !string(current_,"readId").isEmpty() &&
         string(current_,"readId") == string(current_,"operationId"))))
        return {};
    if (method == "Resume" && state == "paused" && string(current_,"receiptSeq").isEmpty())
        return {};
    if (method == "Resume" && state == "paused" && task::number(current_,"remainingMs",0,32000) == std::optional<int>(0) &&
        task::number(current_,"step",0,task::stepCount) != std::optional<int>(task::stepCount))
        return {};
    return "task"+method+fingerprint({session_,focus_,string(current_,"revision")}).left(20);
}

QString TaskPanel::mountKey() const
{
    if (!enabled_ || !visible_)
        return {};
    return QStringLiteral("tasks/")+session_+"/"+ticket("Stop")+"/"+ticket("Resume");
}

QString TaskPanel::listing() const
{
    if (!listLoaded_)
        return {};
    if (rows_.empty())
        return zh(u8"此会话暂无任务。分支继承的任务号可在历史中查看。");
    QStringList entries;
    for (const auto &row : rows_) {
        const auto key = string(row,"taskId");
        entries << (key == focus_ ? zh(u8"当前 ") : QString{})+key+"  "+phase(string(row,"state"));
    }
    return entries.join('\n');
}

QString TaskPanel::description() const
{
    if (current_.type() == Json::Type::Null)
        return {};
    const auto state = string(current_,"state");
    const auto steps = task::number(current_,"step",0,task::stepCount).value_or(0);
    auto result = zh(u8"%1 · 已确认 %2/%3 步\n参与者 · 迪迪与项目模型").arg(phase(state),QString::number(steps),
                                                                                QString::number(task::stepCount));
    if (!model_.isEmpty())
        result += " "+model_;
    const auto read = string(current_,"readId");
    if (!read.isEmpty())
        result += zh(u8"\n本地只读 · %1 · %2").arg(string(current_,"resourceId"),read);
    const auto active = string(current_,"operationId");
    if (!active.isEmpty() && active != read && state == "running")
        result += zh(u8"\n模型请求 · ")+active;
    const auto why = reason(string(current_,"reason"));
    if (!why.isEmpty())
        result += "\n"+why;
    const auto summary = string(current_,"summary");
    if (!summary.isEmpty())
        result += "\n"+summary;
    return result;
}

QString TaskPanel::status() const
{
    if (!status_.isEmpty())
        return status_;
    if (!goal_.isEmpty())
        return zh(u8"可创建任务的提问 · %1").arg(goal_);
    return zh(u8"在聊天历史打开含完整问答的一页后，可以从其中的提问创建任务。");
}

TaskPanel::Json TaskPanel::tree(const QString &draft) const
{
    Json::Array children{node("label@1","taskSession",zh(u8"任务 · ")+session_),
        node("label@1","taskStatus",status()),node("label@1","taskList",listing()),
        node("input@1","message",draft),button("taskSelect",zh(u8"查看输入框中的任务号")),
        button("taskStart",zh(u8"从本页最近提问创建任务")),button("taskNext",zh(u8"下一页任务")),
        node("label@1","taskDetail",description()),node("label@1","taskEvidence",evidence_),
        button("taskEvidencePage",zh(u8"查看步骤证据")),button("taskMoreEvidence",zh(u8"下一页证据"))};
    const auto stop = ticket("Stop"), resume = ticket("Resume");
    if (!stop.isEmpty())
        children.push_back(button(stop,zh(u8"停止任务")));
    if (!resume.isEmpty()) {
        const auto state = string(current_,"state");
        children.push_back(button(resume,state == "needsReview" ? zh(u8"核对读取结果") :
                                         state == "failed" ? zh(u8"开始新的尝试") : zh(u8"继续任务")));
    }
    children.push_back(button("taskBack",zh(u8"返回聊天")));
    children.push_back(button("closeChat",zh(u8"关闭聊天页")));
    return object({{"type",str("column@1")},{"id",str("root")},{"children",Json(std::move(children))}});
}

TaskPanel::Json::Array TaskPanel::changes() const
{
    const auto label = [](const QString &id,const QString &text) { return object({{"id",str(id)},{"text",str(text)}}); };
    return {label("taskStatus",status()),label("taskList",listing()),label("taskDetail",description()),
            label("taskEvidence",evidence_)};
}

void TaskPanel::changeSession(const QString &session)
{
    ++epoch_;
    ++selectEpoch_;
    poll_.stop();
    visible_ = listLoaded_ = listBusy_ = getBusy_ = controlBusy_ = more_ = eventMore_ = false;
    session_ = session;
    goal_ = goalRef_ = focus_ = status_ = evidence_ = QString{};
    page_ = next_ = eventNext_ = "0";
    rows_.clear();
    current_ = Json{};
}

void TaskPanel::goal(const QString &operation,const QString &text)
{
    goalRef_ = operation;
    goal_ = text.left(100);
    if (!goal_.isEmpty() && goal_.at(goal_.size()-1).isHighSurrogate())
        goal_.chop(1);
}

void TaskPanel::open()
{
    ++epoch_;
    visible_ = true;
    listLoaded_ = listBusy_ = getBusy_ = controlBusy_ = false;
    poll_.start();
    list();
    inspect();
    changed_();
}

void TaskPanel::list()
{
    if (!visible_ || listBusy_)
        return;
    listBusy_ = true;
    call_("taskRead","list",object({{"sessionId",str(session_)},{"after",str(page_)},{"limit",Json::fromInteger(5)}}),
        [this,epoch = epoch_](Result<Json> result) {
            if (epoch != epoch_)
                return;
            listBusy_ = false;
            const auto *value = std::get_if<Json>(&result);
            const auto *items = value ? field(*value,"items") : nullptr, *more = value ? field(*value,"more") : nullptr;
            if (!items || !items->array() || items->array()->size() > 5 || !more || !more->boolean() ||
                !task::cursor(*value,"next")) {
                rows_.clear();
                listLoaded_ = more_ = false;
                status_ = zh(u8"任务列表暂不可用。");
                changed_();
                return;
            }
            if (status_ == zh(u8"任务列表暂不可用。"))
                status_.clear();
            rows_.clear();
            listLoaded_ = true;
            for (const auto &item : *items->array())
                if (matching(item,session_))
                    rows_.push_back(item);
            next_ = string(*value,"next");
            more_ = *more->boolean();
            if (focus_.isEmpty() && !rows_.empty())
                select(string(rows_.back(),"taskId"));
            changed_();
        });
}

void TaskPanel::setState(const Json &state)
{
    if (matching(state,session_) && string(state,"taskId") == focus_ &&
        task::cursor(state,"revision").value_or(0) >= task::cursor(current_,"revision").value_or(0)) {
        current_ = state;
        if (status_ == zh(u8"此会话无该任务，或任务暂不可用。"))
            status_.clear();
    }
    changed_();
}

void TaskPanel::select(QString key)
{
    ++selectEpoch_;
    focus_ = std::move(key);
    current_ = Json{};
    getBusy_ = false;
    eventMore_ = false;
    eventNext_ = "0";
    evidence_.clear();
    inspect();
    changed_();
}

void TaskPanel::inspect()
{
    if (!visible_ || focus_.isEmpty() || getBusy_)
        return;
    getBusy_ = true;
    call_("taskRead","get",object({{"sessionId",str(session_)},{"taskId",str(focus_)}}),
        [this,epoch = epoch_,selection = selectEpoch_](Result<Json> result) {
            if (epoch != epoch_ || selection != selectEpoch_)
                return;
            getBusy_ = false;
            if (const auto *value = std::get_if<Json>(&result))
                setState(*value);
            else {
                current_ = Json{};
                status_ = zh(u8"此会话无该任务，或任务暂不可用。");
                changed_();
            }
        });
}

void TaskPanel::events(bool next)
{
    if (focus_.isEmpty() || (next && !eventMore_))
        return;
    call_("taskRead","events",object({{"sessionId",str(session_)},{"taskId",str(focus_)},
        {"after",str(next ? eventNext_ : QStringLiteral("0"))},{"limit",Json::fromInteger(7)}}),
        [this,epoch=epoch_,selection=selectEpoch_](Result<Json> result) {
            if (epoch != epoch_ || selection != selectEpoch_)
                return;
            const auto *page = std::get_if<Json>(&result);
            const auto *rows = page ? field(*page,"items") : nullptr, *more = page ? field(*page,"more") : nullptr;
            QStringList lines;
            if (rows && rows->array() && rows->array()->size() <= 7 && more && more->boolean() && task::cursor(*page,"next")) {
                for (const auto &row : *rows->array()) {
                    if (string(row,"taskId") != focus_ || string(row,"sessionId") != session_)
                        continue;
                    auto line = "#"+string(row,"revision")+"  "+eventTitle(string(row,"type"))+" · "+string(row,"source");
                    if (const auto *data = field(row,"payload")) {
                        auto op = string(*data,"readId");
                        if (op.isEmpty())
                            op = string(*data,"operationId");
                        if (!op.isEmpty())
                            line += " · "+op;
                        const auto outcome = string(*data,"outcome");
                        if (!outcome.isEmpty())
                            line += " · "+outcome;
                    }
                    lines << line;
                }
                eventNext_ = string(*page,"next");
                eventMore_ = *more->boolean();
            }
            evidence_ = lines.isEmpty() ? zh(u8"没有可显示的步骤证据。") : lines.join('\n');
            changed_();
        });
}

void TaskPanel::start()
{
    if (goalRef_.isEmpty() || controlBusy_)
        return;
    const auto seed = fingerprint({QStringLiteral("chat-task"),session_,goalRef_}).left(32);
    controlBusy_ = true;
    status_ = zh(u8"正在受理任务。");
    changed_();
    call_("taskControl","start",object({{"sessionId",str(session_)},{"turnId",str("turn"+seed)},
        {"goalRef",str(goalRef_)},{"requestId",str("request"+seed)}}),[this,epoch=epoch_](Result<Json> result) {
            if (epoch != epoch_)
                return;
            controlBusy_ = false;
            const auto *item = std::get_if<Json>(&result);
            if (item && matching(*item,session_)) {
                status_ = zh(u8"任务已受理。");
                // An idempotent start can finish after the user opened this task's evidence.
                // Preserve its selection epoch and any in-flight page read.
                if (string(*item,"taskId") != focus_)
                    select(string(*item,"taskId"));
                setState(*item);
                list();
            } else {
                status_ = zh(u8"任务未确认，请用同一提问重试受理。");
                if (const auto *error = std::get_if<Error>(&result))
                    status_ += " "+QString::fromLatin1(errorCodeName(error->code));
                changed_();
            }
        });
}

void TaskPanel::control(const QString &method)
{
    controlBusy_ = true;
    status_.clear();
    call_("taskControl",method,object({{"sessionId",str(session_)},{"taskId",str(focus_)},
        {"expectedRevision",str(string(current_,"revision"))},{"requestId",str(task::fresh("request"))}}),
        [this,epoch=epoch_,selection=selectEpoch_](Result<Json> result) {
            if (epoch != epoch_)
                return;
            controlBusy_ = false;
            if (selection != selectEpoch_)
                return;
            const auto *item = std::get_if<Json>(&result);
            if (item && matching(*item,session_)) {
                if (string(*item,"taskId") != focus_)
                    select(string(*item,"taskId"));
                setState(*item);
            } else {
                status_ = zh(u8"任务动作未执行，请核对当前状态。");
                inspect();
                changed_();
            }
        });
}

bool TaskPanel::handles(const QString &action) const { return enabled_ && action.startsWith("task"); }

void TaskPanel::action(const QString &action,const QString &input,const QString &mounted,const Responder &reply)
{
    if (action == "taskOpen" && !visible_) {
        open();
    } else if (!visible_) {
        reply.error(conflict.code,conflict.message);
        return;
    } else if (action == "taskBack") {
        ++epoch_;
        poll_.stop();
        visible_ = false;
        changed_();
    } else if (action == "taskSelect" && id(input.trimmed())) {
        status_.clear();
        select(input.trimmed());
    } else if (action == "taskNext" && more_ && !listBusy_) {
        page_ = next_;
        list();
    } else if (action == "taskStart" && !goalRef_.isEmpty() && !controlBusy_) {
        start();
    } else if (action == "taskEvidencePage" || action == "taskMoreEvidence") {
        events(action == "taskMoreEvidence");
    } else if (!controlBusy_ && mounted == mountKey() && current_.type() != Json::Type::Null) {
        if (action == ticket("Stop"))
            control("stop");
        else if (action == ticket("Resume"))
            control("resume");
        else {
            reply.error(conflict.code,conflict.message);
            return;
        }
    } else {
        reply.error(conflict.code,conflict.message);
        return;
    }
    reply.result(object());
}
}
