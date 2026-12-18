#include "kernel/bus_controller.h"
#include "plugins/ui/workbench/options.h"
#include "plugins/ui/workbench/quarter.h"
#include "plugins/ui/workbench/preferences.h"
#include "plugins/storage/session/session_log.h"
#include "sdk/plugin_host.h"
#include <QDir>
#include <QFile>
#include <QJsonDocument>
#include <QTemporaryDir>
#include <QtTest>

namespace {
using namespace mw::core;
using namespace mw::kernel;
using namespace mw::sdk;
using namespace mw::workbench;
using mw::storage::session::SessionLog;

const QString project="p-1234567890abcdef1234567890abcdef";
const QString checked="work.read";
const QString workbench="ui.workbench@1";
const QString chat="ui.view.chat@1";
const QString actionList="work.actions@1";
const QString skillRead="work.skills@1";
const QString surface="ui.surface@1";

QString bin(const QString &name)
{
    return QCoreApplication::applicationDirPath()+"/"+name
#ifdef Q_OS_WIN
        +".exe"
#endif
        ;
}
QByteArray encode(const QJsonObject &value) {return QJsonDocument(value).toJson(QJsonDocument::Compact);}
JsonValue json(const QJsonObject &value) {return std::get<JsonValue>(JsonValue::parse(encode(value)));}
QJsonObject result(const Result<QJsonObject> &value)
{
    if (auto error=std::get_if<Error>(&value))
        return {{"error",errorCodeName(error->code)}};
    return std::get<QJsonObject>(value);
}
bool write(const QString &path,const QByteArray &bytes)
{
    QFile file(path);
    return file.open(QIODevice::WriteOnly) && file.write(bytes)==bytes.size();
}

QJsonObject entry(const QString &id,const QString &kind,const QString &target,const QString &permission=checked,
                  const QJsonArray &services={})
{
    return {{"id",id},{"kind",kind},{"target",target},{"title",QString::fromUtf8(u8"项目校核")},
        {"summary",QString::fromUtf8(u8"查看工作区已批准的内容。")},{"permission",permission},{"requires",services}};
}

struct Fixture {
    QTemporaryDir temp{QDir::current().filePath("workbench-XXXXXX")};
    QString state=temp.path()+"/state", registry=temp.path()+"/registry";
    QString packages=temp.path()+"/packages", storage=temp.path()+"/sessions", config=temp.path()+"/options.json";
    QString root=temp.path()+"/"+QString::fromUtf8(u8"季度报告资料").repeated(9)+"/"+
        QString::fromUtf8(u8"中文路径版本").repeated(10);
    QString current, next;
    const QString topic="demo.change";
    bool valid=false;

