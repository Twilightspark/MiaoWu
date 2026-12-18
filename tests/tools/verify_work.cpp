#include "contracts/model_share.h"
#include "contracts/task.h"
#include "kernel/bus_controller.h"
#include "plugins/ui/approval/action_approval.h"
#include <QApplication>
#include <QDialog>
#include <QDir>
#include <QFile>
#include <QJsonDocument>
#include <QJsonObject>
#include <QLabel>
#include <QPushButton>
#include <QSaveFile>
#include <QTcpServer>
#include <QTcpSocket>
#include <QTemporaryDir>
#include <QtTest>
#include <algorithm>

namespace {
using namespace mw::action;
using namespace mw::core;
using namespace mw::kernel;
using namespace mw::sdk;
using mw::model::planService;
using mw::model::planTransport;
using mw::share::controlService;
using mw::share::resumeService;

const auto sample = QString::fromUtf8(u8"指标,金额\n收入,120\n备注,F04_PRIVATE_UNSELECTED\n");
const auto question = QString::fromUtf8(u8"读一下我选中的季度表，收入是多少，依据在哪一行？请先调用 readSnapshot。");
const auto finalText = QString::fromUtf8(u8"收入是 120，依据在第 2 行。");

QString exe(const QString &name)
{
    return QCoreApplication::applicationDirPath()+"/"+name
#ifdef Q_OS_WIN
        +".exe"
#endif
        ;
}

bool ok(const Result<void> &result) { return std::holds_alternative<std::monostate>(result); }

QByteArray event(const QByteArray &delta,const QByteArray &finish = "null")
{
    return "data: {\"choices\":[{\"index\":0,\"delta\":"+delta+",\"finish_reason\":"+finish+"}]}\n\n";
}

QByteArray proposal()
{
    return event("{\"tool_calls\":[{\"index\":0,\"id\":\"call-quarter\",\"type\":\"function\","
                 "\"function\":{\"name\":\"readSnapshot\",\"arguments\":\"{\\\"resourceId\\\":\\\"quarter\\\"}\"}}]}")+
        event("{}","\"tool_calls\"")+"data: [DONE]\n\n";
}

QByteArray answer(const QString &text)
{
    return event("{\"content\":"+std::get<QByteArray>(str(text).toJson())+"}")+
        event("{}","\"stop\"")+"data: [DONE]\n\n";
}

class Endpoint final : public QTcpServer {
public:
    enum Mode { Normal, Truncated, Prose, Loop, Hold, Drop, Task, CompleteTask };
    Mode mode = Normal;
    QList<JsonValue> bodies;
    int held = 0;

    Endpoint()
    {
        connect(this,&QTcpServer::newConnection,this,[this] {
            while (auto *socket = nextPendingConnection()) {
                const auto bytes = std::make_shared<QByteArray>();
                connect(socket,&QTcpSocket::disconnected,socket,&QObject::deleteLater);
                connect(socket,&QTcpSocket::readyRead,this,[this,socket,bytes] {
                    *bytes += socket->readAll();
                    const auto end = bytes->indexOf("\r\n\r\n");
                    if (end < 0)
                        return;
                    int size = -1;
                    for (const auto &header : bytes->left(end).split('\n'))
                        if (header.toLower().startsWith("content-length:"))
                            size = header.mid(15).trimmed().toInt();
                    if (size < 0 || bytes->size() < end+4+size)
                        return;
                    socket->disconnect(SIGNAL(readyRead()),this,nullptr);
                    const auto decoded = JsonValue::parse(bytes->mid(end+4,size));
                    const auto *value = std::get_if<JsonValue>(&decoded);
                    QVERIFY(value);
                    bodies.append(*value);
                    if (mode == Drop) {
                        socket->disconnectFromHost();
                        return;
                    }
                    if (mode == Hold) {
                        ++held;
                        connect(socket,&QTcpSocket::disconnected,this,[this] { --held; });
                        return;
                    }
                    QByteArray output;
                    if (mode == Prose)
                        output = answer("{\"name\":\"readSnapshot\",\"resourceId\":\"quarter\"}");
                    else if (mode == CompleteTask && field(*value,"tools"))
                        output = answer(QString::fromUtf8(u8"已核对上一阶段的计划和本轮处理范围。"));
                    else if (mode == Loop || field(*value,"tools"))
                        output = proposal();
                    else if (mode == Task || mode == CompleteTask)
                        output = answer(QString::fromUtf8(u8"先确认所选资料，再核对第二行。"));
                    else
                        output = answer(finalText);
                    if (mode == Truncated)
                        output.chop(int(sizeof("data: [DONE]\n\n")-1));
                    // Delimit complete HTTP replies independently of the peer close notification.
                    // Truncated still omits the SSE terminator, and Drop sends no HTTP response.
                    const auto response="HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nContent-Length: "+
                        QByteArray::number(output.size())+"\r\nConnection: close\r\n\r\n"+output;
                    QCOMPARE(socket->write(response),qint64(response.size()));
                    socket->disconnectFromHost();
                });
            }
        });
    }
};

class Desktop final : public Plugin {
public:
    Context *context = nullptr;
    QMap<QString,QString> labels;
    int revision = 0;
    QString view;

