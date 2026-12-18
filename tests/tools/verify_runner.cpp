#include "kernel/bus_controller.h"
#include "sdk/plugin_host.h"
#include <QCryptographicHash>
#include <QDir>
#include <QJsonArray>
#include <QJsonDocument>
#include <QProcess>
#include <QSaveFile>
#include <QTcpServer>
#include <QTemporaryDir>
#include <QtTest>

namespace {
using namespace mw::core;
using namespace mw::kernel;
using namespace mw::sdk;

QString bin(const QString &name)
{
    return QCoreApplication::applicationDirPath()+"/"+name
#ifdef Q_OS_WIN
        +".exe"
#endif
        ;
}
QString digest(const QByteArray &data) {return QString::fromLatin1(QCryptographicHash::hash(data,QCryptographicHash::Sha256).toHex());}
QByteArray encode(const QJsonObject &object) {return QJsonDocument(object).toJson(QJsonDocument::Compact);}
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

struct Fixture {
    QTemporaryDir temp{QDir::current().filePath("runner-XXXXXX")};
    QString source=temp.path()+"/input",out=temp.path()+"/jobs",config=temp.path()+"/toolchain.json";
    QString pin=QString(64,'0');
    Fixture()
    {
        QDir().mkpath(source);
        QDir().mkpath(out);
    }
    bool approve(const QString &exe)
    {
        QJsonObject tools;
        for (const QString name : {"cmake","g++","ninja","ctest"}) {
            const auto bytes=load("/usr/bin/"+name);
            if (bytes.isEmpty()) return false;
            tools[name]=digest(bytes);
        }
        const auto bytes=load(exe);
        if (bytes.isEmpty()) return false;
        const auto raw=encode({{"format",1},{"tools",tools},
            {"backend",QJsonObject{{"path",exe},{"sha256",digest(bytes)}}}});
        pin=digest(raw);
        return save(config,raw);
    }
    QStringList options() const {return {source,out,config,pin};}
    QJsonObject input(const QString &name,const QMap<QString,QByteArray> &files)
    {
        QDir().mkpath(source+"/"+name);
        QJsonArray manifest;
        for (auto it=files.constBegin();it!=files.constEnd();++it) {
            if (!save(source+"/"+name+"/"+it.key(),it.value()))
                return {};
            manifest.append(QJsonObject{{"path",it.key()},{"sha256",digest(it.value())}});
        }
        return {{"copyId",name},{"files",manifest}};
    }
    QJsonObject call(const QString &method,const QJsonObject &body={})
    {
        QProcess process;
        process.start(bin("mw_code_runner"),QStringList{method}+options());
        if (!process.waitForStarted(5000))
            return {{"error","START"}};
        process.write(encode(body));
        process.closeWriteChannel();
        if (!process.waitForFinished(35000) || process.exitStatus()!=QProcess::NormalExit)
            return {{"error","PROCESS"}};
        if (process.exitCode())
            return {{"error",QString::fromUtf8(process.readAllStandardError()).trimmed()}};
        return QJsonDocument::fromJson(process.readAllStandardOutput()).object();
    }
    QJsonObject run(const QJsonObject &request,int ms=30000)
    {
        return call("run",{{"request",request},{"timeoutMs",ms}});
    }
};

struct Client : Plugin {
    Context *context=nullptr;
    Result<void> activate(Context &available) override {context=&available;return std::monostate{};}
    void deactivate(StopReason) override {context=nullptr;}
};

struct Rig {
    SteadyClock clock;
    Client plugin;
    PluginHost host{plugin,{{},{"runner"},{},{}},[](const JsonValue &){return true;},[](int){}};
    Supervisor supervisor{clock,qEnvironmentVariable("MW_TEST_GUARD")};
    BusController bus{supervisor,clock};
    void start(const Fixture &fixture)
    {
        BusController::Plan plan;
        plan["coordinator"].scope=plan["build"].scope="wsA";
        plan["build"].provide={"code.runner@1"};
        plan["coordinator"].bindings.insert("runner",Binding{"code.runner@1","build",{},std::nullopt,true});
        bus.setDemandProgram("build",bin("mw_code_runner"),QStringList{"serve"}+fixture.options()+QStringList{"wsA","coordinator"});
        QObject::connect(&bus,&BusController::connectionPrepared,&host,[this](const QString &slot,const JsonValue &value){
            if (slot=="coordinator")
                QVERIFY(std::holds_alternative<std::monostate>(host.acceptControl(value)));
        });
        QVERIFY(std::holds_alternative<std::monostate>(bus.start(bin("mw_system_bus"),"runner",1,{},plan,1)));
        QTRY_VERIFY(bus.active());
        QVERIFY(std::holds_alternative<std::monostate>(bus.admit("coordinator","coordinator",{})));
        QTRY_VERIFY(host.state()==PluginHost::State::Online);
    }
};

const QByteArray start="cmake_minimum_required(VERSION 3.24)\nproject(Quarter LANGUAGES CXX)\nenable_testing()\n";
const QByteArray finish="add_executable(quarter quarter.cpp)\nadd_test(NAME arithmetic COMMAND quarter)\n";
const QByteArray bad="int main(){return 100-20==120 ? 0 : 1;}\n";
const QByteArray good="int main(){return 100+20==120 ? 0 : 1;}\n";

class RunnerTest : public QObject {
    Q_OBJECT
private slots:
    void unavailableByDefault()
    {
        Fixture fixture;
        const auto probe=fixture.call("probe");
        QVERIFY(probe.contains("qualified"));
        QVERIFY(!probe["qualified"].toBool());
        const auto request=fixture.input("untouched",{{"CMakeLists.txt",start+finish},{"quarter.cpp",good}});
        QCOMPARE(fixture.run(request)["error"].toString(),QString("DISABLED"));
        QVERIFY(QDir(fixture.out).entryList(QDir::Dirs|QDir::NoDotAndDotDot).isEmpty());
    }

