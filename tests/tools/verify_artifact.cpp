#include "kernel/bus_controller.h"
#include "sdk/plugin_host.h"
#include "plugins/storage/artifact/publication.h"
#include "plugins/storage/artifact/viewer.h"
#include <QLineEdit>
#include <QCryptographicHash>
#ifndef Q_OS_WIN
#include <csignal>
#include <sys/resource.h>
#endif
#include <QDir>
#include <QJsonDocument>
#include <QJsonObject>
#include <QJsonArray>
#include <QProcess>
#include <QTemporaryDir>
#include <QtTest>
#include <QSaveFile>

namespace {
using namespace mw::kernel;
using namespace mw::core;
using namespace mw::sdk;

QString bin(const QString &name)
{
    return QCoreApplication::applicationDirPath()+"/"+name
#ifdef Q_OS_WIN
        +".exe"
#endif
        ;
}

QJsonObject run(const QStringList &args)
{
    QProcess process;
    process.start(bin("mw_storage_artifact"),args);
    if (!process.waitForFinished(10000) || process.exitStatus()!=QProcess::NormalExit)
        return {{"error","PROCESS"}};
    if (process.exitCode())
        return {{"error",QString::fromUtf8(process.readAllStandardError()).trimmed()}};
    return QJsonDocument::fromJson(process.readAllStandardOutput()).object();
}

bool writeFile(const QString &path,const QByteArray &data)
{
    QSaveFile f(path);
    return f.open(QIODevice::WriteOnly) && f.write(data)==data.size() && f.commit();
}

struct Fixture {
    QTemporaryDir temp{QDir::current().filePath("artifact-XXXXXX")};
    QString state=temp.path()+"/state", inbox=temp.path()+"/inbox", dest=temp.path()+"/out", moved=temp.path()+"/moved";
    QString project="p-1234567890abcdef1234567890abcdef";
    Fixture()
    {
        QDir().mkpath(state);
        QDir().mkpath(inbox);
        QDir().mkpath(dest);
        writeFile(inbox+"/source","draft v1");
    }
    QJsonObject registration(const QString &operation="op1",const QString &artifact={})
    {
        return {{"projectId",project},{"operationId",operation},{"artifactId",artifact},{"taskId","task-1"},
                {"name",QString::fromUtf8(u8"报告.txt")},{"type","text-plain"},{"source","source"},{"inputs",QJsonArray{}}};
    }
    QJsonObject local(const QString &method,const QJsonObject &ref,QStringList args={})
    {
        return run(QStringList{method,state,project,ref["artifactId"].toString(),ref["version"].toString()}+args);
    }
};

struct Client : Plugin {
    Context *ctx=nullptr;
    Result<void> activate(Context &context) override { ctx=&context; return std::monostate{}; }
    void deactivate(StopReason) override { ctx=nullptr; }
};
struct Rig {
    SteadyClock clock;
    Client client;
    PluginHost host{client,{{},{"resource","write"},{},{}},[](const JsonValue &){return true;},[](int){}};
    Supervisor supervisor{clock,qEnvironmentVariable("MW_TEST_GUARD")};
    BusController bus{supervisor,clock};
    void start(const Fixture &f,const QString &reader="coordinator")
    {
        BusController::Plan plan;
        const QString service="artifact.index@1", writer="artifact.write@1";
        plan["client"].scope=plan["resource"].scope="wsA";
        plan["resource"].provide={service,writer};
        plan["client"].bindings.insert("resource",Binding{service,"resource",{},std::nullopt,true});
        plan["client"].bindings.insert("write",Binding{writer,"resource",{},std::nullopt,true});
        bus.setDemandProgram("resource",bin("mw_storage_artifact"),{"serve",f.state,f.project,f.inbox,"wsA","coordinator","chat,files,capabilities,coordinator"});
        QObject::connect(&bus,&BusController::connectionPrepared,&host,
            [this](const QString &instance,const JsonValue &message) {
                if (!instance.startsWith("demand-"))
                    QVERIFY(std::holds_alternative<std::monostate>(host.acceptControl(message)));
            });
        QVERIFY(std::holds_alternative<std::monostate>(bus.start(bin("mw_system_bus"),"resource-test",1,{},plan,1)));
        QTRY_VERIFY(bus.active());
        QVERIFY(std::holds_alternative<std::monostate>(bus.admit(reader,"client",{})));
        QTRY_VERIFY(host.state()==PluginHost::State::Online);
    }
    QJsonObject call(const QString &method,const QJsonObject &args)
    {
        if (!client.ctx)
            return {};
        std::optional<Result<JsonValue>> reply;
        auto params=JsonValue::parse(QJsonDocument(args).toJson(QJsonDocument::Compact));
        auto request=client.ctx->call(method=="register" ? "write" : "resource",method,std::get<JsonValue>(params),
            [&reply](Result<JsonValue> result){reply=std::move(result);},5000);
        QElapsedTimer timer;
        timer.start();
        while (!reply && timer.elapsed()<6000)
            QTest::qWait(10);
        if (!reply)
            return {};
        if (auto e=std::get_if<Error>(&*reply)) {
            qInfo() << method << errorCodeName(e->code) << e->message;
            return {{"error",errorCodeName(e->code)}};
        }
        return QJsonDocument::fromJson(std::get<QByteArray>(std::get<JsonValue>(*reply).toJson())).object();
    }
};

class ArtifactTest : public QObject {
    Q_OBJECT
private slots:
    void registerAndResolve()
    {
        Fixture f;
        Rig writer;
        writer.start(f);
        const auto meta=writer.call("register",f.registration());
        QCOMPARE(meta["status"].toString(),QString("staged"));
        QCOMPARE(writer.call("register",f.registration()),meta);
        QVERIFY(writeFile(f.inbox+"/source","draft v2"));
        QCOMPARE(writer.call("register",f.registration())["error"].toString(),QString("CONFLICT"));
        const auto second=writer.call("register",f.registration("op2",meta["artifactId"].toString()));
        QCOMPARE(second["artifactId"],meta["artifactId"]);
        QCOMPARE(second["generation"].toInt(),2);
        QVERIFY(second["version"]!=meta["version"]);
        QJsonObject ref{{"projectId",f.project},{"version",meta["version"]},{"artifactId",meta["artifactId"]}};
        for (const QString reader : {"chat","files","capabilities"}) {
            Rig view;
            view.start(f,reader);
            QCOMPARE(view.call("resolve",ref),meta);
            QCOMPARE(view.call("register",f.registration())["error"].toString(),QString("DENIED"));
            auto wrong=ref;
            wrong["projectId"]="p-other";
            QCOMPARE(view.call("resolve",wrong)["error"].toString(),QString("DENIED"));
            auto page=view.call("list",{{"projectId",f.project},{"offset",0},{"limit",1}});
            QVERIFY(page["more"].toBool());
            QCOMPARE(page["items"].toArray().size(),1);
        }
        const auto preview=f.local("preview",second);
        QCOMPARE(preview["before"].toString(),QString("draft v1"));
        QCOMPARE(preview["after"].toString(),QString("draft v2"));
    }

