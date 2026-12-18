#include "kernel/bus_controller.h"
#include "sdk/plugin_host.h"
#include <QCryptographicHash>
#include <QDir>
#include <QJsonArray>
#include <QJsonDocument>
#include <QLockFile>
#include <QProcess>
#include <QSaveFile>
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

QString hash(const QByteArray &bytes) { return QString::fromLatin1(QCryptographicHash::hash(bytes,QCryptographicHash::Sha256).toHex()); }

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

QJsonObject command(const QString &program,const QStringList &args,const QJsonObject &object={})
{
    QProcess process;
    process.start(bin(program),args);
    if (!process.waitForStarted(5000))
        return {{"error","START"}};
    process.write(QJsonDocument(object).toJson(QJsonDocument::Compact));
    process.closeWriteChannel();
    if (!process.waitForFinished(12000) || process.exitStatus()!=QProcess::NormalExit)
        return {{"error","PROCESS"}};
    if (process.exitCode())
        return {{"error",QString::fromUtf8(process.readAllStandardError()).trimmed()}};
    return QJsonDocument::fromJson(process.readAllStandardOutput()).object();
}

class Fixture {
public:
    QTemporaryDir temp{QDir::current().filePath("code-XXXXXX")};
    QString state=temp.path()+"/state", root=temp.path()+"/project", output=temp.path()+"/copies";
    QString item=u8"源码/季度.cpp", auxiliary="notes.txt", project, binding;
    const QByteArray primary=QByteArray("\xef\xbb\xbf")+u8"// 季度金额\r\nint gross(){return 100;}\nint gross_rate(){return 20;}\r\n";
    const QByteArray other="master notes\rcrate=one\r";
    Fixture()
    {
        QDir().mkpath(state);
        QDir().mkpath(root+u8"/源码");
        QDir().mkpath(output);
        save(root+"/"+item,primary);
        save(root+"/"+auxiliary,other);
        project=command("mw_project",{"register",state,root})["id"].toString();
        binding=QString::fromLatin1(load(state+"/"+project+".binding"));
    }
    QJsonArray manifest() const
    {
        return {entry(item,primary),entry(auxiliary,other)};
    }
    QJsonObject entry(const QString &path,const QByteArray &data) const {return {{"path",path},{"sha256",hash(data)}};}
    QJsonObject initial() const {return {{"projectId",project},{"binding",binding},{"files",manifest()}};}
    QJsonObject patch() const
    {
        auto options=initial();
        const auto offset=QString::fromUtf8(primary.mid(3)).indexOf("100");
        const auto edits=QJsonArray{QJsonObject{{"offset",offset},{"before","100"},{"after","120"}}};
        options["changes"]=QJsonArray{QJsonObject{{"path",item},{"sha256",hash(primary)},{"edits",edits}}};
        return options;
    }
    QJsonObject call(const QString &method,const QJsonObject &object,const QString &git={}) const
    {
        return command("mw_code_workspace",QStringList{method,state,project,output}
            +(git.isEmpty() ? QStringList{} : QStringList{git}),object);
    }
    bool untouched() const {return load(root+"/"+item)==primary && load(root+"/"+auxiliary)==other;}
    QStringList copies() const {return QDir(output).entryList(QDir::Dirs | QDir::NoDotAndDotDot);}
};

struct Client : Plugin {
    Context *ctx=nullptr;
    Result<void> activate(Context &context) override {ctx=&context;return std::monostate{};}
    void deactivate(StopReason) override {ctx=nullptr;}
};

struct Rig {
    SteadyClock clock;
    Client implementation;
    PluginHost client{implementation,{{},{"source","patch"},{},{}},[](const JsonValue &){return true;},[](int){}};
    Supervisor supervisor{clock,qEnvironmentVariable("MW_TEST_GUARD")};
    BusController bus{supervisor,clock};

