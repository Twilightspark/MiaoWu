#include "plugins/policy/selection/selection.h"
#include "plugins/policy/candidate/policy.h"
#include "plugins/storage/backup/bundle.h"
#include "plugins/storage/session/session_log.h"
#include "kernel/bus_controller.h"
#include "sdk/plugin_host.h"
#include <QCryptographicHash>
#include <QDateTime>
#include <QDir>
#include <QFile>
#include <QJsonArray>
#include <QJsonDocument>
#include <QTemporaryDir>
#include <QtTest>

namespace {
using namespace mw::core;
using namespace mw::kernel;
using namespace mw::policy;
using namespace mw::sdk;
using mw::storage::session::SessionLog;
const QString scope="p-"+QString(32,'d'),service="policy.select@1",evidence="policy.evidence@1";
const QJsonObject baseline{{"format",1},{"scope",scope},{"retrieval",QJsonObject{}},{"role",QJsonObject{}}};

QString program(const QString &name)
{
    auto path=QCoreApplication::applicationDirPath()+"/"+name;
#ifdef Q_OS_WIN
    path+=".exe";
#endif
    return path;
}

QByteArray wire(const QJsonObject &value) {return QJsonDocument(value).toJson(QJsonDocument::Compact);}

QJsonObject proposal(const QString &sample,const QString &preference)
{
    const QString id(32,'9');
    const QJsonObject source{{"scope",scope},{"kind","knowledge"},{"id","quarter"},{"revision",QString(32,'1')},
        {"sha256",QString(64,'2')},{"paragraph",1},{"startUtf16",0}};
    const QJsonObject row{{"experienceId",id},{"scope",scope},{"source",source},{"sessionId","main"},
        {"invalidated",false},{"expiresAt",4000000000.0},{"correctionSha256",QString(64,'3')},
        {"condition",QJsonObject{{"feature","retrieval"},{"sample",sample},{"prefer",preference}}}};
    const auto output=candidate(scope,{{"baseline",baseline},{"experienceIds",QJsonArray{id}}},{row},"build");
    return std::get<QJsonObject>(output);
}

bool write(const QString &path,const QByteArray &raw)
{
    QFile file(path);
    return file.open(QIODevice::WriteOnly) && file.write(raw)==raw.size();
}
QJsonObject read(const QString &path)
{
    QFile file(path);
    return file.open(QIODevice::ReadOnly) ? QJsonDocument::fromJson(file.readAll()).object() : QJsonObject{};
}

struct Data {
    QTemporaryDir temporary{QDir::current().filePath("selection-XXXXXX")};
    QString path,sha,state,reports;
    std::optional<mw::evaluation::Fixture> fixture;
    QJsonObject good=proposal("quarter","recent"),bad=proposal("routine","authority"),approved,rejected;
    Data()
    {
        QFile input(":/policy/v09-r2.json");
        if (!temporary.isValid() || !input.open(QIODevice::ReadOnly))
            return;
        const auto bytes=input.readAll();
        const auto root=QFileInfo(temporary.path()).canonicalFilePath();
        path=root+"/fixture.json";
        state=root+"/state";
        reports=root+"/reports";
        if (!write(path,bytes) || !QDir().mkdir(state) || !QDir().mkdir(reports))
            return;
        sha=QString::fromLatin1(QCryptographicHash::hash(bytes,QCryptographicHash::Sha256).toHex());
        auto result=mw::evaluation::loadFixture(path,sha);
        if (const auto *input=std::get_if<mw::evaluation::Fixture>(&result)) {
            fixture=*input;
            approved=std::get<QJsonObject>(mw::evaluation::compare(*fixture,good,scope));
            rejected=std::get<QJsonObject>(mw::evaluation::compare(*fixture,bad,scope));
            if (!save(approved) || !save(rejected))
                fixture.reset();
        }
    }
    bool save(const QJsonObject &report) const
    {
        return write(reports+"/"+report["reportSha256"].toString()+".json",wire(report));
    }
    QJsonObject trial(int revision,const QString &id,const QString &task,const QJsonObject &candidate,
                      const QJsonObject &report) const
    {
        return {{"operationId",id},{"expectedRevision",revision},{"taskId",task},{"candidate",candidate},
            {"reportSha256",report["reportSha256"]},{"expiresAt",static_cast<double>(QDateTime::currentSecsSinceEpoch()+300)}};
    }
};
QJsonObject inspect(const Result<QJsonObject> &result)
{
    if (const auto *error=std::get_if<Error>(&result))
        return {{"error",errorCodeName(error->code)},{"message",error->message}};
    return std::get<QJsonObject>(result);
}

struct Peer final : Plugin {
    Context *context=nullptr;
    std::optional<Handle> handler;
    QString approval;
    bool verifier=false, permitted=true;
    Result<void> activate(Context &host) override
    {
        context=&host;
        if (!verifier)
            return std::monostate{};
        auto provided=host.provide(evidence,"verify",[this](InvokeContext &invoke,const JsonValue &payload,Responder &reply){
            const auto raw=std::get<QByteArray>(payload.toJson());
            const auto request=QJsonDocument::fromJson(raw).object();
            if (invoke.scope!=scope || !permitted || request["candidateSha256"]!=approval) {
                reply.error(ErrorCode::Denied,"Source withdrawn");
                return;
            }
            reply.result(std::get<JsonValue>(JsonValue::parse(wire({{"candidateSha256",approval}}))));
        });
        if (const auto *error=std::get_if<Error>(&provided))
            return *error;
        handler=std::get<Handle>(std::move(provided));
        return std::monostate{};
    }
    void deactivate(StopReason) override {handler.reset();context=nullptr;}
};

struct Rig {
    SteadyClock clock;
    Supervisor supervisor{clock,qEnvironmentVariable("MW_TEST_GUARD")};
    BusController bus{supervisor,clock};
    Peer operatorPeer,source,other;
    PluginHost client{operatorPeer,{{},{"select"},{},{}},[](const JsonValue &){return true;},[](int){}};
    PluginHost proof{source,{{evidence},{},{},{}},[](const JsonValue &){return true;},[](int){}};
    PluginHost outsider{other,{{},{"select"},{},{}},[](const JsonValue &){return true;},[](int){}};