    void failedPublication()
    {
        namespace exportFile=mw::artifact;
        Fixture f;
        const auto directory=exportFile::directoryIdentity(f.dest);
        QVERIFY(!directory.isEmpty());
        const auto path=f.dest+"/result.txt";
        const auto rejected=exportFile::publish(f.dest,directory,"result.txt","draft",
            [](const QString &){return false;});
        QCOMPARE(std::get<Error>(rejected).code,ErrorCode::Unavailable);
        QVERIFY(!QFileInfo::exists(path));
        const auto collided=exportFile::publish(f.dest,directory,"result.txt","draft",
            [&](const QString &){return writeFile(path,"existing");});
        QCOMPARE(std::get<Error>(collided).code,ErrorCode::Conflict);
        QFile file(path);
        QVERIFY(file.open(QIODevice::ReadOnly));
        QCOMPARE(file.readAll(),QByteArray("existing"));
        file.close();
        QVERIFY(QFile::remove(path));
        QCOMPARE(QDir(f.dest).entryList(QDir::Files | QDir::Hidden).size(),0);
#ifndef Q_OS_WIN
        // 由内核拒绝超限写入，确认未进入意图阶段。
        struct rlimit original{};
        QCOMPARE(getrlimit(RLIMIT_FSIZE,&original),0);
        const auto oldSignal=std::signal(SIGXFSZ,SIG_IGN);
        const struct rlimit bounded{16,original.rlim_max};
        QCOMPARE(setrlimit(RLIMIT_FSIZE,&bounded),0);
        bool intended=false;
        const auto shortWrite=exportFile::publish(f.dest,directory,"result.txt",QByteArray(4096,'x'),
            [&](const QString &){intended=true;return true;});
        const auto restored=setrlimit(RLIMIT_FSIZE,&original);
        std::signal(SIGXFSZ,oldSignal);
        QCOMPARE(restored,0);
        QCOMPARE(std::get<Error>(shortWrite).code,ErrorCode::Unavailable);
        QVERIFY(!intended);
        QVERIFY(!QFileInfo::exists(path));
#endif
    }

