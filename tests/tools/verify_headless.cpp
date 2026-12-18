#include "entry/headless/mailbox.h"
#include <QCryptographicHash>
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
QByteArray data(const QString &file)
{
    QFile input(file);
    return input.open(QIODevice::ReadOnly) ? input.readAll() : QByteArray{};
}

bool store(const QString &file,const QByteArray &bytes)
{
    QSaveFile out(file);
    return out.open(QIODevice::WriteOnly) && out.write(bytes)==bytes.size() && out.commit();
}

bool store(const QString &file,const QJsonObject &value)
{
    return store(file,QJsonDocument(value).toJson(QJsonDocument::Compact));
}

QString executable(const QDir &root,const QString &name)
{
#ifdef Q_OS_WIN
    return root.filePath(name+".exe");
#else
    return root.filePath(name);
#endif
}

QProcessEnvironment headlessEnvironment()
{
    auto env=QProcessEnvironment::systemEnvironment();
    for (const auto &key : {"DISPLAY","WAYLAND_DISPLAY","QT_QPA_PLATFORM","QT_PLUGIN_PATH","XDG_SESSION_TYPE"})
        env.remove(key);
    return env;
}

struct Call {int exit=-1; QByteArray output,diagnostics;};
Call run(const QDir &runtime,const QString &program,const QStringList &args)
{
    QProcess child;
    child.setWorkingDirectory(runtime.absolutePath());
    child.setProcessEnvironment(headlessEnvironment());
    child.start(executable(runtime,program),args);
    if (!child.waitForStarted(5000) || !child.waitForFinished(15000)) {
        child.kill();
        child.waitForFinished(2000);
        return {};
    }
    return {child.exitCode(),child.readAllStandardOutput(),child.readAllStandardError()};
}

QJsonObject parse(const QByteArray &bytes) {return QJsonDocument::fromJson(bytes).object();}
}

