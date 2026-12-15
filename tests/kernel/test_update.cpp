#include "kernel/update_transaction.h"
#include "core/json_value.h"
#include <QCryptographicHash>
#include <QDir>
#include <QFile>
#include <QProcess>
#include <QTemporaryDir>
#include <QtTest>
#include <cstdio>

using namespace mw::core;
using namespace mw::kernel;
namespace {
const QString format = "demo-v1";
#ifdef Q_OS_WIN
const QString entry = "kernel.exe";
#else
const QString entry = "kernel";
#endif

bool write(const QString &path,const QByteArray &bytes)
{
    QFile file(path);
    return file.open(QIODevice::WriteOnly | QIODevice::Truncate) && file.write(bytes) == bytes.size() && file.flush();
}
QByteArray read(const QString &path)
{
    QFile file(path);
    return file.open(QIODevice::ReadOnly) ? file.readAll() : QByteArray{};
}
QByteArray sha(const QByteArray &bytes) { return QCryptographicHash::hash(bytes,QCryptographicHash::Sha256).toHex(); }
template<typename T> bool ok(const Result<T> &result)
{ return !std::holds_alternative<Error>(result); }

QMap<QString,Release> approvals()
{
    QMap<QString,Release> result;
    for (const auto &name : {QString("first"),QString("next"),QString("foreign"),QString("oldData")})
        result.insert(name,{name,name=="foreign" ? QStringLiteral("other-os") : hostReleasePlatform(),
            name=="oldData" ? QStringLiteral("demo-v0") : format,true,entry,
            {{entry,sha(name.toUtf8())},{"lock.json",sha("{}")}}});
    return result;
}
Maintenance hooks()
{
    return {[](const QStringList &)->Result<void> {return std::monostate{};},
        [](const Release &)->Result<void> {return std::monostate{};},
        []()->Result<void> {return std::monostate{};},{}};
}
bool executable(const QString &path,const QByteArray &contents)
{
    return write(path,contents) && QFile::setPermissions(path,QFile::ReadOwner|QFile::WriteOwner|QFile::ExeOwner);
}
bool seed(const QString &root)
{
    for (const auto &row : approvals()) {
        const auto path = root+"/bundles/"+row.id;
        if (!QDir().mkpath(path) || !executable(path+"/"+entry,row.id.toUtf8()) || !write(path+"/lock.json","{}"))
            return false;
    }
    UpdateTransaction tx(root,hostReleasePlatform(),format,approvals());
    const auto acquired = tx.acquire();
    if (!ok<void>(acquired)) {
        qWarning().noquote() << std::get<Error>(acquired).message;
        return false;
    }
    const auto installed = tx.update("first",{"echoA"},hooks());
    if (!ok<Selection>(installed))
        qWarning().noquote() << std::get<Error>(installed).message;
    return ok<Selection>(installed);
}
int worker(const QString &root,int point)
{
    UpdateTransaction tx(root,hostReleasePlatform(),format,approvals());
    if (!ok<void>(tx.acquire()))
        return 2;
    auto maintenance = hooks();
    maintenance.observe = [point](UpdatePoint stage) {
        if (int(stage) == point) {
            std::puts("CHECKPOINT");
            std::fflush(stdout);
            QThread::sleep(60);
        }
    };
    return ok<Selection>(tx.update("next",{"echoA"},maintenance)) ? 0 : 1;
}
}