    void interruptedPublication()
    {
        Fixture f;
        Rig writer;
        writer.start(f);
        const auto row=writer.call("register",f.registration());
        QCOMPARE(row["status"].toString(),QString("staged"));
        const auto filename=f.state+"/"+f.project+".artifacts.json";
        QFile db(filename);
        QVERIFY(db.open(QIODevice::ReadOnly));
        auto journal=QJsonDocument::fromJson(db.readAll()).object();
        db.close();
        // 保留真实发布产生的身份，模拟终态回执未写。
        const QStringList target{f.dest,"result.txt"};
        const auto proof=f.local("plan",row,target)["proof"].toString();
        QCOMPARE(f.local("approve",row,target+QStringList{proof})["status"].toString(),QString("published"));
        QVERIFY(db.open(QIODevice::ReadOnly));
        journal=QJsonDocument::fromJson(db.readAll()).object();
        db.close();
        auto rows=journal["rows"].toObject();
        const auto version=row["version"].toString();
        auto pending=rows[version].toObject();
        auto receipt=pending["export"].toObject();
        receipt["state"]="pending";
        pending["export"]=receipt;
        rows[version]=pending;
        journal["rows"]=rows;
        QVERIFY(writeFile(filename,QJsonDocument(journal).toJson(QJsonDocument::Compact)));
        QCOMPARE(f.local("resolve",row)["status"].toString(),QString("presentUnconfirmed"));
        QCOMPARE(f.local("approve",row,target+QStringList{proof})["error"].toString(),QString("UNKNOWN_OUTCOME"));
        QVERIFY(QFile::remove(f.dest+"/result.txt"));
        QCOMPARE(f.local("resolve",row)["status"].toString(),QString("unknown"));
        QCOMPARE(f.local("plan",row,target)["error"].toString(),QString("UNKNOWN_OUTCOME"));
        QVERIFY(!QFileInfo::exists(f.dest+"/result.txt"));
    }

