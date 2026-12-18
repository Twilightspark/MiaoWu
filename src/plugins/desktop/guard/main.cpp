#include "lease.h"
#include "plugins/desktop/target/target.h"
#include "sdk/entry_arguments.h"
#include "sdk/plugin_host.h"

#include <QApplication>
#include <QCloseEvent>
#include <QJsonDocument>
#include <QLabel>
#include <QPushButton>
#include <QTimer>
#include <QVBoxLayout>
#include <QWidget>
#include <vector>

#ifdef Q_OS_WIN
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#endif

namespace {
using namespace mw::desktop;
using namespace mw::core;
using namespace mw::sdk;
const QString service="desktop.guard@1";

class Indicator final : public QWidget {
public:
    Indicator(const QString &directory,const QString &scope)
        : lease_(directory,scope)
    {
        setWindowTitle(tr("Desktop control"));
        setWindowFlags(windowFlags()|Qt::WindowStaysOnTopHint);
        auto *layout=new QVBoxLayout(this);
        status_=new QLabel(tr("Stopped"),this);
        status_->setTextFormat(Qt::PlainText);
        auto *arm=new QPushButton(tr("Authorize desktop control"),this);
        auto *pause=new QPushButton(tr("Pause"),this);
        auto *stop=new QPushButton(tr("Stop"),this);
        for (auto *item : {static_cast<QWidget *>(status_),static_cast<QWidget *>(arm),static_cast<QWidget *>(pause),static_cast<QWidget *>(stop)})
            layout->addWidget(item);
        arm->setEnabled(lease_.ready() && onInputDesktop());
        connect(arm,&QPushButton::clicked,this,[this]{
            if (isVisible() && !isMinimized() && onInputDesktop() && lease_.arm()) {
                status_->setText(tr("Control authorized"));
                heartbeat_.start(150);
            }
        });
        connect(pause,&QPushButton::clicked,this,[this]{halt("paused");});
        connect(stop,&QPushButton::clicked,this,[this]{halt("stopped");});
        connect(&heartbeat_,&QTimer::timeout,this,[this]{
            if (!isVisible() || isMinimized() || !onInputDesktop() || !lease_.refresh())
                halt("stopped");
        });
        heartbeat_.setTimerType(Qt::PreciseTimer);
#ifdef Q_OS_WIN
        const auto native=reinterpret_cast<HWND>(winId());
        hotkey_=RegisterHotKey(native,0x4d57,MOD_CONTROL|MOD_ALT|MOD_NOREPEAT,VK_F12)!=FALSE;
        if (hotkey_)
            stop->setText(tr("Stop (Ctrl+Alt+F12)"));
#endif
    }
    ~Indicator() override
    {
        halt("stopped");
#ifdef Q_OS_WIN
        if (hotkey_)
            UnregisterHotKey(reinterpret_cast<HWND>(winId()),0x4d57);
#endif
    }

    bool halt(const QString &state)
    {
        heartbeat_.stop();
        status_->setText(state=="paused" ? tr("Paused") : tr("Stopped"));
        return lease_.halt(state);
    }

protected:
    void closeEvent(QCloseEvent *event) override
    {
        halt("stopped");
        event->accept();
    }

#ifdef Q_OS_WIN
    bool nativeEvent(const QByteArray &kind,void *event,long *result) override
    {
        const auto *message=static_cast<const MSG *>(event);
        if (kind=="windows_generic_MSG" && message && message->message==WM_HOTKEY && message->wParam==0x4d57) {
            halt("stopped");
            *result=0;
            return true;
        }
        return false;
    }
#endif
private:
    GuardLease lease_;
    QLabel *status_=nullptr;
    QTimer heartbeat_;
    bool hotkey_=false;
};

class GuardPlugin final : public Plugin {
public:
    GuardPlugin(QString directory,QString workspace,QString owner)
        : directory_(std::move(directory)),workspace_(std::move(workspace)),owner_(std::move(owner)),
          indicator_(directory_,workspace_) {}
    Result<void> activate(Context &context) override
    {
        indicator_.show();
        for (const auto &method : {QStringLiteral("state"),QStringLiteral("pause"),QStringLiteral("stop")}) {
            auto handle=context.provide(service,method,[this,method](InvokeContext &call,const JsonValue &args,Responder &reply){
                if (call.scope!=workspace_ || call.caller!=owner_) {
                    reply.error(ErrorCode::Denied,"The local guard owns desktop control");
                    return;
                }
                if (!args.object() || !args.object()->empty()) {
                    reply.error(ErrorCode::Invalid,"Unexpected guard arguments");
                    return;
                }
                if (method=="pause") indicator_.halt("paused");
                if (method=="stop") indicator_.halt("stopped");
                auto snapshot=guardState(directory_);
                snapshot.remove("pid");
                const auto encoded=JsonValue::parse(QJsonDocument(snapshot).toJson(QJsonDocument::Compact));
                reply.result(std::get<JsonValue>(encoded));
            });
            if (const auto error=std::get_if<Error>(&handle))
                return *error;
            handles_.push_back(std::get<Handle>(std::move(handle)));
        }
        auto lost=context.onDisconnect([this]{indicator_.halt("stopped");});
        if (const auto error=std::get_if<Error>(&lost))
            return *error;
        handles_.push_back(std::get<Handle>(std::move(lost)));
        return std::monostate{};
    }
    void deactivate(StopReason) override
    {
        indicator_.halt("stopped");
        indicator_.hide();
        handles_.clear();
    }
private:
    QString directory_,workspace_,owner_;
    Indicator indicator_;
    std::vector<Handle> handles_;
};
}

int main(int argc,char **argv)
{
    QApplication app(argc,argv);
    const auto args=serviceArguments(app.arguments(),{"directory","workspace","owner"});
    if (args.size()!=5 || args[1]!="serve")
        return 2;
    app.setQuitOnLastWindowClosed(false);
    GuardPlugin guard(args[2],args[3],args[4]);
    return runPlugin(guard,{{service},{},{},{}});
}
