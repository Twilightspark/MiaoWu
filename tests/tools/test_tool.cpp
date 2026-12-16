#include "kernel/bus_controller.h"
#include "plugins/model/stream_contract.h"
#include "plugins/ui/approval/approval.h"
#include "plugins/ui/desktop/surface_host.h"
#include "sdk/plugin_host.h"
#include <QApplication>
#include <QCryptographicHash>
#include <QDialog>
#include <QDir>
#include <QFile>
#include <QFileInfo>
#include <QLabel>
#include <QLineEdit>
#include <QPlainTextEdit>
#include <QPushButton>
#include <QTemporaryDir>
#include <QtTest>
#include <map>
#include <vector>

namespace {
using namespace mw::core;
using namespace mw::model;
using namespace mw::kernel;
using namespace mw::sdk;
JsonValue obj(JsonValue::Object fields={}) { return JsonValue(std::move(fields)); }
JsonValue str(QString value) { return JsonValue(std::move(value)); }
bool ok(const Result<void> &value) { return std::holds_alternative<std::monostate>(value); }
QString get(const JsonValue &value,const QString &key)
{
    const auto *entry=string(value,key);
    return entry ? *entry : QString{};
}
QString executable(const QString &name)
{
#ifdef Q_OS_WIN
    return QCoreApplication::applicationDirPath()+"/"+name+".exe";
#else
    return QCoreApplication::applicationDirPath()+"/"+name;
#endif
}

using Done=std::function<void(Result<JsonValue>)>;
class Calls {
    std::map<quint64,Request> pending_;
    quint64 sequence_=0;
public:
    void clear() { pending_.clear(); }
    void call(Context &context,const QString &alias,const QString &method,JsonValue value,Done done,
              const QString &parent={},int timeout=15000)
    {
        const auto id=++sequence_;
        auto finish=[this,id,done](Result<JsonValue> result) {
            pending_.erase(id);
            done(std::move(result));
        };
        auto started=context.call(alias,method,std::move(value),finish,timeout,parent);
        if (auto *error=std::get_if<Error>(&started))
            finish(*error);
        else
            pending_.emplace(id,std::get<Request>(std::move(started)));
    }
};

class Driver final : public Plugin {
    Calls calls_;
    std::vector<Handle> handles_;
public:
    Driver() : surface([this](const QString &,const QString &,const QString &view,const QString &action,JsonValue values) {
        calls_.call(*context,"page","action",obj({{"viewId",str(view)},{"action",str(action)},{"values",std::move(values)}}),
            [this](Result<JsonValue> result) { actionResult=std::move(result); });
    }) {}