    Fixture()
    {
        for (const auto &dir : {state,registry,packages+"/core",packages+"/addon",storage,root})
            if (!QDir().mkpath(dir))
                return;
        if (!write(registry+"/projects.json",encode({{"format",1},{"projects",QJsonObject{{project,root}}}})))
            return;
        SessionLog sessions(storage);
        if (!std::holds_alternative<std::monostate>(sessions.open()) ||
            !std::holds_alternative<QString>(sessions.append("wsA",{"one","op-one","0","turn-one","user","First question"})) ||
            !std::holds_alternative<QString>(sessions.append("wsA",{"two","op-two","0","turn-two","user","Second question"})))
            return;
        sessions.close();
        auto diagnostics=entry("diagnostics","setting","preference");
        diagnostics["setting"]=QJsonObject{{"scope","both"},{"type","boolean"},{"default",false}};
        auto zoom=entry("zoom","setting","preference");
        zoom["setting"]=QJsonObject{{"scope","both"},{"type","integer"},{"min",80},{"max",150},{"default",100}};
        auto model=entry("route","setting","model");
        model["setting"]=QJsonObject{{"scope","both"},{"type","choice"},{"choices",QJsonArray{"local","review"}},
            {"default","local"}};
        auto grant=entry("permission","setting","grant");
        grant["setting"]=QJsonObject{{"scope","workspace"},{"type","boolean"},{"default",false}};
        const QByteArray body="Read only the selected quarter.\n";
        auto skill=entry("help","skill","guide.txt");
        skill["sha256"]=hash(body);
        if (!write(packages+"/addon/guide.txt",body))
            return;
        const auto core=package("core","mw.core",QJsonArray{diagnostics,zoom,model,grant,
            entry("work","page","sessions",checked,{"session.manage@1"}),entry("inspect","action","sessions")});
        const auto addon=package("addon","addon.review",QJsonArray{entry("work","page","capabilities"),
            entry("inspect","action","capabilities"),entry("updates","subscription",topic),skill,
            entry("knowledge","page","knowledge",checked,{"knowledge.source@1"}),
            entry("artifacts","page","artifacts",checked,{"artifact.index@1"})});
        if (core.isEmpty() || addon.isEmpty())
            return;
        const auto index=encode({{"format",1},{"generation",1},{"packages",QJsonArray{core,addon}}});
        const auto replacement=encode({{"format",1},{"generation",2},{"packages",QJsonArray{core}}});
        current=hash(index);
        next=hash(replacement);
        if (!write(packages+"/initial.json",index) || !write(packages+"/reduced.json",replacement))
            return;
        const auto options=encode({{"format",1},{"registry",registry},{"state",state},{"workspace","wsA"},
            {"projectId",project},{"owner","owner"},{"coordinator","planner"},{"catalogIndex","initial.json"},
            {"catalogRoot",packages},{"catalogSha256",current},{"permissions",QJsonArray{checked}},
            {"topics",QJsonArray{topic}},{"bindings",QJsonObject{{"sessions","session.manage@1"},
                {"chat","ui.chat.navigation@1"},{"knowledge","knowledge.source@1"},{"artifacts","artifact.index@1"}}}});
        valid=write(config,options);
    }

    QJsonObject package(const QString &path,const QString &id,const QJsonArray &entries)
    {
        const auto bytes=encode({{"format",1},{"packageId",id},{"version","1.0.0"},{"entries",entries}});
        if (!write(packages+"/"+path+"/contributions.json",bytes))
            return {};
        return {{"id",id},{"version","1.0.0"},{"path",path},{"sha256",hash(bytes)}};
    }
};

struct Client final : Plugin {
    Context *ctx=nullptr;
    QString rendered;
    int revision=0, knowledgeCalls=0, artifactCalls=0;
    bool suppliesSurface=false;
    std::vector<Handle> handles;
    Result<void> activate(Context &context) override
    {
        ctx=&context;
        if (!suppliesSurface)
            return std::monostate{};
        for (const auto &method : {"capabilities","mount","patch","unmount"}) {
            const auto command=QString::fromLatin1(method);
            auto handler=ctx->provide(surface,command,[this,command](InvokeContext &,const JsonValue &params,Responder &reply){
                if (command=="capabilities") {
                    reply.result(json({{"components",QJsonArray{"column@1","label@1","input@1","button@1"}}}));
                } else if (command=="unmount") {
                    rendered.clear();
                    reply.result(json({}));
                } else {
                    const auto raw=params.toJson();
                    if (auto data=std::get_if<QByteArray>(&raw))
                        rendered=QString::fromUtf8(*data);
                    revision=command=="mount" ? 1 : revision+1;
                    reply.result(json({{"revision",QString::number(revision)}}));
                }
            });
            if (auto error=std::get_if<Error>(&handler))
                return *error;
            handles.push_back(std::get<Handle>(std::move(handler)));
        }
        auto knowledge=ctx->provide("knowledge.source@1","find",[this](InvokeContext &invoke,const JsonValue &,Responder &reply) {
            if (invoke.caller!="bench" || invoke.scope!="wsA") {
                reply.error(ErrorCode::Denied,"Knowledge fixture identity mismatch");
                return;
            }
            ++knowledgeCalls;
            reply.result(json({{"matches",QJsonArray{QJsonObject{{"excerpt","Reviewed growth"},
                {"ref",QJsonObject{{"id","quarter-source"}}}}}}}));
        });
        auto artifacts=ctx->provide("artifact.index@1","list",[this](InvokeContext &invoke,const JsonValue &params,Responder &reply) {
            const auto raw=std::get<QByteArray>(params.toJson());
            const auto args=QJsonDocument::fromJson(raw).object();
            if (invoke.caller!="bench" || invoke.scope!="wsA" || args["projectId"]!=project) {
                reply.error(ErrorCode::Denied,"Artifact fixture identity mismatch");
                return;
            }
            ++artifactCalls;
            reply.result(json({{"items",QJsonArray{QJsonObject{{"name","quarter.xlsx"},{"sha256",QString(64,'3')}}}}}));
        });
        if (auto error=std::get_if<Error>(&knowledge))
            return *error;
        if (auto error=std::get_if<Error>(&artifacts))
            return *error;
        handles.push_back(std::get<Handle>(std::move(knowledge)));
        handles.push_back(std::get<Handle>(std::move(artifacts)));
        return std::monostate{};
    }
    void deactivate(StopReason) override {handles.clear();ctx=nullptr;}
};

struct Rig {
    Fixture fixture;
    SteadyClock clock;
    Supervisor supervisor{clock,qEnvironmentVariable("MW_TEST_GUARD")};
    BusController bus{supervisor,clock};
    Client owner,planner,desktop;
    PluginHost ownerHost{owner,{{},{"work"},{},{}},[](const JsonValue &){return true;},[](int){}};
    PluginHost plannerHost{planner,{{},{"actions","skills","forged"},{},{}},[](const JsonValue &){return true;},[](int){}};
    PluginHost desktopHost{desktop,{{surface,"knowledge.source@1","artifact.index@1"},{"view"},{},{}},[](const JsonValue &){return true;},[](int){}};

