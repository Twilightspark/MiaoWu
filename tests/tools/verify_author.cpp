#include "kernel/bus_controller.h"
#include "sdk/plugin_host.h"
#include <QDir>
#include <QFile>
#include <QJsonArray>
#include <QJsonDocument>
#include <QProcess>
#include <QTemporaryDir>
#include <QtTest>

namespace {
using namespace mw::core;
using namespace mw::kernel;
using namespace mw::sdk;
const QString scope="p-"+QString(32,'c'),service="dev.agent@1",model="model.chat@1";

QString program(const QString &name)
{
    auto path=QCoreApplication::applicationDirPath()+"/"+name;
#ifdef Q_OS_WIN
    path+=".exe";
#endif
    return path;
}
QByteArray bytes(const QJsonObject &value) {return QJsonDocument(value).toJson(QJsonDocument::Compact);}
JsonValue json(const QJsonObject &value) {return std::get<JsonValue>(JsonValue::parse(bytes(value)));}
QByteArray read(const QString &name)
{
    QFile file(name);
    return file.open(QIODevice::ReadOnly) ? file.readAll() : QByteArray{};
}
bool write(const QString &name,const QByteArray &value)
{
    QFile file(name);
    return file.open(QIODevice::WriteOnly|QIODevice::NewOnly) && file.write(value)==value.size();
}
QJsonObject object(const QByteArray &value) {return QJsonDocument::fromJson(value).object();}

struct Fixture {
    QTemporaryDir temp{QDir::current().filePath("author-XXXXXX")};
    QString bundle,scaffold,pin,root;
    QJsonObject request;
    Fixture()
    {
        auto environment=[](const char *name,const QString &fallback) {
            const auto value=qEnvironmentVariable(name);
            return value.isEmpty() ? fallback : QDir::fromNativeSeparators(value);
        };
        const auto base=QCoreApplication::applicationDirPath();
        bundle=environment("MW_DEV_BUNDLE",base+"/release");
        scaffold=environment("MW_DEV_SCAFFOLD",base+"/scaffold");
        pin=environment("MW_DEV_SOURCE_PIN",QString::fromLatin1(read(base+"/source-pin.txt")).trimmed());
        root=environment("MW_DEV_OUTPUT",QFileInfo(temp.path()).canonicalFilePath());
        const auto manifest=object(read(bundle+"/source-manifest.json"));
        const auto receipt=object(read(scaffold+"/scaffold-receipt.json"));
        if (manifest.isEmpty() || receipt.isEmpty() || pin.size()!=64 || root.isEmpty())
            return;
        request={{"release",manifest["release"]},{"platform",manifest["platform"]},{"coreSha256",manifest["coreSha256"]},
            {"requestId",QString(32,'5')},{"scaffoldPlanSha256",receipt["planSha256"]},{"previewRows",20},
            {"need",QString::fromUtf8(u8"把 .mwtable 文件的前 20 行作为只读表格预览，首行是表头。")}};
    }
};

struct Peer final : Plugin {
    Context *context=nullptr;
    std::optional<Handle> route;
    int calls=0;
    bool fixture=false;
    QString output="constexpr int previewRows = 20;";

    Result<void> activate(Context &host) override
    {
        context=&host;
        if (!fixture)
            return std::monostate{};
        auto provided=host.provide(model,"generate",[this](InvokeContext &invoke,const JsonValue &input,Responder &reply){
            const auto body=object(std::get<QByteArray>(input.toJson()));
            const auto request=body["messages"].toArray().at(0).toObject()["text"].toString();
            if (invoke.scope!=scope || !request.contains(".mwtable") || !request.contains("Read-only contract")) {
                reply.error(ErrorCode::Denied,"Fixture received the wrong source context");
                return;
            }
            ++calls;
            reply.chunk(json({{"text",output.left(11)}}));
            reply.chunk(json({{"text",output.mid(11)}}));
            reply.result(json({{"finish","stop"}}));
        },true);
        if (auto error=std::get_if<Error>(&provided))
            return *error;
        route=std::get<Handle>(std::move(provided));
        return std::monostate{};
    }
    void deactivate(StopReason) override {route.reset();context=nullptr;}
};

struct Rig {
    SteadyClock clock;
    Supervisor supervisor{clock,qEnvironmentVariable("MW_TEST_GUARD")};
    BusController bus{supervisor,clock};
    Peer owner,stranger,modelFixture;
    PluginHost client{owner,{{},{"author"},{},{}},[](const JsonValue &){return true;},[](int){}};
    PluginHost outsider{stranger,{{},{"author"},{},{}},[](const JsonValue &){return true;},[](int){}};
    PluginHost replay{modelFixture,{{model},{},{},{}},[](const JsonValue &){return true;},[](int){}};

    void start(const Fixture &data,const QString &weights={})
    {
        modelFixture.fixture=true;
        BusController::Plan plan;
        for (const auto &slot : {"author","owner","outsider","model"})
            plan[slot].scope=scope;
        plan["author"].provide={service};
        plan["model"].provide={model};
        plan["author"].bindings.insert("localModel",Binding{model,"model",{"stream"},std::nullopt,true});
        for (const auto &slot : {"owner","outsider"})
            plan[slot].bindings.insert("author",Binding{service,"author",{},std::nullopt,true});
        bus.setDemandProgram("author",program("mw_agent_dev"),{"serve",data.bundle,data.pin,scope,"workbench"},{"stream"});
        if (!weights.isEmpty())
            bus.setDemandProgram("model",program("mw_model_local"),{"--weights="+weights},{"stream"});
        QObject::connect(&bus,&BusController::connectionPrepared,&client,[this](const QString &name,const JsonValue &control){
            auto *host=name=="workbench" ? &client : name=="stranger" ? &outsider : name=="fixture-model" ? &replay : nullptr;
            if (host)
                QVERIFY(std::holds_alternative<std::monostate>(host->acceptControl(control)));
        });
        QVERIFY(std::holds_alternative<std::monostate>(bus.start(program("mw_system_bus"),"draft-test",1,{"stream"},plan,1)));
        QTRY_VERIFY(bus.active());
        QVERIFY(std::holds_alternative<std::monostate>(bus.admit("workbench","owner",{})));
        QVERIFY(std::holds_alternative<std::monostate>(bus.admit("stranger","outsider",{})));
        if (weights.isEmpty()) {
            QVERIFY(std::holds_alternative<std::monostate>(bus.admit("fixture-model","model",{"stream"})));
            QTRY_VERIFY(replay.state()==PluginHost::State::Online);
        }
        QTRY_VERIFY(client.state()==PluginHost::State::Online && outsider.state()==PluginHost::State::Online);
    }

