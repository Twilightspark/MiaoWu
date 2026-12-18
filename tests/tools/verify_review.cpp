#include "plugins/code/review/review.h"
#include "plugins/code/review/repository.h"
#include <QCryptographicHash>
#include <QDir>
#include <QJsonArray>
#include <QJsonDocument>
#include <QProcess>
#include <QSaveFile>
#include <QTemporaryDir>
#include <QtTest>

namespace {
using namespace mw::code;
using namespace mw::core;

QString sha(const QByteArray &bytes)
{
    return QString::fromLatin1(QCryptographicHash::hash(bytes,QCryptographicHash::Sha256).toHex());
}
QByteArray bytes(const QJsonObject &object) {return QJsonDocument(object).toJson(QJsonDocument::Compact);}
bool save(const QString &path,const QByteArray &data)
{
    QSaveFile file(path);
    return file.open(QIODevice::WriteOnly) && file.write(data)==data.size() && file.commit();
}
QByteArray load(const QString &path)
{
    QFile file(path);
    return file.open(QIODevice::ReadOnly) ? file.readAll() : QByteArray{};
}
QJsonObject object(const Result<QJsonObject> &result)
{
    if (const auto failure=std::get_if<Error>(&result))
        return {{"error",errorCodeName(failure->code)}};
    return std::get<QJsonObject>(result);
}
QJsonObject error(ErrorCode value) {return {{"error",errorCodeName(value)}};}

struct Fixture {
    QTemporaryDir temp{QDir::current().filePath("review-XXXXXX")};
    QString root=temp.path()+"/project";
    QString branch="miaowu-review-test";
    Review review{{temp.path()+"/state","p-12340000000000000000000000000000",temp.path()+"/copies",{}},
        temp.path()+"/runs",temp.path()+"/release",QString(64,'7'),branch};
    QString binding=QString(32,'3');
    QByteArray original="int percent(){return 20;}\n";
    QByteArray patched="int percent(){return 25;}\n";
    QString path=u8"源码.cpp";
    QString run="job-review";
    QJsonObject patch, copy, report;
    bool valid=false;

