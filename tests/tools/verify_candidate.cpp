#include "plugins/policy/candidate/policy.h"
#include "kernel/bus_controller.h"
#include "sdk/plugin_host.h"
#include <QJsonDocument>
#include <QtTest>

namespace {
using namespace mw::core;
using namespace mw::kernel;
using namespace mw::policy;
using namespace mw::sdk;
const QString scope="p-"+QString(32,'a'),other="p-"+QString(32,'b');
const QString policyService="policy.candidate@1",experienceService="experience.store@1";
const QString first(32,'1'),second(32,'2');
const QJsonObject baseline{{"format",1},{"scope",scope},{"retrieval",QJsonObject{}},{"role",QJsonObject{}}};

QString bin(const QString &name)
{
    auto path=QCoreApplication::applicationDirPath()+"/"+name;
#ifdef Q_OS_WIN
    path+=".exe";
#endif
    return path;
}
JsonValue json(const QJsonObject &value)
{
    return std::get<JsonValue>(JsonValue::parse(QJsonDocument(value).toJson(QJsonDocument::Compact)));
}
QJsonObject experience(const QString &id,const QString &feature,const QString &prefer)
{
    return {{"experienceId",id},{"scope",scope},{"source",QJsonObject{{"scope",scope},{"kind","knowledge"},
        {"id","quarter"},{"revision",QString(32,'5')},{"sha256",QString(64,'3')},{"paragraph",1},{"startUtf16",0}}},
        {"sessionId","main"},{"invalidated",false},{"expiresAt",4000000000.0},{"correctionSha256",QString(64,'4')},
        {"condition",QJsonObject{{"feature",feature},{"sample","quarter"},{"prefer",prefer}}}};
}

struct Peer final : Plugin {
    Context *context=nullptr;
    std::optional<Handle> list;
    QJsonArray records;
    bool provider=false, enabled=true;
    int requested=0;
    Result<void> activate(Context &host) override
    {
        context=&host;
        if (!provider)
            return std::monostate{};
        auto handler=host.provide(experienceService,"list",[this](InvokeContext &invoke,const JsonValue &,Responder &reply) {
            if (invoke.scope!=scope || !invoke.caller.startsWith("demand-")) {
                reply.error(ErrorCode::Denied,"Outside fixture scope");
                return;
            }
            ++requested;
            reply.result(json({{"enabled",enabled},{"revision",3},{"entries",records}}));
        });
        if (const auto *error=std::get_if<Error>(&handler))
            return *error;
        list=std::get<Handle>(std::move(handler));
        return std::monostate{};
    }
    void deactivate(StopReason) override {list.reset();context=nullptr;}
};

struct Rig {
    SteadyClock clock;
    Supervisor supervisor{clock,qEnvironmentVariable("MW_TEST_GUARD")};
    BusController bus{supervisor,clock};
    Peer input,owner,stranger;
    PluginHost source{input,{{experienceService},{},{},{}},[](const JsonValue &){return true;},[](int){}};
    PluginHost client{owner,{{},{"candidate"},{},{}},[](const JsonValue &){return true;},[](int){}};
    PluginHost outsider{stranger,{{},{"candidate"},{},{}},[](const JsonValue &){return true;},[](int){}};

    void start()
    {
        input.provider=true;
        input.records={experience(first,"retrieval","recent"),experience(second,"role","reviewer")};
        BusController::Plan plan;
        for (const auto &slot : {"candidate","source","owner","outsider"})
            plan[slot].scope=scope;
        plan["candidate"].provide={policyService};
        plan["source"].provide={experienceService};
        plan["candidate"].bindings.insert("experience",Binding{experienceService,"source",{},std::nullopt,true});
        for (const auto &slot : {"owner","outsider"})
            plan[slot].bindings.insert("candidate",Binding{policyService,"candidate",{},std::nullopt,true});
        bus.setDemandProgram("candidate",bin("mw_policy_candidate"),{"--reader=workbench","--scope="+scope});
        QObject::connect(&bus,&BusController::connectionPrepared,&client,[this](const QString &name,const JsonValue &control){
            auto &host=name=="workbench" ? client : name=="stranger" ? outsider : source;
            if (name=="workbench" || name=="stranger" || name=="experience")
                QVERIFY(std::holds_alternative<std::monostate>(host.acceptControl(control)));
        });
        QVERIFY(std::holds_alternative<std::monostate>(bus.start(bin("mw_system_bus"),"candidate-test",1,{},plan,1)));
        QTRY_VERIFY(bus.active());
        QVERIFY(std::holds_alternative<std::monostate>(bus.admit("workbench","owner",{})));
        QVERIFY(std::holds_alternative<std::monostate>(bus.admit("stranger","outsider",{})));
        QVERIFY(std::holds_alternative<std::monostate>(bus.admit("experience","source",{})));
        QTRY_VERIFY(client.state()==PluginHost::State::Online && outsider.state()==PluginHost::State::Online &&
                    source.state()==PluginHost::State::Online);
    }

