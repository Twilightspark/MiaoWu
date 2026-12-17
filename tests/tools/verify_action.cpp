#include "contracts/action.h"
#include "kernel/bus_controller.h"
#include "plugins/ui/approval/action_approval.h"
#include "sdk/plugin_host.h"

#include <QApplication>
#include <QDialog>
#include <QDir>
#include <QFile>
#include <QLabel>
#include <QPushButton>
#include <QSaveFile>
#include <QSignalSpy>
#include <QTemporaryDir>
#include <QtTest>
#include <array>
#include <map>

namespace {
using namespace mw::action;
using namespace mw::approval;
using namespace mw::core;
using namespace mw::kernel;
using namespace mw::sdk;

const QString sha = "3b0be8a0a704f1f075957cf112a276597c788e70d57ca9764c9da6e971836140";
const QString sampleFingerprint = "070aca25dfdee1690026b566172e7c25208ca3a3d2e2fc5afc66f7963bff2cf8";
const QByteArray sample = u8"季度一\n收入,120\n";
const QString snapshotService = "tool.snapshot@1";
using Outcome = std::optional<Result<JsonValue>>;

bool ok(const Result<void> &r) { return std::holds_alternative<std::monostate>(r); }
bool errorCode(const Outcome &reply,ErrorCode code)
{
    return reply && std::holds_alternative<Error>(*reply) && std::get<Error>(*reply).code == code;
}
QString stateOf(const Outcome &reply)
{
    const auto *data = reply ? std::get_if<JsonValue>(&*reply) : nullptr;
    return data ? string(*data,"state") : QString{};
}
QString executable(const QString &name)
{
    return QCoreApplication::applicationDirPath() + "/" + name
#ifdef Q_OS_WIN
        + ".exe"
#endif
        ;
}
JsonValue submission(const QString &op,const QString &digest = sha)
{
    return object({{"operationId",str(op)},{"sessionId",str("session")},{"turnId",str("turn")},
                   {"stepId",str("step")},{"action",str(operation)},
                   {"args",object({{"resourceId",str("quarter")},{"sha256",str(digest)}})}});
}
JsonValue lookup(const QString &op) { return object({{"operationId",str(op)}}); }
QDialog *prompt()
{
    for (auto *widget : QApplication::topLevelWidgets())
        if (widget->isVisible() && widget->objectName() == "actionApproval")
            return qobject_cast<QDialog *>(widget);
    return nullptr;
}
bool prepare(const QTemporaryDir &dir)
{
    QDir root(dir.path());
    QFile file(dir.filePath("snapshot.txt"));
    return dir.isValid() && root.mkdir("audit") && root.mkdir("ledger") &&
        file.open(QIODevice::WriteOnly) && file.write(sample) == sample.size();
}
void respond(Responder reply,const Result<JsonValue> &result)
{
    if (const auto *error = std::get_if<Error>(&result))
        reply.error(error->code,error->message);
    else
        reply.result(std::get<JsonValue>(result));
}

class Calls {
public:
    void send(Context &context,const QString &alias,const QString &method,JsonValue params,
              ReplyHandler done,const QString &parent = {},int timeout = 25000)
    {
        const auto key = ++sequence_;
        auto finish = [this,key,done](Result<JsonValue> value) { pending_.erase(key); done(std::move(value)); };
        auto result = context.call(alias,method,std::move(params),finish,timeout,parent);
        if (auto *request = std::get_if<Request>(&result))
            pending_.emplace(key,std::move(*request));
        else
            done(std::get<Error>(result));
    }
private:
    quint64 sequence_ = 0;
    std::map<quint64,Request> pending_;
};

class Client final : public Plugin {
public:
    Result<void> activate(Context &ctx) override { context = &ctx; return std::monostate{}; }
    void deactivate(StopReason) override { context = nullptr; }
    Context *context = nullptr;
};

class ProfileCheck final : public Plugin {
public:
    explicit ProfileCheck(QString receipt) : receipt_(std::move(receipt)) {}
    Result<void> activate(Context &context) override
    {
        context_ = &context;
        watch_ = context.watch("action",[this](bool available) {
            if (available && !attempts_)
                check();
        });
        QTimer::singleShot(22000,QCoreApplication::instance(),[] { QCoreApplication::exit(1); });
        return std::monostate{};
    }
    void deactivate(StopReason) override { context_ = nullptr; watch_.reset(); }
private:
    void check()
    {
        if (!context_)
            return;
        ++attempts_;
        calls_.send(*context_,"action","get",lookup("new-operation"),[this](Result<JsonValue> result) {
            const auto *error = std::get_if<Error>(&result);
            if (error && error->code == ErrorCode::Unavailable && attempts_ < 5) {
                QTimer::singleShot(250,QCoreApplication::instance(),[this] { check(); });
                return;
            }
            QSaveFile receipt(receipt_);
            const QByteArray proof("F02 native profile PASS\n");
            const bool valid = error && error->code == ErrorCode::NotFound && receipt.open(QIODevice::WriteOnly) &&
                receipt.write(proof) == proof.size() && receipt.commit();
            QCoreApplication::exit(valid ? 0 : 1);
        },{},5000);
    }
    QString receipt_;
    Context *context_ = nullptr;
    Handle watch_;
    Calls calls_;
    int attempts_ = 0;
};

class Observer final : public Plugin {
public:
    Result<void> activate(Context &ctx) override
    {
        context = &ctx;
        for (const auto &service : {snapshotService,auditService,ledgerService}) {
            for (const auto &method : service == snapshotService ? QStringList{"read"} : QStringList{"record","lookup"}) {
                auto reg = ctx.provide(service,method,[this,service,method](InvokeContext &invoke,const JsonValue &params,Responder &reply) {
                    const auto alias = service == snapshotService ? "realSnapshot" :
                                       (service == auditService ? "realAudit" : "realLedger");
                    const auto stage = string(params,"stage");
                    const auto point = QString(alias)+"/"+(stage.isEmpty() ? method : stage);
                    if (method == "read")
                        ++reads;
                    if (point == unavailable) {
                        reply.error(ErrorCode::Unavailable,"Injected service failure");
                        return;
                    }
                    calls.send(*context,alias,method,params,[this,point,reply](Result<JsonValue> result) {
                        if (point == interrupted && std::holds_alternative<JsonValue>(result)) {
                            reached = true;
                            return; // Journal/snapshot completed. Stop before the manager receives its reply.
                        }
                        respond(reply,result);
                    },invoke.id,invoke.timeoutMs);
                });
                if (auto *error = std::get_if<Error>(&reg))
                    return *error;
                handles.push_back(std::get<Handle>(std::move(reg)));
            }
        }
        return std::monostate{};
    }
    void deactivate(StopReason) override { handles.clear(); context = nullptr; }
    QString interrupted, unavailable;
    int reads = 0;
    bool reached = false;
    Context *context = nullptr;
    Calls calls;
    std::vector<Handle> handles;
};

class Rig {
    SteadyClock clock_;
    Calls calls_;
    Client client_, impostor_;
    ActionApproval approval_{"wsA","manager",true};
    PluginHost clientHost_{client_,{{},{"action"},{},{}},[](const JsonValue &) { return true; },[](int) {}};
    PluginHost impostorHost_{impostor_,{{},{"action"},{},{}},[](const JsonValue &) { return true; },[](int) {}};
    PluginHost approvalHost_{approval_,{{approvalService},{},{},{}},[](const JsonValue &) { return true; },[](int) {}};
public:
    Observer observer;
    PluginHost observerHost{observer,{{snapshotService,auditService,ledgerService},
        {"realSnapshot","realAudit","realLedger"},{},{}},[](const JsonValue &) { return true; },[](int) {}};
    Supervisor supervisor{clock_,qEnvironmentVariable("MW_TEST_GUARD")};
    BusController bus{supervisor,clock_};
    BusController::Plan plan;
    explicit Rig(const QTemporaryDir &dir,bool allowApproval = true)
    {
        for (const QString slot : {"client","impostor","approval","manager","observer","snapshot","audit","ledger"})
            plan[slot].scope = "wsA";
        const auto bind = [this](const QString &from,const QString &alias,const QString &to,const QString &service) {
            plan[to].provide.insert(service);
            plan[from].bindings.insert(alias,Binding{service,to,{},std::nullopt,true});
        };
        bind("client","action","manager",dispatchService);
        bind("impostor","action","manager",dispatchService);
        if (allowApproval)
            bind("manager","approval","approval",approvalService);
        else
            plan["approval"].provide.insert(approvalService);
        bind("manager","audit","observer",auditService);
        bind("manager","ledger","observer",ledgerService);
        bind("manager","snapshot","observer",snapshotService);
        bind("observer","realSnapshot","snapshot",snapshotService);
        bind("observer","realAudit","audit",auditService);
        bind("observer","realLedger","ledger",ledgerService);
        bus.setDemandProgram("snapshot",executable("mw_tool_snapshot"),
            {"--workspace=wsA","--manager=observer","--resource=quarter","--digest="+sha,"--file="+dir.filePath("snapshot.txt")});
        for (const QString kind : {"ledger","audit"})
            bus.setDemandProgram(kind,executable("mw_action_journal"),
                {"--workspace=wsA","--manager=observer","--kind="+kind,"--root="+dir.filePath(kind)});
        QObject::connect(&bus,&BusController::connectionPrepared,&bus,[this](const QString &instance,const JsonValue &msg) {
            if (instance == "manager")
                QVERIFY(ok(supervisor.send("manager",msg)));
            else if (instance == "client")
                QVERIFY(ok(clientHost_.acceptControl(msg)));
            else if (instance == "impostor")
                QVERIFY(ok(impostorHost_.acceptControl(msg)));
            else if (instance == "approval")
                QVERIFY(ok(approvalHost_.acceptControl(msg)));
            else if (instance == "observer")
                QVERIFY(ok(observerHost.acceptControl(msg)));
        });
    }
    void start()
    {
        QVERIFY(ok(bus.start(executable("mw_system_bus"),"action-test",1,{},plan,1)));
        QTRY_VERIFY(bus.active());
        QSignalSpy online(&bus,&BusController::online);
        QVERIFY(ok(supervisor.start("manager",Supervisor::Role::Plugin,executable("mw_tool_action"),
            {"--workspace=wsA","--client=client","--resource=quarter","--revision=r1","--digest="+sha})));
        for (const QString id : {"client","impostor","approval","observer","manager"})
            QVERIFY(ok(bus.admit(id,id,{})));
        QTRY_COMPARE_WITH_TIMEOUT(online.size(),5,15000);
        QVERIFY(client_.context && impostor_.context && observer.context);
    }
    void close()
    {
        QVERIFY(ok(bus.stop()));
        QVERIFY(ok(supervisor.stop("manager")));
        QTRY_VERIFY(!supervisor.contains("manager") && !supervisor.contains("system.bus") &&
                    !supervisor.contains("audit") && !supervisor.contains("ledger") && !supervisor.contains("snapshot"));
    }
    void request(const QString &method,JsonValue data,Outcome &result,bool impostor = false,int timeout = 25000)
    {
        calls_.send(*(impostor ? impostor_ : client_).context,"action",method,std::move(data),[&result](Result<JsonValue> value) {
            result = std::move(value);
        },{},timeout);
    }
};

class Test final : public QObject {
    Q_OBJECT
private slots:
    void auditAndApprove();
    void refusalAndCancellation();
    void expiryAndRevocation();
    void unavailableServices();
    void interruptions_data();
    void interruptions();
};

void Test::auditAndApprove()
{
    QTemporaryDir dir(QDir::current().filePath("action-XXXXXX"));
    QVERIFY(prepare(dir));
    Rig rig(dir);
    rig.start();
    auto record = object({{"operationId",str("audit-test")},{"subject",str("client")},{"action",str(operation)},
                          {"argsDigest",str(sampleFingerprint)},{"stage",str("requested")},{"outcome",str("pending")}});
    Outcome auditFirst,auditRepeat,auditBad;
    const auto journal = [&](JsonValue args,Outcome &reply) {
        rig.observer.calls.send(*rig.observer.context,"realAudit","record",std::move(args),
            [&reply](Result<JsonValue> result) { reply = std::move(result); });
    };
    journal(record,auditFirst);
    QTRY_VERIFY(auditFirst);
    QVERIFY(std::holds_alternative<JsonValue>(*auditFirst));
    QVERIFY(*field(std::get<JsonValue>(*auditFirst),"created")->boolean());
    journal(record,auditRepeat);
    QTRY_VERIFY(auditRepeat);
    QVERIFY(std::holds_alternative<JsonValue>(*auditRepeat));
    QVERIFY(!*field(std::get<JsonValue>(*auditRepeat),"created")->boolean());
    auto edited = *record.object();
    edited.at("argsDigest") = str(sha);
    journal(object(edited),auditBad);
    QTRY_VERIFY(errorCode(auditBad,ErrorCode::Conflict));

    std::array<Outcome,10> submissions;
    for (auto &result : submissions)
        rig.request("submit",submission("op1"),result);
    QTRY_VERIFY(prompt());
    auto *labels = prompt()->findChild<QLabel *>("actionApprovalDetails");
    QVERIFY(labels && labels->text().contains(sampleFingerprint) && labels->text().contains(sha) &&
            labels->text().contains("quarter") && labels->text().contains("op1"));
    Outcome changed, other;
    rig.request("submit",submission("op1",QString(64,'0')),changed);
    rig.request("get",lookup("op1"),other,true);
    QTRY_VERIFY(errorCode(changed,ErrorCode::Conflict) && errorCode(other,ErrorCode::Denied));
    QCOMPARE(rig.observer.reads,0);
    prompt()->findChild<QPushButton *>("approveAction")->click();
    QTRY_COMPARE(stateOf(submissions.front()),QString("completed"));
    for (const auto &result : submissions)
        QVERIFY(result && std::holds_alternative<JsonValue>(*result));
    QCOMPARE(rig.observer.reads,1);
    Outcome found;
    rig.request("get",lookup("op1"),found);
    QTRY_COMPARE(stateOf(found),QString("completed"));
    const auto *snapshot = field(std::get<JsonValue>(*found),"snapshot");
    QVERIFY(snapshot && validSnapshot(*snapshot,"op1","quarter",sha));
    QDir root(dir.path());
    QFile original(root.filePath("snapshot.txt"));
    QVERIFY(original.open(QIODevice::ReadOnly));
    QCOMPARE(original.readAll(),sample);
    rig.close();
}

void Test::refusalAndCancellation()
{
    QTemporaryDir dir(QDir::current().filePath("action-XXXXXX"));
    QVERIFY(prepare(dir));
    Rig rig(dir);
    rig.start();
    Outcome denied, stopped, cancel, outside, invalid;
    auto bad = *submission("bad").object();
    bad.emplace("destination",str("outside"));
    rig.request("submit",object(bad),invalid);
    QTRY_VERIFY(errorCode(invalid,ErrorCode::Invalid));
    rig.request("submit",submission("outside"),outside,true);
    QTRY_VERIFY(errorCode(outside,ErrorCode::Denied));
    rig.request("submit",submission("deny"),denied);
    QTRY_VERIFY(prompt());
    prompt()->close();
    QTRY_COMPARE(stateOf(denied),QString("denied"));
    rig.request("submit",submission("stop"),stopped);
    QTRY_VERIFY(prompt());
    rig.request("cancel",lookup("stop"),cancel);
    QTRY_COMPARE(stateOf(cancel),QString("cancelling"));
    QTRY_COMPARE(stateOf(stopped),QString("cancelled"));
    QTRY_VERIFY(!prompt());
    QCOMPARE(rig.observer.reads,0);
    rig.close();
}

void Test::unavailableServices()
{
    QTemporaryDir dir(QDir::current().filePath("action-XXXXXX"));
    QVERIFY(prepare(dir));
    Rig rig(dir,false);
    rig.start();
    Outcome missingApproval, auditFailure;
    rig.request("submit",submission("missingApproval"),missingApproval);
    QTRY_COMPARE(stateOf(missingApproval),QString("denied"));
    rig.observer.unavailable = "realAudit/requested";
    rig.request("submit",submission("auditFailure"),auditFailure);
    QTRY_VERIFY(errorCode(auditFailure,ErrorCode::Unavailable));
    QVERIFY(!prompt());
    QCOMPARE(rig.observer.reads,0);
    rig.close();
}

void Test::expiryAndRevocation()
{
    QTemporaryDir dir(QDir::current().filePath("action-XXXXXX"));
    QVERIFY(prepare(dir));
    Rig rig(dir);
    rig.plan["impostor"].scope = "wsB";
    rig.start();
    Outcome expired, revoked, outsider;
    rig.request("submit",submission("crossScope"),outsider,true);
    QTRY_VERIFY(errorCode(outsider,ErrorCode::Denied));
    rig.request("submit",submission("expires"),expired,false,4000);
    QTRY_VERIFY(prompt());
    QTRY_VERIFY_WITH_TIMEOUT(expired,6000);
    QVERIFY(errorCode(expired,ErrorCode::Timeout) || stateOf(expired) == "cancelled" || stateOf(expired) == "denied");
    QTRY_VERIFY(!prompt());
    rig.request("submit",submission("revoked"),revoked);
    QTRY_VERIFY(prompt());
    rig.plan["manager"].bindings.remove("snapshot");
    QSignalSpy synced(&rig.bus,&BusController::catalogSynced);
    QVERIFY(ok(rig.bus.install(rig.plan,2)));
    QTRY_VERIFY(!synced.isEmpty());
    QTest::qWait(100);
    prompt()->findChild<QPushButton *>("approveAction")->click();
    QTRY_COMPARE(stateOf(revoked),QString("cancelled"));
    QCOMPARE(rig.observer.reads,0);
    rig.close();
}

void Test::interruptions_data()
{
    QTest::addColumn<QString>("point");
    QTest::addColumn<QString>("after");
    QTest::addColumn<int>("reads");
    QTest::newRow("approval-interrupted") << QString("window") << QString("cancelled") << 0;
    QTest::newRow("approved-before-reservation") << QString("realAudit/approved") << QString("cancelled") << 0;
    QTest::newRow("reserved-before-dispatch") << QString("realLedger/dispatching") << QString("needsReview") << 0;
    QTest::newRow("dispatched-before-receipt") << QString("realSnapshot/read") << QString("needsReview") << 1;
    QTest::newRow("receipt-before-terminal-audit") << QString("realLedger/observed") << QString("completed") << 1;
    QTest::newRow("terminal-audit-before-response") << QString("realAudit/completed") << QString("completed") << 1;
    QTest::newRow("terminal-audit-failure") << QString("failedAudit") << QString("completed") << 1;
    QTest::newRow("cancel-after-dispatch") << QString("cancelRead") << QString("needsReview") << 1;
    QTest::newRow("bus-exit-after-dispatch") << QString("busExit") << QString("needsReview") << 1;
    QTest::newRow("executor-disconnect-after-dispatch") << QString("executorExit") << QString("needsReview") << 1;
}

void Test::interruptions()
{
    QFETCH(QString,point);
    QFETCH(QString,after);
    QFETCH(int,reads);
    QTemporaryDir dir(QDir::current().filePath("action-XXXXXX"));
    QVERIFY(prepare(dir));
    {
        Rig rig(dir);
        rig.start();
        if (point == "failedAudit")
            rig.observer.unavailable = "realAudit/completed";
        else
            rig.observer.interrupted = (point == "cancelRead" || point == "busExit" || point == "executorExit")
                ? QString("realSnapshot/read") : point;
        Outcome submitted, query, cancelled;
        rig.request("submit",submission("op1"),submitted);
        QTRY_VERIFY(prompt());
        if (point != "window")
            prompt()->findChild<QPushButton *>("approveAction")->click();
        if (point == "failedAudit") {
            QTRY_VERIFY(errorCode(submitted,ErrorCode::UnknownOutcome));
        } else if (point == "cancelRead") {
            QTRY_VERIFY(rig.observer.reached);
            rig.request("cancel",lookup("op1"),cancelled);
            QTRY_COMPARE(stateOf(cancelled),QString("needsReview"));
            QTRY_VERIFY(errorCode(submitted,ErrorCode::UnknownOutcome));
        } else if (point != "window")
            QTRY_VERIFY(rig.observer.reached);
        rig.request("get",lookup("op1"),query);
        QTRY_VERIFY(query);
        QVERIFY(!stateOf(query).isEmpty());
        if (point == "failedAudit")
            QCOMPARE(stateOf(query),QString("needsReview"));
        QCOMPARE(rig.observer.reads,reads);
        if (point == "busExit") {
            rig.supervisor.terminate("system.bus");
            QTRY_VERIFY(!rig.supervisor.contains("system.bus"));
            QTRY_VERIFY(errorCode(submitted,ErrorCode::UnknownOutcome));
        } else if (point == "executorExit") {
            rig.observerHost.controlEof();
            QTRY_VERIFY(errorCode(submitted,ErrorCode::UnknownOutcome));
        } else if (point != "failedAudit" && point != "cancelRead") {
            rig.supervisor.terminate("manager");
            QTRY_VERIFY(!rig.supervisor.contains("manager"));
        }
    }
    QTRY_VERIFY(!prompt());
    Rig recovered(dir);
    recovered.start();
    Outcome observed, repeated;
    recovered.request("get",lookup("op1"),observed);
    QTRY_COMPARE(stateOf(observed),after);
    if (after == "completed") {
        auto *expired = field(std::get<JsonValue>(*observed),"resultExpired");
        QVERIFY(expired && expired->boolean() && *expired->boolean());
    }
    recovered.request("submit",submission("op1"),repeated);
    QTRY_COMPARE(stateOf(repeated),after);
    QCOMPARE(recovered.observer.reads,0);
    QVERIFY(!prompt());
    recovered.close();
}
}

int main(int argc,char **argv)
{
    QApplication app(argc,argv);
    app.setQuitOnLastWindowClosed(false);
    const auto args = app.arguments();
    if (args.size() == 2 && args.at(1).startsWith("--receipt=")) {
        ProfileCheck probe(args.at(1).mid(10));
        return runPlugin(probe,{{},{"action"},{},{}});
    }
    Test test;
    return QTest::qExec(&test,argc,argv);
}

#include "verify_action.moc"
