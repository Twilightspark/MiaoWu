#include "kernel/bus_controller.h"
#include "plugins/model/stream_contract.h"
#include "plugins/storage/session/session_log.h"
#include "plugins/ui/approval/approval.h"
#include "sdk/plugin_host.h"
#include <QApplication>
#include <QCryptographicHash>
#include <QDialog>
#include <QDir>
#include <QFile>
#include <QFileInfo>
#include <QPlainTextEdit>
#include <QPushButton>
#include <QTemporaryDir>
#include <QtTest>

namespace {
using namespace mw::core;
using namespace mw::kernel;
using namespace mw::model;
using namespace mw::sdk;
JsonValue object(JsonValue::Object fields = {}) { return JsonValue(std::move(fields)); }
JsonValue str(QString data) { return JsonValue(std::move(data)); }
bool ok(const Result<void> &value) { return std::holds_alternative<std::monostate>(value); }

QString executable(const QString &name)
{
#ifdef Q_OS_WIN
    return QCoreApplication::applicationDirPath()+"/"+name+".exe";
#else
    return QCoreApplication::applicationDirPath()+"/"+name;
#endif
}

class Caller final : public Plugin {
public:
    Context *context = nullptr;
    Result<void> activate(Context &value) override { context=&value; return std::monostate{}; }
    void deactivate(StopReason) override { context=nullptr; }
};

struct Outcome {
    std::optional<Result<JsonValue>> result;
};
Result<Request> request(Context &context,const QString &alias,const QString &method,JsonValue args,
                        Outcome &out,int timeout=15000)
{
    return context.call(alias,method,std::move(args),[&out](Result<JsonValue> result) {
        out.result=std::move(result);
    },timeout);
}

bool approved(const Outcome &out)
{
    const auto *value=out.result ? std::get_if<JsonValue>(&*out.result) : nullptr;
    const auto *decision=value ? field(*value,"approved") : nullptr;
    return decision && decision->boolean() && *decision->boolean();
}
bool denied(const Outcome &out)
{
    const auto *value=out.result ? std::get_if<JsonValue>(&*out.result) : nullptr;
    const auto *decision=value ? field(*value,"approved") : nullptr;
    return decision && decision->boolean() && !*decision->boolean();
}
QDialog *prompt()
{
    for (auto *window : QApplication::topLevelWidgets())
        if (auto *dialog=qobject_cast<QDialog *>(window); dialog && dialog->isVisible())
            return dialog;
    return nullptr;
}
}

class ApprovalTest : public QObject {
    Q_OBJECT
private slots:
    void realAuditAndTrustedWindow();
};