    void qualifiedBuild()
    {
        Fixture f;
        const auto exe=qEnvironmentVariable("MW_F14_BWRAP");
        QVERIFY(f.approve(exe));
        const auto probe=f.call("probe");
        QVERIFY2(probe["qualified"].toBool(),qPrintable(QString::fromUtf8(encode(probe))));
        qInfo().noquote() << encode(probe);
        const auto stable=load(f.config);
        QVERIFY(save(f.config,stable+" "));
        QVERIFY(!f.call("probe")["qualified"].toBool());
        QVERIFY(save(f.config,stable));
        const auto red=f.input("red",{{"CMakeLists.txt",start+finish},{"quarter.cpp",bad}});
        const auto green=f.input("green",{{"CMakeLists.txt",start+finish},{"quarter.cpp",good}});
        const auto first=f.run(red),second=f.run(green);
        QVERIFY2(first["status"]=="failed",qPrintable(QString::fromUtf8(encode(first))));
        QCOMPARE(first["endedAtPhase"].toString(),QString("test"));
        QVERIFY2(second["status"]=="passed",qPrintable(QString::fromUtf8(encode(second))));
        QCOMPARE(second["phases"].toArray().size(),3);
        const auto file=f.out+"/"+second["jobId"].toString()+"/runner-report.json";
        QCOMPARE(digest(load(file)),second["reportSha256"].toString());
        QCOMPARE(load(f.source+"/red/quarter.cpp"),bad);
        QCOMPARE(load(f.source+"/green/quarter.cpp"),good);
        qInfo() << "red configure/build passed, arithmetic failed" << first["reportSha256"].toString();
        qInfo() << "green configure/build/test passed" << second["reportSha256"].toString();

        const auto secret=f.temp.path()+"/host-only.txt";
        QVERIFY(save(secret,"host-only"));
        QTcpServer server;
        QVERIFY(server.listen(QHostAddress::LocalHost,0));
        const auto network=QByteArray("#include <sys/socket.h>\n#include <arpa/inet.h>\n#include <unistd.h>\n"
            "#include <fstream>\n#include <cstdlib>\nint main(){\n"
            "if(std::getenv(\"MW_RUNNER_PRIVATE_MARKER\")) return 1;\n"
            "std::ifstream outside(\"")+secret.toUtf8()+"\"); if(outside.good()) return 2;\n"
            "std::ofstream hostWrite(\""+secret.toUtf8()+"\"); if(hostWrite.good()) return 6;\n"
            "std::ofstream forbidden(\"/src/forbidden.txt\"); if(forbidden.good()) return 3;\n"
            "int fd=socket(AF_INET,SOCK_STREAM,0); if(fd<0) return 4;\n"
            "sockaddr_in address{}; address.sin_family=AF_INET; address.sin_addr.s_addr=htonl(INADDR_LOOPBACK);\n"
            "address.sin_port=htons("+QByteArray::number(server.serverPort())+");"
            "if(connect(fd,reinterpret_cast<sockaddr*>(&address),sizeof(address))==0) return 5;\n"
            "close(fd); return 0; }";
        qputenv("MW_RUNNER_PRIVATE_MARKER","synthetic-only");
        const auto bounded=f.input("boundaries",{{"CMakeLists.txt",start+finish},{"quarter.cpp",network}});
        const auto checked=f.run(bounded);
        qunsetenv("MW_RUNNER_PRIVATE_MARKER");
        QVERIFY2(checked["status"]=="passed",qPrintable(QString::fromUtf8(encode(checked))));
        QVERIFY(!server.waitForNewConnection(100));
        QVERIFY(!QFileInfo::exists(f.source+"/boundaries/forbidden.txt"));
        QCOMPARE(load(secret),QByteArray("host-only"));
        qInfo() << "Passed private file, source write, loopback and environment checks";
    }

