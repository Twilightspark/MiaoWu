#include "contracts/task.h"
#include "kernel/bus_controller.h"
#include "plugins/model/plan_contract.h"
#include "sdk/plugin_host.h"
#include <QDir>
#include <QEventLoop>
#include <QTemporaryDir>
#include <QtTest>

namespace {
using namespace mw::action;
using namespace mw::task;
using namespace mw::core;
using namespace mw::kernel;
using namespace mw::sdk;

QString binary(const QString &name)
{
    auto executable = QCoreApplication::applicationDirPath()+"/"+name;
#ifdef Q_OS_WIN
    executable += ".exe";
#endif
    return executable;
}
bool ok(const Result<void> &r) { return std::holds_alternative<std::monostate>(r); }

class Peer final : public Plugin {
public:
    Context *context = nullptr;
    bool model = false, stalled = false, stalledAnswer = false, repeat = false, invalidModel = false;
    int requests = 0;
    QStringList turns;
    std::vector<InvokeContext> outstanding;
    std::optional<Handle> handle;
    Result<void> activate(Context &ctx) override
    {
        context = &ctx;
        if (!model)
            return std::monostate{};
        auto method = ctx.provide(mw::model::planService,"step",[this](InvokeContext &invoke,const JsonValue &data,Responder &reply) {
            ++requests;
            turns.append(string(data,"turnId"));
            const auto *tools = field(data,"tools");
            if (invoke.caller != "agent" || invoke.scope != "wsF" || !tools || !tools->array() || !tools->array()->empty()) {
                reply.error(ErrorCode::Denied,"Unexpected model grant");
                return;
            }
            const bool answer = string(data,"stepId") == "answer";
            if (stalled || (stalledAnswer && answer)) {
                outstanding.push_back(invoke);
                return;
            }
            if (invalidModel) {
                reply.error(ErrorCode::Protocol,"Injected invalid model response");
                return;
            }
            reply.result(object({{"kind",str("answer")},{"text",str(answer && !repeat ? "Concluded: 42" : "Check the goal")}}));
        });
        if (const auto *error = std::get_if<Error>(&method))
            return *error;
        handle.emplace(std::get<Handle>(std::move(method)));
        return std::monostate{};
    }
    void deactivate(StopReason) override { handle.reset(); context = nullptr; }
};

Result<JsonValue> rpc(Peer &peer,const QString &alias,const QString &method,JsonValue args)
{
    if (!peer.context)
        return Error{ErrorCode::Unavailable,"Test peer not online"};
    std::optional<Result<JsonValue>> result;
    QEventLoop loop;
    auto request = peer.context->call(alias,method,std::move(args),[&](Result<JsonValue> value) {
        result = std::move(value);
        loop.quit();
    },6000);
    if (const auto *error = std::get_if<Error>(&request))
        return *error;
    QTimer::singleShot(6500,&loop,&QEventLoop::quit);
    if (!result)
        loop.exec();
    if (!result) {
        std::get<Request>(request).cancel();
        return Error{ErrorCode::Timeout,"Test RPC did not finish"};
    }
    return *result;
}

JsonValue value(const Result<JsonValue> &result)
{
    if (const auto *error = std::get_if<Error>(&result)) {
        qInfo() << errorCodeName(error->code) << error->message;
        return object();
    }
    return std::get<JsonValue>(result);
}
bool error(const Result<JsonValue> &result,ErrorCode code)
{
    const auto *item = std::get_if<Error>(&result);
    return item && item->code == code;
}
JsonValue start(const QString &request,const QString &turn,const QString &session = "main")
{
    return object({{"requestId",str(request)},{"turnId",str(turn)},{"sessionId",str(session)},{"goalRef",str("seed-user")}});
}
JsonValue taskRef(const JsonValue &state,const QString &session = "main")
{
    return object({{"taskId",str(string(state,"taskId"))},{"sessionId",str(session)}});
}
JsonValue update(const JsonValue &state,const QString &type,const QString &event,const JsonValue &data = object(),
                 const QString &lease = {})
{
    auto args = *taskRef(state).object();
    args.emplace("expectedRevision",str(string(state,"revision")));
    args.emplace("type",str(type));
    args.emplace("eventId",str(event));
    args.emplace("payload",data);
    if (!lease.isEmpty())
        args.emplace("lease",str(lease));
    return object(std::move(args));
}
JsonValue command(const JsonValue &state,const QString &request)
{
    auto args = *taskRef(state).object();
    args.emplace("expectedRevision",str(string(state,"revision")));
    args.emplace("requestId",str(request));
    return object(std::move(args));
}

class Rig {
    SteadyClock clock_;
    const QTemporaryDir &temp_;
    bool withAgent_;
public:
    Supervisor supervisor{clock_,qEnvironmentVariable("MW_TEST_GUARD")};
    BusController bus{supervisor,clock_};
    Peer driver,reader,foreign,model;
    PluginHost driverHost{driver,{{},{"write","read","task","public","control","duplicate","forged"},{},{}},[](const JsonValue &) {return true;},[](int) {}};
    PluginHost readerHost{reader,{{},{"public","task"},{},{}},[](const JsonValue &) {return true;},[](int) {}};
    PluginHost foreignHost{foreign,{{},{"public"},{},{}},[](const JsonValue &) {return true;},[](int) {}};
    PluginHost modelHost{model,{{mw::model::planService},{},{},{}},[](const JsonValue &) {return true;},[](int) {}};

