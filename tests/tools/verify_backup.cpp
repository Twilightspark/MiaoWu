#include "kernel/bus_controller.h"
#include "plugins/agent/team/conversation.h"
#include "plugins/storage/backup/bundle.h"
#include "plugins/storage/session/session_log.h"
#include "sdk/plugin_host.h"

#include <QCryptographicHash>
#include <QDirIterator>
#include <QFile>
#include <QJsonArray>
#include <QJsonDocument>
#include <QProcess>
#include <QTemporaryDir>
#include <QtTest>

namespace {
using namespace mw::backup;
using namespace mw::core;
using namespace mw::kernel;
using namespace mw::sdk;
using namespace mw::storage::session;

const QString first="p-11111111111111111111111111111111";
const QString second="p-22222222222222222222222222222222";
const QString task="task-quarter";
const QString question="Verify the quarter and keep the review with its evidence";
const QByteArray report="Selected quarter artifact\n";
const QByteArray comparative="Comparative quarter artifact\n";
const QJsonObject dependency{{"id","office.sheet"},{"version","1.0.0"},{"sha256",QString(64,'a')}};
const QJsonObject readyDeployment{{"packages",QJsonArray{dependency}}};

QString bin(const QString &name)
{
    return QCoreApplication::applicationDirPath()+"/"+name
#ifdef Q_OS_WIN
        +".exe"
#endif
        ;
}
QString sha(const QByteArray &value) {return QString::fromLatin1(QCryptographicHash::hash(value,QCryptographicHash::Sha256).toHex());}
QByteArray encode(const QJsonObject &value) {return QJsonDocument(value).toJson(QJsonDocument::Compact);}
QJsonObject object(const Result<QJsonObject> &value)
{
    if (auto error=std::get_if<Error>(&value))
        return {{"error",errorCodeName(error->code)}};
    return std::get<QJsonObject>(value);
}
QJsonObject error(ErrorCode code) {return {{"error",errorCodeName(code)}};}
JsonValue json(const QJsonObject &value) {return std::get<JsonValue>(JsonValue::parse(encode(value)));}

bool write(const QString &path,const QByteArray &data)
{
    QFile file(path);
    return file.open(QIODevice::WriteOnly) && file.write(data)==data.size();
}
QByteArray read(const QString &path)
{
    QFile file(path);
    return file.open(QIODevice::ReadOnly) ? file.readAll() : QByteArray{};
}
QJsonObject document(const QString &path) {return QJsonDocument::fromJson(read(path)).object();}

int execute(const QString &program,const QStringList &arguments)
{
    QProcess process;
    process.start(bin(program),arguments);
    if (!process.waitForFinished(30000) || process.exitStatus()!=QProcess::NormalExit)
        return -1;
    if (process.exitCode())
        qWarning().noquote()<<process.readAllStandardError();
    return process.exitCode();
}

struct Fixture {
    QTemporaryDir temp{QDir::current().filePath("backup-XXXXXX")};
    QString profile=temp.path()+"/profile";
    QString state=profile+"/state";
    QString sessions=profile+"/sessions";
    QString output=temp.path()+"/project.json";
    Bundle bundle{bin("mw_session_backup")};
    bool valid=false;
    Fixture()
    {
        const QStringList dirs{state,sessions,profile+"/files/Report",profile+"/files/Other",profile+"/team/"+first,
            temp.path()+"/original-a",temp.path()+"/original-b",temp.path()+"/registry",profile+"/tasks"};
        for (const auto &dir : dirs)
            if (!QDir().mkpath(dir))
                return;
        SessionLog session(sessions);
        if (!std::holds_alternative<std::monostate>(session.open()))
            return;
        for (const auto &item : QVector<QPair<QString,QString>>{{"personal","PersonalOnlyMarker"},
                {first,"ProjectOneOnlyMarker"},{second,"ProjectTwoOnlyMarker"}})
            if (!std::holds_alternative<QString>(session.append(item.first,
                    {"main","operation-1","0","turn-1","user",item.second})))
                return;
        session.close();
        SessionLog jobs(profile+"/tasks");
        if (!std::holds_alternative<std::monostate>(jobs.open()))
            return;
        const auto created=encode({{"eventId","ev-created"},{"taskId","task-queued"},{"sessionId","main"},
            {"revision","1"},{"type","create"},{"source","agent"},{"payload",QJsonObject{{"turnId","turn-1"},
                {"goalRef","operation-1"},{"parentId",""},{"receiptSeq",""}}}});
        if (!std::holds_alternative<QString>(jobs.append(first,{"task-journal","ev-created","0","task","user",
            QString::fromUtf8(created)})))
            return;
        jobs.close();

        const QByteArray memory="First project's approved memory";
        const auto catalog=encode({{"example",QJsonObject{{"id","example"},{"state","active"},
            {"revision",QString(32,'a')},{"content",QString::fromUtf8(memory)},{"sha256",sha(memory)}}}});
        if (!write(state+"/"+first+".memory.json",catalog) ||
            !write(state+"/settings-workspace-"+first+".json",encode({{"schemaVersion",1},{"revision",3},
                {"values",QJsonObject{{"mw.core/zoom",125},{"security/credentials","ExcludedStateExample"}}}})) ||
            !write(state+"/settings-user.json",encode({{"schemaVersion",1},{"revision",1},
                {"values",QJsonObject{{"mw.core/zoom",115}}}})) ||
            !write(state+"/projects.json",encode({{"format",1},
                {"projects",QJsonObject{{first,temp.path()+"/original-a"},{second,temp.path()+"/original-b"}}}})) ||
            !write(profile+"/files/Report/quarter.xlsx",report) ||
            !write(profile+"/files/Other/quarter.xlsx",comparative) ||
            !write(state+"/api-token.json","ExcludedCredentialMarker"))
            return;

        mw::team::Conversation team(profile+"/team/"+first);
        valid=std::holds_alternative<QJsonObject>(team.open(task,question,{{"modelCalls",8},{"durationMs",120000}})) &&
            std::holds_alternative<int>(team.modelUse());
    }