    void start()
    {
        QVERIFY(fixture.valid);
        desktop.suppliesSurface=true;
        BusController::Plan plan;
        for (const auto *slot : {"owner","planner","desk","bench","chat","store"})
            plan[slot].scope="wsA";
        plan["bench"].provide={workbench,actionList,skillRead};
        plan["chat"].provide={chat,"ui.chat.navigation@1"};
        plan["store"].provide={"session.manage@1","session.read@1","session.write@1","session.context@1"};
        plan["desk"].provide={surface,"knowledge.source@1","artifact.index@1"};
        plan["bench"].subscribe={fixture.topic};
        auto bind=[&](const QString &from,const QString &alias,const QString &target,const QString &service) {
            plan[from].bindings.insert(alias,Binding{service,target,{},std::nullopt,true});
        };
        bind("owner","work","bench",workbench);
        bind("planner","actions","bench",actionList);
        bind("planner","skills","bench",skillRead);
        bind("planner","forged","bench",workbench);
        bind("desk","view","chat",chat);
        bind("bench","chat","chat","ui.chat.navigation@1");
        bind("bench","sessions","store","session.manage@1");
        bind("bench","knowledge","desk","knowledge.source@1");
        bind("bench","artifacts","desk","artifact.index@1");
        bind("chat","surface","desk",surface);
        bind("chat","read","store","session.read@1");
        bind("chat","manage","store","session.manage@1");
        connectHost("owner",ownerHost);
        connectHost("planner",plannerHost);
        connectHost("desk",desktopHost);
        QObject::connect(&bus,&BusController::connectionPrepared,&bus,[this](const QString &name,const JsonValue &control){
            if (name=="bench" || name=="chat" || name=="store")
                QVERIFY(std::holds_alternative<std::monostate>(supervisor.send(name,control)));
        });
        QObject::connect(&bus,&BusController::online,&bus,[](const QString &name){qInfo()<<"Online"<<name;});
        QObject::connect(&supervisor,&Supervisor::failed,&bus,[](const QString &name,const QString &code,const QString &reason){qInfo()<<name<<code<<reason;});
        QVERIFY(std::holds_alternative<std::monostate>(bus.start(bin("mw_system_bus"),"workbench-test",1,{"events"},plan,1)));
        QTRY_VERIFY(bus.active());
        for (const auto *slot : {"owner","planner","desk"})
            QVERIFY(std::holds_alternative<std::monostate>(bus.admit(slot,slot,{"events"})));
        QTRY_VERIFY(owner.ctx && planner.ctx && desktop.ctx);
        for (const auto &row : QVector<QPair<QString,QStringList>>{
            {"store",{"mw_storage_context","--storage-root="+fixture.storage}},
            {"chat",{"mw_ui_chat","--workspace=wsA","--session=one","--manage=on","--navigator=bench"}},
            {"bench",{"mw_ui_workbench",fixture.config}}}) {
            const auto args=row.second;
            QVERIFY(std::holds_alternative<std::monostate>(supervisor.start(row.first,Supervisor::Role::Plugin,
                    bin(args.first()),args.mid(1))));
            QVERIFY(std::holds_alternative<std::monostate>(bus.admit(row.first,row.first,{"events"})));
        }
    }

