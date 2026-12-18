#include "entry/headless/handoff.h"
#include "entry/headless/mailbox.h"
#include <QCryptographicHash>
#include <QDateTime>
#include <QDir>
#include <QFile>
#include <QFileInfo>
#include <QJsonDocument>
#include <QProcess>
#include <QProcessEnvironment>
#include <QSaveFile>
#include <QTest>

using namespace mw::headless;
namespace {
QByteArray load(const QString &path)
{
    QFile file(path);
    return file.open(QIODevice::ReadOnly) ? file.readAll() : QByteArray{};
}

bool write(const QString &path,const QByteArray &body)
{
    QSaveFile file(path);
    return file.open(QIODevice::WriteOnly) && file.write(body)==body.size() && file.commit();
}

QJsonObject parse(const QByteArray &bytes) {return QJsonDocument::fromJson(bytes).object();}

QString executable(const QDir &root,const QString &name)
{
#ifdef Q_OS_WIN
    return root.filePath(name+".exe");
#else
    return root.filePath(name);
#endif
}

struct Fixture {
    QDir runtime;
    QString scope,inbox,descriptor;
    QJsonObject resource;
    explicit Fixture(QString path):runtime(path)
    {
        const auto raw=load(runtime.filePath("profile-headless-check.json"));
        if (raw.isEmpty()) return;
        const auto lock=parse(raw);
        scope=lock["lock"].toObject()["slots"].toObject()["headless"].toObject()["scope"].toString();
        descriptor=QString::fromLatin1(QCryptographicHash::hash(raw,QCryptographicHash::Sha256).toHex());
        const auto state=runtime.filePath("check-data/profiles/"+lock["stateProfile"].toString());
        inbox=state+"/headless";
        const auto registry=state+"/project-registry", work=state+"/fixture";
        if (!QDir().mkpath(inbox) || !QDir().mkpath(registry) || !QDir().mkpath(work)) return;
        if (!write(work+"/evidence.txt","synthetic resident") ||
            !write(registry+"/projects.json",QJsonDocument(QJsonObject{{"format",1},{"projects",QJsonObject{{scope,work}}}})
                       .toJson(QJsonDocument::Compact))) return;
        const auto binding=run({"tree",registry,scope})["binding"].toString();
        const auto proof=run({"prepare",registry,scope,binding,"evidence.txt"})["proof"].toString();
        const auto chosen=run({"choose",registry,scope,binding,"evidence.txt",proof});
        if (!chosen.isEmpty())
            resource={{"projectId",scope},{"binding",binding},{"resourceId",chosen["resourceId"]},{"revision",chosen["revision"]}};
    }

    QJsonObject run(const QStringList &args)
    {
        QProcess command;
        start(command,"mw_storage_resource",args);
        if (!command.waitForStarted(3000) || !command.waitForFinished(5000) || command.exitCode()!=0) return {};
        return parse(command.readAllStandardOutput());
    }

    void start(QProcess &child,const QString &program,const QStringList &args)
    {
        child.setWorkingDirectory(runtime.absolutePath());
        auto env=QProcessEnvironment::systemEnvironment();
        for (const auto &key : {"DISPLAY","WAYLAND_DISPLAY","QT_PLUGIN_PATH","QT_QPA_PLATFORM"}) env.remove(key);
        child.setProcessEnvironment(env);
        child.start(executable(runtime,program),args);
    }

    bool queue(Mailbox &mail,const QString &id,const QString &action,const QJsonObject &target={},const QString &revision="0")
    {
        return mail.enqueue({{"format",1},{"requestId",id},{"action",action},{"workspace",scope},
                             {"target",target},{"expectedRevision",revision}});
    }

    QString state(Mailbox &mail,const QString &id)
    {
        bool valid=false;
        const auto latest=mail.latest(id,valid);
        return valid && latest ? latest->value("state").toString() : QString{};
    }
};
QString req(char digit) {return "req-"+QString(32,QChar::fromLatin1(digit));}
}