void ApprovalTest::realAuditAndTrustedWindow()
{
    qInfo().noquote() << "approval QPA" << QApplication::platformName();
    for (const QString name : {"mw_storage_audit","mw_ui_approval","test_approval"}) {
        QFile file(executable(name));
        QCryptographicHash digest(QCryptographicHash::Sha256);
        QVERIFY(file.open(QIODevice::ReadOnly) && digest.addData(&file));
        qInfo().noquote() << "B04_SHA256" << digest.result().toHex() << QFileInfo(file).fileName();
    }
    QTemporaryDir temp(QDir::current().filePath("approval-test-XXXXXX"));
    QVERIFY(temp.isValid() && QDir().mkpath(temp.filePath("audit")) && QDir().mkpath(temp.filePath("blocked")));
    mw::storage::session::SessionLog lock(temp.filePath("blocked"));
    QVERIFY(ok(lock.open()));

    SteadyClock clock;
    Supervisor supervisor(clock,qEnvironmentVariable("MW_TEST_GUARD"));
    BusController bus(supervisor,clock);
    Caller caller;
    mw::approval::Approval interactive("wsA",true,1500), headless("wsA",false);
    PluginHost client(caller,{{},{"audit","blocked","approval","headless","echo"},{},{}},
                      [](const JsonValue &){return true;},[](int){});
    PluginHost dialog(interactive,{{"approval.ask@1"},{},{},{}},[](const JsonValue &){return true;},[](int){});
    PluginHost absent(headless,{{"approval.ask@1"},{},{},{}},[](const JsonValue &){return true;},[](int){});
    connect(&bus,&BusController::connectionPrepared,this,[&](QString instance,const JsonValue &message) {
        if (instance=="clientProc") QVERIFY(ok(client.acceptControl(message)));
        if (instance=="dialogProc") QVERIFY(ok(dialog.acceptControl(message)));
        if (instance=="headlessProc") QVERIFY(ok(absent.acceptControl(message)));
    });

    BusController::Plan plan;
    for (const QString name : {"client","audit","blocked","approval","headless"})
        plan[name].scope="wsA";
    const auto bind=[&](const QString &alias,const QString &service) {
        plan[alias].provide.insert(service);
        plan["client"].bindings.insert(alias,Binding{service,alias,{},std::nullopt,true});
    };
    bind("audit","audit.append@1"); bind("blocked","audit.append@1");
    bind("approval","approval.ask@1"); bind("headless","approval.ask@1");
    for (const QString slot : {"audit","blocked"})
        bus.setDemandProgram(slot,executable("mw_storage_audit"),
                             {"--workspace=wsA","--audit-root="+temp.filePath(slot)},{});
    QVERIFY(ok(bus.start(qEnvironmentVariable("MW_TEST_BUS"),"approvalTest",1,{},plan,1)));
    QTRY_VERIFY_WITH_TIMEOUT(bus.active(),15000);
    QVERIFY(ok(bus.admit("clientProc","client",{})));
    QVERIFY(ok(bus.admit("dialogProc","approval",{})));
    QVERIFY(ok(bus.admit("headlessProc","headless",{})));
    QTRY_VERIFY_WITH_TIMEOUT(client.state()==PluginHost::State::Online &&
                             dialog.state()==PluginHost::State::Online &&
                             absent.state()==PluginHost::State::Online,15000);
    QVERIFY(std::holds_alternative<Error>(caller.context->call("echo","run",object(),[](Result<JsonValue>){})));

    const auto privateText=QString::fromUtf8(u8"<b>正文不进审计</b>");
    const auto hash=QString::fromLatin1(QCryptographicHash::hash(privateText.toUtf8(),QCryptographicHash::Sha256).toHex());
    auto record=[&](QString operation,QString stage,QString digest,QString scope=QStringLiteral("wsA")) {
        return object({{"operationId",str(operation)},{"caller",str("originalCaller")},{"scope",str(scope)},
                       {"tool",str("echo")},{"argsDigest",str(digest)},{"stage",str(stage)}});
    };
    auto ask=[&](QString operation) {
        return object({{"operationId",str(operation)},{"caller",str("originalCaller")},{"tool",str("echo")},
                       {"args",object({{"text",str(privateText)}})}});
    };
    auto audit=[&](const QString &slot,JsonValue args) -> Result<JsonValue> {
        Outcome outcome;
        auto active=request(*caller.context,slot,"record",std::move(args),outcome);
        if (auto *error=std::get_if<Error>(&active))
            return *error;
        QElapsedTimer time;
        time.start();
        while (!outcome.result && time.elapsed()<15000)
            QTest::qWait(10);
        return outcome.result.value_or(Error{ErrorCode::Timeout,"Test wait expired"});
    };

    QCOMPARE(std::get<Error>(audit("audit",record("opA","completed",hash))).code,ErrorCode::Conflict);
    QCOMPARE(std::get<Error>(audit("audit",record("opA","requested",hash,"wsB"))).code,ErrorCode::Denied);
    QVERIFY(std::holds_alternative<JsonValue>(audit("audit",record("opA","requested",hash))));
    QVERIFY(std::holds_alternative<JsonValue>(audit("audit",record("opA","requested",hash))));
    QCOMPARE(std::get<Error>(audit("audit",record("opA","requested",QString(64,'0')))).code,ErrorCode::Conflict);
    const int countBefore=QApplication::topLevelWidgets().size();
    bool wouldExecute=false;
    const auto failed=audit("blocked",record("opB","requested",hash));
    if (std::holds_alternative<JsonValue>(failed))
        wouldExecute=true;
    QVERIFY(!wouldExecute);
    QCOMPARE(QApplication::topLevelWidgets().size(),countBefore);
    QVERIFY(!prompt());

    Outcome closed;
    auto dismiss=request(*caller.context,"approval","confirm",ask("opA"),closed);
    QVERIFY(std::holds_alternative<Request>(dismiss));
    QTRY_VERIFY(prompt());
    auto *text=prompt()->findChild<QPlainTextEdit *>("approvalText");
    QVERIFY(text && text->isReadOnly());
    QCOMPARE(text->toPlainText(),privateText);
    prompt()->close();
    QTRY_VERIFY(denied(closed));
    QVERIFY(std::holds_alternative<JsonValue>(audit("audit",record("opA","denied",hash))));
    QCOMPARE(std::get<Error>(audit("audit",record("opA","approved",hash))).code,ErrorCode::Conflict);

    Outcome noUi, timed;
    auto noUiCall=request(*caller.context,"headless","confirm",ask("opC"),noUi);
    QVERIFY(std::holds_alternative<Request>(noUiCall));
    QTRY_VERIFY(denied(noUi));
    QVERIFY(!prompt());
    auto timedCall=request(*caller.context,"approval","confirm",ask("opC"),timed,8000);
    QVERIFY(std::holds_alternative<Request>(timedCall));
    QTRY_VERIFY(prompt());
    QTRY_VERIFY(denied(timed));
    QVERIFY(!prompt());

    QVERIFY(std::holds_alternative<JsonValue>(audit("audit",record("opD","requested",hash))));
    Outcome manual;
    auto explicitCall=request(*caller.context,"approval","confirm",ask("opD"),manual);
    QVERIFY(std::holds_alternative<Request>(explicitCall));
    QTRY_VERIFY(prompt());
    auto *button=prompt()->findChild<QPushButton *>("approve");
    QVERIFY(button);
    button->click();
    QTRY_VERIFY(approved(manual));
    QVERIFY(std::holds_alternative<JsonValue>(audit("audit",record("opD","approved",hash))));
    QVERIFY(std::holds_alternative<JsonValue>(audit("audit",record("opD","completed",hash))));
    QVERIFY(std::holds_alternative<JsonValue>(audit("audit",record("opD","completed",hash))));
    QCOMPARE(std::get<Error>(audit("audit",record("opD","failed",hash))).code,ErrorCode::Conflict);

    QFile raw(temp.filePath("audit/v1/wsA/opD.jsonl"));
    QVERIFY(raw.open(QIODevice::ReadOnly));
    const auto bytes=raw.readAll();
    QCOMPARE(bytes.count('\n'),3);
    QVERIFY(!bytes.contains(privateText.toUtf8()) && bytes.contains(hash.toLatin1()));
    qInfo() << "durable audit stages and deduplication verified; unavailable audit gated";
    qInfo() << "explicit approval, close, deadline and unavailable UI verified";
    QVERIFY(ok(bus.stop()));
    QTRY_VERIFY_WITH_TIMEOUT(!supervisor.contains("audit") && !supervisor.contains("blocked"),15000);
}

int main(int argc,char **argv)
{
    QApplication app(argc,argv);
    app.setQuitOnLastWindowClosed(false);
    ApprovalTest test;
    return QTest::qExec(&test,argc,argv);
}
#include "test_approval.moc"
