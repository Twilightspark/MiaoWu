#include "kernel/bus_controller.h"
#include "sdk/plugin_host.h"
#include "plugins/ui/files/files.h"
#include <QtTest>
#include <QSaveFile>
#include <QLineEdit>
#ifdef Q_OS_WIN
#include <windows.h>
#include <winioctl.h>
#else
#include <sys/stat.h>
#include <unistd.h>
#endif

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

QJsonObject run(const QString &exe,const QStringList &args)
{
    QProcess p;
    p.start(bin(exe),args);
    if (!p.waitForFinished(10000) || p.exitStatus()!=QProcess::NormalExit)
        return {{"failure","process"}};
    if (p.exitCode()==3)
        return {};
    if (p.exitCode())
        return {{"failure",p.exitCode()}};
    return QJsonDocument::fromJson(p.readAllStandardOutput()).object();
}

bool writeFile(const QString &path,const QByteArray &data)
{
    QSaveFile f(path);
    return f.open(QIODevice::WriteOnly) && f.write(data)==data.size() && f.commit();
}

struct Fixture {
    QTemporaryDir temp{QDir::current().filePath("resource-XXXXXX")};
    QString state=temp.path()+"/state", root=temp.path()+u8"/A/同名", other=temp.path()+u8"/B/同名";
    QString name=u8"表格/收入.csv", path=root+"/"+name, project, binding;
    Fixture()
    {
        QDir().mkpath(state);
        QDir().mkpath(root+u8"/表格");
        QDir().mkpath(other);
        writeFile(path,"abc120");
        project=run("mw_project",{"register",state,root})["id"].toString();
        binding=local("tree")["binding"].toString();
    }
    QJsonObject local(const QString &method,QStringList args={})
    {
        return run("mw_storage_resource",QStringList{method,state,project}+args);
    }
    QJsonObject grant(const QString &file)
    {
        auto proof=local("prepare",{binding,file})["proof"].toString();
        return local("choose",{binding,file,proof});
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
    PluginHost host{client,{{},{"resource"},{},{}},[](const JsonValue &){return true;},[](int){}};
    Supervisor supervisor{clock,qEnvironmentVariable("MW_TEST_GUARD")};
    BusController bus{supervisor,clock};
    void start(const Fixture &f,const QString &reader="reader")
    {
        BusController::Plan plan;
        const QString service="resource.read@1";
        plan["client"].scope=plan["resource"].scope="wsA";
        plan["resource"].provide.insert(service);
        plan["client"].bindings.insert("resource",Binding{service,"resource",{},std::nullopt,true});
        bus.setDemandProgram("resource",bin("mw_storage_resource"),{"serve",f.state,f.project,"wsA","reader"});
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
        auto request=client.ctx->call("resource",method,std::get<JsonValue>(params),
            [&reply](Result<JsonValue> result){reply=std::move(result);},5000);
        QElapsedTimer timer;
        timer.start();
        while (!reply && timer.elapsed()<6000)
            QTest::qWait(10);
        if (!reply)
            return {};
        if (auto e=std::get_if<Error>(&*reply))
            return {{"error",errorCodeName(e->code)}};
        return QJsonDocument::fromJson(std::get<QByteArray>(std::get<JsonValue>(*reply).toJson())).object();
    }
};

class ResourceTest : public QObject {
    Q_OBJECT
private slots:
    void reads()
    {
        Fixture f;
        QVERIFY(!f.binding.isEmpty());
        auto other=run("mw_project",{"register",f.state,f.other})["id"].toString();
        QVERIFY(!other.isEmpty() && other!=f.project);
        auto row=f.grant(f.name);
        QVERIFY(row.contains("sha256"));
        QVERIFY(writeFile(f.root+"/more","more"));
        QVERIFY(f.grant("more").contains("resourceId"));
        Rig rig;
        rig.start(f);
        QJsonObject page{{"projectId",f.project},{"version",""},{"offset",0},{"limit",1}};
        auto first=rig.call("list",page);
        QVERIFY(first["more"].toBool());
        page["version"]=first["version"];
        page["offset"]=1;
        auto second=rig.call("list",page);
        QCOMPARE(second["items"].toArray().size(),1);
        QVERIFY(first["items"]!=second["items"]);
        page["offset"]=2;
        QCOMPARE(rig.call("list",page)["error"].toString(),QString("INVALID"));
        QJsonObject ref{{"projectId",f.project},{"binding",f.binding},{"revision",row["revision"]},
                        {"resourceId",row["resourceId"]}};
        QCOMPARE(rig.call("describe",ref),row);
        QVERIFY(!row.contains("relative"));
        auto slice=ref;
        slice["sha256"]=row["sha256"];
        slice["offset"]=3;
        slice["length"]=3;
        QCOMPARE(rig.call("slice",slice)["base64"].toString(),QString("MTIw"));
        for (int n : {-1,0,4,32769,2147483647}) {
            auto bad=slice;
            bad["length"]=n;
            QCOMPARE(rig.call("slice",bad)["error"].toString(),QString("INVALID"));
        }
        auto bad=slice;
        bad["projectId"]=other;
        QCOMPARE(rig.call("slice",bad)["error"].toString(),QString("DENIED"));
        bad=slice;
        bad["path"]=f.path;
        QCOMPARE(rig.call("slice",bad)["error"].toString(),QString("INVALID"));
        bad=slice;
        bad["sha256"]=QString(64,'0');
        QCOMPARE(rig.call("slice",bad)["error"].toString(),QString("CONFLICT"));
        auto next=f.grant(f.name);
        QCOMPARE(next["resourceId"],row["resourceId"]);
        QCOMPARE(rig.call("slice",slice)["error"].toString(),QString("CONFLICT"));
        page["offset"]=1;
        QCOMPARE(rig.call("list",page)["error"].toString(),QString("CONFLICT"));
        slice["revision"]=next["revision"];
        QVERIFY(rig.call("slice",slice).contains("base64"));
        QVERIFY(f.local("revoke",{f.binding,row["resourceId"].toString()})["revoked"].toBool());
        const QJsonObject denied{{"error","DENIED"}};
        QCOMPARE(rig.call("slice",slice),denied);
        QCOMPARE(rig.call("describe",ref),denied);
        Rig fresh;
        fresh.start(f);
        QCOMPARE(fresh.call("slice",slice),denied);
        Rig fake;
        fake.start(f,"impostor");
        page["offset"]=0;
        page["version"]="";
        QCOMPARE(fake.call("list",page),denied);
    }
    void replacement()
    {
        Fixture f;
        auto proof=f.local("prepare",{f.binding,f.name})["proof"].toString();
        QVERIFY(!proof.isEmpty());
        QVERIFY(writeFile(f.path,"abc120"));
        QVERIFY(f.local("choose",{f.binding,f.name,proof}).isEmpty());
        auto row=f.grant(f.name);
        QJsonObject ref{{"projectId",f.project},{"binding",f.binding},{"revision",row["revision"]},
                        {"resourceId",row["resourceId"]}};
        Rig rig;
        rig.start(f);
        QCOMPARE(rig.call("describe",ref),row);
        QVERIFY(writeFile(f.path,"abc120"));
        QCOMPARE(rig.call("describe",ref)["error"].toString(),QString("CONFLICT"));
        ref["revision"]=f.grant(f.name)["revision"];
        QFile file(f.path);
        QVERIFY(file.open(QIODevice::WriteOnly));
        QCOMPARE(file.write("abc999"),qint64(6));
        file.close();
        QCOMPARE(rig.call("describe",ref)["error"].toString(),QString("CONFLICT"));
        ref["revision"]=f.grant(f.name)["revision"];
        auto moved=f.root+"-moved";
        QVERIFY(QDir().rename(f.root,moved));
        QCOMPARE(rig.call("describe",ref)["error"].toString(),QString("CONFLICT"));
        QCOMPARE(run("mw_project",{"rebind",f.state,f.project,f.root,moved})["id"].toString(),f.project);
        QVERIFY(QDir().rename(moved,f.root));
        QCOMPARE(run("mw_project",{"rebind",f.state,f.project,moved,f.root})["id"].toString(),f.project);
        QVERIFY(f.binding!=f.local("tree")["binding"].toString());
        QCOMPARE(rig.call("describe",ref)["error"].toString(),QString("DENIED"));
    }
    void links()
    {
        Fixture f;
        auto reject=[&](QString name){QVERIFY(f.local("prepare",{f.binding,name}).isEmpty());};
        reject("../"+QFileInfo(f.root).fileName()+"/"+f.name);
        reject(f.path);
        reject("NUL");
        reject("a:stream");
        reject(u8"表格");
        QVERIFY(writeFile(f.root+"/large",QByteArray(8388609,'a')));
        reject("large");
        auto link=f.root+"/link";
#ifdef Q_OS_WIN
        auto from=QDir::toNativeSeparators(f.path),to=QDir::toNativeSeparators(link);
        QVERIFY(CreateHardLinkW(reinterpret_cast<LPCWSTR>(to.utf16()),reinterpret_cast<LPCWSTR>(from.utf16()),nullptr));
#else
        QCOMPARE(::link(QFile::encodeName(f.path),QFile::encodeName(link)),0);
#endif
        reject("link");
        reject(f.name);
        QVERIFY(QFile::remove(link));
#ifdef Q_OS_WIN
        auto source=QDir::toNativeSeparators(f.root+u8"/表格");
        auto dst=reinterpret_cast<LPCWSTR>(to.utf16()),src=reinterpret_cast<LPCWSTR>(source.utf16());
        if (!CreateSymbolicLinkW(dst,src,3) && !CreateSymbolicLinkW(dst,src,1)) {
            // 普通用户使用 NTFS 目录联接覆盖重解析点。
            QVERIFY(QDir().mkdir(link));
            HANDLE dir=CreateFileW(dst,GENERIC_WRITE,0,nullptr,OPEN_EXISTING,
                FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS,nullptr);
            QVERIFY(dir!=INVALID_HANDLE_VALUE);
            const auto target=QStringLiteral("\\??\\")+source;
            struct Junction {
                DWORD tag=IO_REPARSE_TAG_MOUNT_POINT;
                WORD size=0,reserved=0,offset=0,length=0,printOffset=0,printSize=0;
                wchar_t names[2048]{};
            } data;
            QVERIFY(target.size()+2<2048);
            data.length=WORD(target.size()*2);
            data.printOffset=data.length+2;
            data.size=8+data.length+4;
            target.toWCharArray(data.names);
            DWORD returned=0;
            const bool made=DeviceIoControl(dir,FSCTL_SET_REPARSE_POINT,&data,8+data.size,
                                            nullptr,0,&returned,nullptr);
            CloseHandle(dir);
            QVERIFY(made);
        }
#else
        QCOMPARE(::mkfifo(QFile::encodeName(link),0600),0);
        reject("link");
        QVERIFY(QFile::remove(link));
        QCOMPARE(::symlink(QFile::encodeName(f.root+u8"/表格"),QFile::encodeName(link)),0);
#endif
        reject(u8"link/收入.csv");
#ifdef Q_OS_WIN
        QVERIFY(RemoveDirectoryW(dst));
#else
        QVERIFY(QFile::remove(link));
#endif
    }
    void selector()
    {
        Fixture f;
        Files ui(f.state,f.project);
        ui.show();
        auto tree=ui.findChild<QTreeWidget *>();
        QVERIFY(tree);
        auto buttons=ui.findChildren<QPushButton *>();
        QCOMPARE(buttons.size(),3);
        QTimer dialog;
        int phase=0;
        connect(&dialog,&QTimer::timeout,this,[&] {
            if (auto chooser=qobject_cast<QFileDialog *>(QApplication::activeModalWidget())) {
                if (!phase) {
                    ++phase;
                    auto input=chooser->findChild<QLineEdit *>("fileNameEdit");
                    QVERIFY(input);
                    input->setText(f.path);
                    QMetaObject::invokeMethod(chooser,"accept",Qt::QueuedConnection);
                }
            } else if (auto prompt=qobject_cast<QMessageBox *>(QApplication::activeModalWidget())) {
                if (prompt->text().contains("SHA-256")) {
                    ++phase;
                    prompt->button(QMessageBox::Yes)->click();
                }
            }
        });
        QTimer::singleShot(8000,&ui,[]{if(auto modal=QApplication::activeModalWidget()) modal->close();});
        dialog.start(100);
        buttons[0]->click();
        dialog.stop();
        QCOMPARE(phase,2);
        QCOMPARE(tree->topLevelItemCount(),1);
        auto child=tree->topLevelItem(0)->child(0);
        QVERIFY(child);
        QCOMPARE(child->text(0),QString::fromUtf8(u8"收入.csv"));
        tree->setCurrentItem(child);
        buttons[1]->click();
        QCOMPARE(tree->topLevelItemCount(),0);
        QCOMPARE(f.local("tree")["items"].toArray().size(),0);
    }
};
}
QTEST_MAIN(ResourceTest)
#include "verify_resource.moc"