    void connectHost(const QString &name,PluginHost &host)
    {
        QObject::connect(&bus,&BusController::connectionPrepared,&host,[name,&host](const QString &instance,const JsonValue &content){
            if (instance==name)
                QVERIFY(std::holds_alternative<std::monostate>(host.acceptControl(content)));
        });
    }

    QJsonObject ask(Client &peer,const QString &alias,const QString &method,const QJsonObject &args={})
    {
        if (!peer.ctx)
            return {};
        auto delivered=std::make_shared<std::optional<QJsonObject>>();
        auto ticket=peer.ctx->call(alias,method,json(args),[delivered](Result<JsonValue> reply){
            if (auto failure=std::get_if<Error>(&reply))
                *delivered=QJsonObject{{"error",errorCodeName(failure->code)}};
            else {
                const auto raw=std::get<QByteArray>(std::get<JsonValue>(reply).toJson());
                *delivered=QJsonDocument::fromJson(raw).object();
            }
        },6500);
        if (auto failure=std::get_if<Error>(&ticket))
            return {{"error",errorCodeName(failure->code)}};
        QElapsedTimer deadline;
        deadline.start();
        while (!*delivered && deadline.elapsed()<7000)
            QTest::qWait(10);
        return delivered->value_or(QJsonObject{});
    }
};

class WorkbenchTest : public QObject {
    Q_OBJECT
private slots:
    void quarterBasis()
    {
        QJsonObject result{{"gross",300},{"net",280},{"returns",20},{"unit",u8"万元"},
            {"selectionRequired",true},{"sources",QJsonArray{QJsonObject{},
                QJsonObject{{"sheet",u8"财务"},{"cell","B3"}},QJsonObject{}}}};
        const auto question=quarterQuestion(result,"B3");
        for (const auto text : {u8"300万元",u8"280万元",u8"20万元",u8"财务!B3",u8"总额还是净额？"})
            QVERIFY(question.contains(QString::fromUtf8(text)));
        QVERIFY(quarterQuestion(result,"B4").isEmpty());
        result["net"]=300;
        QVERIFY(quarterQuestion(result,"B3").isEmpty());
        result["net"]=280;
        result["basis"]="gross";
        QVERIFY(quarterQuestion(result,"B3").isEmpty());
    }
    void settingsAndCatalog()
    {
        Fixture f;
        QVERIFY(f.valid);
        const auto loaded=Options::read(f.config);
        QVERIFY(std::holds_alternative<Options>(loaded));
        const auto &setup=std::get<Options>(loaded);
        auto access=setup.declared();
        QCOMPARE(setup.catalog.project("page",access).size(),4);
        const auto actions=setup.catalog.project("action",access);
        QCOMPARE(actions.size(),2);
        QCOMPARE(actions[0].toObject()["title"],actions[1].toObject()["title"]);
        QVERIFY(actions[0].toObject()["key"]!=actions[1].toObject()["key"]);
        QVERIFY(!actions[1].toObject().contains("body"));
        const auto skill=result(setup.catalog.skill("addon.review/help",access));
        QVERIFY(skill["body"].toString().contains("selected quarter"));
        QVERIFY(write(f.packages+"/addon/guide.txt","Modified help"));
        QCOMPARE(result(setup.catalog.skill("addon.review/help",access))["error"].toString(),QString("CONFLICT"));
        const auto projectResult=result(Recent{f.registry,f.state}.select(f.root));
        QCOMPARE(projectResult["projectId"].toString(),project);
        const auto relativeChinesePath=QDir(f.temp.path()).relativeFilePath(f.root);
        QVERIFY(relativeChinesePath.size()>110);
        QVERIFY(relativeChinesePath.contains(QString::fromUtf8(u8"中文路径")));
        QVERIFY(result(Recent{f.registry,f.state}.show())["projects"].toArray().first().toObject()["recent"].toBool());
        QCOMPARE(result(Recent{f.registry,f.state}.select(f.state))["error"].toString(),QString("DENIED"));
        Preferences prefs{f.state,"wsA",setup.catalog,access};
        const QJsonObject badZoom{{"layer","user"},{"key","mw.core/zoom"},{"value",260},{"revision",0}};
        QCOMPARE(result(prefs.plan(badZoom))["error"].toString(),QString("INVALID"));
        QJsonObject user{{"layer","user"},{"key","mw.core/zoom"},{"value",120},{"revision",0}};
        QCOMPARE(result(prefs.apply(user,{}))["revision"].toInt(),1);
        QCOMPARE(result(prefs.apply(user,{}))["error"].toString(),QString("CONFLICT"));
        const QJsonObject scoped{{"layer","workspace"},{"key","mw.core/zoom"},{"value",130},{"revision",0}};
        QCOMPARE(result(prefs.apply(scoped,{}))["revision"].toInt(),1);
        const QJsonObject model{{"layer","workspace"},{"key","mw.core/route"},{"value","review"},{"revision",1}};
        const QJsonObject grant{{"layer","workspace"},{"key","mw.core/permission"},{"value",true},{"revision",1}};
        const auto modelPlan=result(prefs.plan(model)),grantPlan=result(prefs.plan(grant));
        QVERIFY(modelPlan["approvalRequired"].toBool() && grantPlan["approvalRequired"].toBool());
        QVERIFY(modelPlan["proof"]!=grantPlan["proof"]);
        QCOMPARE(result(prefs.apply(grant,modelPlan["proof"].toString()))["error"].toString(),QString("DENIED"));
        QCOMPARE(result(prefs.apply(model,modelPlan["proof"].toString()))["value"].toString(),QString("review"));
        QCOMPARE(result(prefs.apply(grant,grantPlan["proof"].toString()))["error"].toString(),QString("CONFLICT"));
        const auto rows=result(prefs.show())["entries"].toArray();
        for (const auto &item : rows)
            if (item.toObject()["key"]=="mw.core/zoom")
                QCOMPARE(item.toObject()["value"].toInt(),130);
        qInfo()<<"Chinese registered project characters:"<<f.root.size();
    }

