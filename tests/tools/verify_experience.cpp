#include <QtTest>
#include <QDateTime>
#include <QFile>
#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QProcess>
#include <QTemporaryDir>

namespace {
QString binary(const char *name)
{
    auto path=QCoreApplication::applicationDirPath()+"/"+QString::fromLatin1(name);
#ifdef Q_OS_WIN
    path+=".exe";
#endif
    return path;
}
const QString project="p-"+QString(32,'a'),other="p-"+QString(32,'b');

struct Response {int code;QJsonObject value;QByteArray error;};

Response run(const QString &program,const QStringList &args,const QJsonObject &input={},
             const QProcessEnvironment &environment=QProcessEnvironment::systemEnvironment())
{
    QProcess process;
    process.setProcessEnvironment(environment);
    process.start(program,args);
    if (!process.waitForStarted(5000))
        return {-1,{},process.errorString().toUtf8()};
    process.write(QJsonDocument(input).toJson(QJsonDocument::Compact));
    process.closeWriteChannel();
    if (!process.waitForFinished(8000))
        return {-1,{},process.errorString().toUtf8()};
    return {process.exitCode(),QJsonDocument::fromJson(process.readAllStandardOutput()).object(),
            process.readAllStandardError()};
}

class ExperienceTest : public QObject {
    Q_OBJECT
private slots:
    void permissionsAndReplay()
    {
        QTemporaryDir temporary(QDir::currentPath()+"/g01-fixture-XXXXXX");
        QVERIFY2(temporary.isValid(),qPrintable(temporary.errorString()));
        const auto root=QDir::fromNativeSeparators(QFileInfo(temporary.path()).canonicalFilePath());
        const auto state=root+"/experience",sources=root+"/sources",authority=root+"/authority",text=root+"/sample.txt";
        QVERIFY(QDir().mkdir(state));
        QVERIFY(QDir().mkdir(sources));
        QVERIFY(QDir().mkdir(authority));
        QFile sample(text);
        const QByteArray correction("G01_CAPTURE_SUMMARY_3829");
        QVERIFY(sample.open(QIODevice::WriteOnly));
        QCOMPARE(sample.write("Quarterly results."),qint64(18));
        sample.close();
        auto environment=QProcessEnvironment::systemEnvironment();
        environment.insert("MW_KNOWLEDGE_AUTHORITY",authority);
        const auto written=run(binary("mw_knowledge"),{"put",sources,project,"report","new",text},{},environment);
        QCOMPARE(written.code,0);
        const auto sourceRevision=written.value["revision"].toString();
        QVERIFY(!sourceRevision.isEmpty());
        const auto located=run(binary("mw_knowledge_space"),{"find",sources,authority,project,"knowledge"},{{"query","Quarterly"}});
        QCOMPARE(located.code,0);
        const auto source=located.value["matches"].toArray().at(0).toObject()["ref"].toObject();
        QVERIFY(!source.isEmpty());
        const auto call=[&](const QString &method,const QJsonObject &input={},const QString &scope=project) {
            return run(binary("mw_storage_experience"),{method,state,sources,authority,scope},input);
        };
        QJsonObject proposed{{"operationId",QString(32,'2')},{"expectedRevision",0},{"scope",project},
            {"temporary",false},{"source",source},{"sessionId","main"},{"correction",QString::fromLatin1(correction)},
            {"expiresAt",static_cast<double>(QDateTime::currentSecsSinceEpoch()+60)},
            {"condition",QJsonObject{{"feature","retrieval"},{"sample","quarter"},{"prefer","recent"}}}};
        const auto initial=call("status");
        QCOMPARE(initial.code,0);
        QCOMPARE(initial.value["enabled"].toBool(),false);
        QCOMPARE(initial.value["revision"].toInt(),0);
        QCOMPARE(call("propose",proposed).code,3);
        QVERIFY(QDir(state).entryList(QDir::Files).isEmpty());
        QCOMPARE(call("configure",{{"operationId",QString(32,'1')},{"expectedRevision",0},{"enabled",true}}).code,0);
        proposed["expectedRevision"]=1;
        auto changed=proposed;
        changed["temporary"]=true;
        QCOMPARE(call("propose",changed).code,3);
        QCOMPARE(call("propose",proposed,other).code,3);
        changed=proposed;
        changed["scope"]=other;
        QCOMPARE(call("propose",changed).code,3);
        changed=proposed;
        changed["expiresAt"]=1;
        QCOMPARE(call("propose",changed).code,3);
        const auto accepted=call("propose",proposed);
        QCOMPARE(accepted.code,0);
        QCOMPARE(call("propose",proposed).value,accepted.value);
        changed=proposed;
        changed["correction"]="Changed receipt";
        QCOMPARE(call("propose",changed).code,3);
        QCOMPARE(call("list").value["entries"].toArray().size(),1);
        QCOMPARE(call("list",{},other).value["entries"].toArray().size(),0);
        QFile saved(state+"/"+project+".experience.json");
        QVERIFY(saved.open(QIODevice::ReadOnly));
        QVERIFY(!saved.readAll().contains(correction));
        saved.close();

        const auto gone=run(binary("mw_knowledge"),{"revoke",sources,project,"report",sourceRevision},{},environment);
        QCOMPARE(gone.code,0);
        QCOMPARE(call("list").value["entries"].toArray().size(),0);
        changed=proposed;
        changed["operationId"]=QString(32,'3');
        changed["expectedRevision"]=2;
        QCOMPARE(call("propose",changed).code,3);
        const QJsonObject forget{{"operationId",QString(32,'4')},{"expectedRevision",2},
            {"experienceId",QString(32,'2')}};
        const auto forgotten=call("invalidate",forget);
        QCOMPARE(forgotten.code,0);
        QCOMPARE(call("invalidate",forget).value,forgotten.value);
        QCOMPARE(call("configure",{{"operationId",QString(32,'5')},{"expectedRevision",3},{"enabled",false}}).code,0);
        QCOMPARE(call("status").value["enabled"].toBool(),false);
        QCOMPARE(call("list").value["entries"].toArray().size(),0);
        qInfo("G01 disabled zero capture, temporary and cross-project denied, consent, receipt replay, source revocation, forget and pause");
    }
};
}

QTEST_GUILESS_MAIN(ExperienceTest)
#include "verify_experience.moc"