    Result<void> activate(Context &ctx) override
    {
        context = &ctx;
        auto reset = ctx.onDisconnect([this] { view.clear(); labels.clear(); });
        if (const auto *error = std::get_if<Error>(&reset))
            return *error;
        handles_.push_back(std::get<Handle>(std::move(reset)));
        for (const QString method : {"capabilities","mount","patch","unmount"}) {
            auto result = ctx.provide("ui.surface@1",method,[this,method](InvokeContext &,const JsonValue &args,Responder &reply) {
                if (method == "capabilities") {
                    reply.result(object({{"components",JsonValue(JsonValue::Array{
                        str("column@1"),str("label@1"),str("input@1"),str("button@1")})}}));
                    return;
                }
                if (method == "mount") {
                    view = string(args,"viewId");
                    revision = 1;
                    labels.clear();
                    const auto *tree = field(args,"tree");
                    if (const auto *children = tree ? field(*tree,"children") : nullptr; children && children->array())
                        read(*children->array());
                } else if (method == "patch") {
                    ++revision;
                    const auto *changes = field(args,"changes");
                    if (changes && changes->array())
                        read(*changes->array());
                } else if (method == "unmount" && string(args,"viewId") == view) {
                    view.clear();
                    labels.clear();
                }
                reply.result(object({{"revision",str(QString::number(revision))}}));
            });
            if (const auto *error = std::get_if<Error>(&result))
                return *error;
            handles_.push_back(std::get<Handle>(std::move(result)));
        }
        return std::monostate{};
    }
    void deactivate(StopReason) override { handles_.clear(); context = nullptr; }
private:
    void read(const JsonValue::Array &values)
    {
        for (const auto &entry : values)
            labels[string(entry,"id")] = string(entry,"text");
    }
    std::vector<Handle> handles_;
};

class Caller final : public Plugin {
public:
    Context *context = nullptr;
    Result<void> activate(Context &ctx) override { context = &ctx; return std::monostate{}; }
    void deactivate(StopReason) override { context = nullptr; }
};

QStringList config(const QTemporaryDir &temp,const QString &name,const QString &opt,const JsonValue &value)
{
    QFile file(temp.filePath(name+".json"));
    const auto bytes = std::get<QByteArray>(value.toJson());
    if (!file.open(QIODevice::WriteOnly) || file.write(bytes) != bytes.size())
        return {};
    return {"--"+opt+"="+file.fileName(),"--"+opt+"-sha256="+hash(bytes),"--plan=on"};
}

QDialog *prompt()
{
    for (auto *widget : QApplication::topLevelWidgets())
        if (widget->isVisible() && widget->objectName() == "actionApproval")
            return qobject_cast<QDialog *>(widget);
    return nullptr;
}
}

class WorkTest final : public QObject {
    Q_OBJECT
private slots:
    void protocol();
    void online();
    void routeChange();
    void taskViews();
    void nativeTaskView();
private:
    void run(bool online,bool changedRoute = false,bool tasks = false);
};

void WorkTest::protocol() { run(false); }
void WorkTest::routeChange() { run(false,true); }
void WorkTest::taskViews() { run(false,false,true); }

void WorkTest::nativeTaskView()
{
    const auto jointFolder = qEnvironmentVariable("MW_TEST_F20_JOINT_PROFILE");
    const bool joint = !jointFolder.isEmpty();
    const auto folder = joint ? jointFolder : qEnvironmentVariable("MW_TEST_F06_PROFILE");
    if (folder.isEmpty())
        QSKIP("An independent F06 or F20 profile supplies the native task view");
    const QDir package(folder);
    QFile descriptor(package.filePath(joint ? "profile-f20-joint-approved.json" : "profile-f06-check.json"));
    QVERIFY(descriptor.open(QIODevice::ReadOnly));
    const auto bytes = descriptor.readAll();
    descriptor.close();
    const auto parsed = JsonValue::parse(bytes);
    const auto *profile = std::get_if<JsonValue>(&parsed);
    const auto *lock = profile ? field(*profile,"lock") : nullptr;
    const auto *slotTable = lock ? field(*lock,"slots") : nullptr;
    const auto *desktop = slotTable ? field(*slotTable,"desktop") : nullptr;
    const auto workspace = desktop ? string(*desktop,"scope") : QString{};
    QVERIFY(id(workspace));
    const auto write = [](const QString &path,const QByteArray &data) {
        QSaveFile file(path);
        return file.open(QIODevice::WriteOnly) && file.write(data) == data.size() && file.commit();
    };
    Endpoint endpoint;
    QVERIFY(endpoint.listen(QHostAddress::LocalHost));
    QFile routes(package.filePath("model-routes.json"));
    QVERIFY(routes.open(QIODevice::ReadOnly));
    auto route = QJsonDocument::fromJson(routes.readAll()).object().value("f04route").toObject();
    route["fixture"] = true;
    route["credentialEnv"] = "";
    route["endpoint"] = QString("http://127.0.0.1:%1/chat/completions").arg(endpoint.serverPort());
    const auto local = QJsonDocument(QJsonObject{{"f04route",route}}).toJson();
    QVERIFY(write(package.filePath("native-routes.json"),local));
    QJsonObject baseline, localModel, localSlot;
    if (joint) {
        QFile fixture(package.filePath("profile-f20-chat-check.json"));
        QVERIFY(fixture.open(QIODevice::ReadOnly));
        const auto check = QJsonDocument::fromJson(fixture.readAll()).object();
        localModel = check.value("packages").toObject().value("model").toObject();
        localSlot = check.value("lock").toObject().value("slots").toObject().value("model").toObject();
        QVERIFY(!localModel.isEmpty() && !localSlot.isEmpty());
    } else {
        QFile previous(package.filePath("profile-f04-work.json"));
        QVERIFY(previous.open(QIODevice::ReadOnly));
        baseline = QJsonDocument::fromJson(previous.readAll()).object();
    }
    const auto native = QJsonDocument::fromJson(bytes).object();
    QByteArray log;
    const auto exercise = [&](bool tasks,bool restored) {
        const QString name = joint ? "f20-native" : tasks ? "f06-native" : "f04-native";
        auto config = tasks ? native : baseline;
        config["mode"] = "interactive-check";
        auto packages = config["packages"].toObject();
        packages["desktop"] = native.value("packages").toObject().value("desktop");
        if (joint) {
            auto desktop = packages.value("desktop").toObject();
            auto options = desktop.value("options").toObject();
            options["check-dir"] = QJsonObject{{"type","data-directory"},{"value","controls"}};
            desktop["options"] = options;
            packages["desktop"] = desktop;
            packages["local-model"] = localModel;
            auto lock = config.value("lock").toObject();
            auto slotMap = lock.value("slots").toObject();
            slotMap["local-model"] = localSlot;
            lock["slots"] = slotMap;
            config["lock"] = lock;
        }
        auto gateway = packages["gateway"].toObject();
        gateway.remove("secretEnv");
        auto options = gateway["options"].toObject();
        options["profiles"] = QJsonObject{{"type","resource-file"},{"value","native-routes.json"}};
        options["profiles-sha256"] = QJsonObject{{"type","literal"},{"value",hash(local)}};
        gateway["options"] = options;
        packages["gateway"] = gateway;
        config["packages"] = packages;
        const auto data = QJsonDocument(config).toJson();
        QVERIFY(write(package.filePath("profile-"+name+".json"),data));
        const auto stateProfile = config.value("stateProfile").toString(name);
        const auto controls = package.filePath("check-data/profiles/"+stateProfile+"/controls/"+workspace);
        if (restored) {
            QVERIFY(QFile::remove(controls+".command-close"));
            QVERIFY(QFile::remove(controls+".ready"));
            QVERIFY(QFile::remove(controls+".page-match"));
        }
        const auto pageCommand = controls+".page-test", match = controls+".page-match";
        QVERIFY(!QFile::exists(controls+".ready"));
        QProcess launcher;
        launcher.setWorkingDirectory(folder);
        launcher.setProcessChannelMode(QProcess::MergedChannels);
        launcher.start(package.filePath(
#ifdef Q_OS_WIN
            "MiaoWu.exe"
#else
            "MiaoWu"
#endif
        ),{"--check-profile",name,hash(data)});
        QVERIFY(launcher.waitForStarted(7000));
        QTRY_VERIFY_WITH_TIMEOUT(QFile::exists(controls+".ready"),15000);
        const auto seen = [&](const QByteArray &expected) {
            QFile file(match);
            return file.open(QIODevice::ReadOnly) && file.readAll() == expected;
        };
        const auto command = [&](const QByteArray &expected) {
            QVERIFY(write(pageCommand,expected));
            QTRY_VERIFY2_WITH_TIMEOUT(seen(expected),expected.constData(),10000);
        };
        const auto question = tasks ? "FM1-task" : "FM1-baseline";
        if (!restored) {
            endpoint.mode = Endpoint::Prose;
            command(QByteArray("input|page|message|send|")+question);
            command(u8"observe|page|status|已保存");
        }
        command(QByteArray("observe|page|history|")+question);
        if (tasks) {
            command("input|page|message|taskOpen|");
            if (!restored) {
                command(u8"observe|page|taskList|暂无任务");
                endpoint.mode = Endpoint::CompleteTask;
                command("input|page|message|taskStart|");
            }
            command(u8"observe|page|taskDetail|已完成");
            command(u8"observe|page|taskDetail|已确认 2/2");
            command("input|page|message|closeChat|");
            QVERIFY(QFile::remove(pageCommand));
            QVERIFY(QFile::remove(controls+".ready"));
            QVERIFY(write(controls+".command-open","open"));
            QTRY_VERIFY_WITH_TIMEOUT(QFile::exists(controls+".ready"),10000);
            command("input|page|message|taskOpen|reopened");
            command(u8"observe|page|taskDetail|已完成");
        }
        QVERIFY(QFile::remove(pageCommand));
        QVERIFY(write(controls+".command-close","close"));
        QVERIFY(launcher.waitForFinished(15000));
        const auto output = launcher.readAll();
        log += output;
        QVERIFY(write(package.filePath(joint ? "F20-native-profile.txt" : "F06-native-profile.txt"),log));
        QCOMPARE(launcher.exitStatus(),QProcess::NormalExit);
        QCOMPARE(launcher.exitCode(),0);
        QVERIFY(output.contains("activated epoch 1") && output.contains("stopped residual=0"));
        qInfo() << name << "restored" << restored << "requests" << endpoint.bodies.size();
    };
    if (joint) {
        exercise(true,false);
        QCOMPARE(endpoint.bodies.size(),3);
        exercise(true,true);
        QCOMPARE(endpoint.bodies.size(),3);
        return;
    }
    exercise(false,false);
    QCOMPARE(endpoint.bodies.size(),1);
    exercise(true,false);
    QCOMPARE(endpoint.bodies.size(),4);
    exercise(true,true);
    exercise(false,true);
    QCOMPARE(endpoint.bodies.size(),4);
}