    void liveWorkbench()
    {
        Rig r;
        r.start();
        QJsonObject screen;
        QTRY_VERIFY((screen=r.ask(r.owner,"work","state")).contains("pages"));
        QTRY_COMPARE(r.ask(r.owner,"work","state")["subscriptions"].toArray().size(),1);
        QCOMPARE(r.ask(r.planner,"actions","proposals")["actions"].toArray().size(),2);
        QVERIFY(r.ask(r.planner,"skills","read",{{"key","addon.review/help"}})["body"].toString().contains("selected quarter"));
        QCOMPARE(r.ask(r.planner,"forged","show")["error"].toString(),QString("DENIED"));
        const auto selected=r.ask(r.owner,"work","selectProject",{{"directory",r.fixture.root}});
        QCOMPARE(selected["projectId"].toString(),project);
        const auto open=r.ask(r.desktop,"view","open");
        QVERIFY2(open.contains("viewId"),encode(open).constData());
        const auto changed=r.ask(r.owner,"work","openSession",{{"sessionId","two"}});
        QCOMPARE(changed["sessionId"].toString(),QString("two"));
        QTRY_VERIFY(r.desktop.rendered.contains("Second question"));
        const auto legacy=r.ask(r.desktop,"view","action",{{"viewId",open["viewId"]},{"action","selectSession"},
            {"values",QJsonObject{{"message","one"}}}});
        QVERIFY(!legacy.contains("error"));
        QTRY_VERIFY(r.desktop.rendered.contains("First question"));
        QVERIFY(!r.ask(r.owner,"work","hide")["visible"].toBool());
        QCOMPARE(r.ask(r.owner,"work","openSession",{{"sessionId","two"}})["sessionId"].toString(),QString("two"));
        QTRY_VERIFY(r.desktop.rendered.contains("Second question"));
        const auto knowledge=r.ask(r.owner,"work","searchKnowledge",{{"query","growth"}});
        QCOMPARE(knowledge["matches"].toArray().first().toObject()["excerpt"].toString(),QString("Reviewed growth"));
        QCOMPARE(r.desktop.knowledgeCalls,1);
        QCOMPARE(r.ask(r.owner,"work","visit",{{"key","addon.review/artifacts"}})["page"].toString(),QString("artifacts"));
        QTRY_COMPARE(r.desktop.artifactCalls,1);
        auto setup=std::get<Options>(Options::read(r.fixture.config));
        Preferences prefs{setup.state,setup.workspace,setup.catalog,setup.declared()};
        auto enabled=result(prefs.apply({{"layer","user"},{"key","mw.core/diagnostics"},{"value",true},{"revision",0}},{}));
        QCOMPARE(enabled["revision"].toInt(),1);
        QVERIFY(r.ask(r.owner,"work","refreshPreferences")["sampling"].toBool());
        QTRY_VERIFY(r.ask(r.owner,"work","state")["diagnosticsSamples"].toInt()>0);
        auto disabled=result(prefs.apply({{"layer","user"},{"key","mw.core/diagnostics"},{"value",false},{"revision",1}},{}));
        QCOMPARE(disabled["revision"].toInt(),2);
        QVERIFY(!r.ask(r.owner,"work","refreshPreferences")["sampling"].toBool());
        QCOMPARE(r.ask(r.owner,"work","state")["diagnosticsSamples"].toInt(),0);
        QCOMPARE(result(prefs.apply({{"layer","user"},{"key","mw.core/zoom"},{"value",125},{"revision",2}},{}))["revision"].toInt(),3);
        r.ask(r.owner,"work","refreshPreferences");
        QCOMPARE(r.ask(r.owner,"work","state")["zoom"].toInt(),125);
        const auto switched=r.ask(r.owner,"work","replace",{{"index","reduced.json"},{"sha256",r.fixture.next},{"permissions",QJsonArray{}}});
        QCOMPARE(switched["generation"].toInt(),2);
        const auto stripped=r.ask(r.owner,"work","state");
        QVERIFY(!encode(stripped).contains("addon.review"));
        QVERIFY(stripped["settings"].toArray().isEmpty() && stripped["subscriptions"].toArray().isEmpty());
        QVERIFY(r.ask(r.planner,"actions","proposals")["actions"].toArray().isEmpty());
        QCOMPARE(r.ask(r.owner,"work","visit",{{"key","addon.review/artifacts"}})["error"].toString(),QString("DENIED"));
        QCOMPARE(result(prefs.plan({{"layer","user"},{"key","mw.core/zoom"},{"value",120},{"revision",3}}))["error"].toString(),QString("CONFLICT"));
        QCOMPARE(r.ask(r.planner,"skills","read",{{"key","addon.review/help"}})["error"].toString(),QString("DENIED"));
        QCOMPARE(r.ask(r.owner,"work","openSession",{{"sessionId","one"}})["sessionId"].toString(),QString("one"));
        qInfo("Both chat entries selected both stored sessions. Removing contributions left the fallback and cleared sampling.");
    }
};
}
QTEST_GUILESS_MAIN(WorkbenchTest)
#include "verify_workbench.moc"