    void viewerApproval()
    {
        Fixture f;
        Rig writer;
        writer.start(f);
        QCOMPARE(writer.call("register",f.registration())["status"].toString(),QString("staged"));
        Viewer viewer(f.state,f.project);
        viewer.show();
        auto button=viewer.findChild<QPushButton *>("approveExport");
        QVERIFY(button && button->isEnabled());
        const auto name=f.dest+"/viewer.txt";
        auto respond=[&](QMessageBox::StandardButton decision){
            QTimer advance,timeout;
            timeout.setSingleShot(true);
            int phase=0;
            connect(&advance,&QTimer::timeout,&viewer,[&]{
                auto modal=QApplication::activeModalWidget();
                if (auto chooser=qobject_cast<QFileDialog *>(modal)) {
                    if (phase!=0) return;
                    auto edit=chooser->findChild<QLineEdit *>("fileNameEdit");
                    QVERIFY(edit);
                    edit->setText(name);
                    ++phase;
                    QMetaObject::invokeMethod(chooser,"accept",Qt::QueuedConnection);
                } else if (auto question=qobject_cast<QMessageBox *>(modal)) {
                    if (phase!=1 || !question->text().contains("SHA-256")) return;
                    ++phase;
                    question->button(decision)->click();
                }
            });
            connect(&timeout,&QTimer::timeout,&viewer,[]{
                if (auto modal=QApplication::activeModalWidget()) modal->close();
            });
            timeout.start(12000);
            advance.start(100);
            button->click();
            QCOMPARE(phase,2);
        };
        respond(QMessageBox::No);
        QVERIFY(!QFileInfo::exists(name));
        respond(QMessageBox::Yes);
        QFile exported(name);
        QVERIFY(exported.open(QIODevice::ReadOnly));
        QCOMPARE(exported.readAll(),QByteArray("draft v1"));
        viewer.close();
        QCOMPARE(run({"list",f.state,f.project,"0"})["items"].toArray().at(0).toObject()["status"].toString(),
                 QString("published"));
    }

    void exportAndInspect()
    {
        Fixture f;
        Rig writer;
        writer.start(f);
        const auto row=writer.call("register",f.registration());
        QCOMPARE(row["status"].toString(),QString("staged"));
        const QString name=u8"交付.txt",path=f.dest+"/"+name;
        const QStringList args{f.dest,name};
        auto plan=f.local("plan",row,args);
        QVERIFY(plan.contains("proof"));
        QVERIFY(!QFileInfo::exists(path));
        QCOMPARE(f.local("approve",row,args+QStringList{"false"})["error"].toString(),QString("CONFLICT"));
        QVERIFY(writeFile(path,"keep this"));
        QCOMPARE(f.local("approve",row,args+QStringList{plan["proof"].toString()})["error"].toString(),QString("CONFLICT"));
        QFile existing(path);
        QVERIFY(existing.open(QIODevice::ReadOnly));
        QCOMPARE(existing.readAll(),QByteArray("keep this"));
        existing.close();
        QVERIFY(QFile::remove(path));
        QVERIFY(QDir().rename(f.dest,f.moved));
        QVERIFY(QDir().mkdir(f.dest));
        QCOMPARE(f.local("approve",row,args+QStringList{plan["proof"].toString()})["error"].toString(),QString("CONFLICT"));
        QVERIFY(!QFileInfo::exists(path));
        plan=f.local("plan",row,args);
        QVERIFY(plan.contains("proof"));
        const auto result=f.local("approve",row,args+QStringList{plan["proof"].toString()});
        QCOMPARE(result["status"].toString(),QString("published"));
        QVERIFY(existing.open(QIODevice::ReadOnly));
        QCOMPARE(existing.readAll(),QByteArray("draft v1"));
        existing.close();
        QCOMPARE(f.local("approve",row,args+QStringList{plan["proof"].toString()})["error"].toString(),QString("CONFLICT"));
        const QString moved=f.dest+"/renamed.txt";
        QVERIFY(QFile::rename(path,moved));
        QCOMPARE(f.local("resolve",row)["status"].toString(),QString("missing"));
        QCOMPARE(f.local("locate",row,{f.dest,"renamed.txt"})["status"].toString(),QString("published"));
        QVERIFY(writeFile(moved,"modified"));
        QCOMPARE(f.local("resolve",row)["status"].toString(),QString("stale"));
        QCOMPARE(f.local("locate",row,{f.dest,"renamed.txt"})["error"].toString(),QString("CONFLICT"));
        QVERIFY(QDir().rename(f.dest,f.dest+"-new"));
        QCOMPARE(f.local("resolve",row)["status"].toString(),QString("needsRebind"));
    }
};
}
QTEST_MAIN(ArtifactTest)
#include "verify_artifact.moc"