    QJsonObject select(bool user=false) const
    {
        QJsonArray artifacts;
        if (!user) {
            artifacts.append(QJsonObject{{"artifactId","current"},{"version","v-one"},{"name","quarter.xlsx"},
                {"sha256",sha(report)},{"file","Report/quarter.xlsx"}});
            artifacts.append(QJsonObject{{"artifactId","comparison"},{"version","v-two"},{"name","quarter.xlsx"},
                {"sha256",sha(comparative)},{"file","Other/quarter.xlsx"}});
            artifacts.append(QJsonObject{{"artifactId","reference"},{"version","v-three"},{"name","unavailable.txt"},
                {"sha256",QString(64,'b')}});
        }
        return {{"dependencies",QJsonArray{dependency}},{"settings",QJsonArray{"mw.core/zoom"}},
            {"tasks",user ? QJsonArray{} : QJsonArray{task}},{"artifacts",artifacts}};
    }

    QJsonObject saveProject() {return object(bundle.backup("project",first,profile,select(),output));}
};

class Peer final : public Plugin {
public:
    Context *ctx=nullptr;
    Result<void> activate(Context &context) override {ctx=&context;return std::monostate{};}
    void deactivate(StopReason) override {ctx=nullptr;}
};

struct TemporaryRig {
    SteadyClock clock;
    Supervisor supervisor{clock,qEnvironmentVariable("MW_TEST_GUARD")};
    BusController bus{supervisor,clock};
    Peer peer;
    PluginHost host{peer,{{},{"read","write"},{},{}},[](const JsonValue &){return true;},[](int){}};
    QString online;

    void start()
    {
        BusController::Plan plan;
        plan["owner"].scope=plan["temporary"].scope="temporary";
        plan["temporary"].provide={"session.read@1","session.write@1"};
        plan["owner"].bindings.insert("read",Binding{"session.read@1","temporary",{},std::nullopt,true});
        plan["owner"].bindings.insert("write",Binding{"session.write@1","temporary",{},std::nullopt,true});
        QObject::connect(&bus,&BusController::connectionPrepared,&host,[this](const QString &name,const JsonValue &value){
            if (name=="owner")
                QVERIFY(std::holds_alternative<std::monostate>(host.acceptControl(value)));
            else
                QVERIFY(std::holds_alternative<std::monostate>(supervisor.send("temporary",value)));
        });
        QObject::connect(&bus,&BusController::online,&host,[this](const QString &name){online=name;});
        QVERIFY(std::holds_alternative<std::monostate>(bus.start(bin("mw_system_bus"),"temporary-test",1,{},plan,1)));
        QTRY_VERIFY(bus.active());
        QVERIFY(std::holds_alternative<std::monostate>(bus.admit("owner","owner",{})));
        QTRY_VERIFY(peer.ctx);
    }