class UpdateTest : public QObject {
    Q_OBJECT
private slots:
    void interruptedUpdate()
    {
        QVERIFY(!hostReleasePlatform().isEmpty());
        for (int phase=0;phase<=5;++phase)
            for (int attempt=0;attempt<3;++attempt) {
                QTemporaryDir dir(QDir::current().filePath("update cuts-XXXXXX"));
                QVERIFY(dir.isValid() && seed(dir.path()));
                QProcess child;
                child.start(QCoreApplication::applicationFilePath(),{"--worker",dir.path(),QString::number(phase)});
                QVERIFY(child.waitForStarted(5000));
                QByteArray notification;
                QDeadlineTimer deadline(10000);
                while (!notification.contains("CHECKPOINT") && !deadline.hasExpired()) {
                    child.waitForReadyRead(50);
                    notification += child.readAllStandardOutput();
                    if (child.state()==QProcess::NotRunning)
                        break;
                }
                QVERIFY(notification.contains("CHECKPOINT"));
                {
                    UpdateTransaction competing(dir.path(),hostReleasePlatform(),format,approvals());
                    const auto locked = competing.acquire();
                    QVERIFY(std::holds_alternative<Error>(locked) && std::get<Error>(locked).code==ErrorCode::Busy);
                }
                child.kill();
                QVERIFY(child.waitForFinished(5000));
                UpdateTransaction reopened(dir.path(),hostReleasePlatform(),format,approvals());
                QVERIFY(ok<void>(reopened.acquire()));
                const auto selected = reopened.recover();
                QVERIFY2(ok<Selection>(selected),!ok<Selection>(selected) ? qPrintable(std::get<Error>(selected).message) : "");
                const auto &slot = std::get<Selection>(selected);
                const auto committed = phase>=int(UpdatePoint::PointerReplaced);
                QCOMPARE(slot.release,QString(committed ? "next" : "first"));
                QCOMPARE(slot.generation,quint64(committed ? 2 : 1));
                qInfo().nospace() << "phase=" << phase << " attempt=" << attempt+1 << " gen=" << slot.generation
                    << " active_sha=" << sha(read(dir.filePath("active.json"))) << " writer=exclusive";
            }
    }

    void preflightAndRollback()
    {
        QTemporaryDir dir(QDir::current().filePath("update checks-XXXXXX"));
        QVERIFY(dir.isValid() && seed(dir.path()));
        UpdateTransaction tx(dir.path(),hostReleasePlatform(),format,approvals());
        QVERIFY(ok<void>(tx.acquire()));
        const auto path = dir.filePath("active.json");
        const auto old = read(path);
        int stopped=0,resumed=0;
        auto check = hooks();
        check.quiesce = [&](const QStringList &)->Result<void> { ++stopped;return std::monostate{}; };
        check.resumeOld = [&]()->Result<void> { ++resumed;return std::monostate{}; };
        check.verifyIsolated=[](const Release &)->Result<void> {return Error{ErrorCode::Unavailable,"trial refused"};};
        for (auto name : {"foreign","oldData"}) {
            QVERIFY(!ok<Selection>(tx.update(name,{"echoA"},check)));
            QCOMPARE(stopped,0);
        }
        QVERIFY(!ok<Selection>(tx.update("next",{"echoA"},check)));
        QCOMPARE(stopped,1);
        QCOMPARE(resumed,1);
        QCOMPARE(read(path),old);
        auto next = tx.update("next",{"echoA"},hooks());
        QVERIFY(ok<Selection>(next));
        QCOMPARE(std::get<Selection>(next).generation,quint64(3));
        const auto reverted = tx.rollback(hooks());
        QVERIFY(ok<Selection>(reverted));
        QCOMPARE(std::get<Selection>(reverted).release,QString("first"));
        QCOMPARE(std::get<Selection>(reverted).generation,quint64(4));
    }

    void corruptPointer()
    {
        QTemporaryDir dir(QDir::current().filePath("update corrupt-XXXXXX"));
        QVERIFY(dir.isValid() && seed(dir.path()));
        UpdateTransaction tx(dir.path(),hostReleasePlatform(),format,approvals());
        QVERIFY(ok<void>(tx.acquire()));
        const auto next = tx.update("next",{"echoA"},hooks());
        QVERIFY(ok<Selection>(next));
        const auto pointer = dir.filePath("active.json");
        auto valid = read(pointer);
        auto unknown = valid;
        unknown.replace("\"generation\":\"2\"","\"generation\":\"93\"");
        QVERIFY(unknown != valid && write(pointer,unknown));
        QVERIFY(!ok<Selection>(tx.recover()));
        QCOMPARE(read(pointer),unknown);
        auto wrong = valid;
        wrong.replace(std::get<Selection>(next).digest,QByteArray(64,'a'));
        QVERIFY(wrong != valid && write(pointer,wrong));
        QVERIFY(!ok<Selection>(tx.recover()));
        QCOMPARE(read(pointer),wrong);
        QVERIFY(write(pointer,"{\"gener"));
        const auto restored = tx.recover();
        QVERIFY(ok<Selection>(restored));
        QCOMPARE(std::get<Selection>(restored).generation,quint64(3));
        QCOMPARE(std::get<Selection>(restored).release,QString("first"));
        QVERIFY(write(dir.filePath("bundles/first/lock.json"),"tampered"));
        QVERIFY(write(pointer,"{}"));
        QVERIFY(!ok<Selection>(tx.recover()));
        QCOMPARE(read(pointer),QByteArray("{}"));
    }

