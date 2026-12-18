#include "control.h"
#include "plugins/desktop/guard/lease.h"
#include "sdk/entry_arguments.h"
#include "sdk/plugin_host.h"
#include <QApplication>
#include <QJsonDocument>
#include <QMap>
#include <QUuid>
#include <memory>
#include <vector>

#ifdef Q_OS_WIN
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#endif

namespace {
using namespace mw::core;
using namespace mw::desktop;
using namespace mw::sdk;
const QString service="desktop.control@1";

class Editor {
public:
    Editor()
    {
#ifdef Q_OS_WIN
        if (!onInputDesktop())
            return;
        const auto module=GetModuleHandleW(nullptr);
        WNDCLASSW definition{};
        definition.hInstance=module;
        definition.lpfnWndProc=DefWindowProcW;
        definition.hbrBackground=reinterpret_cast<HBRUSH>(COLOR_WINDOW+1);
        definition.lpszClassName=L"MiaoWuSyntheticEditor";
        RegisterClassW(&definition);
        const auto top=CreateWindowExW(0,definition.lpszClassName,L"MiaoWu controlled sample editor",WS_OVERLAPPEDWINDOW,
                                       CW_USEDEFAULT,CW_USEDEFAULT,400,180,nullptr,nullptr,module,nullptr);
        if (top) {
            window=reinterpret_cast<quintptr>(top);
            control=reinterpret_cast<quintptr>(CreateWindowExW(0,L"EDIT",L"",WS_VISIBLE|WS_CHILD|WS_BORDER|ES_AUTOHSCROLL,
                                      20,30,310,28,top,nullptr,module,nullptr));
            ShowWindow(top,SW_SHOW);
            UpdateWindow(top);
        }
#endif
    }
    ~Editor()
    {
#ifdef Q_OS_WIN
        if (window) DestroyWindow(reinterpret_cast<HWND>(window));
#endif
    }
    quintptr window=0,control=0;
};

class ControlPlugin final : public Plugin {
public:
    ControlPlugin(QString directory,QString scope,QString manager)
        : directory_(std::move(directory)),scope_(std::move(scope)),manager_(std::move(manager)) {}
    Result<void> activate(Context &context) override
    {
        editor_=std::make_unique<Editor>();
        control_=std::make_unique<SemanticControl>(editor_->control,directory_,scope_);
        for (const auto &method : {QStringLiteral("prepare"),QStringLiteral("insert"),QStringLiteral("invoke")}) {
            auto handle=context.provide(service,method,[this,method](InvokeContext &call,const JsonValue &input,Responder &reply){
                if (call.scope!=scope_ || call.caller!=manager_) {
                    reply.error(ErrorCode::Denied,"Desktop actions require the trusted manager");
                    return;
                }
                const auto raw=input.toJson();
                const auto *bytes=std::get_if<QByteArray>(&raw);
                if (!bytes || !input.object() || bytes->size()>4096) {
                    reply.error(ErrorCode::Invalid,"Invalid desktop action");
                    return;
                }
                const auto args=QJsonDocument::fromJson(*bytes).object();
                if (method=="prepare")
                    prepare(args,reply);
                else
                    run(method,args,reply);
            });
            if (const auto error=std::get_if<Error>(&handle))
                return *error;
            handles_.push_back(std::get<Handle>(std::move(handle)));
        }
        auto disconnect=context.onDisconnect([this]{plans_.clear();});
        if (const auto error=std::get_if<Error>(&disconnect))
            return *error;
        handles_.push_back(std::get<Handle>(std::move(disconnect)));
        return std::monostate{};
    }

    void deactivate(StopReason) override
    {
        handles_.clear();
        plans_.clear();
        control_.reset();
        editor_.reset();
    }
private:
    struct Plan {WindowIdentity identity; DesktopAction action;};
    QString directory_,scope_,manager_;
    std::unique_ptr<Editor> editor_;
    std::unique_ptr<SemanticControl> control_;
    QMap<QString,Plan> plans_;
    std::vector<Handle> handles_;

    void publish(Responder &reply,const QJsonObject &value)
    {
        const auto result=JsonValue::parse(QJsonDocument(value).toJson(QJsonDocument::Compact));
        if (const auto data=std::get_if<JsonValue>(&result)) reply.result(*data);
        else reply.error(ErrorCode::Unavailable,"Desktop result unavailable");
    }

    void prepare(const QJsonObject &args,Responder &reply)
    {
        const auto mode=args["action"].toString(), text=args["text"].toString();
        if (args.size()!=2 || !args["text"].isString() || (mode!="selectAll" && mode!="insert") ||
            text.size()>512 || (mode=="selectAll" && !text.isEmpty())) {
            reply.error(ErrorCode::Invalid,"Choose a supported sample editor action");
            return;
        }
        const auto now=desktopClock();
        for (auto it=plans_.begin();it!=plans_.end();)
            if (it->action.deadline<=now) it=plans_.erase(it); else ++it;
        const auto current=identifyWindow(editor_->window);
        const auto revision=current ? control_->observe(*current) : QString{};
        const auto generation=guardState(directory_)["generation"].toString();
        if (revision.isEmpty() || plans_.size()>=16 || !guardAllows(directory_,scope_,generation)) {
            reply.error(ErrorCode::Denied,"Select the editor and authorize desktop control again");
            return;
        }
        DesktopAction action{"op-"+QUuid::createUuid().toString(QUuid::Id128),mode,text,revision,generation,now+10000};
        plans_.insert(action.operationId,{*current,action});
        publish(reply,{{"operationId",action.operationId},{"operationSha256",QString::fromLatin1(control_->digest(*current,action))},
                       {"observation",revision},{"guardGeneration",generation},{"deadline",QString::number(action.deadline)},
                       {"approvalRequired",true}});
    }

    void run(const QString &method,const QJsonObject &args,Responder &reply)
    {
        const auto operation=args["operationId"].toString();
        const auto item=plans_.constFind(operation);
        const auto approved=args["approvedSha256"].toString().toLatin1();
        if (args.size()!=2 || item==plans_.cend() || approved.size()!=64 ||
            (method=="insert" && item->action.action!="insert") || (method=="invoke" && item->action.action!="selectAll")) {
            reply.error(ErrorCode::Denied,"Desktop operation lacks exact approval");
            return;
        }
        const auto status=control_->execute(item->identity,item->action,approved);
        if (status==ActionStatus::Applied || status==ActionStatus::NeedsReview) {
            publish(reply,{{"operationId",operation},{"state",status==ActionStatus::Applied ? "applied" : "needsReview"}});
            return;
        }
        const auto code=status==ActionStatus::Changed || status==ActionStatus::Duplicate ? ErrorCode::Conflict : ErrorCode::Denied;
        reply.error(code,"Desktop action must be reapproved against the current editor");
    }
};
}

int main(int argc,char **argv)
{
    QApplication app(argc,argv);
    const auto args=serviceArguments(app.arguments(),{"directory","workspace","manager"});
    if (args.size()!=5 || args[1]!="serve")
        return 2;
    ControlPlugin controller(args[2],args[3],args[4]);
    return runPlugin(controller,{{service},{},{},{}});
}
