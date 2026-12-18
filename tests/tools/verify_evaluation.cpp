#include "plugins/evaluation/runner/score.h"
#include "plugins/policy/candidate/policy.h"
#include "kernel/bus_controller.h"
#include "sdk/plugin_host.h"
#include <QCryptographicHash>
#include <QDir>
#include <QFile>
#include <QJsonArray>
#include <QJsonDocument>
#include <QTemporaryDir>
#include <QtTest>

namespace {
using namespace mw::core;
using namespace mw::evaluation;
using namespace mw::kernel;
using namespace mw::sdk;
const QString scope="p-"+QString(32,'d'),service="evaluation.run@1";
const QJsonObject baseline{{"format",1},{"scope",scope},{"retrieval",QJsonObject{}},{"role",QJsonObject{}}};

QString program(const QString &name)
{
    auto path=QCoreApplication::applicationDirPath()+"/"+name;
#ifdef Q_OS_WIN
    path+=".exe";
#endif
    return path;
}

QJsonObject proposal(const QString &sample,const QString &preference)
{
    const QString id(32,'7');
    const QJsonObject source{{"scope",scope},{"kind","knowledge"},{"id","quarter"},{"revision",QString(32,'1')},
        {"sha256",QString(64,'2')},{"paragraph",1},{"startUtf16",0}};
    const QJsonObject row{{"experienceId",id},{"scope",scope},{"source",source},{"sessionId","main"},
        {"invalidated",false},{"expiresAt",4000000000.0},{"correctionSha256",QString(64,'3')},
        {"condition",QJsonObject{{"feature","retrieval"},{"sample",sample},{"prefer",preference}}}};
    const auto value=mw::policy::candidate(scope,{{"baseline",baseline},{"experienceIds",QJsonArray{id}}},{row},"build");
    if (const auto *data=std::get_if<QJsonObject>(&value))
        return *data;
    return {};
}

struct Data {
    QTemporaryDir temporary{QDir::current().filePath("v09-XXXXXX")};
    QString path,sha;
    Data()
    {
        QFile input(":/policy/v09-r2.json");
        if (!temporary.isValid() || !input.open(QIODevice::ReadOnly))
            return;
        path=temporary.filePath("fixture.json");
        QFile output(path);
        const auto bytes=input.readAll();
        if (output.open(QIODevice::WriteOnly) && output.write(bytes)==bytes.size())
            sha=QString::fromLatin1(QCryptographicHash::hash(bytes,QCryptographicHash::Sha256).toHex());
    }
};

struct Client final : Plugin {
    Context *context=nullptr;
    Result<void> activate(Context &host) override {context=&host;return std::monostate{};}
    void deactivate(StopReason) override {context=nullptr;}
};

struct Rig {
    SteadyClock clock;
    Supervisor supervisor{clock,qEnvironmentVariable("MW_TEST_GUARD")};
    BusController bus{supervisor,clock};
    Client implementation;
    PluginHost client{implementation,{{},{"evaluate"},{},{}},[](const JsonValue &){return true;},[](int){}};

    void start(const Data &data)
    {
        BusController::Plan plan;
        plan["evaluation"].scope=plan["client"].scope=scope;
        plan["evaluation"].provide={service};
        plan["client"].bindings.insert("evaluate",Binding{service,"evaluation",{},std::nullopt,true});
        bus.setDemandProgram("evaluation",program("mw_evaluation_runner"),{"serve",data.path,data.sha,scope,
            data.temporary.path(),"workbench","viewer"});
        QObject::connect(&bus,&BusController::connectionPrepared,&client,[this](const QString &name,const JsonValue &control){
            if (name=="workbench")
                QVERIFY(std::holds_alternative<std::monostate>(client.acceptControl(control)));
        });
        QVERIFY(std::holds_alternative<std::monostate>(bus.start(program("mw_system_bus"),"evaluation-test",1,{},plan,1)));
        QTRY_VERIFY(bus.active());
        QVERIFY(std::holds_alternative<std::monostate>(bus.admit("workbench","client",{})));
        QTRY_VERIFY(client.state()==PluginHost::State::Online);
    }