void WorkTest::online()
{
    if (qEnvironmentVariable("MW_TEST_F04_ONLINE") != "1")
        QSKIP("Opt in to the approved DeepSeek connection");
    QVERIFY(qEnvironmentVariableIsSet("MW_MODEL_SECRET_DEEPSEEK"));
    run(true);
}

void WorkTest::run(bool live,bool changedRoute,bool tasks)
{
    QTemporaryDir temp(QDir::current().filePath("work-XXXXXX"));
    QVERIFY(temp.isValid());
    QString scope = "p-f04fixture", scopeB;
    const auto sha = hash(sample.toUtf8());
    QFile source(temp.filePath("snapshot.txt"));
    QVERIFY(source.open(QIODevice::WriteOnly));
    QCOMPARE(source.write(sample.toUtf8()),qint64(sample.toUtf8().size()));
    source.close();
    for (const QString &path : {"audit","ledger","sessions"})
        QVERIFY(QDir().mkdir(temp.filePath(path)));
    if (tasks)
        for (const QString &path : {"tasks","tasksB","sessionsB"})
            QVERIFY(QDir().mkdir(temp.filePath(path)));
    if (tasks) {
        QVERIFY(QDir().mkdir(temp.filePath("projects")));
        const auto registerProject = [&](const QString &parent) {
            const auto path = temp.filePath(parent+"/Quarter");
            if (!QDir().mkpath(path))
                return QString{};
            QProcess cli;
            cli.start(exe("mw_project"),{"register",temp.filePath("projects"),path});
            if (!cli.waitForFinished(6000) || cli.exitCode())
                return QString{};
            const auto result = JsonValue::parse(cli.readAllStandardOutput());
            const auto *data = std::get_if<JsonValue>(&result);
            return data ? string(*data,"id") : QString{};
        };
        scope = registerProject("a");
        scopeB = registerProject("b");
        QVERIFY(id(scope) && id(scopeB) && scope != scopeB);
    }
    Endpoint endpoint;
    QVERIFY(endpoint.listen(QHostAddress::LocalHost));
    const auto model = live ? "deepseek-v4-flash" : "fixture-model";
    const auto provider = config(temp,"adapter","config",object({
        {"connection",str("f04route")},{"revision",str("r1")},{"model",str(model)},
        {"share",object({{"scope",str(scope)},{"manager",str("manager")},{"coordinator",str("agent")}})}}));
    const auto route = object({
        {"endpoint",str(live ? QStringLiteral("https://api.deepseek.com/chat/completions") :
            QStringLiteral("http://127.0.0.1:%1/chat/completions").arg(endpoint.serverPort()))},
        {"caller",str("model")},{"scope",str(scope)},{"revision",str("r1")},{"protocol",str("chat-completions")},
        {"model",str(model)},{"credentialEnv",str(live ? "MW_MODEL_SECRET_DEEPSEEK" : "")},
        {"fixture",JsonValue(!live)},{"openCodeGo",JsonValue(false)},{"plan",JsonValue(true)},{"share",JsonValue(true)},
        {"maxOutput",JsonValue::fromInteger(256)},{"timeoutMs",JsonValue::fromInteger(15000)},{"idleMs",JsonValue::fromInteger(10000)}});
    const auto gateway = config(temp,"routes","profiles",object({{"f04route",route}}));
    QCOMPARE(provider.size(),3);
    QCOMPARE(gateway.size(),3);

    SteadyClock clock;
    Supervisor supervisor(clock,qEnvironmentVariable("MW_TEST_GUARD"));
    BusController bus(supervisor,clock);
    BusController::Plan plan;
    for (const QString &slot : {"desktop","chat","agent","model","manager","approval","gateway","snapshot","audit","ledger","store"})
        plan[slot].scope = scope;
    plan["other"].scope="personal";
    auto bind = [&](const QString &from,const QString &alias,const QString &to,const QString &service) {
        plan[to].provide.insert(service);
        plan[from].bindings.insert(alias,Binding{service,to,{},std::nullopt,true});
    };
    bind("desktop","chat","chat","ui.view.chat@1");
    bind("chat","surface","desktop","ui.surface@1");
    bind("chat","agent","agent","agent.run@1");
    bind("chat","work","agent",controlService);
    bind("chat","read","store","session.read@1");
    bind("agent","read","store","session.read@1");
    bind("agent","write","store","session.write@1");
    bind("agent","actions","manager",dispatchService);
    bind("agent","plan","model",planService);
    bind("manager","resume","model",resumeService);
    bind("manager","approval","approval",approvalService);
    bind("manager","snapshot","snapshot","tool.snapshot@1");
    bind("manager","audit","audit",auditService);
    bind("manager","ledger","ledger",ledgerService);
    bind("model","transport","gateway",planTransport);
    plan["gateway"].provide.insert("model.sse@1");
    bind("desktop","forged","model",resumeService);
    bind("other","foreign","model",planService);
    if (tasks) {
        for (const QString slot : {"desktopB","chatB","tasksB","storeB"})
            plan[slot].scope = scopeB;
        plan["tasks"].scope = scope;
        plan["chat"].subscribe.insert("system.offline");
        plan["chatB"].subscribe.insert("system.offline");
        bind("chat","manage","store","session.manage@1");
        bind("chat","taskControl","agent",mw::task::controlService);
        bind("chat","taskRead","tasks",mw::task::readService);
        bind("agent","taskRead","tasks",mw::task::readService);
        bind("agent","taskWrite","tasks",mw::task::storeService);
        bind("desktopB","chat","chatB","ui.view.chat@1");
        bind("chatB","surface","desktopB","ui.surface@1");
        bind("chatB","read","storeB","session.read@1");
        bind("chatB","taskRead","tasksB",mw::task::readService);
        plan["tasksB"].provide.insert(mw::task::storeService);
        plan["storeB"].provide.insert("session.write@1");
        bind("desktopB","foreign","chat","ui.view.chat@1");
    }

    Desktop desktop, rebuilt, desktopB;
    Caller other;
    mw::approval::ActionApproval approval(scope,"manager",true,true);
    const auto control = [](const JsonValue &) { return true; };
    const auto close = [](int) {};
    PluginHost desktopHost(desktop,{{"ui.surface@1"},{"chat","forged"},{},{}},control,close);
    PluginHost rebuiltHost(rebuilt,{{"ui.surface@1"},{"chat","forged"},{},{}},control,close);
    PluginHost desktopBHost(desktopB,{{"ui.surface@1"},{"chat","foreign"},{},{}},control,close);
    PluginHost foreign(other,{{},{"foreign"},{},{}},control,close);
    PluginHost approvalHost(approval,{{approvalService},{},{},{}},control,close);
    connect(&bus,&BusController::connectionPrepared,this,[&](const QString &id,const JsonValue &message) {
        if (id == "desktop")
            QVERIFY(ok(desktopHost.acceptControl(message)));
        else if (id == "rebuilt")
            QVERIFY(ok(rebuiltHost.acceptControl(message)));
        else if (id == "desktopB")
            QVERIFY(ok(desktopBHost.acceptControl(message)));
        else if (id == "approval")
            QVERIFY(ok(approvalHost.acceptControl(message)));
        else if (id == "other")
            QVERIFY(ok(foreign.acceptControl(message)));
        else if (id == "model" || id == "agent" || id == "manager" || id == "chat" || id == "chatB")
            QVERIFY(ok(supervisor.send(id,message)));
    });
    bus.setDemandProgram("gateway",exe("mw_sse_gateway"),gateway,{"stream"},
                        live ? QSet<QString>{"MW_MODEL_SECRET_DEEPSEEK"} : QSet<QString>{});
    bus.setDemandProgram("store",exe(tasks ? "mw_storage_context" : "mw_storage_session"),
                         {"--storage-root="+temp.filePath("sessions")},{"stream"});
    if (tasks) {
        plan["store"].provide.unite({"session.context@1","session.manage@1"});
        bus.setDemandProgram("tasks",exe("mw_storage_task"),
                             {"--root="+temp.filePath("tasks"),"--workspace="+scope,"--writer=agent","--reader=chat"});
        bus.setDemandProgram("tasksB",exe("mw_storage_task"),
                             {"--root="+temp.filePath("tasksB"),"--workspace="+scopeB,"--writer=agentB","--reader=chatB"});
        bus.setDemandProgram("storeB",exe("mw_storage_session"),{"--storage-root="+temp.filePath("sessionsB")});
    }
    bus.setDemandProgram("snapshot",exe("mw_tool_snapshot"),{"--workspace="+scope,"--manager=manager",
                         "--resource=quarter","--digest="+sha,"--file="+source.fileName()},{"stream"});
    for (const QString kind : {"ledger","audit"})
        bus.setDemandProgram(kind,exe("mw_action_journal"),{"--workspace="+scope,"--manager=manager",
                             "--kind="+kind,"--root="+temp.filePath(kind)},{"stream"});
    const QSet<QString> features = tasks ? QSet<QString>{"stream","events"} : QSet<QString>{"stream"};
    QVERIFY(ok(bus.start(exe("mw_system_bus"),tasks ? "f06-test" : "f04-test",1,features,plan,1)));
    QTRY_VERIFY(bus.active());
    const auto start = [&](const QString &slot,const QString &binary,const QStringList &args) {
        QVERIFY(ok(supervisor.start(slot,Supervisor::Role::Plugin,exe(binary),args)));
        QVERIFY(ok(bus.admit(slot,slot,features)));
    };
    QSignalSpy online(&bus,&BusController::online);
    connect(&bus,&BusController::online,this,[](const QString &slot) { qInfo() << "F04 online" << slot; });
    const QStringList managerArgs{"--workspace="+scope,"--client=agent","--resource=quarter",
          "--revision=r1","--digest="+sha,changedRoute ? "--connection=otherroute" : "--connection=f04route",
          "--route-revision=r1"};
    start("model","mw_model_openai_chat",provider);
    start("manager","mw_tool_action",managerArgs);
    QStringList agentArgs{"--workspace="+scope,"--client=chat","--resource=quarter","--digest="+sha};
    QStringList chatArgs{"--workspace="+scope,"--session=main","--work=on","--timeout-ms=80000"};
    if (tasks) {
        agentArgs << "--tasks=on" << "--task-read=on";
        chatArgs << "--tasks=on" << "--manage=on" << "--model=Fixture";
        start("chatB","mw_ui_chat",{"--workspace="+scopeB,"--session=main","--work=on","--tasks=on","--model=Fixture"});
        QVERIFY(ok(bus.admit("desktopB","desktopB",features)));
    }
    start("agent","mw_agent_work",agentArgs);
    start("chat","mw_ui_chat",chatArgs);
    for (const QString slot : {"desktop","approval","other"})
        QVERIFY(ok(bus.admit(slot,slot,features)));
    QTRY_VERIFY_WITH_TIMEOUT(online.size()>=(tasks ? 9 : 7),15000);

    const auto rpc = [&](Context &context,const QString &alias,const QString &method,const JsonValue &args,
                         std::optional<ErrorCode> expected = {},bool *viewChanging = nullptr) {
        std::optional<Result<JsonValue>> out;
        auto handle = context.call(alias,method,args,[&out](Result<JsonValue> value) { out = std::move(value); },10000);
        QVERIFY(std::holds_alternative<Request>(handle));
        QTRY_VERIFY_WITH_TIMEOUT(out.has_value(),11000);
        if (expected) {
            const auto *error = std::get_if<Error>(&*out);
            QVERIFY(error);
            QCOMPARE(error->code,*expected);
        } else {
            if (const auto *error = std::get_if<Error>(&*out)) {
                if (viewChanging && (error->message == "Chat view is inactive" || error->message == "Chat view is changing")) {
                    *viewChanging = true;
                    return;
                }
                qInfo() << "Work RPC failed" << alias << method << string(args,"action") << errorCodeName(error->code) << error->message;
            }
            QVERIFY(std::holds_alternative<JsonValue>(*out));
        }
    };
    const auto press = [&](const QString &action,const QString &text) {
        rpc(*desktop.context,"chat","action",object({{"viewId",str(desktop.view)},{"action",str(action)},
                                                    {"values",object({{"message",str(text)}})}}));
    };
    const auto approve = [&](bool allowed) {
        QVERIFY(prompt());
        auto *button = prompt()->findChild<QPushButton *>(allowed ? "approveAction" : "denyAction");
        QVERIFY(button);
        QTest::mouseClick(button,Qt::LeftButton);
    };
    const auto startTurn = [&](const QString &suffix) { press("send",question+suffix); };
    const auto ready = [&] {
        return desktop.labels.value("localSnapshot").contains(QString::fromUtf8(u8"2  收入,120"));
    };
    const auto done = [&] { return desktop.labels.value("status").contains(QString::fromUtf8(u8"已保存")); };
    const auto ledgerPath = temp.filePath("sessions/v1/"+scope+"/main.jsonl");
    const auto terminals = [&] {
        QFile log(ledgerPath);
        QList<QString> phases;
        if (log.open(QIODevice::ReadOnly))
            while (!log.atEnd()) {
                const auto decoded = JsonValue::parse(log.readLine());
                if (const auto *value = std::get_if<JsonValue>(&decoded); value && string(*value,"kind") != "user")
                    phases.append(string(*value,"kind"));
            }
        return phases;
    };

    rpc(*desktop.context,"chat","open",object());
    rpc(*desktop.context,"forged","resume",object(),ErrorCode::Denied);
    rpc(*other.context,"foreign","step",object(),ErrorCode::Denied);
    if (tasks) {
        auto *active = &desktop;
        const auto pressView = [&](Desktop &host,const QString &action,const QString &text = {},
                                   std::optional<ErrorCode> expected = {},const QString &oldView = {}) {
            for (int attempt = 0; attempt < 5; ++attempt) {
                if (oldView.isEmpty())
                    QTRY_VERIFY(!host.view.isEmpty());
                bool changing = false;
                rpc(*host.context,"chat","action",object({{"viewId",str(oldView.isEmpty() ? host.view : oldView)},
                    {"action",str(action)},{"values",object({{"message",str(text)}})}}),expected,&changing);
                if (!changing)
                    return;
                QTest::qWait(30);
            }
            QFAIL("The active chat view did not settle");
        };
        const auto details = [&](const QString &text) { return active->labels.value("taskDetail").contains(text); };
        const auto button = [&](const QString &prefix) {
            for (const auto &key : active->labels.keys())
                if (key.startsWith(prefix) && key.size() > prefix.size())
                    return key;
            return QString{};
        };
        const auto visible = [&](Desktop &host,const QString &id) { return host.labels.contains(id) && !host.view.isEmpty(); };
        const auto tasksPage = [&] {
            pressView(*active,"taskOpen");
            QTRY_VERIFY(visible(*active,"taskList"));
        };
        const auto back = [&] {
            pressView(*active,"taskBack");
            QTRY_VERIFY(visible(*active,"status"));
        };
        const auto seed = [&](const QString &suffix) {
            endpoint.mode = Endpoint::Prose;
            pressView(*active,"send",question+suffix);
            QTRY_VERIFY_WITH_TIMEOUT(active->labels.value("status").contains(QString::fromUtf8(u8"已保存")),10000);
            QTRY_VERIFY(active->labels.value("history").contains(suffix));
        };
        seed("V03-first");
        tasksPage();
        endpoint.mode = Endpoint::Task;
        pressView(*active,"taskStart");
        QTRY_VERIFY2_WITH_TIMEOUT(prompt(),qPrintable(active->labels.value("taskDetail")),10000);
        QTRY_VERIFY(details(QString::fromUtf8(u8"等待读取审批")));
        QTRY_VERIFY(details(QString::fromUtf8(u8"已确认 1/2")));
        const auto taskText = active->labels.value("taskList");
        const auto firstId = QRegularExpression("task[a-f0-9]{32}").match(taskText).captured();
        QVERIFY(id(firstId));
        const auto oldView = active->view;
        const auto oldStop = button("taskStop");
        QVERIFY(!oldStop.isEmpty());
        pressView(*active,"taskStart");
        QCOMPARE(endpoint.bodies.size(),3);
        pressView(*active,"closeChat");
        QTRY_VERIFY(active->view.isEmpty());
        QVERIFY(prompt());
        approve(true);
        QTRY_VERIFY(!prompt());

        rpc(*desktopB.context,"foreign","open",object(),ErrorCode::Denied);
        rpc(*desktopB.context,"chat","open",object());
        pressView(desktopB,"taskOpen");
        QTRY_VERIFY(visible(desktopB,"taskList"));
        QTRY_VERIFY(desktopB.labels.value("taskList").contains(QString::fromUtf8(u8"暂无任务")));
        QVERIFY(!desktopB.labels.value("taskList").contains(firstId));
        QVERIFY(desktopB.labels.value("taskSession").endsWith("main"));
        QSignalSpy revoked(&bus,&BusController::revoked);
        QVERIFY(ok(bus.revoke("desktop")));
        QTRY_VERIFY(!revoked.isEmpty());
        QVERIFY(ok(bus.admit("rebuilt","desktop",features)));
        QTRY_COMPARE(rebuiltHost.state(),PluginHost::State::Online);
        active = &rebuilt;
        rpc(*active->context,"chat","open",object());
        tasksPage();
        QTRY_VERIFY(details(QString::fromUtf8(u8"已确认 2/2")));
        QCOMPARE(endpoint.bodies.size(),3);
        pressView(*active,oldStop,{},ErrorCode::Conflict,oldView);
        pressView(*active,"taskStart");
        QCOMPARE(endpoint.bodies.size(),3);
        pressView(*active,"taskEvidencePage");
        QTRY_VERIFY(active->labels.value("taskEvidence").contains(QString::fromUtf8(u8"本地读取")));
        QTRY_VERIFY(active->labels.value("taskStatus").contains(QString::fromUtf8(u8"任务已受理")));
        QVERIFY(active->labels.value("taskEvidence").contains(QString::fromUtf8(u8"本地读取")));
        QVERIFY(!active->labels.value("taskEvidence").contains("F04_PRIVATE_UNSELECTED"));
        back();
        QTRY_VERIFY(active->labels.value("history").contains(firstId));
        pressView(*active,"fork","branch 4");
        QTRY_VERIFY(active->labels.value("sessionName").endsWith("/ branch"));
        QTRY_VERIFY(active->labels.value("history").contains(firstId));
        tasksPage();
        QTRY_VERIFY(active->labels.value("taskList").contains(QString::fromUtf8(u8"暂无任务")));
        const auto branchView = active->view;
        pressView(*active,oldStop,{},ErrorCode::Conflict,branchView);
        back();
        pressView(*active,"selectSession","secondary");
        QTRY_VERIFY(active->labels.value("sessionName").endsWith("/ secondary"));
        seed("V03-stop");
        tasksPage();
        endpoint.mode = Endpoint::Task;
        pressView(*active,"taskStart");
        QTRY_VERIFY(prompt());
        QTRY_VERIFY(details(QString::fromUtf8(u8"等待读取审批")));
        pressView(*active,button("taskStop"));
        QTRY_VERIFY(!prompt());
        QTRY_VERIFY(details(QString::fromUtf8(u8"已取消")) || details(QString::fromUtf8(u8"待核对")));
        if (details(QString::fromUtf8(u8"待核对"))) {
            QTRY_VERIFY(!button("taskResume").isEmpty());
            pressView(*active,button("taskResume"));
            QTRY_VERIFY(details(QString::fromUtf8(u8"已取消")));
        }
        QCOMPARE(endpoint.bodies.size(),6);

        back();
        seed("V03-restart");
        tasksPage();
        endpoint.mode = Endpoint::Task;
        pressView(*active,"taskStart");
        QTRY_VERIFY(prompt());
        QTRY_VERIFY(details(QString::fromUtf8(u8"等待读取审批")));
        const auto n = endpoint.bodies.size();
        const auto peers = QStringList{"agent","chat","chatB","manager","model"};
        QVERIFY(ok(bus.stop()));
        for (const auto &slot : peers)
            supervisor.terminate(slot);
        const auto peersStopped = [&] {
            return std::none_of(peers.cbegin(),peers.cend(),[&](const auto &slot) { return supervisor.contains(slot); });
        };
        QTRY_VERIFY_WITH_TIMEOUT(peersStopped() && !supervisor.contains("system.bus") && bus.demandSlots().isEmpty(),15000);
        QTRY_VERIFY(!prompt());
        QTRY_VERIFY(rebuiltHost.state() != PluginHost::State::Online && approvalHost.state() != PluginHost::State::Online);
        online.clear();
        QVERIFY(ok(bus.start(exe("mw_system_bus"),"f06-test",2,features,plan,1)));
        QTRY_VERIFY(bus.active());
        QVERIFY(ok(bus.admit("rebuilt","desktop",features)));
        QVERIFY(ok(bus.admit("approval","approval",features)));
        start("model","mw_model_openai_chat",provider);
        start("manager","mw_tool_action",managerArgs);
        start("agent","mw_agent_work",agentArgs);
        start("chat","mw_ui_chat",chatArgs);
        QTRY_COMPARE(rebuiltHost.state(),PluginHost::State::Online);
        const auto chatOnline = [&] {
            return std::any_of(online.cbegin(),online.cend(),[](const auto &event) { return event.at(0).toString() == "chat"; });
        };
        QTRY_VERIFY(chatOnline());
        rpc(*active->context,"chat","open",object());
        QTRY_VERIFY(visible(*active,"sessionName"));
        pressView(*active,"selectSession","secondary");
        QTRY_VERIFY(active->labels.value("sessionName").endsWith("/ secondary"));
        tasksPage();
        QTRY_VERIFY(!prompt());
        QTRY_VERIFY(details(QString::fromUtf8(u8"待核对")));
        QTRY_VERIFY(!button("taskResume").isEmpty());
        pressView(*active,button("taskResume"));
        QTRY_VERIFY(details(QString::fromUtf8(u8"已暂停")));
        QCOMPARE(endpoint.bodies.size(),n);
        endpoint.mode = Endpoint::CompleteTask;
        QTRY_VERIFY(!button("taskResume").isEmpty());
        pressView(*active,button("taskResume"));
        QTRY_VERIFY(details(QString::fromUtf8(u8"已确认 2/2")));
        QCOMPARE(endpoint.bodies.size(),n+1);
        QVERIFY(std::get<QByteArray>(endpoint.bodies.back().toJson()).contains("using this prior plan"));
        QVERIFY(!prompt());

        back();
        pressView(*active,"selectSession","main");
        QTRY_VERIFY(active->labels.value("sessionName").endsWith("/ main"));
        seed("V03-model-cancel");
        tasksPage();
        endpoint.mode = Endpoint::Hold;
        pressView(*active,"taskStart");
        QTRY_COMPARE(endpoint.held,1);
        QTRY_VERIFY(details(QString::fromUtf8(u8"模型请求")));
        pressView(*active,button("taskStop"));
        QTRY_VERIFY(details(QString::fromUtf8(u8"待核对")));
        QTRY_COMPARE_WITH_TIMEOUT(endpoint.held,0,3000);
        QVERIFY(button("taskResume").isEmpty());
        QVERIFY(!prompt());

        QFile raw(temp.filePath("sessions/v1/"+scope+"/main.jsonl"));
        QVERIFY(raw.open(QIODevice::ReadOnly));
        const auto data = raw.readAll();
        QCOMPARE(data.count(firstId.toUtf8()),1);
        QVERIFY(!data.contains("F04_PRIVATE_UNSELECTED"));
        const auto audit = QDir(temp.filePath("audit/v1/"+scope)).entryList({"*.jsonl"},QDir::Files);
        int completedReads = 0;
        for (const auto &path : audit) {
            QFile record(temp.filePath("audit/v1/"+scope+"/"+path));
            QVERIFY(record.open(QIODevice::ReadOnly));
            while (!record.atEnd()) {
                const auto decoded = JsonValue::parse(record.readLine());
                const auto *row = std::get_if<JsonValue>(&decoded);
                QVERIFY(row);
                completedReads += string(*row,"operationId") == "completed";
            }
        }
        QCOMPARE(completedReads,1);
        for (const auto &body : endpoint.bodies) {
            const auto bytes = std::get<QByteArray>(body.toJson());
            QVERIFY(!bytes.contains("F04_PRIVATE_UNSELECTED") && !bytes.contains("120"));
        }
        QVERIFY(ok(bus.stop()));
        for (const QString slot : {"chat","agent","model","manager"})
            QVERIFY(ok(supervisor.stop(slot)));
        QTRY_VERIFY_WITH_TIMEOUT(!supervisor.contains("system.bus") && !supervisor.contains("tasks") &&
                                 !supervisor.contains("tasksB") && !supervisor.contains("agent"),15000);
        qInfo() << "F06 V03 two same-name projects, three sessions, close and rebuild, branch-only reference,"
                   " stop propagation, restart verification, one task receipt and one read";
        return;
    }
    for (int round=0; round<(live ? 2 : 1); ++round) {
        startTurn(QString::number(round));
        QTRY_VERIFY_WITH_TIMEOUT(prompt(),18000);
        auto *details = prompt()->findChild<QLabel *>("actionApprovalDetails");
        QVERIFY(details && details->text().contains(sha));
        QVERIFY(!details->text().contains("F04_PRIVATE_UNSELECTED"));
        if (!live) {
            QCOMPARE(endpoint.bodies.size(),1);
            const auto first = std::get<QByteArray>(endpoint.bodies.front().toJson());
            QVERIFY(first.contains("readSnapshot") && first.contains("quarter"));
            QVERIFY(!first.contains(sha.toLatin1()) && !first.contains("120") && !first.contains("F04_PRIVATE_UNSELECTED"));
        }
        approve(true);
        QTRY_VERIFY_WITH_TIMEOUT(ready(),15000);
        press("shareLine","2");
        QTRY_VERIFY(prompt());
        details = prompt()->findChild<QLabel *>("actionApprovalDetails");
        QVERIFY(details && details->text().contains(changedRoute ? "otherroute" : "f04route") && details->text().contains("call"));
        QVERIFY(details->text().contains(QString::fromUtf8(u8"收入,120")) && !details->text().contains("F04_PRIVATE_UNSELECTED"));
        approve(true);
        if (changedRoute) {
            QTRY_VERIFY(desktop.labels.value("status").contains("UNKNOWN_OUTCOME"));
            QCOMPARE(endpoint.bodies.size(),1);
            QVERIFY(ready());
            qInfo() << "F04 changed destination kept the approved row local";
            break;
        }
        QTRY_VERIFY_WITH_TIMEOUT(done(),20000);
        QVERIFY(desktop.labels.value("answer").contains("120"));
        QVERIFY(desktop.labels.value("answer").contains(QString::fromUtf8(u8"第 2 行")));
        QVERIFY(ready());
        qInfo() << "F04 approved read and single-line resume" << (live ? "DeepSeek" : "loopback") << round + 1;
    }
    if (!live && !changedRoute) {
        QCOMPARE(endpoint.bodies.size(),2);
        const auto &second = endpoint.bodies.back();
        const auto &messages = *field(second,"messages")->array();
        QCOMPARE(messages.size(),size_t(3));
        const auto &tool = field(messages.at(1),"tool_calls")->array()->front();
        QCOMPARE(string(tool,"id"),QString("call-quarter"));
        QCOMPARE(string(messages.back(),"tool_call_id"),string(tool,"id"));
        QCOMPARE(string(messages.back(),"content"),*mw::share::linePayload(2,QString::fromUtf8(u8"收入,120")));
        QVERIFY(!field(second,"tools"));
        QVERIFY(!std::get<QByteArray>(second.toJson()).contains("F04_PRIVATE_UNSELECTED"));

        startTurn("deny-read");
        QTRY_VERIFY(prompt());
        approve(false);
        // The preceding turn can still display both "saved" and its local preview.
        QTRY_VERIFY(done() && !ready() && desktop.labels.value("history").contains("deny-read"));
        QCOMPARE(endpoint.bodies.size(),3);
        startTurn("deny-send");
        QTRY_VERIFY(prompt());
        approve(true);
        QTRY_VERIFY(ready());
        press("shareLine","2");
        QTRY_VERIFY(prompt());
        approve(false);
        QTRY_VERIFY(done());
        QVERIFY(ready());
        QCOMPARE(endpoint.bodies.size(),4);

        endpoint.mode = Endpoint::Truncated;
        startTurn("truncated");
        QTRY_VERIFY(desktop.labels.value("status").contains("PROTOCOL"));
        QVERIFY(!prompt() && !ready());
        QCOMPARE(endpoint.bodies.size(),5);
        const auto following = std::get<QByteArray>(endpoint.bodies.back().toJson());
        QVERIFY(!following.contains("F04_PRIVATE_UNSELECTED") && !following.contains("120") && !following.contains(sha.toLatin1()));
        endpoint.mode = Endpoint::Prose;
        startTurn("prose");
        QTRY_VERIFY(done());
        QVERIFY(!prompt() && !ready());
        QCOMPARE(endpoint.bodies.size(),6);

        endpoint.mode = Endpoint::Loop;
        startTurn("loop");
        QTRY_VERIFY(prompt());
        approve(true);
        QTRY_VERIFY(ready());
        press("shareLine","2");
        QTRY_VERIFY(prompt());
        approve(true);
        QTRY_VERIFY(done());
        QVERIFY(desktop.labels.value("answer").contains(QString::fromUtf8(u8"达到上限")));
        QCOMPARE(endpoint.bodies.size(),8);

        endpoint.mode = Endpoint::Hold;
        startTurn("cancel");
        QTRY_COMPARE(endpoint.held,1);
        press("cancel","");
        QTRY_COMPARE(endpoint.held,0);
        QVERIFY(!prompt() && !ready());
        QTRY_COMPARE(terminals().size(),7);
        QCOMPARE(terminals().back(),QString("cancelled"));

        endpoint.mode = Endpoint::Drop;
        startTurn("drop");
        QTRY_COMPARE(terminals().size(),8);
        QCOMPARE(terminals().back(),QString("failed"));
        QTRY_VERIFY(desktop.labels.value("status").contains("UNAVAILABLE"));
        QVERIFY(!prompt() && !ready());
        QCOMPARE(endpoint.bodies.size(),10);
        endpoint.mode = Endpoint::Normal;
        startTurn("revoke");
        QTRY_VERIFY2(prompt(),qPrintable(desktop.labels.value("status")));
        approve(true);
        QTRY_VERIFY(ready());
        press("shareLine","2");
        QTRY_VERIFY(prompt());
        const auto sent = endpoint.bodies.size();
        auto reconfigured = plan;
        reconfigured["manager"].bindings.remove("resume");
        QSignalSpy synced(&bus,&BusController::catalogSynced);
        QVERIFY(ok(bus.install(reconfigured,2)));
        QTRY_COMPARE(synced.size(),1);
        QTRY_VERIFY(!prompt());
        QCOMPARE(endpoint.bodies.size(),sent);
        QTRY_COMPARE(terminals().size(),9);
        qInfo() << "F04 no resume on refusal, cancellation or revocation; partial/prose/loop covered";
    }
    QVERIFY(source.open(QIODevice::ReadOnly));
    QCOMPARE(hash(source.readAll()),sha);
    const auto stores = QDir(temp.filePath("sessions/v1/"+scope)).entryList({"*.jsonl"},QDir::Files);
    QCOMPARE(stores.size(),1);
    QFile history(temp.filePath("sessions/v1/"+scope+"/"+stores.front()));
    QVERIFY(history.open(QIODevice::ReadOnly));
    QMap<QString,int> terminalByTurn;
    while (!history.atEnd()) {
        const auto decoded = JsonValue::parse(history.readLine());
        const auto *entry = std::get_if<JsonValue>(&decoded);
        QVERIFY(entry);
        const auto text = string(*entry,"text");
        QVERIFY(!text.contains("F04_PRIVATE_UNSELECTED") && !text.contains("120"));
        const auto turn = string(*entry,"turnId");
        if (string(*entry,"kind") == "user") {
            QVERIFY(!terminalByTurn.contains(turn));
            terminalByTurn[turn] = 0;
        } else {
            QVERIFY(terminalByTurn.contains(turn));
            ++terminalByTurn[turn];
        }
    }
    for (const auto count : terminalByTurn)
        QCOMPARE(count,1);
    QVERIFY(ok(bus.stop()));
    for (const QString slot : {"chat","agent","model","manager"})
        QVERIFY(ok(supervisor.stop(slot)));
    QTRY_VERIFY_WITH_TIMEOUT(!supervisor.contains("manager") && !supervisor.contains("system.bus") &&
                             !supervisor.contains("gateway") && !supervisor.contains("store"),15000);
}

QTEST_MAIN(WorkTest)
#include "verify_work.moc"