    void start(const Data &data)
    {
        source.verifier=true;
        source.approval=data.good["candidateSha256"].toString();
        BusController::Plan plan;
        for (const auto &id : {"controller","owner","candidate","stranger"})
            plan[id].scope=scope;
        plan["controller"].provide={service};
        plan["candidate"].provide={evidence};
        plan["controller"].bindings.insert("candidate",Binding{evidence,"candidate",{},std::nullopt,true});
        for (const auto &slot : {"owner","stranger"})
            plan[slot].bindings.insert("select",Binding{service,"controller",{},std::nullopt,true});
        bus.setDemandProgram("controller",program("mw_policy_selection"),{"serve",data.state,data.reports,
            data.path,data.sha,scope,"workbench","runner"});
        QObject::connect(&bus,&BusController::connectionPrepared,&client,[this](const QString &name,const JsonValue &control){
            auto *host=name=="workbench" ? &client : name=="policy" ? &proof : name=="stranger" ? &outsider : nullptr;
            if (host)
                QVERIFY(std::holds_alternative<std::monostate>(host->acceptControl(control)));
        });
        QVERIFY(std::holds_alternative<std::monostate>(bus.start(program("mw_system_bus"),"selection-test",1,{},plan,1)));
        QTRY_VERIFY(bus.active());
        QVERIFY(std::holds_alternative<std::monostate>(bus.admit("workbench","owner",{})));
        QVERIFY(std::holds_alternative<std::monostate>(bus.admit("policy","candidate",{})));
        QVERIFY(std::holds_alternative<std::monostate>(bus.admit("stranger","stranger",{})));
        QTRY_VERIFY(client.state()==PluginHost::State::Online && proof.state()==PluginHost::State::Online &&
                    outsider.state()==PluginHost::State::Online);
    }