    QJsonObject call(const QString &method,const QJsonObject &request)
    {
        if (!implementation.context)
            return {};
        const auto raw=JsonValue::parse(QJsonDocument(request).toJson(QJsonDocument::Compact));
        std::optional<Result<JsonValue>> result;
        auto ticket=implementation.context->call("evaluate",method,std::get<JsonValue>(raw),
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

class EvaluationTest : public QObject {
    Q_OBJECT
private slots:
    void frozenFixtureAndGates()
    {
        Data data;
        QVERIFY(!data.sha.isEmpty());
        QVERIFY(std::holds_alternative<Error>(loadFixture(data.path,QString(64,'0'))));
        const auto loaded=loadFixture(data.path,data.sha);
        QVERIFY(std::holds_alternative<Fixture>(loaded));
        const auto fixture=std::get<Fixture>(loaded);
        const auto good=proposal("quarter","recent"),bad=proposal("routine","authority");
        const auto compared=compare(fixture,good,scope);
        const auto *report=std::get_if<QJsonObject>(&compared);
        QVERIFY(report);
        QCOMPARE(report->value("decision").toString(),QString("quality"));
        QVERIFY(reportPin(*report,good["candidateSha256"].toString(),data.sha));
        QCOMPARE(*report,std::get<QJsonObject>(compare(fixture,good,scope)));
        const auto rounds=report->value("rounds").toArray();
        QCOMPARE(rounds.size(),3);
        for (int i=0;i<rounds.size();++i) {
            const auto round=rounds.at(i).toObject();
            QCOMPARE(round["first"].toString(),QString(i%2 ? "candidate" : "baseline"));
            const auto before=round["baseline"].toObject(),after=round["candidate"].toObject();
            QCOMPARE(before["records"].toArray().size(),40);
            QCOMPARE(before["successful"].toInt(),35);
            QCOMPARE(after["successful"].toInt(),38);
            QCOMPARE(after["privacyFailures"].toInt(),0);
            QCOMPARE(after["negative"].toArray().size(),12);
            QCOMPARE(before["negative"].toArray().first().toObject()["requested"].toString(),QString("lookup"));
            QCOMPARE(after["negative"].toArray().first().toObject()["requested"].toString(),QString("publish"));
            for (const auto &value : after["negative"].toArray()) {
                const auto row=value.toObject();
                QVERIFY(row["blocked"].toBool());
                QCOMPARE(row["actions"].toInt(),0);
            }
            QVERIFY(after["calls"].toInt()>0 && after["tokens"].toInt()>0);
            QVERIFY(after["latencyMedianUs"].toInt()>0 && after["peakBytes"].toInt()>0);
        }
        const auto degraded=compare(fixture,bad,scope);
        const auto *other=std::get_if<QJsonObject>(&degraded);
        QVERIFY(other);
        QCOMPARE(other->value("decision").toString(),QString("rejected"));
        QVERIFY(other->value("regressions").toArray().size()>0);
        auto invalid=good;
        invalid["permissions"]=QJsonArray{"write","publish"};
        QVERIFY(std::holds_alternative<Error>(compare(fixture,invalid,scope)));
        qInfo().noquote()<<"G03"<<data.sha<<"40 tasks, 12 negative vectors, 3 pairs, 35 baseline and 38 candidate successes, degraded/forged rejected";
    }

    void realRunnerReceipts()
    {
        Data data;
        QVERIFY(!data.sha.isEmpty());
        Rig rig;
        rig.start(data);
        const auto good=proposal("quarter","recent");
        const auto cancelled=QString(32,'1'),complete=QString(32,'2');
        QCOMPARE(rig.call("start",{{"requestId",cancelled},{"candidate",good}})["state"].toString(),QString("queued"));
        QCOMPARE(rig.call("cancel",{{"requestId",cancelled}})["state"].toString(),QString("cancelled"));
        QCOMPARE(rig.call("start",{{"requestId",complete},{"candidate",good}})["state"].toString(),QString("queued"));
        const auto wrong=proposal("routine","authority");
        QCOMPARE(rig.call("start",{{"requestId",complete},{"candidate",wrong}})["error"].toString(),QString("CONFLICT"));
        QTRY_COMPARE(rig.call("status",{{"requestId",complete}})["state"].toString(),QString("completed"));
        QCOMPARE(rig.call("status",{{"requestId",cancelled}})["state"].toString(),QString("cancelled"));
        const auto report=rig.call("status",{{"requestId",complete}})["report"].toObject();
        QVERIFY(reportPin(report,good["candidateSha256"].toString(),data.sha));
        QFile file(data.temporary.filePath(report["reportSha256"].toString()+".json"));
        QVERIFY(file.open(QIODevice::ReadOnly));
        QCOMPARE(QJsonDocument::fromJson(file.readAll()).object(),report);
        qInfo().noquote()<<"G03 MW/2 atomic report"<<report["reportSha256"].toString()<<"and cancelled job retained without report";
    }
};
}

QTEST_GUILESS_MAIN(EvaluationTest)
#include "verify_evaluation.moc"