    Rig(const QTemporaryDir &temp,bool agent) : temp_(temp),withAgent_(agent) { model.model = true; }
    void open()
    {
        BusController::Plan plan;
        for (const QString slot : {"driver","reader","foreign","tasks","duplicate","sessions","agent","model","disabledActions"})
            plan[slot].scope = slot == "foreign" ? "wsOther" : "wsF";
        const auto bind = [&](const QString &from,const QString &alias,const QString &to,const QString &service) {
            plan[to].provide.insert(service);
            plan[from].bindings.insert(alias,Binding{service,to,{},std::nullopt,true});
        };
        bind("driver","public","tasks",readService);
        bind("reader","public","tasks",readService);
        bind("foreign","public","tasks",readService);
        bind("reader","task","tasks",storeService);
        if (withAgent_) {
            bind("driver","control","agent",controlService);
            bind("driver","write","sessions","session.write@1");
            bind("driver","read","sessions","session.read@1");
            bind("agent","read","sessions","session.read@1");
            bind("agent","write","sessions","session.write@1");
            bind("agent","plan","model",mw::model::planService);
            bind("agent","taskWrite","tasks",storeService);
            bind("agent","taskRead","tasks",readService);
            bind("agent","actions","disabledActions",dispatchService);
            plan["agent"].provide.unite({"agent.run@1","work.turn@1"});
        } else {
            bind("driver","task","tasks",storeService);
            bind("driver","duplicate","duplicate",readService);
            plan["duplicate"].provide.insert(storeService);
        }
        const auto args = QStringList{"--root="+temp_.filePath("tasks"),"--workspace=wsF",
            withAgent_ ? "--writer=agent" : "--writer=driver","--reader=reader"};
        // In the coordinator scenario the test observer needs the journal's read grant.
        auto taskArgs = args;
        if (withAgent_)
            taskArgs.back() = "--reader=driver";
        bus.setDemandProgram("tasks",binary("mw_storage_task"),taskArgs);
        bus.setDemandProgram("duplicate",binary("mw_storage_task"),args);
        bus.setDemandProgram("sessions",binary("mw_storage_session"),{"--storage-root="+temp_.filePath("sessions")});
        QObject::connect(&bus,&BusController::connectionPrepared,&bus,[this](const QString &slot,const JsonValue &frame) {
            if (slot == "driver") QVERIFY(ok(driverHost.acceptControl(frame)));
            if (slot == "reader") QVERIFY(ok(readerHost.acceptControl(frame)));
            if (slot == "foreign") QVERIFY(ok(foreignHost.acceptControl(frame)));
            if (slot == "model") QVERIFY(ok(modelHost.acceptControl(frame)));
            if (slot == "agent") QVERIFY(ok(supervisor.send("agent",frame)));
        });
        QVERIFY(ok(bus.start(binary("mw_system_bus"),"f05-check",1,{"stream"},plan,1)));
        QTRY_VERIFY(bus.active());
        for (const QString slot : {"driver","reader","foreign"})
            QVERIFY(ok(bus.admit(slot,slot,{"stream"})));
        if (withAgent_) {
            QVERIFY(ok(bus.admit("model","model",{"stream"})));
            startAgent();
        }
        QTRY_VERIFY(driverHost.state() == PluginHost::State::Online && readerHost.state() == PluginHost::State::Online &&
                    foreignHost.state() == PluginHost::State::Online);
    }
    void startAgent()
    {
        QVERIFY(ok(supervisor.start("agent",Supervisor::Role::Plugin,binary("mw_agent_work"),
            {"--workspace=wsF","--client=driver","--resource=quarter","--digest="+QString(64,'a'),"--tasks=on"})));
        QVERIFY(ok(bus.admit("agent","agent",{"stream"})));
    }
    void close()
    {
        QVERIFY(ok(bus.stop()));
        if (withAgent_)
            QVERIFY(ok(supervisor.stop("agent")));
        QTRY_VERIFY_WITH_TIMEOUT(!supervisor.contains("tasks") && !supervisor.contains("sessions") &&
                                 !supervisor.contains("system.bus") && !supervisor.contains("agent"),12000);
    }
    JsonValue get(const JsonValue &state)
    {
        return value(rpc(withAgent_ ? driver : reader,"public","get",taskRef(state)));
    }
    JsonValue append(const JsonValue &state,const QString &type,const QString &event,const JsonValue &data = object(),
                     const QString &lease = {})
    {
        return value(rpc(driver,"task","append",update(state,type,event,data,lease)));
    }
    void seed()
    {
        for (const QString kind : {"user","assistant"}) {
            const auto user = kind == "user";
            const auto saved = value(rpc(driver,"write","append",object({
                {"sessionId",str("main")},{"operationId",str("seed-"+kind)},{"expectedSeq",str(user ? "0" : "1")},
                {"turnId",str("seed")},{"kind",str(kind)},{"text",str(user ? "Find the answer" : "Ready")}})));
            QCOMPARE(string(saved,"seq"),QString(user ? "1" : "2"));
        }
    }
};
}