    QJsonObject call(Peer &from,const QString &method,const QJsonObject &request)
    {
        if (!from.context)
            return {};
        std::optional<Result<JsonValue>> result;
        auto ticket=from.context->call("candidate",method,json(request),
            [&result](Result<JsonValue> reply){result=std::move(reply);},6000);
        QElapsedTimer timer;
        timer.start();
        while (!result && timer.elapsed()<6500)
            QTest::qWait(10);
        if (!result)
            return {};
        if (const auto *error=std::get_if<Error>(&*result))
            return {{"error",errorCodeName(error->code)}};
        const auto raw=std::get<JsonValue>(*result).toJson();
        return QJsonDocument::fromJson(std::get<QByteArray>(raw)).object();
    }
};

class CandidateTest : public QObject {
    Q_OBJECT
private slots:
    void reproducibleAndBounded()
    {
        using mw::policy::candidate;
        const QJsonObject request{{"baseline",baseline},{"experienceIds",QJsonArray{second,first}}};
        const auto retrieved=experience(first,"retrieval","recent"),delegated=experience(second,"role","reviewer");
        const auto result=candidate(scope,request,{retrieved,delegated},"build");
        const auto value=std::get_if<QJsonObject>(&result);
        QVERIFY(value);
        QVERIFY(pinned(*value,scope));
        QCOMPARE(value->value("baseline").toObject(),baseline);
        const auto changed=value->value("policy").toObject();
        QCOMPARE(selection(changed,"retrieval","quarter"),QString("recent"));
        QCOMPARE(selection(changed,"role","quarter"),QString("reviewer"));
        QCOMPARE(selection(baseline,"retrieval","quarter"),QString("exact"));
        QCOMPARE(selection(baseline,"role","quarter"),QString("direct"));
        QCOMPARE(std::get<QJsonObject>(candidate(scope,request,{delegated,retrieved},"build")),*value);
        auto diff=request;
        diff["candidateSha256"]=value->value("candidateSha256");
        QCOMPARE(std::get<QJsonObject>(candidate(scope,diff,{retrieved,delegated},"diff")),*value);
        QVERIFY(std::holds_alternative<Error>(candidate(scope,diff,{delegated},"diff")));
        diff["candidateSha256"]=QString(64,'0');
        QVERIFY(std::holds_alternative<Error>(candidate(scope,diff,{retrieved,delegated},"diff")));
        for (const auto &key : {"script","permissions","unknown","endpoint"}) {
            auto unsafe=baseline;
            unsafe[key]="unsupported";
            auto wrong=request;
            wrong["baseline"]=unsafe;
            QVERIFY(std::holds_alternative<Error>(candidate(scope,wrong,{retrieved,delegated},"build")));
        }
        QVERIFY(std::holds_alternative<Error>(candidate(scope,request,{experience(first,"retrieval","shell"),delegated},"build")));
        QVERIFY(std::holds_alternative<Error>(candidate(other,request,{retrieved,delegated},"build")));
        auto falsified=*value;
        falsified["policy"]=baseline;
        QVERIFY(!pinned(falsified,scope));
        qInfo("G02 reproducible retrieval and role diffs, reviewed baseline unchanged, policy expansion and stale evidence rejected");
    }

    void mw2ReadOnly()
    {
        Rig rig;
        rig.start();
        const QJsonObject request{{"baseline",baseline},{"experienceIds",QJsonArray{first,second}}};
        QCOMPARE(rig.call(rig.stranger,"build",request)["error"].toString(),QString("DENIED"));
        QCOMPARE(rig.input.requested,0);
        const auto approved=rig.call(rig.owner,"build",request);
        QVERIFY2(pinned(approved,scope),qPrintable(QString::fromUtf8(QJsonDocument(approved).toJson())));
        QCOMPARE(rig.input.requested,1);
        auto diff=request;
        diff["candidateSha256"]=approved.value("candidateSha256");
        QCOMPARE(rig.call(rig.owner,"diff",diff),approved);
        rig.input.records.removeAt(0);
        QCOMPARE(rig.call(rig.owner,"diff",diff)["error"].toString(),QString("DENIED"));
        rig.input.enabled=false;
        QCOMPARE(rig.call(rig.owner,"build",request)["error"].toString(),QString("UNAVAILABLE"));
        qInfo("G02 MW/2 demand service, caller isolation, read-only inputs, withdrawn evidence and paused learning");
    }
};
}

QTEST_GUILESS_MAIN(CandidateTest)
#include "verify_candidate.moc"