    QJsonObject call(const QJsonObject &request,bool foreign=false,int timeout=12000)
    {
        auto *context=foreign ? stranger.context : owner.context;
        if (!context)
            return {};
        std::optional<Result<JsonValue>> result;
        auto ticket=context->call("author","propose",json(request),[&result](Result<JsonValue> reply){
            result=std::move(reply);
        },timeout);
        QElapsedTimer timer;
        timer.start();
        while (!result && timer.elapsed()<timeout+500)
            QTest::qWait(10);
        if (!result)
            return {};
        if (const auto *error=std::get_if<Error>(&*result))
            return {{"error",errorCodeName(error->code)},{"message",error->message}};
        return object(std::get<QByteArray>(std::get<JsonValue>(*result).toJson()));
    }
};

QJsonObject materialize(const Fixture &data,const QString &file,const QString &fingerprint,const QString &target)
{
    QProcess child;
    child.start(program("mw_agent_dev"),{"materialize",data.scaffold,file,fingerprint,target});
    if (!child.waitForFinished(20000) || child.exitStatus()!=QProcess::NormalExit)
        return {};
    if (child.exitCode())
        return {{"error",QString::fromLatin1(child.readAllStandardError()).trimmed()}};
    return object(child.readAllStandardOutput());
}

class AuthorTest : public QObject {
    Q_OBJECT
private slots:
    void replayAndSourceOnly()
    {
        Fixture data;
        QVERIFY(!data.request.isEmpty());
        Rig rig;
        rig.start(data);
        QCOMPARE(rig.call(data.request,true)["error"].toString(),QString("DENIED"));
        QCOMPARE(rig.modelFixture.calls,0);
        const auto original=read(data.scaffold+"/main.cpp");
        rig.modelFixture.output="constexpr int previewRows = 20; int extra = 3;";
        QCOMPARE(rig.call(data.request)["error"].toString(),QString("INVALID"));
        rig.modelFixture.output="constexpr int previewRows = 20;";
        const auto draft=rig.call(data.request);
        QVERIFY2(draft["previewRows"]==20,qPrintable(QString::fromUtf8(bytes(draft))));
        QCOMPARE(draft["buildStarted"],QJsonValue(false));
        QCOMPARE(draft["changes"].toArray().size(),2);
        QCOMPARE(draft["usedSources"].toArray().size(),2);
        QCOMPARE(rig.modelFixture.calls,2);
        const auto file=data.root+"/replay-proposal.json",target=data.root+"/replay-candidate";
        QVERIFY(write(file,bytes(draft)));
        QCOMPARE(materialize(data,file,QString(64,'0'),target)["error"].toString(),QString("CONFLICT"));
        QVERIFY(!QFileInfo::exists(target));
        const auto saved=materialize(data,file,draft["proposalSha256"].toString(),target);
        QVERIFY2(saved["candidateSha256"].toString().size()==64,qPrintable(QString::fromUtf8(bytes(saved))));
        QCOMPARE(read(data.scaffold+"/main.cpp"),original);
        QVERIFY(read(target+"/viewer_limits.h").contains("previewRows = 20"));
        QVERIFY(read(target+"/candidate.patch").contains("maxRows=mwtable::previewRows"));
        QVERIFY(QDir(target).entryList({"*.exe","*.so","*.dll"}).isEmpty());
        QCOMPARE(saved["buildStarted"],QJsonValue(false));
        qInfo().noquote()<<"G07 source-only proposal, wrong caller and extra code denied, candidate"<<saved["candidateSha256"].toString();
    }

    void realLocalModel()
    {
        Fixture data;
        const auto weights=QDir::fromNativeSeparators(qEnvironmentVariable("MW_DEV_NATIVE_WEIGHTS"));
        QVERIFY(!weights.isEmpty() && !data.request.isEmpty());
        Rig rig;
        rig.start(data,weights);
        const auto draft=rig.call(data.request,false,116000);
        QVERIFY2(draft["previewRows"]==20,qPrintable(QString::fromUtf8(bytes(draft))));
        const auto proposal=data.root+"/native-proposal.json",target=data.root+"/native-candidate";
        QVERIFY(write(proposal,bytes(draft)));
        const auto result=materialize(data,proposal,draft["proposalSha256"].toString(),target);
        QVERIFY2(result["candidateSha256"].toString().size()==64,qPrintable(QString::fromUtf8(bytes(result))));
        QCOMPARE(result["buildStarted"],QJsonValue(false));
        qInfo().noquote()<<"G07 real local Qwen declaration:" << draft["modelAnswer"].toString();
        qInfo().noquote()<<"G07 real candidate" << result["candidateSha256"].toString();
    }
};
}

QTEST_GUILESS_MAIN(AuthorTest)
#include "verify_author.moc"