    Result<void> activate(Context &value) override
    {
        context=&value;
        for (const QString method : {"capabilities","mount","patch","unmount"}) {
            auto provide=context->provide("ui.surface@1",method,[this,method](InvokeContext &invoke,const JsonValue &params,Responder &reply) {
                auto result=surface.invoke(invoke.scope,invoke.caller,method,params);
                send(reply,std::move(result));
            });
            if (auto *error=std::get_if<Error>(&provide))
                return *error;
            handles_.push_back(std::get<Handle>(std::move(provide)));
        }
        return std::monostate{};
    }
    void deactivate(StopReason) override { calls_.clear();handles_.clear();context=nullptr; }
    static void send(Responder reply,Result<JsonValue> result)
    {
        if (auto *error=std::get_if<Error>(&result))
            reply.error(error->code,error->message);
        else
            reply.result(std::get<JsonValue>(std::move(result)));
    }
    Context *context=nullptr;
    mw::ui::SurfaceHost surface;
    std::optional<Result<JsonValue>> actionResult;
};

class Observe final : public Plugin {
    Calls calls_;
    std::vector<Handle> handles_;
public:
    QMap<QString,int> executions;
    QStringList order;
    Result<void> activate(Context &context) override
    {
        auto audit=context.provide("audit.append@1","record",
            [this,&context](InvokeContext &invoke,const JsonValue &args,Responder &reply) {
                const auto op=get(args,"operationId"), stage=get(args,"stage");
                if ((op=="pre-fail" && stage=="requested") || (op=="post-fail" && stage=="completed")) {
                    reply.error(ErrorCode::Unavailable,"Fixture audit failure");
                    return;
                }
                calls_.call(context,"realAudit","record",args,[this,op,stage,reply](Result<JsonValue> result) {
                    if (std::holds_alternative<JsonValue>(result))
                        order.append(op+":"+stage);
                    Driver::send(reply,std::move(result));
                },invoke.id,invoke.timeoutMs);
            });
        auto echo=context.provide("tool.echo@1","run",
            [this,&context](InvokeContext &invoke,const JsonValue &args,Responder &reply) {
                const auto op=get(args,"operationId");
                ++executions[op];
                order.append(op+":executed");
                calls_.call(context,"realEcho","run",args,[reply](Result<JsonValue> result) {
                    Driver::send(reply,std::move(result));
                },invoke.id,invoke.timeoutMs);
            });
        for (auto *reg : {&audit,&echo}) {
            if (auto *error=std::get_if<Error>(reg))
                return *error;
            handles_.push_back(std::get<Handle>(std::move(*reg)));
        }
        return std::monostate{};
    }
    void deactivate(StopReason) override { calls_.clear();handles_.clear(); }
};

struct Outcome { std::optional<Result<JsonValue>> result; };
Result<Request> run(Context &context,const QString &id,const QString &text,Outcome &out)
{
    return context.call("dispatch","run",obj({{"operationId",str(id)},{"tool",str("echo")},
        {"args",obj({{"text",str(text)}})}}),[&out](Result<JsonValue> result){out.result=std::move(result);});
}
QDialog *prompt()
{
    for (auto *widget : QApplication::topLevelWidgets())
        if (auto *dialog=qobject_cast<QDialog *>(widget); dialog && dialog->isVisible())
            return dialog;
    return nullptr;
}
}

class ToolTest : public QObject {
    Q_OBJECT
private slots:
    void gatedEcho();
};

