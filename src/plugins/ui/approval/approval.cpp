#include "plugins/ui/approval/approval.h"
#include "plugins/model/stream_contract.h"
#include <QDialog>
#include <QDeadlineTimer>
#include <QLabel>
#include <QPlainTextEdit>
#include <QPushButton>
#include <QHBoxLayout>
#include <QVBoxLayout>

namespace mw::approval {
namespace {
using namespace core;
using namespace sdk;
using namespace model;
JsonValue decision(bool allowed) { return JsonValue(JsonValue::Object{{"approved",JsonValue(allowed)}}); }
}

struct Approval::Prompt {
    InvokeContext invoke;
    Responder reply;
    QDeadlineTimer deadline;
    std::unique_ptr<QDialog> window;
};

Approval::Approval(QString workspace,bool interactive,int maximumPromptMs)
    : workspace_(std::move(workspace)), interactive_(interactive), maximumPromptMs_(maximumPromptMs)
{
    monitor_.setInterval(20);
    QObject::connect(&monitor_,&QTimer::timeout,&monitor_,[this] {
        if (prompt_ && prompt_->invoke.cancelled())
            dismiss(false);
        else if (prompt_ && prompt_->deadline.hasExpired())
            dismiss(true);
    });
}

Approval::~Approval() { dismiss(false); }

Result<void> Approval::activate(Context &context)
{
    auto method = context.provide("approval.ask@1","confirm",
        [this](InvokeContext &invoke,const JsonValue &args,Responder &reply) {
            confirm(invoke,args,reply);
        });
    if (auto *error=std::get_if<Error>(&method))
        return *error;
    handles_.push_back(std::get<Handle>(std::move(method)));
    auto closed = context.onDisconnect([this] { dismiss(false); });
    if (auto *error=std::get_if<Error>(&closed))
        return *error;
    handles_.push_back(std::get<Handle>(std::move(closed)));
    return std::monostate{};
}

void Approval::deactivate(StopReason) { dismiss(false); handles_.clear(); }

void Approval::dismiss(bool report)
{
    monitor_.stop();
    auto prompt = std::move(prompt_);
    if (!prompt)
        return;
    prompt->window->disconnect(&monitor_);
    prompt->window->hide();
    prompt->window.release()->deleteLater();
    if (report && !prompt->invoke.cancelled())
        prompt->reply.result(decision(false));
}

void Approval::confirm(InvokeContext &invoke,const JsonValue &params,Responder &reply)
{
    if (invoke.scope != workspace_) {
        reply.error(ErrorCode::Denied,"Approval belongs to another workspace");
        return;
    }
    const auto *op = string(params,"operationId"), *caller = string(params,"caller");
    const auto *tool = string(params,"tool");
    const auto *args = field(params,"args");
    const auto *text = args ? string(*args,"text") : nullptr;
    if (!exact(params,4) || !op || !id(*op) || !caller || !id(*caller) || !tool || *tool != "echo" ||
        !args || !exact(*args,1) || !text || text->toUtf8().size() > 4096) {
        reply.error(ErrorCode::Invalid,"Invalid approval request");
        return;
    }
    const int timeout = qMin(maximumPromptMs_,invoke.timeoutMs-100);
    if (!interactive_ || prompt_ || timeout <= 0) {
        reply.result(decision(false));
        return;
    }

    auto window = std::make_unique<QDialog>();
    window->setWindowTitle(QString::fromUtf8(u8"工具执行确认"));
    window->setWindowModality(Qt::ApplicationModal);
    window->resize(520,330);
    auto *layout = new QVBoxLayout(window.get());
    auto *identity = new QLabel(QString::fromUtf8(u8"回声工具\n调用方 %1\n操作 %2").arg(*caller,*op),window.get());
    identity->setTextFormat(Qt::PlainText);
    layout->addWidget(identity);
    auto *parameters = new QPlainTextEdit(*text,window.get());
    parameters->setReadOnly(true);
    parameters->setObjectName("approvalText");
    layout->addWidget(parameters);
    auto *actions = new QHBoxLayout();
    actions->addStretch();
    auto *refuse = new QPushButton(QString::fromUtf8(u8"拒绝"),window.get());
    refuse->setObjectName("refuse");
    auto *approve = new QPushButton(QString::fromUtf8(u8"批准本次执行"),window.get());
    approve->setObjectName("approve");
    for (auto *button : {refuse,approve}) {
        button->setAutoDefault(false);
        actions->addWidget(button);
    }
    layout->addLayout(actions);
    prompt_ = std::make_unique<Prompt>(Prompt{invoke,reply,QDeadlineTimer(timeout),std::move(window)});
    auto *dialog = prompt_->window.get();
    QObject::connect(refuse,&QPushButton::clicked,dialog,&QDialog::reject);
    QObject::connect(approve,&QPushButton::clicked,&monitor_,[this,dialog] {
        if (!prompt_ || prompt_->window.get() != dialog)
            return;
        if (prompt_->invoke.cancelled() || prompt_->deadline.hasExpired()) {
            dismiss(true);
            return;
        }
        const auto reply = prompt_->reply;
        dismiss(false);
        reply.result(decision(true));
    });
    QObject::connect(dialog,&QDialog::finished,&monitor_,[this,dialog] {
        if (prompt_ && prompt_->window.get() == dialog)
            dismiss(true);
    });
    dialog->show();
    refuse->setFocus();
    monitor_.start();
}
}