class VerifyHeadless : public QObject {
    Q_OBJECT
private slots:
    void packaged()
    {
        const auto location=qEnvironmentVariable("MW_HEADLESS_RUNTIME");
        const QDir runtime(location.isEmpty() ? QDir::current().filePath("runtime") : location);
        const auto raw=data(runtime.filePath("profile-headless-check.json"));
        QVERIFY(!raw.isEmpty());
        const auto profile=parse(raw);
        const auto scope=profile["lock"].toObject()["slots"].toObject()["headless"].toObject()["scope"].toString();
        QVERIFY(workspaceId(scope));
        QVERIFY(!QFileInfo::exists(executable(runtime,"mw_desktop")));
        const auto activated=runtime.filePath("check-data/profiles/"+profile["stateProfile"].toString());
        const auto registry=activated+"/project-registry", inbox=activated+"/headless";
        const auto sample=activated+"/fixture";
        QVERIFY(QDir().mkpath(registry) && QDir().mkpath(inbox) && QDir().mkpath(sample));
        QVERIFY(store(sample+"/test.txt",QByteArray("synthetic headless sample")));
        QVERIFY(store(registry+"/projects.json",QJsonObject{{"format",1},{"projects",QJsonObject{{scope,sample}}}}));
        const auto tree=run(runtime,"mw_storage_resource",{"tree",registry,scope});
        QCOMPARE(tree.exit,0);
        const auto bound=parse(tree.output)["binding"].toString();
        QVERIFY(!bound.isEmpty());
        const auto grant=run(runtime,"mw_storage_resource",{"prepare",registry,scope,bound,"test.txt"});
        QCOMPARE(grant.exit,0);
        const auto chosen=run(runtime,"mw_storage_resource",{"choose",registry,scope,bound,"test.txt",parse(grant.output)["proof"].toString()});
        QCOMPARE(chosen.exit,0);
        const auto chosenData=parse(chosen.output);
        const QJsonObject selected{{"operation","describe"},{"projectId",scope},{"binding",bound},
                                   {"resourceId",chosenData["resourceId"]},{"revision",chosenData["revision"]}};
        const QString readId="req-"+QString(32,'1'),exportId="req-"+QString(32,'2'),
                      forbiddenId="req-"+QString(32,'3'),foreignId="req-"+QString(32,'4'),
                      statusId="req-"+QString(32,'5');
        const auto submission=activated+"/submission.json";
        auto queue=[&](const QString &id,const QString &verb,const QJsonObject &target,const QString &project){
            if (!store(submission,QJsonObject{{"format",1},{"requestId",id},{"workspace",project},{"action",verb},
                                              {"target",target},{"expectedRevision","0"}}))
                return -1;
            return run(runtime,"mw_headless_entry",{"submit",inbox,submission}).exit;
        };
        QCOMPARE(queue(readId,"start",selected,scope),4);
        QCOMPARE(queue(readId,"start",selected,scope),4);
        QCOMPARE(queue(readId,"export",{},scope),3);
        QCOMPARE(queue(exportId,"export",{},scope),4);
        QCOMPARE(queue(forbiddenId,"start",{{"operation","overwrite"}},scope),4);
        QCOMPARE(queue(foreignId,"start",selected,"p-"+QString(32,'a')),4);
        QCOMPARE(queue(statusId,"status",{{"requestId",readId}},scope),4);
        const QString digest=QString::fromLatin1(QCryptographicHash::hash(raw,QCryptographicHash::Sha256).toHex());
        const QStringList arguments{"--check-profile","headless-check",digest};
        QProcess first;
        first.setProcessEnvironment(headlessEnvironment());
        first.setWorkingDirectory(runtime.absolutePath());
        first.start(executable(runtime,"MiaoWu"),arguments);
        QVERIFY(first.waitForStarted(5000));
        QTRY_VERIFY_WITH_TIMEOUT(QFileInfo::exists(inbox+"/headless.lock"),7000);
        const auto contender=run(runtime,"MiaoWu",arguments);
        QCOMPARE(contender.exit,3);
        QVERIFY(contender.diagnostics.contains("Profile already running"));
        QVERIFY(first.state()==QProcess::NotRunning || first.waitForFinished(20000));
        const auto stdoutLog=first.readAllStandardOutput();
        qInfo().noquote()<<QString::fromUtf8(stdoutLog).trimmed();
        qInfo().noquote()<<QString::fromUtf8(first.readAllStandardError()).trimmed();
        QCOMPARE(first.exitStatus(),QProcess::NormalExit);
        QCOMPARE(first.exitCode(),0);
        QVERIFY(stdoutLog.contains("stopped residual=0"));

        const auto receipt=run(runtime,"mw_headless_entry",{"receipt",inbox,readId});
        QCOMPARE(receipt.exit,0);
        QCOMPARE(parse(receipt.output)["state"].toString(),QString("completed"));
        QCOMPARE(parse(receipt.output)["result"].toObject()["sha256"].toString(),chosenData["sha256"].toString());
        const auto waiting=run(runtime,"mw_headless_entry",{"receipt",inbox,exportId});
        QCOMPARE(waiting.exit,4);
        QCOMPARE(parse(waiting.output)["state"].toString(),QString("waitingInput"));
        QCOMPARE(run(runtime,"mw_headless_entry",{"receipt",inbox,forbiddenId}).exit,3);
        QCOMPARE(run(runtime,"mw_headless_entry",{"receipt",inbox,foreignId}).exit,3);
        QCOMPARE(run(runtime,"mw_headless_entry",{"receipt",inbox,statusId}).exit,0);
        QVERIFY(store(inbox+"/"+exportId+".receipt.1.json",data(inbox+"/"+readId+".receipt.1.json")));
        QCOMPARE(run(runtime,"mw_headless_entry",{"receipt",inbox,exportId}).exit,3);
        qInfo("completed=1 waiting_input=1 denied=2 duplicate_requests=1 forged_receipts_accepted=0");
    }
};

QTEST_GUILESS_MAIN(VerifyHeadless)
#include "verify_headless.moc"