    Fixture()
    {
        for (const auto &dir : {root,review.workspace.state,review.workspace.output,review.runs,review.ledger})
            if (!QDir().mkpath(dir))
                return;
        const auto &workspace=review.workspace;
        if (!save(workspace.state+"/projects.json",bytes({{"format",1},{"projects",QJsonObject{{workspace.project,root}}}})) ||
            !save(workspace.state+"/"+workspace.project+".binding",binding.toLatin1()) ||
            !save(root+"/"+path,original))
            return;
        const QJsonArray fileList{QJsonObject{{"path",path},{"sha256",sha(original)}}};
        const QJsonArray edits{QJsonObject{{"offset",original.indexOf("20")},{"before","20"},{"after","25"}}};
        patch={{"projectId",workspace.project},{"binding",binding},{"files",fileList},
            {"changes",QJsonArray{QJsonObject{{"path",path},{"sha256",sha(original)},{"edits",edits}}}}};
        auto prepare=patch;
        prepare["proof"]=object(workspace.run("preview",patch))["proof"];
        copy=object(workspace.run("copy",prepare));
        if (!copy.contains("copyId") || !QDir().mkdir(review.runs+"/"+run))
            return;
        QJsonArray phases;
        for (const auto name : {"configure","build","test"})
            phases.append(QJsonObject{{"phase",name},{"status","passed"},{"exit",0}});
        report={{"jobId",run},{"copyId",copy["copyId"]},{"toolchainSha256",review.toolchain},
            {"status","passed"},{"endedAtPhase","test"},{"phases",phases},
            {"files",QJsonArray{QJsonObject{{"path",path},{"sha256",sha(patched)}}}}};
        valid=writeReport();
    }
    bool writeReport() const {return save(review.runs+"/"+run+"/runner-report.json",bytes(report));}
    QJsonObject inputs(bool passed=true) const
    {
        auto request=patch;
        request["copyId"]=copy["copyId"];
        request["jobId"]=passed ? run : QString{};
        request["reportSha256"]=passed ? sha(bytes(report)) : QString{};
        request["opinion"]=QString::fromUtf8(u8"已复核增长率及测试范围。");
        return request;
    }
    QJsonObject release(const QString &action,bool passed=true,const QString &base={}) const
    {
        return {{"review",inputs(passed)},{"base",base},{"action",action}};
    }
    QString planId(const QJsonObject &request)
    {
        return object(review.run("plan",request))["operationId"].toString();
    }
    QJsonObject lookup(const QString &id) {return object(review.run("status",{{"operationId",id}}));}
    bool clean() const {return load(root+"/"+path)==original;}
};

QByteArray git(const QString &program,const QString &root,const QStringList &args)
{
    QProcess process;
    process.setWorkingDirectory(root);
    process.start(program,QStringList{"-c","core.autocrlf=false","-c","user.name=Fixture",
        "-c","user.email=fixture@example.invalid","-c","commit.gpgsign=false"}+args);
    if (!process.waitForFinished(10000) || process.exitStatus()!=QProcess::NormalExit || process.exitCode()) {
        qWarning().noquote()<<process.errorString()<<process.readAllStandardError();
        return QByteArray("ERROR");
    }
    return process.readAllStandardOutput();
}

class ReviewTest : public QObject {
    Q_OBJECT
private slots:
    void mergeOriginal()
    {
        Fixture f;
        QVERIFY(f.valid);
        const auto request=f.release("merge");
        const auto id=f.planId(request);
        QCOMPARE(id.size(),64);
        QCOMPARE(object(f.review.run("merge",request)),error(ErrorCode::Denied));
        QCOMPARE(object(f.review.run("plan",f.release("merge",false))),error(ErrorCode::Disabled));
        QVERIFY(save(f.root+"/notes.txt","user changes"));
        QVERIFY(save(f.root+"/"+f.path,"external edit"));
        QCOMPARE(object(f.review.run("merge",request,id)),error(ErrorCode::Conflict));
        QCOMPARE(load(f.root+"/"+f.path),QByteArray("external edit"));
        QVERIFY(save(f.root+"/"+f.path,f.original));
        QCOMPARE(object(f.review.run("merge",request,id)),error(ErrorCode::Conflict));
    }
    void mergeRecovery()
    {
        Fixture f;
        QVERIFY(f.valid);
        const auto request=f.release("merge");
        const auto id=f.planId(request);
        QVERIFY(save(f.root+"/notes.txt","user changes"));
        QCOMPARE(object(f.review.run("merge",request,id,[]{return true;})),error(ErrorCode::UnknownOutcome));
        QCOMPARE(load(f.root+"/"+f.path),f.patched);
        QCOMPARE(load(f.root+"/notes.txt"),QByteArray("user changes"));
        const auto status=f.lookup(id);
        QCOMPARE(status["state"].toString(),QString("merged"));
        QVERIFY(save(f.root+"/"+f.path,"later edit"));
        QCOMPARE(object(f.review.run("merge",request,id)),status);
        QCOMPARE(load(f.root+"/"+f.path),QByteArray("later edit"));
    }
    void releaseAndStale()
    {
        Fixture f;
        QVERIFY(f.valid);
        const auto details=object(f.review.run("inspect",f.inputs()));
        QVERIFY(details["tested"].toBool());
        const auto apply=f.release("apply");
        const auto id=f.planId(apply);
        QVERIFY(!id.isEmpty());
        QCOMPARE(object(f.review.run("apply",apply)),error(ErrorCode::Denied));
        QVERIFY(f.clean());
        QCOMPARE(f.lookup(id),error(ErrorCode::NotFound));
        auto changed=apply;
        auto note=changed["review"].toObject();
        note["opinion"]="Different approved text";
        changed["review"]=note;
        QCOMPARE(object(f.review.run("apply",changed,id)),error(ErrorCode::Denied));
        auto originalReport=f.report;
        f.report["status"]="failed";
        QVERIFY(f.writeReport());
        QCOMPARE(object(f.review.run("apply",apply,id)),error(ErrorCode::Conflict));
        f.report=originalReport;
        QVERIFY(f.writeReport());
        QVERIFY(save(f.root+"/"+f.path,"int percent(){return 22;}\n"));
        QCOMPARE(object(f.review.run("apply",apply,id)),error(ErrorCode::Conflict));
        QVERIFY(load(f.root+"/"+f.path).contains("22"));
        QCOMPARE(f.lookup(id),error(ErrorCode::NotFound));
        qInfo("Unapproved, changed review, retired report and concurrent source edit left no delivery");
    }