    void launch(const QString &identity)
    {
        QVERIFY(std::holds_alternative<std::monostate>(supervisor.start("temporary",Supervisor::Role::Plugin,
            bin("mw_storage_temporary"),{"--mode=temporary"})));
        QVERIFY(std::holds_alternative<std::monostate>(bus.admit(identity,"temporary",{})));
        QTRY_COMPARE(online,identity);
    }

    void stop(const QString &identity)
    {
        QVERIFY(std::holds_alternative<std::monostate>(bus.revoke(identity)));
        QVERIFY(std::holds_alternative<std::monostate>(supervisor.stop("temporary")));
        QTRY_VERIFY(!supervisor.contains("temporary"));
    }

    QJsonObject call(const QString &alias,const QString &name,const QJsonObject &params)
    {
        auto outcome=std::make_shared<std::optional<QJsonObject>>();
        auto ticket=peer.ctx->call(alias,name,json(params),[outcome](Result<JsonValue> reply){
            if (auto failure=std::get_if<Error>(&reply))
                *outcome=error(failure->code);
            else
                *outcome=QJsonDocument::fromJson(std::get<QByteArray>(std::get<JsonValue>(reply).toJson())).object();
        },6000);
        if (auto failure=std::get_if<Error>(&ticket))
            return error(failure->code);
        QElapsedTimer deadline;
        deadline.start();
        while (!*outcome && deadline.elapsed()<6500)
            QTest::qWait(10);
        return outcome->value_or(QJsonObject{});
    }
};

class BackupTest : public QObject {
    Q_OBJECT
private slots:
    void twoScopesAndLegacy()
    {
        Fixture f;
        QVERIFY(f.valid);
        const auto projectExport=f.saveProject();
        QVERIFY2(projectExport.contains("sha256"),encode(projectExport).constData());
        const auto userPackage=f.temp.path()+"/user.json";
        const auto user=object(f.bundle.backup("user","personal",f.profile,f.select(true),userPackage));
        QVERIFY(user.contains("sha256"));
        QCOMPARE(user["metadata"].toObject()["projects"].toArray().size(),2);
        QVERIFY(!encode(user).contains("original-a/"));
        const auto restored=f.temp.path()+"/restored";
        const auto planned=object(f.bundle.restore("project",first,f.output,readyDeployment,restored,false,false));
        QCOMPARE(planned["state"].toString(),QString("ready"));
        QVERIFY(!QFileInfo::exists(restored));
        const auto published=object(f.bundle.restore("project",first,f.output,readyDeployment,restored,true,false));
        QVERIFY(published["rebindRequired"].toBool());
        QVERIFY(!published["authorizationRestored"].toBool(true));
        QCOMPARE(object(f.bundle.restore("project",first,f.output,readyDeployment,restored,true,false)),published);
        const auto journal=read(restored+"/tasks/v1/"+first+"/task-journal.jsonl");
        QVERIFY(journal.contains("recover"));
        QVERIFY(!read(f.profile+"/tasks/v1/"+first+"/task-journal.jsonl").contains("recover"));
        QCOMPARE(published["metadata"].toObject()["artifacts"].toArray().size(),3);
        QCOMPARE(read(restored+"/files/Report/quarter.xlsx"),report);
        QCOMPARE(read(restored+"/files/Other/quarter.xlsx"),comparative);
        QVERIFY(!QFileInfo::exists(restored+"/files/unavailable.txt"));
        QVERIFY(read(restored+"/sessions/v1/"+first+"/main.jsonl").contains("ProjectOneOnlyMarker"));
        QVERIFY(!QFileInfo::exists(restored+"/sessions/v1/"+second));
        QVERIFY(!QFileInfo::exists(restored+"/sessions/v1/personal"));
        QVERIFY(read(restored+"/state/"+first+".memory.json").contains("approved memory"));
        const auto settings=document(restored+"/state/settings-workspace-"+first+".json")["values"].toObject();
        QCOMPARE(settings["mw.core/zoom"].toInt(),125);
        QVERIFY(!settings.contains("security/credentials"));
        QVERIFY(!QFileInfo::exists(restored+"/state/api-token.json"));
        QVERIFY(!QFileInfo::exists(restored+"/state/projects.json"));
        QVERIFY(!QFileInfo::exists(f.temp.path()+"/registry/"+first+".binding"));
        QCOMPARE(execute("mw_project",{"bind-restored",f.temp.path()+"/registry",restored+"/sessions",restored+"/files"}),0);
        QVERIFY(QFileInfo::exists(f.temp.path()+"/registry/"+first+".binding"));
        QVERIFY(read(f.sessions+"/v1/"+first+"/main.jsonl").contains("ProjectOneOnlyMarker"));

        mw::team::Conversation taskCopy(restored+"/team/"+first);
        const auto reopened=object(taskCopy.open(task,question,{}));
        QCOMPARE(reopened["phase"].toString(),QString("paused"));
        QCOMPARE(taskCopy.modelRemaining(),7);
        QVERIFY(taskCopy.elapsedLimitMs()>0);
        const auto userTarget=f.temp.path()+"/restored-user";
        QVERIFY(object(f.bundle.restore("user","personal",userPackage,readyDeployment,userTarget,true,false)).contains("target"));
        QVERIFY(read(userTarget+"/sessions/v1/personal/main.jsonl").contains("PersonalOnlyMarker"));
        QVERIFY(!QFileInfo::exists(userTarget+"/sessions/v1/"+first));
        const auto legacy=f.temp.path()+"/legacy.json",old=f.temp.path()+"/restored-v2";
        QCOMPARE(execute("mw_session_backup",{"export","project",first,f.sessions,legacy,f.state}),0);
        QCOMPARE(object(f.bundle.restore("project",first,legacy,readyDeployment,old,true,false))["format"].toInt(),2);
        QVERIFY(read(old+"/sessions/v1/"+first+"/main.jsonl").contains("ProjectOneOnlyMarker"));
        const auto spec=f.temp.path()+"/selection.json", deployment=f.temp.path()+"/deployment.json";
        const auto cliPackage=f.temp.path()+"/from-cli.json", cliTarget=f.temp.path()+"/from-cli";
        QVERIFY(write(spec,encode(f.select())) && write(deployment,encode(readyDeployment)));
        QCOMPARE(execute("mw_work_backup",{"export","project",first,f.profile,spec,cliPackage}),0);
        QCOMPARE(execute("mw_work_backup",{"preflight","project",first,cliPackage,deployment,cliTarget}),0);
        QVERIFY(!QFileInfo::exists(cliTarget));
        QCOMPARE(execute("mw_work_backup",{"restore","project",first,cliPackage,deployment,cliTarget}),0);
        QVERIFY(QFileInfo::exists(cliTarget+"/work-restore.json"));
        qInfo("Both CLI and core paths verified scoped bundles, optional files, paused tasks, migration and E v2 import");
    }