    void limitsAndCancellation()
    {
        Fixture f;
        QVERIFY(f.approve(qEnvironmentVariable("MW_F14_BWRAP")));
        const auto marker="mw-f14-child-"+QFileInfo(f.temp.path()).fileName();
        const QByteArray sleepy="execute_process(COMMAND /usr/bin/sh -c "
            "\"printf started > /out/started; /usr/bin/sleep 15; printf late > /out/late\" "
            +marker.toUtf8()+")\n";
        const auto sleeper=f.input("slow",{{"CMakeLists.txt",start+sleepy+finish},{"quarter.cpp",good}});
        const auto timed=f.run(sleeper,1400);
        QCOMPARE(timed["status"].toString(),QString("timeout"));
        QCOMPARE(timed["endedAtPhase"].toString(),QString("configure"));
        const auto large=f.input("large",{{"CMakeLists.txt",start+
            "string(REPEAT x 100000 text)\nmessage(STATUS \"" "$" "{text}\")\n"+finish},{"quarter.cpp",good}});
        const auto limited=f.run(large);
        QCOMPARE(limited["status"].toString(),QString("outputLimit"));
        QVERIFY(limited["phases"].toArray()[0].toObject()["stdout"].toString().toUtf8().size()<=32768);

        Rig rig;
        rig.start(f);
        QSet<QString> old;
        for (const auto &job : QDir(f.out).entryList({"job-*"},QDir::Dirs)) old.insert(job);
        auto parsed=JsonValue::parse(encode(sleeper));
        auto result=rig.plugin.context->call("runner","run",std::get<JsonValue>(parsed),[](Result<JsonValue>){},30000);
        QVERIFY(std::holds_alternative<Request>(result));
        auto started=[&]() {
            for (const auto &entry : QDir(f.out).entryList({"job-*"},QDir::Dirs))
                if (!old.contains(entry) && QFileInfo::exists(f.out+"/"+entry+"/out/started"))
                    return entry;
            return QString{};
        };
        QTRY_VERIFY_WITH_TIMEOUT(!started().isEmpty(),6000);
        const auto job=started();
        auto childVisible=[&](){
            for (const auto &entry : QDir("/proc").entryList(QDir::Dirs | QDir::NoDotAndDotDot)) {
                bool pid=false;
                entry.toUInt(&pid);
                if (pid && load("/proc/"+entry+"/cmdline").split('\0').contains(marker.toUtf8()))
                    return true;
            }
            return false;
        };
        QTRY_VERIFY_WITH_TIMEOUT(childVisible(),2000);
        std::get<Request>(result).cancel();
        const auto receipt=f.out+"/"+job+"/runner-report.json";
        QTRY_VERIFY_WITH_TIMEOUT(QFileInfo::exists(receipt),5000);
        QCOMPARE(QJsonDocument::fromJson(load(receipt)).object()["status"].toString(),QString("cancelled"));
        QTRY_VERIFY_WITH_TIMEOUT(!childVisible(),2000);
        QVERIFY(!QFileInfo::exists(f.out+"/"+job+"/out/late"));
        qInfo() << "Time budget, output limit and MW/2 cancel reached terminal with no test success";
    }
};
}

QTEST_GUILESS_MAIN(RunnerTest)
#include "verify_runner.moc"