    void start(const Fixture &f,const QString &identity)
    {
        BusController::Plan plan;
        plan["client"].scope=plan["code"].scope="wsA";
        plan["code"].provide={"code.source@1","code.patch@1"};
        plan["client"].bindings.insert("source",Binding{"code.source@1","code",{},std::nullopt,true});
        plan["client"].bindings.insert("patch",Binding{"code.patch@1","code",{},std::nullopt,true});
        bus.setDemandProgram("code",bin("mw_code_workspace"),{"serve",f.state,f.project,f.output,"wsA","reader","editor"});
        QObject::connect(&bus,&BusController::connectionPrepared,&client,[this,identity](const QString &name,const JsonValue &content) {
            if (name==identity)
                QVERIFY(std::holds_alternative<std::monostate>(client.acceptControl(content)));
        });
        QVERIFY(std::holds_alternative<std::monostate>(bus.start(bin("mw_system_bus"),"code-workspace-test",1,{},plan,1)));
        QTRY_VERIFY(bus.active());
        QVERIFY(std::holds_alternative<std::monostate>(bus.admit(identity,"client",{})));
        QTRY_VERIFY(client.state()==PluginHost::State::Online);
    }

    QJsonObject call(const QString &alias,const QString &method,const QJsonObject &object)
    {
        auto value=JsonValue::parse(QJsonDocument(object).toJson(QJsonDocument::Compact));
        std::optional<Result<JsonValue>> result;
        auto ticket=implementation.ctx->call(alias,method,std::get<JsonValue>(value),
            [&](Result<JsonValue> answer){result=std::move(answer);},5000);
        QElapsedTimer timer;
        timer.start();
        while (!result && timer.elapsed()<5500)
            QTest::qWait(10);
        if (!result)
            return {};
        if (auto failure=std::get_if<Error>(&*result))
            return {{"error",errorCodeName(failure->code)}};
        return QJsonDocument::fromJson(std::get<QByteArray>(std::get<JsonValue>(*result).toJson())).object();
    }
};

class CodeTest : public QObject {
    Q_OBJECT
private slots:
    void searchAndCopy()
    {
        Fixture f;
        QVERIFY(!f.binding.isEmpty());
        auto find=f.initial();
        find["query"]="gross";
        find["kind"]="symbol";
        const auto found=f.call("search",find)["matches"].toArray();
        QCOMPARE(found.size(),1);
        QCOMPARE(found[0].toObject()["path"].toString(),f.item);
        QCOMPARE(found[0].toObject()["line"].toInt(),2);
        find["query"]="crate";
        const auto legacy=f.call("search",find)["matches"].toArray();
        QCOMPARE(legacy.size(),1);
        QCOMPARE(legacy[0].toObject()["line"].toInt(),2);
        QCOMPARE(legacy[0].toObject()["offset"].toInt(),13);
        auto patch=f.patch();
        const auto preview=f.call("preview",patch);
        QVERIFY(preview.contains("proof"));
        const auto changes=preview["changes"].toArray();
        QCOMPARE(changes.size(),1);
        QCOMPARE(changes.at(0).toObject()["lineEnding"].toString(),QString("mixed"));
        QCOMPARE(changes.at(0).toObject()["encoding"].toString(),QString("utf8-bom"));
        QVERIFY(f.copies().isEmpty());

        patch["proof"]=preview["proof"];
        const auto copied=f.call("copy",patch);
        const auto installed=copied["copyId"].toString();
        QVERIFY(!installed.isEmpty());
        const auto path=f.output+"/"+installed;
        auto expected=f.primary;
        expected.replace("100","120");
        QCOMPARE(load(path+"/"+f.item),expected);
        QCOMPARE(load(path+"/"+f.auxiliary),f.other);
        const auto receipt=QJsonDocument::fromJson(load(path+"/miaowu-copy.json")).object();
        QCOMPARE(receipt,copied);
        QVERIFY(f.untouched());
        QCOMPARE(f.call("status",f.initial())["available"].toBool(),false);
    }