    void invalidAndInterrupted()
    {
        Fixture f;
        QVERIFY(f.valid);
        QVERIFY(f.saveProject().contains("sha256"));
        const auto destination=f.temp.path()+"/new";
        const QJsonObject unavailableDeployment{{"packages",QJsonArray{}}};
        const auto preview=object(f.bundle.restore("project",first,f.output,unavailableDeployment,destination,false,false));
        QCOMPARE(preview["state"].toString(),QString("disabled"));
        QCOMPARE(preview["missing"].toArray().size(),1);
        QCOMPARE(object(f.bundle.restore("project",first,f.output,unavailableDeployment,destination,true,false)),
            error(ErrorCode::NotFound));
        QCOMPARE(object(f.bundle.restore("project",first,f.output,readyDeployment,destination,false,false,512)),
            error(ErrorCode::Unavailable));
        QVERIFY(!QFileInfo::exists(destination));

        auto reject=[&](QJsonObject modified,const QString &name,bool reseal) {
            const auto file=f.temp.path()+"/bad-"+name+".json";
            if (reseal) {
                modified.remove("manifestSha256");
                modified.insert("manifestSha256",sha(encode(modified)));
            }
            return write(file,encode(modified)) &&
                object(f.bundle.restore("project",first,file,readyDeployment,destination,true,false))==error(ErrorCode::Conflict) &&
                !QFileInfo::exists(destination);
        };
        auto corrupt=document(f.output);
        corrupt["metadata"]=QJsonObject{};
        QVERIFY(reject(corrupt,"changed",false));
        auto removed=document(f.output);
        auto files=removed["files"].toObject();
        files.remove("files/Report/quarter.xlsx");
        removed["files"]=files;
        QVERIFY(reject(removed,"missing",true));
        auto swap=document(f.output);
        files=swap["files"].toObject();
        const auto a=files["files/Report/quarter.xlsx"].toObject(),b=files["files/Other/quarter.xlsx"].toObject();
        files["files/Report/quarter.xlsx"]=b;
        files["files/Other/quarter.xlsx"]=a;
        swap["files"]=files;
        QVERIFY(reject(swap,"swapped",true));

        QCOMPARE(object(f.bundle.restore("project",first,f.output,readyDeployment,destination,true,false,0,[]{return true;})),
            error(ErrorCode::Cancelled));
        QVERIFY(!QFileInfo::exists(destination));
        QVERIFY(QDir(f.temp.path()).entryList({".mw-work-restore-*"},QDir::Dirs|QDir::Hidden).isEmpty());
        QVERIFY(QDir().mkpath(destination));
        QCOMPARE(object(f.bundle.restore("project",first,f.output,readyDeployment,destination,true,false)),error(ErrorCode::Invalid));
        const auto disabled=f.temp.path()+"/disabled";
        const auto recovered=object(f.bundle.restore("project",first,f.output,unavailableDeployment,disabled,true,true));
        QCOMPARE(recovered["state"].toString(),QString("disabled"));
        QVERIFY(QFileInfo::exists(disabled+"/work-restore.json"));
        qInfo("Missing package, limited space, tampering, same-name swap, existing target and interrupted restore verified");
    }