void ToolTest::gatedEcho()
{
    qInfo().noquote() << "tool QPA" << QApplication::platformName();
    for (const QString name : {"mw_tool_manager","mw_tool_echo","mw_ui_chat","test_tool"}) {
        QFile binary(executable(name));
        QCryptographicHash hash(QCryptographicHash::Sha256);
        QVERIFY(binary.open(QIODevice::ReadOnly) && hash.addData(&binary));
        qInfo().noquote() << "B05_SHA256" << hash.result().toHex() << QFileInfo(binary).fileName();
    }
    QTemporaryDir temp(QDir::current().filePath("tool-XXXXXX"));
    QVERIFY(temp.isValid() && QDir().mkpath(temp.filePath("audit")) && QDir().mkpath(temp.filePath("ledger")));
    SteadyClock clock;
    Supervisor supervisor(clock,qEnvironmentVariable("MW_TEST_GUARD"));
    BusController bus(supervisor,clock);
    Driver driver;
    Observe observe;
    mw::approval::Approval approval("wsA",true);
    PluginHost client(driver,{{"ui.surface@1"},{"dispatch","executor","page"},{},{}},
                      [](const JsonValue &){return true;},[](int){});
    PluginHost observer(observe,{{"audit.append@1","tool.echo@1"},{"realAudit","realEcho"},{},{}},
                        [](const JsonValue &){return true;},[](int){});
    PluginHost dialog(approval,{{"approval.ask@1"},{},{},{}},[](const JsonValue &){return true;},[](int){});
    connect(&bus,&BusController::connectionPrepared,this,[&](QString id,const JsonValue &message) {
        if (id=="testProc") QVERIFY(ok(client.acceptControl(message)));
        if (id=="observerProc") QVERIFY(ok(observer.acceptControl(message)));
        if (id=="dialogProc") QVERIFY(ok(dialog.acceptControl(message)));
    });
    BusController::Plan plan;
    for (const QString slot : {"client","observe","approval","manager","audit","echo","chat"})
        plan[slot].scope="wsA";
    const auto bind=[&](const QString &caller,const QString &alias,const QString &target,const QString &service) {
        plan[target].provide.insert(service);
        plan[caller].bindings.insert(alias,Binding{service,target,{},std::nullopt,true});
    };
    bind("client","dispatch","manager","tool.dispatch@1");
    bind("manager","audit","observe","audit.append@1");
    bind("manager","executor","observe","tool.echo@1");
    bind("manager","approval","approval","approval.ask@1");
    bind("observe","realAudit","audit","audit.append@1");
    bind("observe","realEcho","echo","tool.echo@1");
    bind("client","page","chat","ui.view.chat@1");
    bind("chat","surface","client","ui.surface@1");
    bind("chat","tool","manager","tool.dispatch@1");
    bus.setDemandProgram("manager",executable("mw_tool_manager"),
                         {"--workspace=wsA","--tool-root="+temp.filePath("ledger")},{});
    bus.setDemandProgram("audit",executable("mw_storage_audit"),
                         {"--workspace=wsA","--audit-root="+temp.filePath("audit")},{});
    bus.setDemandProgram("echo",executable("mw_tool_echo"),{"--workspace=wsA"},{});
    bus.setDemandProgram("chat",executable("mw_ui_chat"),{"--workspace=wsA","--session=chat"},{});
    QVERIFY(ok(bus.start(qEnvironmentVariable("MW_TEST_BUS"),"toolTest",1,{},plan,1)));
    QTRY_VERIFY_WITH_TIMEOUT(bus.active(),15000);
    QVERIFY(ok(bus.admit("testProc","client",{})));
    QVERIFY(ok(bus.admit("observerProc","observe",{})));
    QVERIFY(ok(bus.admit("dialogProc","approval",{})));
    QTRY_VERIFY_WITH_TIMEOUT(client.state()==PluginHost::State::Online &&
                             observer.state()==PluginHost::State::Online &&
                             dialog.state()==PluginHost::State::Online,15000);

    auto direct=driver.context->call("executor","run",obj(),[](Result<JsonValue>){});
    QVERIFY(std::holds_alternative<Error>(direct));
    QVERIFY(observe.executions.isEmpty());

    Outcome refused;
    auto deny=run(*driver.context,"closed","blocked by user",refused);
    QVERIFY(std::holds_alternative<Request>(deny));
    QTRY_VERIFY_WITH_TIMEOUT(prompt(),15000);
    QCOMPARE(observe.order,QStringList{"closed:requested"});
    prompt()->close();
    QTRY_VERIFY(refused.result.has_value());
    QCOMPARE(std::get<Error>(*refused.result).code,ErrorCode::Denied);
    QVERIFY(observe.executions.isEmpty());
    QVERIFY(observe.order.contains("closed:denied"));

    Outcome missing;
    auto fail=run(*driver.context,"pre-fail","blocked by audit",missing);
    QVERIFY(std::holds_alternative<Request>(fail));
    QTRY_VERIFY(missing.result.has_value());
    QCOMPARE(std::get<Error>(*missing.result).code,ErrorCode::Unavailable);
    QVERIFY(!prompt() && observe.executions.isEmpty());

    const auto payload=QString::fromUtf8(u8"<b>原始回声</b>");
    Outcome first, duplicate, conflict;
    auto allowed=run(*driver.context,"approved",payload,first);
    QVERIFY(std::holds_alternative<Request>(allowed));
    QTRY_VERIFY_WITH_TIMEOUT(prompt(),15000);
    QVERIFY(observe.executions.isEmpty());
    Outcome inFlight;
    auto duplicatePending=run(*driver.context,"approved",payload,inFlight);
    QVERIFY(std::holds_alternative<Request>(duplicatePending));
    QTRY_VERIFY(inFlight.result.has_value());
    QCOMPARE(std::get<Error>(*inFlight.result).code,ErrorCode::Busy);
    auto *input=prompt()->findChild<QPlainTextEdit *>("approvalText");
    QVERIFY(input && input->toPlainText()==payload);
    auto *yes=prompt()->findChild<QPushButton *>("approve");
    QVERIFY(yes);
    yes->click();
    QTRY_VERIFY_WITH_TIMEOUT(first.result.has_value(),15000);
    QVERIFY(std::holds_alternative<JsonValue>(*first.result));
    QCOMPARE(get(std::get<JsonValue>(*first.result),"text"),payload);
    const int requested=observe.order.indexOf("approved:requested"), approved=observe.order.indexOf("approved:approved"),
        executed=observe.order.indexOf("approved:executed"), committed=observe.order.indexOf("approved:completed");
    QVERIFY(requested>=0 && requested<approved && approved<executed && executed<committed);
    QCOMPARE(observe.executions["approved"],1);

    auto repeated=run(*driver.context,"approved",payload,duplicate);
    QVERIFY(std::holds_alternative<Request>(repeated));
    QTRY_VERIFY(duplicate.result.has_value());
    QCOMPARE(get(std::get<JsonValue>(*duplicate.result),"text"),payload);
    auto changed=run(*driver.context,"approved","other",conflict);
    QVERIFY(std::holds_alternative<Request>(changed));
    QTRY_VERIFY(conflict.result.has_value());
    QCOMPARE(std::get<Error>(*conflict.result).code,ErrorCode::Conflict);
    QVERIFY(!prompt());
    QCOMPARE(observe.executions["approved"],1);

    Outcome post;
    auto uncertain=run(*driver.context,"post-fail",payload,post);
    QVERIFY(std::holds_alternative<Request>(uncertain));
    QTRY_VERIFY_WITH_TIMEOUT(prompt(),15000);
    prompt()->findChild<QPushButton *>("approve")->click();
    QTRY_VERIFY_WITH_TIMEOUT(post.result.has_value(),15000);
    QCOMPARE(std::get<Error>(*post.result).code,ErrorCode::UnknownOutcome);
    QCOMPARE(observe.executions["post-fail"],1);
    QSignalSpy revoked(&bus,&BusController::revoked);
    QVERIFY(ok(supervisor.stop("manager")));
    QTRY_VERIFY_WITH_TIMEOUT(!supervisor.contains("manager") && !revoked.isEmpty(),15000);
    Outcome afterRestart;
    auto retry=run(*driver.context,"post-fail",payload,afterRestart);
    QVERIFY(std::holds_alternative<Request>(retry));
    QTRY_VERIFY_WITH_TIMEOUT(afterRestart.result.has_value(),15000);
    QCOMPARE(std::get<Error>(*afterRestart.result).code,ErrorCode::UnknownOutcome);
    QCOMPARE(observe.executions["post-fail"],1);
    QVERIFY(!prompt());
    qInfo() << "denied and pre-audit failed execute zero; approved executes once; restart keeps uncertain operation fenced";

    Outcome page;
    auto opening=driver.context->call("page","open",obj(),[&](Result<JsonValue> result){page.result=std::move(result);});
    QVERIFY(std::holds_alternative<Request>(opening));
    QTRY_VERIFY_WITH_TIMEOUT(page.result && std::holds_alternative<JsonValue>(*page.result),15000);
    QTRY_VERIFY(driver.surface.findChild<QPushButton *>("toolEcho"));
    auto *message=driver.surface.findChild<QLineEdit *>("message");
    QVERIFY(message);
    message->setText(payload);
    driver.surface.findChild<QPushButton *>("toolEcho")->click();
    QTRY_VERIFY_WITH_TIMEOUT(prompt(),15000);
    prompt()->findChild<QPushButton *>("approve")->click();
    QTRY_COMPARE(driver.surface.findChild<QLabel *>("toolResult")->text(),payload);
    plan["chat"].bindings.remove("tool");
    QVERIFY(ok(bus.install(plan,2)));
    QTRY_VERIFY(!driver.surface.findChild<QPushButton *>("toolEcho"));
    QVERIFY(ok(bus.stop()));
    QTRY_VERIFY_WITH_TIMEOUT(!supervisor.contains("manager") && !supervisor.contains("echo") &&
                             !supervisor.contains("audit") && !supervisor.contains("chat"),15000);
    qInfo() << "optional chat control verified with explicit approval and real echo";
}
int main(int argc,char **argv)
{
    QApplication app(argc,argv);
    app.setQuitOnLastWindowClosed(false);
    ToolTest test;
    return QTest::qExec(&test,argc,argv);
}
#include "test_tool.moc"
