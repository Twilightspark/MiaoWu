#include "action_approval.h"
#include "contracts/action.h"
#include "contracts/model_share.h"

#include <QDeadlineTimer>
#include <QDialog>
#include <QDialogButtonBox>
#include <QLabel>
#include <QPushButton>
#include <QVBoxLayout>

namespace mw::approval {
using namespace action;
using namespace core;
using namespace sdk;

namespace {
JsonValue choice(const QString &challenge,const QString &hash,bool approved)
{
    return object({{"challenge",str(challenge)},{"argsDigest",str(hash)},{"approved",JsonValue(approved)}});
}
}

struct ActionApproval::Prompt {
    InvokeContext invoke;
    Responder reply;
    QDeadlineTimer deadline;
    QString challenge, hash;
    std::unique_ptr<QDialog> dialog;
};

ActionApproval::ActionApproval(QString scope,QString manager,bool interactive,bool sharing)
    : scope_(std::move(scope)),manager_(std::move(manager)),interactive_(interactive),sharing_(sharing)
{
    monitor_.setInterval(20);
    QObject::connect(&monitor_,&QTimer::timeout,&monitor_,[this] {
        if (prompt_ && prompt_->invoke.cancelled())
            dismiss({});
        else if (prompt_ && prompt_->deadline.hasExpired())
            dismiss(false);
    });
}

ActionApproval::~ActionApproval() { dismiss({}); }

Result<void> ActionApproval::activate(Context &context)
{
    auto confirmMethod = context.provide(approvalService,"confirm",
        [this](InvokeContext &invoke,const JsonValue &params,Responder &reply) { confirm(invoke,params,reply); });
    auto disconnected = context.onDisconnect([this] { dismiss({}); });
    for (auto *item : {&confirmMethod,&disconnected}) {
        if (auto *error = std::get_if<Error>(item))
            return *error;
        handles_.push_back(std::get<Handle>(std::move(*item)));
    }
    return std::monostate{};
}

void ActionApproval::deactivate(StopReason) { dismiss({}); handles_.clear(); }

void ActionApproval::dismiss(std::optional<bool> approved)
{
    monitor_.stop();
    auto prompt = std::move(prompt_);
    if (!prompt)
        return;
    prompt->dialog->disconnect(&monitor_);
    prompt->dialog->hide();
    prompt->dialog.release()->deleteLater();
    if (approved && !prompt->invoke.cancelled())
        prompt->reply.result(choice(prompt->challenge,prompt->hash,*approved && !prompt->deadline.hasExpired()));
}

void ActionApproval::confirm(InvokeContext &invoke,const JsonValue &params,Responder &reply)
{
    if (invoke.scope != scope_ || invoke.caller != manager_) {
        reply.error(ErrorCode::Denied,"Approval caller not authorized");
        return;
    }
    const auto op = string(params,"operationId"), subject = string(params,"subject"),
               hash = string(params,"argsDigest"), challenge = string(params,"challenge");
    const auto *display = field(params,"display");
    const bool share = string(params,"action") == mw::share::actionName;
    const auto *lineValue = display ? field(*display,"line") : nullptr;
    const auto line = lineValue ? lineValue->boundedInteger(1,4096) : std::nullopt;
    const auto payload = display ? string(*display,"payload") : QString{};
    const auto payloadSha = display ? string(*display,"payloadSha256") : QString{};
    const auto parsedPayload = JsonValue::parse(payload.toUtf8());
    const auto *parsed = std::get_if<JsonValue>(&parsedPayload);
    const bool validShare = share && sharing_ && display && exact(*display,12) && line && parsed &&
        mw::share::linePayload(*line,string(*parsed,"text")) == std::optional<QString>(payload) &&
        mw::action::hash(payload.toUtf8()) == payloadSha &&
        id(string(*display,"destination")) && id(string(*display,"routeRevision")) &&
        id(string(*display,"readId")) && id(string(*display,"sessionId")) && id(string(*display,"turnId")) &&
        mw::model::vendorCallId(string(*display,"callId"));
    const bool validRead = string(params,"action") == operation && display && exact(*display,4) &&
        string(*display,"destination") == "local";
    if (!exact(params,6) || !id(op) || !id(subject) || !digest(hash) || !id(challenge) ||
        (!validShare && !validRead) ||
        !id(string(*display,"resourceId")) || !id(string(*display,"revision")) ||
        !digest(string(*display,"sha256"))) {
        reply.error(ErrorCode::Invalid,"Invalid snapshot approval");
        return;
    }
    const int timeout = qMin(15000,invoke.timeoutMs-100);
    if (!interactive_ || prompt_ || timeout <= 0) {
        reply.result(choice(challenge,hash,false));
        return;
    }
    auto dialog = std::make_unique<QDialog>();
    dialog->setObjectName("actionApproval");
    dialog->setWindowTitle(QString::fromUtf8(share ? u8"确认向模型发送所选行" : u8"确认读取快照"));
    dialog->setWindowModality(Qt::ApplicationModal);
    auto *layout = new QVBoxLayout(dialog.get());
    const auto identity = QString::fromUtf8(
        u8"工作区 %1 · 调用方 %2\n操作 %3\n资源 %4 · 版本 %5\n快照 SHA-256\n%6\n批准参数摘要\n%7")
        .arg(scope_,subject,op,string(*display,"resourceId"),string(*display,"revision"),string(*display,"sha256"),hash);
    const auto title = share ? QString::fromUtf8(u8"单次外发 · 连接 %1 · 修订 %2\n关联读取 %3 · 调用 %4\n会话 %5 · 轮次 %6\n第 %7 行实际发送内容\n%8\n发送字节 SHA-256\n%9\n")
        .arg(string(*display,"destination"),string(*display,"routeRevision"),string(*display,"readId"),
             string(*display,"callId"),string(*display,"sessionId"),string(*display,"turnId"),QString::number(*line),payload,payloadSha)
        : QString::fromUtf8(u8"只读访问 · 结果仅返回本机调用方\n");
    auto *details = new QLabel(title+identity);
    details->setObjectName("actionApprovalDetails");
    details->setTextFormat(Qt::PlainText);
    details->setTextInteractionFlags(Qt::TextSelectableByMouse);
    if (share) {
        details->setWordWrap(true);
        dialog->resize(620,450);
    }
    layout->addWidget(details);
    auto *buttons = new QDialogButtonBox(dialog.get());
    auto *deny = buttons->addButton(QString::fromUtf8(u8"拒绝"),QDialogButtonBox::RejectRole);
    auto *approve = buttons->addButton(QString::fromUtf8(share ? u8"仅发送所选行" : u8"批准本次读取"),QDialogButtonBox::AcceptRole);
    deny->setObjectName("denyAction");
    approve->setObjectName("approveAction");
    deny->setDefault(true);
    approve->setAutoDefault(false);
    layout->addWidget(buttons);
    auto *window = dialog.get();
    prompt_ = std::make_unique<Prompt>(Prompt{invoke,reply,QDeadlineTimer(timeout),challenge,hash,std::move(dialog)});
    QObject::connect(buttons,&QDialogButtonBox::accepted,&monitor_,[this] { dismiss(true); });
    QObject::connect(buttons,&QDialogButtonBox::rejected,window,&QDialog::reject);
    QObject::connect(window,&QDialog::finished,&monitor_,[this] { dismiss(false); });
    deny->setFocus();
    window->show();
    monitor_.start();
}
}