    void temporaryRestart()
    {
        Fixture f;
        QVERIFY(f.valid);
        TemporaryRig r;
        r.start();
        r.launch("memory-first");
        const QString marker="TemporaryOnlyMarker-9deef2";
        QJsonObject append{{"sessionId","main"},{"operationId","op-one"},{"turnId","turn-one"},
            {"kind","user"},{"text",marker},{"expectedSeq","0"}};
        QCOMPARE(r.call("write","append",append)["seq"].toString(),QString("1"));
        QCOMPARE(r.call("write","append",append)["seq"].toString(),QString("1"));
        QCOMPARE(r.call("read","list",{{"sessionId","main"},{"after","0"},{"limit",20}})
            ["events"].toArray().first().toObject()["text"].toString(),marker);
        append["text"]="tampered";
        QCOMPARE(r.call("write","append",append),error(ErrorCode::Conflict));
        r.stop("memory-first");
        r.launch("memory-second");
        QCOMPARE(r.call("read","lookup",{{"sessionId","main"},{"operationId","op-one"}})["found"].toBool(true),false);
        QVERIFY(r.call("read","list",{{"sessionId","main"},{"after","0"},{"limit",20}})["events"].toArray().isEmpty());
        r.stop("memory-second");

        QVERIFY(f.saveProject().contains("sha256"));
        const auto unpacked=QByteArray::fromBase64(document(f.output)["base"].toObject()["base64"].toString().toLatin1());
        QVERIFY(!unpacked.contains(marker.toUtf8()));
        QDirIterator files(f.temp.path(),QDir::Files|QDir::Hidden,QDirIterator::Subdirectories);
        while (files.hasNext())
            QVERIFY2(!read(files.next()).contains(marker.toUtf8()),qPrintable(files.filePath()));
        qInfo("Real temporary store process restarted empty; persistent fixture and backup scan found zero markers");
    }
};
}
QTEST_GUILESS_MAIN(BackupTest)
#include "verify_backup.moc"