    void launcherUsesPinnedIndex()
    {
        QTemporaryDir dir(QDir::current().filePath("update app-XXXXXX"));
        QVERIFY(dir.isValid());
        const auto base=dir.filePath("bundles/only");
        QVERIFY(QDir().mkpath(base));
        const auto self=read(QCoreApplication::applicationFilePath());
        QVERIFY(!self.isEmpty() && executable(base+"/"+entry,self) && write(base+"/lock.json","{}"));
        Release row{"only",hostReleasePlatform(),format,true,entry,{{entry,sha(self)},{"lock.json",sha("{}")}}};
        JsonValue::Object entries;
        for(auto it=row.files.cbegin();it!=row.files.cend();++it)
            entries.emplace(it.key(),JsonValue(QString::fromLatin1(it.value())));
        JsonValue record(JsonValue::Object{{"id",JsonValue(row.id)},{"entry",JsonValue(row.entry)},
            {"approved",JsonValue(true)},{"platform",JsonValue(row.platform)},{"data",JsonValue(row.dataFormat)},
            {"files",JsonValue(std::move(entries))}});
        const auto index = std::get<QByteArray>(JsonValue(JsonValue::Array{record}).toJson());
        QVERIFY(write(dir.filePath("release-index.json"),index));
        const auto launcher=qEnvironmentVariable("MW_TEST_LAUNCHER");
        QVERIFY(!launcher.isEmpty());
        QProcess process;
#ifdef Q_OS_WIN
        auto env=QProcessEnvironment::systemEnvironment();
        env.insert("PATH",QCoreApplication::applicationDirPath()+";"+env.value("PATH"));
        process.setProcessEnvironment(env);
#endif
        process.start(launcher,{"--activate-installed",dir.path(),QString::fromLatin1(sha(index)),row.id});
        QVERIFY(process.waitForFinished(15000));
        QVERIFY2(process.exitCode()==0,process.readAllStandardError());
        QVERIFY(process.readAllStandardOutput().contains("Active generation 1"));
        process.start(launcher,{"--installed",dir.path(),QString::fromLatin1(sha(index))});
        QVERIFY(process.waitForFinished(15000));
        QVERIFY2(process.exitCode()==0,process.readAllStandardError());
        QVERIFY(process.readAllStandardOutput().contains("Verified installed slot executed"));
        {
            QLockFile previousKernel(dir.filePath("runtime.lock"));
            QVERIFY(previousKernel.tryLock(0));
            process.start(launcher,{"--activate-installed",dir.path(),QString::fromLatin1(sha(index)),row.id});
            QVERIFY(process.waitForFinished(10000));
            QCOMPARE(process.exitCode(),3);
            QVERIFY(process.readAllStandardError().contains("runtime lock"));
        }
        process.start(launcher,{"--installed",dir.path(),QString(64,'a')});
        QVERIFY(process.waitForFinished(10000));
        QCOMPARE(process.exitCode(),3);
        QVERIFY(process.readAllStandardError().contains("trusted digest"));
    }
};

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args=app.arguments();
    if (args.value(1)=="--check-demo")
        return 0;
    if (args.value(1)=="--installed-demo") {
        QLockFile writer(args.value(2)+"/runtime.lock");
        writer.setStaleLockTime(0);
        if (!writer.tryLock(0))
            return 3;
        std::puts("Verified installed slot executed");
        return 0;
    }
    if (args.value(1)=="--worker")
        return worker(args.value(2),args.value(3).toInt());
    UpdateTest test;
    return QTest::qExec(&test,argc,argv);
}
#include "test_update.moc"