class TasksTest final : public QObject {
    Q_OBJECT
private slots:
    void durable();
    void scheduled();
};

void TasksTest::durable()
{
    QTemporaryDir temp(QDir::current().filePath("f05-XXXXXX"));
    QVERIFY(temp.isValid() && QDir().mkdir(temp.filePath("tasks")));
    Rig rig(temp,false);
    rig.open();
    const auto base = start("new","turn");
    QVERIFY(error(rpc(rig.reader,"task","create",base),ErrorCode::Denied));
    const auto accepted = value(rpc(rig.driver,"task","create",base));
    const auto key = string(accepted,"taskId");
    QVERIFY(id(key));
    QCOMPARE(string(value(rpc(rig.driver,"task","create",base)),"taskId"),key);
    QVERIFY(error(rpc(rig.driver,"task","create",start("new","other")),ErrorCode::Conflict));
    QVERIFY(error(rpc(rig.foreign,"public","get",taskRef(accepted)),ErrorCode::Denied));
    QVERIFY(error(rpc(rig.reader,"public","get",taskRef(accepted,"other")),ErrorCode::NotFound));
    const auto list = rpc(rig.reader,"public","list",object({{"sessionId",str("main")},{"after",str("0")},{"limit",JsonValue::fromInteger(5)}}));
    QVERIFY(std::holds_alternative<JsonValue>(list));
    const auto competing = rpc(rig.driver,"duplicate","get",taskRef(accepted));
    QVERIFY(std::holds_alternative<Error>(competing));
    const auto interruptedStart = start("cold","coldTurn");
    const auto noReceipt = value(rpc(rig.driver,"task","create",interruptedStart));
    auto beforeDispatch = value(rpc(rig.driver,"task","create",start("before","beforeTurn")));
    beforeDispatch = rig.append(beforeDispatch,"accepted","receiptBefore",object({{"receiptSeq",str("5")}}));
    beforeDispatch = rig.append(beforeDispatch,"lease","leaseBefore");

    auto work = rig.append(accepted,"accepted","receipt",object({{"receiptSeq",str("3")}}));
    work = rig.append(work,"lease","leaseA");
    const auto lease = string(work,"lease");
    QVERIFY(id(lease));
    auto dispatch = rig.append(work,"dispatch","dispatchA",object({{"operationId",str("stepA")}}),lease);
    QCOMPARE(string(dispatch,"operationId"),QString("stepA"));
    auto confirmed = rig.append(dispatch,"result","resultA",object({{"operationId",str("stepA")},{"summary",str("Evidence")}}),lease);
    const auto duplicate = rig.append(dispatch,"result","resultA",object({{"operationId",str("stepA")},{"summary",str("Evidence")}}),lease);
    QCOMPARE(string(duplicate,"revision"),string(confirmed,"revision"));

    auto pending = value(rpc(rig.driver,"task","create",start("pending","pendingTurn")));
    pending = rig.append(pending,"accepted","receiptB",object({{"receiptSeq",str("4")}}));
    pending = rig.append(pending,"lease","leaseB");
    const auto oldLease = string(pending,"lease");
    pending = rig.append(pending,"dispatch","dispatchB",object({{"operationId",str("stepB")}}),oldLease);
    rig.supervisor.terminate("tasks");
    QTRY_VERIFY(!rig.supervisor.contains("tasks"));
    confirmed = rig.get(confirmed);
    pending = rig.get(pending);
    QCOMPARE(string(confirmed,"state"),QString("paused"));
    QCOMPARE(*number(confirmed,"step",0,2),1);
    QCOMPARE(string(pending,"state"),QString("needsReview"));
    QCOMPARE(string(pending,"operationId"),QString("stepB"));
    const auto cold = value(rpc(rig.driver,"task","create",interruptedStart));
    QCOMPARE(string(cold,"taskId"),string(noReceipt,"taskId"));
    QCOMPARE(string(cold,"state"),QString("paused"));
    QVERIFY(string(cold,"receiptSeq").isEmpty());
    QCOMPARE(string(rig.get(beforeDispatch),"state"),QString("paused"));
    QCOMPARE(number(rig.get(beforeDispatch),"attempts",0,4),std::optional<int>(0));
    QVERIFY(error(rpc(rig.driver,"task","append",update(pending,"result","stale",
        object({{"operationId",str("stepB")},{"summary",str("Late")}}),oldLease)),ErrorCode::Denied));
    QVERIFY(error(rpc(rig.driver,"task","append",update(pending,"lease","retryUnsafe")),ErrorCode::Conflict));
    QCOMPARE(string(value(rpc(rig.driver,"task","create",base)),"taskId"),key);
    const auto page = value(rpc(rig.reader,"public","events",object({{"sessionId",str("main")},{"taskId",str(key)},
                {"after",str("1")},{"limit",JsonValue::fromInteger(2)}})));
    QVERIFY(field(page,"items") && field(page,"items")->array());
    QCOMPARE(field(page,"items")->array()->size(),size_t(2));
    QCOMPARE(string(page,"next"),QString("3"));
    QVERIFY(*field(page,"more")->boolean());
    confirmed = rig.append(confirmed,"lease","leaseC");
    const auto newLease = string(confirmed,"lease");
    confirmed = rig.append(confirmed,"dispatch","dispatchC",object({{"operationId",str("stepC")}}),newLease);
    confirmed = rig.append(confirmed,"result","resultC",object({{"operationId",str("stepC")},{"summary",str("Final")}}),newLease);
    rig.supervisor.terminate("tasks");
    QTRY_VERIFY(!rig.supervisor.contains("tasks"));
    confirmed = rig.get(confirmed);
    QCOMPARE(string(confirmed,"state"),QString("paused"));
    QCOMPARE(number(confirmed,"step",0,2),std::optional<int>(2));
    confirmed = rig.append(confirmed,"lease","leaseD");
    confirmed = rig.append(confirmed,"finish","done",object(),string(confirmed,"lease"));
    rig.supervisor.terminate("tasks");
    QTRY_VERIFY(!rig.supervisor.contains("tasks"));
    QCOMPARE(string(rig.get(confirmed),"state"),QString("succeeded"));
    QVERIFY(error(rpc(rig.driver,"task","append",update(confirmed,"stop","stop")),ErrorCode::Conflict));
    qInfo() << "F05 writer exclusion, cursor, idempotency, interrupted dispatch, stale lease and durable terminal verified";
    rig.close();
}