    QJsonObject call(const QString &method,const QJsonObject &request,bool foreign=false)
    {
        auto *context=foreign ? other.context : operatorPeer.context;
        if (!context)
            return {};
        std::optional<Result<JsonValue>> result;
        auto ticket=context->call("select",method,std::get<JsonValue>(JsonValue::parse(wire(request))),
            [&result](Result<JsonValue> reply){result=std::move(reply);},6000);
        QElapsedTimer clock;
        clock.start();
        while (!result && clock.elapsed()<6500)
            QTest::qWait(5);
        if (!result)
            return {};
        if (const auto *error=std::get_if<Error>(&*result))
            return {{"error",errorCodeName(error->code)}};
        return QJsonDocument::fromJson(std::get<QByteArray>(std::get<JsonValue>(*result).toJson())).object();
    }
};

QJsonObject resolve(const QString &task) {return {{"taskId",task},{"feature","retrieval"},{"sample","quarter"}};}

class SelectionTest : public QObject {
    Q_OBJECT
private slots:
    void atomicTrialAndRollback()
    {
        Data data;
        QVERIFY(data.fixture);
        const auto live=data.good["candidateSha256"].toString();
        Selection store(data.state,data.reports,scope,*data.fixture);
        const auto bad=data.trial(0,QString(32,'1'),"bad",data.bad,data.rejected);
        QCOMPARE(inspect(store.call("trial",bad,data.bad["candidateSha256"].toString()))["error"].toString(),QString("DENIED"));

        auto forged=data.rejected;
        forged.remove("reportSha256");
        forged["decision"]="quality";
        forged.insert("reportSha256",hash(forged));
        QVERIFY(data.save(forged));
        const auto unsafe=data.trial(0,QString(32,'1'),"bad",data.bad,forged);
        QCOMPARE(inspect(store.call("trial",unsafe,data.bad["candidateSha256"].toString()))["error"].toString(),QString("DENIED"));
        const auto trial=data.trial(0,QString(32,'2'),"approved",data.good,data.approved);
        const auto opened=inspect(store.call("trial",trial,live));
        QCOMPARE(opened["generation"].toInt(),1);
        QCOMPARE(inspect(store.call("trial",trial,live)),opened);
        QCOMPARE(inspect(store.call("pin",{{"taskId","outside"}},live))["candidateSha256"].toString(),QString{});
        QCOMPARE(inspect(store.call("resolve",resolve("outside"),live))["choice"].toString(),QString("exact"));
        QCOMPARE(inspect(store.call("pin",{{"taskId","approved"}},live))["candidateSha256"].toString(),live);
        QCOMPARE(inspect(store.call("resolve",resolve("approved"),live))["choice"].toString(),QString("recent"));
        QCOMPARE(inspect(store.call("resolve",resolve("approved")))["state"].toString(),QString("paused"));

        Selection fresh(data.state,data.reports,scope,*data.fixture);
        const QJsonObject promotion{{"operationId",QString(32,'3')},{"expectedRevision",3},
            {"taskId","approved"},{"candidateSha256",live}};
        QCOMPARE(inspect(fresh.call("promote",promotion,live))["active"].toString(),live);
        QCOMPARE(inspect(fresh.call("resolve",resolve("outside"),live))["choice"].toString(),QString("exact"));
        QCOMPARE(inspect(fresh.call("pin",{{"taskId","next"}},live))["candidateSha256"].toString(),live);
        const auto saved=inspect(fresh.call("backup",{}));
        QCOMPARE(saved["active"].toString(),live);
        const QJsonObject rollback{{"operationId",QString(32,'4')},{"expectedRevision",5}};
        QCOMPARE(inspect(fresh.call("rollback",rollback))["active"].toString(),QString{});
        QCOMPARE(inspect(store.call("resolve",resolve("next"),live))["state"].toString(),QString("paused"));
        QCOMPARE(inspect(store.call("resolve",resolve("outside"),live))["choice"].toString(),QString("exact"));
        QCOMPARE(inspect(store.call("restore",{{"operationId",QString(32,'5')},{"expectedRevision",6},{"snapshot",saved}}))
            ["active"].toString(),QString{});
        QCOMPARE(inspect(store.call("pin",{{"taskId","restored"}},live))["candidateSha256"].toString(),QString{});
        QCOMPARE(inspect(store.call("resolve",resolve("restored"),live))["choice"].toString(),QString("exact"));
        qInfo("G04 trial task, baseline outside, forged/negative reports denied, reconstruction, promotion, rollback and inert restore");
    }