    void rejectedPaths()
    {
        Fixture f;
        auto duplicate=f.initial();
        auto manifest=duplicate["files"].toArray();
        manifest.append(f.entry(f.item.toUpper(),f.primary));
        duplicate["files"]=manifest;
        QVERIFY(f.call("describe",duplicate).contains("error"));
        for (const QString &path : {"../notes.txt","/absolute.cpp",".git/config","abc:stream","dir/a. ","NUL"}) {
            auto bad=f.initial();
            bad["files"]=QJsonArray{f.entry(path,f.other)};
            QCOMPARE(f.call("describe",bad)["error"].toString(),QString("INVALID"));
        }
        QVERIFY(save(f.root+"/binary.bin",QByteArray("X\0Y",3)));
        auto binary=f.initial();
        binary["files"]=QJsonArray{f.entry("binary.bin",QByteArray("X\0Y",3))};
        QCOMPARE(f.call("describe",binary)["error"].toString(),QString("INVALID"));
        auto patch=f.patch();
        auto files=patch["changes"].toArray();
        files.append(QJsonObject{{"path",f.auxiliary},{"sha256",hash(f.other)},
            {"edits",QJsonArray{QJsonObject{{"offset",0},{"before","nonsense"},{"after","replacement"}}}}});
        auto partial=patch;
        partial["changes"]=files;
        QCOMPARE(f.call("preview",partial)["error"].toString(),QString("CONFLICT"));
        QVERIFY(f.copies().isEmpty());
        patch["proof"]=f.call("preview",patch)["proof"];
        QVERIFY(patch["proof"].isString());
        QLockFile owner(f.state+"/projects.json.lock");
        QVERIFY(owner.tryLock(0));
        QCOMPARE(f.call("copy",patch)["error"].toString(),QString("BUSY"));
        owner.unlock();
        QVERIFY(save(f.root+"/"+f.item,f.primary));
        QCOMPARE(f.call("copy",patch)["error"].toString(),QString("CONFLICT"));
        QVERIFY(f.copies().isEmpty());
        QVERIFY(f.untouched());
    }

    void busGrants()
    {
        Fixture f;
        auto find=f.initial();
        find["query"]="gross";
        find["kind"]="symbol";
        Rig reader;
        reader.start(f,"reader");
        QCOMPARE(reader.call("source","search",find)["matches"].toArray().size(),1);
        QCOMPARE(reader.call("patch","preview",f.patch())["error"].toString(),QString("DENIED"));
        Rig editor;
        editor.start(f,"editor");
        const auto approved=editor.call("patch","preview",f.patch());
        QVERIFY(approved.contains("proof"));
        auto copy=f.patch();
        copy["proof"]=approved["proof"];
        QVERIFY(editor.call("patch","copy",copy).contains("copyId"));
        QVERIFY(f.untouched());
    }

    void gitStatus()
    {
        const auto git=QDir::fromNativeSeparators(qEnvironmentVariable("MW_CODE_GIT"));
        QVERIFY(!git.isEmpty());
        Fixture f;
        auto setup=[&](const QStringList &args) {
            QProcess process;
            process.start(git,QStringList{"-C",f.root,"-c","core.autocrlf=false","-c","user.name=MiaoWu Fixture",
                "-c","user.email=fixture@example.invalid"}+args);
            return process.waitForFinished(10000) && process.exitStatus()==QProcess::NormalExit && process.exitCode()==0;
        };
        QVERIFY(setup({"init","-q"}));
        QVERIFY(setup({"add","--","."}));
        QVERIFY(setup({"commit","-qm","fixture baseline"}));
        QVERIFY(save(f.root+"/"+f.auxiliary,"uncommitted change\n"));
        auto manifest=f.initial();
        auto list=f.manifest();
        list[1]=f.entry(f.auxiliary,"uncommitted change\n");
        manifest["files"]=list;
        const auto status=f.call("status",manifest,git);
        QVERIFY(status["available"].toBool());
        const auto changes=status["changes"].toArray();
        QCOMPARE(changes.size(),1);
        QCOMPARE(changes[0].toObject()["path"].toString(),f.auxiliary);
        QCOMPARE(changes[0].toObject()["status"].toString(),QString(" M"));
        QCOMPARE(load(f.root+"/"+f.auxiliary),QByteArray("uncommitted change\n"));
    }
};
}
QTEST_GUILESS_MAIN(CodeTest)
#include "verify_code.moc"