void TasksTest::scheduled()
{
    QTemporaryDir temp(QDir::current().filePath("f05-XXXXXX"));
    QVERIFY(temp.isValid() && QDir().mkdir(temp.filePath("tasks")) && QDir().mkdir(temp.filePath("sessions")));
    Rig rig(temp,true);
    rig.open();
    rig.seed();
    const auto submit = [&](const QString &req,const QString &turn) {
        return rpc(rig.driver,"control","start",start(req,turn));
    };
    JsonValue initial;
    QTRY_VERIFY_WITH_TIMEOUT((initial = value(submit("initial","initialTurn"))).object() &&
                             id(string(initial,"taskId")),10000);
    QCOMPARE(string(value(submit("initial","initialTurn")),"taskId"),string(initial,"taskId"));
    QTRY_COMPARE(string(rig.get(initial),"state"),QString("succeeded"));
    QCOMPARE(rig.model.requests,2);
    QCOMPARE(string(rig.get(initial),"summary"),QString("Concluded: 42"));
    const auto receipt = value(rpc(rig.driver,"read","lookup",object({{"sessionId",str("main")},{"operationId",str("initialTurn-end")}})));
    QVERIFY(field(receipt,"event") && string(*field(receipt,"event"),"text").contains(string(initial,"taskId")));

    rig.model.repeat = true;
    auto stalled = value(submit("repeat","repeatTurn"));
    QTRY_COMPARE(string(rig.get(stalled),"state"),QString("paused"));
    stalled = rig.get(stalled);
    QCOMPARE(string(stalled,"reason"),QString("noProgress"));
    QCOMPARE(*number(stalled,"attempts",0,4),2);
    rig.model.repeat = false;
    QVERIFY(std::holds_alternative<JsonValue>(rpc(rig.driver,"control","resume",command(stalled,"continue"))));
    QTRY_COMPARE(string(rig.get(stalled),"state"),QString("succeeded"));
    QCOMPARE(*number(rig.get(stalled),"attempts",0,4),3);
    rig.model.repeat = true;
    auto quota = value(submit("budget","budgetTurn"));
    QTRY_COMPARE(string(rig.get(quota),"state"),QString("paused"));
    for (int attempt = 3; attempt <= maximumAttempts; ++attempt) {
        const auto before = rig.get(quota);
        QVERIFY(std::holds_alternative<JsonValue>(rpc(rig.driver,"control","resume",
                   command(before,"budget"+QString::number(attempt)))));
        QTRY_COMPARE(string(rig.get(quota),"state"),QString("paused"));
        QCOMPARE(number(rig.get(quota),"attempts",0,4),std::optional<int>(attempt));
    }
    quota = rig.get(quota);
    QCOMPARE(number(quota,"remainingMs",0,stepMs*maximumAttempts),std::optional<int>(0));
    QVERIFY(error(rpc(rig.driver,"control","resume",command(quota,"budgetEmpty")),ErrorCode::Conflict));
    rig.model.repeat = false;
    const auto modelCount = rig.model.requests;

    rig.model.stalled = true;
    const auto slow = value(submit("deadline","deadlineTurn"));
    QTRY_COMPARE_WITH_TIMEOUT(string(rig.get(slow),"state"),QString("paused"),12000);
    QCOMPARE(string(rig.get(slow),"reason"),QString("modelTimeout"));
    QCOMPARE(rig.model.requests,modelCount+1);
    const auto stopping = value(submit("stopping","stoppingTurn"));
    QTRY_COMPARE(rig.model.requests,modelCount+2);
    const auto stopped = value(rpc(rig.driver,"control","stop",command(rig.get(stopping),"stop")));
    QCOMPARE(string(stopped,"state"),QString("needsReview"));
    QTRY_VERIFY(!rig.model.outstanding.empty() && rig.model.outstanding.back().cancelled());
    QVERIFY(error(rpc(rig.driver,"control","resume",command(stopped,"unsafe")),ErrorCode::Conflict));

    rig.model.stalled = false;
    rig.model.invalidModel = true;
    const auto failed = value(submit("failed","failedTurn"));
    QTRY_COMPARE(string(rig.get(failed),"state"),QString("failed"));
    rig.model.invalidModel = false;
    const auto retry = value(rpc(rig.driver,"control","resume",command(rig.get(failed),"retry")));
    QVERIFY(string(retry,"taskId") != string(failed,"taskId"));
    QCOMPARE(string(retry,"parentId"),string(failed,"taskId"));
    QTRY_COMPARE(string(rig.get(retry),"state"),QString("succeeded"));
    QCOMPARE(string(rig.get(failed),"state"),QString("failed"));
    rig.model.stalled = true;
    const auto beforeRestart = rig.model.requests;
    const auto displaced = value(submit("displaced","displacedTurn"));
    QTRY_COMPARE(rig.model.requests,beforeRestart+1);
    rig.supervisor.terminate("agent");
    QTRY_VERIFY(!rig.supervisor.contains("agent"));
    QSignalSpy revoked(&rig.bus,&BusController::revoked);
    QVERIFY(ok(rig.bus.revoke("agent")));
    QTRY_COMPARE(revoked.size(),1);
    rig.startAgent();
    QTRY_COMPARE(string(rig.get(displaced),"state"),QString("needsReview"));
    QCOMPARE(rig.model.requests,beforeRestart+1);
    QCOMPARE(QSet<QString>(rig.model.turns.begin(),rig.model.turns.end()).size(),rig.model.turns.size());
    qInfo() << "F05 short acceptance, two model steps, persistent budget, no-progress pause, timeout, stop and linked retry verified";
    rig.close();
}

QTEST_GUILESS_MAIN(TasksTest)
#include "verify_tasks.moc"