    void mw2Rechecks()
    {
        Data data;
        QVERIFY(data.fixture);
        Rig rig;
        rig.start(data);
        const auto live=data.good["candidateSha256"].toString();
        const auto trial=data.trial(0,QString(32,'6'),"work",data.good,data.approved);
        QCOMPARE(rig.call("trial",trial,true)["error"].toString(),QString("DENIED"));
        QCOMPARE(rig.call("trial",trial)["generation"].toInt(),1);
        QCOMPARE(rig.call("pin",{{"taskId","work"}})["candidateSha256"].toString(),live);
        QCOMPARE(rig.call("resolve",resolve("work"))["choice"].toString(),QString("recent"));
        rig.source.permitted=false;
        QCOMPARE(rig.call("resolve",resolve("work"))["state"].toString(),QString("paused"));
        QCOMPARE(rig.call("stop",{{"operationId",QString(32,'7')},{"expectedRevision",2}})["active"].toString(),QString{});
        rig.source.permitted=true;
        QCOMPARE(rig.call("resolve",resolve("work"))["state"].toString(),QString("paused"));
        qInfo("G04 real MW/2 selection service with controlled source evidence, stop invalidates the old plan");
    }

    void projectBackupPendingPolicy()
    {
        Data data;
        QVERIFY(data.fixture);
        Selection store(data.state,data.reports,scope,*data.fixture);
        const auto live=data.good["candidateSha256"].toString();
        const auto trial=data.trial(0,QString(32,'8'),"work",data.good,data.approved);
        QCOMPARE(inspect(store.call("trial",trial,live))["generation"].toInt(),1);
        const auto snapshot=inspect(store.call("backup",{}));
        const auto root=QFileInfo(data.temporary.path()).canonicalFilePath();
        const auto profile=root+"/profile", backup=root+"/project.json", restored=root+"/restored";
        QVERIFY(QDir().mkpath(profile+"/sessions") && QDir().mkpath(profile+"/state"));
        SessionLog log(profile+"/sessions");
        QVERIFY(std::holds_alternative<std::monostate>(log.open()));
        QVERIFY(std::holds_alternative<QString>(log.append(scope,{"main","op-one","0","turn-one","user","G04 test"})));
        log.close();
        mw::backup::Bundle bundle{program("mw_session_backup")};
        const QJsonObject selected{{"tasks",QJsonArray{}},{"artifacts",QJsonArray{}},{"settings",QJsonArray{}},
            {"dependencies",QJsonArray{}},{"policySnapshot",snapshot}};
        const auto saved=bundle.backup("project",scope,profile,selected,backup);
        QVERIFY2(std::holds_alternative<QJsonObject>(saved),qPrintable(QString::fromUtf8(wire(inspect(saved)))));
        const auto receipt=bundle.restore("project",scope,backup,{{"packages",QJsonArray{}}},restored,true,false);
        QVERIFY2(std::holds_alternative<QJsonObject>(receipt),qPrintable(QString::fromUtf8(wire(inspect(receipt)))));
        QCOMPARE(inspect(receipt)["policyRestored"].toString(),QString("pending-review"));
        QCOMPARE(read(restored+"/policy-state/import-pending.json"),snapshot);
        Selection recovered(restored+"/policy-state",data.reports,scope,*data.fixture);
        QCOMPARE(inspect(recovered.call("pin",{{"taskId","work"}},live))["candidateSha256"].toString(),QString{});
        QCOMPARE(inspect(recovered.call("resolve",resolve("work"),live))["choice"].toString(),QString("exact"));
        qInfo("G04 F19 project backup carries an inert policy reference; imported runtime starts at baseline");
    }
};
}

QTEST_GUILESS_MAIN(SelectionTest)
#include "verify_selection.moc"
