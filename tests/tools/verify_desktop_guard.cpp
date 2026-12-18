#include "plugins/desktop/guard/lease.h"

#include <QCoreApplication>
#include <QDir>
#include <QFile>
#include <QJsonDocument>
#include <QLocalServer>
#include <QProcess>
#include <QTemporaryDir>
#include <QTest>
#include <QTimer>
#include <QUuid>

using namespace mw::desktop;
const QString scope="fixture-workspace";

static bool signalStop(const QString &directory)
{
    QFile signal(QDir(directory).filePath("qa-stop"));
    return signal.open(QIODevice::WriteOnly) && signal.write("stop")==4;
}

static int child(const QString &directory)
{
    GuardLease lease(directory,scope);
    if (!lease.arm())
        return 2;
    QTimer pulse;
    quint64 ticks=0;
    QObject::connect(&pulse,&QTimer::timeout,&pulse,[&]{
        if (QFile::exists(QDir(directory).filePath("qa-stop"))) {
            const auto stopped=lease.halt("stopped");
            QCoreApplication::exit(stopped ? 0 : 3);
        } else if (++ticks%10==0 && !lease.refresh()) {
            QCoreApplication::exit(4);
        }
    });
    pulse.setTimerType(Qt::PreciseTimer);
    pulse.start(15);
    return QCoreApplication::exec();
}

class VerifyDesktopGuard : public QObject {
    Q_OBJECT
private slots:
    void faults()
    {
        qint64 worst=0;
        for (const auto &caseName : {"normal","model-stalled","bus-lost","primary-closed"}) {
            qint64 localWorst=0;
            for (int attempt=0;attempt<5;++attempt) {
                QTemporaryDir directory(QDir::current().filePath("mw-h03-XXXXXX"));
                QVERIFY(directory.isValid());
                QProcess background;
                QLocalServer broker;
                const bool model=qstrcmp(caseName,"model-stalled")==0;
                const bool primary=qstrcmp(caseName,"primary-closed")==0;
                const bool bus=qstrcmp(caseName,"bus-lost")==0;
                if (model || primary) {
                    background.start(QCoreApplication::applicationFilePath(),{"--stall-qa-child"});
                    QVERIFY(background.waitForStarted(3000));
                }
                if (bus)
                    QVERIFY(broker.listen("mw-h03-"+QUuid::createUuid().toString(QUuid::Id128)));
                QProcess guard;
                guard.start(QCoreApplication::applicationFilePath(),{"--qa-child",directory.path()});
                QVERIFY(guard.waitForStarted(3000));
                QTRY_VERIFY_WITH_TIMEOUT(guardState(directory.path())["state"]=="armed",3000);
                const auto generation=guardState(directory.path())["generation"].toString();
                QVERIFY(guardAllows(directory.path(),scope,generation));
                QVERIFY(!guardAllows(directory.path(),"foreign",generation));
                int accepted=0;
                if (guardAllows(directory.path(),scope,generation)) ++accepted;
                if (bus)
                    broker.close();
                if (primary) {
                    background.kill();
                    QVERIFY(background.waitForFinished(2000));
                }
                const auto start=desktopClock();
                QVERIFY(signalStop(directory.path()));
                QTRY_VERIFY_WITH_TIMEOUT(!guardAllows(directory.path(),scope,generation),1000);
                localWorst=qMax(localWorst,desktopClock()-start);
                QVERIFY(guard.state()==QProcess::NotRunning || guard.waitForFinished(2000));
                QCOMPARE(guard.exitCode(),0);
                QCOMPARE(guardState(directory.path())["state"].toString(),QString("stopped"));
                for (int after=0;after<5;++after)
                    if (guardAllows(directory.path(),scope,generation)) ++accepted;
                QCOMPARE(accepted,1);
                if (background.state()!=QProcess::NotRunning) {
                    background.kill();
                    QVERIFY(background.waitForFinished(2000));
                }
            }
            worst=qMax(worst,localWorst);
            qInfo("%s repeats=5 max_latch_ms=%lld commits_after_stop=0",caseName,
                  static_cast<long long>(localWorst));
        }
        QVERIFY(worst<=1000);
    }

    void lossAndRearm()
    {
        QTemporaryDir directory(QDir::current().filePath("mw-h03-XXXXXX"));
        QVERIFY(directory.isValid());
        QProcess guard;
        guard.start(QCoreApplication::applicationFilePath(),{"--qa-child",directory.path()});
        QVERIFY(guard.waitForStarted(2000));
        QTRY_VERIFY_WITH_TIMEOUT(guardState(directory.path())["state"]=="armed",2000);
        const auto old=guardState(directory.path())["generation"].toString();
        GuardLease competing(directory.path(),scope);
        QVERIFY(!competing.ready());
        QVERIFY(!competing.arm());
        guard.kill();
        QVERIFY(guard.waitForFinished(2000));
        const auto started=desktopClock();
        QTRY_VERIFY_WITH_TIMEOUT(!guardAllows(directory.path(),scope,old),1000);
        const auto expiry=desktopClock()-started;
        QVERIFY(expiry<=750);
        GuardLease replacement(directory.path(),scope);
        QVERIFY(replacement.ready());
        QVERIFY(!guardAllows(directory.path(),scope,old));
        QVERIFY(replacement.arm());
        const auto next=replacement.generation();
        QVERIFY(next!=old && guardAllows(directory.path(),scope,next));
        QVERIFY(replacement.halt("paused"));
        QVERIFY(!guardAllows(directory.path(),scope,next));
        qInfo("lost_pulse_ms=%lld stale_generation_denied=1",static_cast<long long>(expiry));
    }
};

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args=app.arguments();
    if (args.size()==3 && args[1]=="--qa-child")
        return child(args[2]);
    if (args.size()==2 && args[1]=="--stall-qa-child")
        return app.exec();
    VerifyDesktopGuard suite;
    return QTest::qExec(&suite,argc,argv);
}
#include "verify_desktop_guard.moc"