    void fallbackAndRecovery()
    {
        Fixture f;
        QVERIFY(f.valid);
        QCOMPARE(object(f.review.run("plan",f.release("apply",false))),error(ErrorCode::Disabled));
        const auto exportRequest=f.release("export",false);
        const auto exportId=f.planId(exportRequest);
        QVERIFY(!exportId.isEmpty());
        const auto exported=object(f.review.run("export",exportRequest,exportId));
        QCOMPARE(exported["state"].toString(),QString("published"));
        QVERIFY(exported["name"].toString().endsWith(".patch.json"));
        QVERIFY(load(f.review.ledger+"/"+exported["name"].toString()).contains("miaowu-patch-v1"));

        const auto apply=f.release("apply");
        const auto id=f.planId(apply);
        QVERIFY(!id.isEmpty());
        QCOMPARE(object(f.review.run("apply",apply,id,[]{return true;})),error(ErrorCode::UnknownOutcome));
        const Review restarted=f.review;
        const auto status=object(restarted.run("status",{{"operationId",id}}));
        QCOMPARE(status["state"].toString(),QString("published"));
        QCOMPARE(object(restarted.run("apply",apply,id)),status);
        const auto data=QJsonDocument::fromJson(load(f.review.ledger+"/"+status["name"].toString())).object();
        QCOMPARE(data["format"].toString(),QString("miaowu-reviewed-copy-v1"));
        QCOMPARE(QByteArray::fromBase64(data["payload"].toArray().first().toObject()["base64"].toString().toLatin1()),f.patched);
        QCOMPARE(object(restarted.run("plan",f.release("commit",true,QString(40,'1')))),error(ErrorCode::Disabled));
        QVERIFY(f.clean());
        QCOMPARE(QDir(f.review.ledger).entryList({"*.copy.json"},QDir::Files).size(),1);
        qInfo("Fallback patch exported, applied delivery re-opened, duplicate operation converged with original untouched");
    }

    void localGit()
    {
        Fixture f;
        QVERIFY(f.valid);
        auto &review=f.review;
        const auto program=QDir::fromNativeSeparators(qEnvironmentVariable("MW_TEST_REVIEW_GIT"));
        QVERIFY(!program.isEmpty());
        review.workspace.git=program;
        QVERIFY(git(program,f.root,{"init","-q"})!="ERROR");
        QVERIFY(git(program,f.root,{"add","--",f.path})!="ERROR");
        QVERIFY(git(program,f.root,{"commit","-qm","baseline"})!="ERROR");
        QVERIFY(git(program,f.root,{"branch",f.branch})!="ERROR");
        const auto base=QString::fromLatin1(git(program,f.root,{"rev-parse","HEAD"}).trimmed());
        QVERIFY(base.size()>=40);
        const auto calls=f.release("commit",true,base);
        QCOMPARE(object(review.run("plan",calls)),error(ErrorCode::Denied));
        const auto apply=f.release("apply");
        const auto a=f.planId(apply);
        QVERIFY(!a.isEmpty());
        QCOMPARE(object(review.run("apply",apply,a))["state"].toString(),QString("published"));
        const auto id=f.planId(calls);
        QVERIFY(!id.isEmpty());
        QCOMPARE(object(review.run("commit",calls)),error(ErrorCode::Denied));
        const auto ref="refs/heads/"+f.branch;
        const auto alternate=QString::fromLatin1(git(program,f.root,{"commit-tree","HEAD^{tree}","-p",base,
            "-m","Concurrent local fixture revision"}).trimmed());
        QVERIFY(alternate!=base && alternate.size()==base.size());
        QVERIFY(git(program,f.root,{"update-ref",ref,alternate,base})!="ERROR");
        QCOMPARE(object(review.run("commit",calls,id)),error(ErrorCode::Conflict));
        QVERIFY(git(program,f.root,{"update-ref",ref,base,alternate})!="ERROR");
        const auto checksum=sha(load(f.root+"/.git/index"));
        QCOMPARE(object(review.run("commit",calls,id,[]{return true;})),error(ErrorCode::UnknownOutcome));
        const Review restarted=review;
        const auto committed=object(restarted.run("status",{{"operationId",id}}));
        QCOMPARE(committed["state"].toString(),QString("committed"));
        QCOMPARE(object(restarted.run("commit",calls,id)),committed);
        QCOMPARE(git(program,f.root,{"rev-list","--count",base+".."+ref}).trimmed(),QByteArray("1"));
        QCOMPARE(git(program,f.root,{"show",ref+":"+f.path}),f.patched);
        QCOMPARE(git(program,f.root,{"rev-parse","HEAD"}).trimmed(),base.toLatin1());
        QCOMPARE(sha(load(f.root+"/.git/index")),checksum);
        QVERIFY(f.clean());
        qInfo("Concurrent ref rejected, interrupted CAS recovered one commit, work tree and index unchanged");
    }
};
}

QTEST_GUILESS_MAIN(ReviewTest)
#include "verify_review.moc"