class VerifyResident : public QObject {
    Q_OBJECT
private slots:
    void approvedAndRecovered()
    {
        const auto where=qEnvironmentVariable("MW_HEADLESS_RUNTIME",QDir::current().filePath("runtime"));
        Fixture fixture(where);
        QVERIFY(workspaceId(fixture.scope) && !fixture.resource.isEmpty());
        QCOMPARE(fixture.resource.size(),4);
        Mailbox mail(fixture.inbox);
        QVERIFY(mail.initialize());
        const auto exportRequest=req('1'),interrupted=req('2'),stale=req('3'),pause=req('4'),unpause=req('5'),stop=req('6');
        QVERIFY(fixture.queue(mail,exportRequest,"export",fixture.resource));
        QVERIFY(fixture.queue(mail,interrupted,"start",{{"operation","describe"}}));
        QVERIFY(mail.append(interrupted,"task-interrupted","running","fixtureInterrupted"));
        QProcess active;
        fixture.start(active,"MiaoWu",{"--check-profile","headless-check",fixture.descriptor});
        QVERIFY(active.waitForStarted(5000));
        QTRY_COMPARE_WITH_TIMEOUT(fixture.state(mail,exportRequest),QString("waitingInput"),6000);
        QTRY_COMPARE_WITH_TIMEOUT(fixture.state(mail,interrupted),QString("needsReview"),6000);
        QVERIFY(QDir(fixture.inbox).entryList({"*.export.json"},QDir::Files).isEmpty());
        QVERIFY(fixture.queue(mail,pause,"pause"));
        QTRY_COMPARE_WITH_TIMEOUT(fixture.state(mail,pause),QString("completed"),6000);
        QVERIFY(reviewable(mail,exportRequest).isEmpty());
        QVERIFY(fixture.queue(mail,unpause,"unpause"));
        QTRY_COMPARE_WITH_TIMEOUT(fixture.state(mail,unpause),QString("completed"),6000);
        const auto view=reviewable(mail,exportRequest);
        QVERIFY(!view.isEmpty());
        const auto currentGeneration=view["generation"];
        QVERIFY(mail.writeControl(stale+".approval.json",{{"format",1},{"resumeId",stale},{"source",exportRequest},
             {"revision",view["revision"]},{"taskId",view["taskId"]},{"generation",QString(32,'0')},{"workspace",fixture.scope},
             {"expires",QString::number(QDateTime::currentMSecsSinceEpoch()+5000)}}));
        QVERIFY(fixture.queue(mail,stale,"resume",{{"requestId",exportRequest}},"1"));
        QTRY_COMPARE_WITH_TIMEOUT(fixture.state(mail,stale),QString("denied"),6000);
        QCOMPARE(reviewable(mail,exportRequest)["generation"],currentGeneration);
        QVERIFY(authorize(mail,exportRequest,17).isEmpty());
        const auto fresh=authorize(mail,exportRequest,view["revision"].toInt());
        QVERIFY(requestId(fresh));
        QTRY_COMPARE_WITH_TIMEOUT(fixture.state(mail,fresh),QString("completed"),8500);
        QCOMPARE(fixture.state(mail,exportRequest),QString("completed"));
        QCOMPARE(QDir(fixture.inbox).entryList({"*.export.json"},QDir::Files).size(),1);
        QVERIFY(authorize(mail,exportRequest,view["revision"].toInt()).isEmpty());
        QVERIFY(fixture.queue(mail,req('7'),"cancel",{{"requestId",interrupted}},"2"));
        QTRY_COMPARE_WITH_TIMEOUT(fixture.state(mail,interrupted),QString("cancelled"),6000);
        QVERIFY(fixture.queue(mail,stop,"shutdown"));
        QVERIFY(active.state()==QProcess::NotRunning || active.waitForFinished(15000));
        QCOMPARE(active.exitCode(),0);
        QCOMPARE(fixture.state(mail,stop),QString("completed"));
        QCOMPARE(mail.readControl("resident.json")["state"].toString(),QString("stopped"));
        QVERIFY(active.readAllStandardOutput().contains("stopped residual=0"));
        qInfo("stale_approval_accepted=0 interruptions_need_review=1 exports=1 target_cancelled=1");
    }

    void withoutApproval()
    {
        const auto where=qEnvironmentVariable("MW_HEADLESS_NO_APPROVAL",QDir::current().filePath("runtime-no-approval"));
        Fixture fixture(where);
        QVERIFY(workspaceId(fixture.scope) && !fixture.resource.isEmpty());
        Mailbox mail(fixture.inbox);
        QVERIFY(fixture.queue(mail,req('8'),"export",fixture.resource));
        QProcess active;
        fixture.start(active,"MiaoWu",{"--check-profile","headless-check",fixture.descriptor});
        QVERIFY(active.waitForStarted(5000));
        QTRY_COMPARE_WITH_TIMEOUT(fixture.state(mail,req('8')),QString("waitingInput"),6500);
        QVERIFY(reviewable(mail,req('8')).isEmpty());
        QVERIFY(authorize(mail,req('8'),1).isEmpty());
        QVERIFY(QDir(fixture.inbox).entryList({"*.export.json"},QDir::Files).isEmpty());
        QVERIFY(fixture.queue(mail,req('9'),"shutdown"));
        QVERIFY(active.state()==QProcess::NotRunning || active.waitForFinished(15000));
        QCOMPARE(active.exitCode(),0);
        qInfo("without_approval executions=0");
    }
};

QTEST_GUILESS_MAIN(VerifyResident)
#include "verify_headless_resident.moc"
