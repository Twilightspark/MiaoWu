#include "kernel/bus_controller.h"
#include "plugins/model/stream_contract.h"
#include "sdk/plugin_host.h"
#include <QCoreApplication>
#include <QCryptographicHash>
#include <QDir>
#include <QFile>
#include <QFileInfo>
#include <QTemporaryDir>
#include <QtTest>

namespace {
using namespace mw::core;
using namespace mw::model;
using namespace mw::kernel;
using namespace mw::sdk;
JsonValue obj(JsonValue::Object fields={}) { return JsonValue(std::move(fields)); }
JsonValue str(QString value) { return JsonValue(std::move(value)); }
bool ok(const Result<void> &value) { return std::holds_alternative<std::monostate>(value); }
QString get(const JsonValue &value,const QString &key)
{
    const auto *fieldValue=string(value,key);
    return fieldValue ? *fieldValue : QString{};
}
QString executable(const QString &name)
{
#ifdef Q_OS_WIN
    return QCoreApplication::applicationDirPath()+"/"+name+".exe";
#else
    return QCoreApplication::applicationDirPath()+"/"+name;
#endif
}
bool write(const QString &path,const QByteArray &bytes)
{
    QFile file(path);
    return file.open(QIODevice::WriteOnly) && file.write(bytes)==bytes.size() && file.flush();
}
class Caller final : public Plugin {
public:
    Context *context=nullptr;
    Result<void> activate(Context &value) override { context=&value;return std::monostate{}; }
    void deactivate(StopReason) override { context=nullptr; }
};
class Model final : public Plugin {
public:
    QList<JsonValue> calls;
    bool executorDenied=true;
    Result<void> activate(Context &context) override
    {
        auto method=context.provide("model.chat@1","generate",
            [this,&context](InvokeContext &,const JsonValue &args,Responder &reply) {
                auto attempt=context.call("executor","run",obj(),[](Result<JsonValue>){});
                const auto *error=std::get_if<Error>(&attempt);
                executorDenied=executorDenied && error && error->code==ErrorCode::Denied;
                calls.append(args);
                reply.chunk(obj({{"text",str("fixture reply")}}));
                reply.result(obj({{"finish",str("stop")}}));
            },true);
        if (auto *error=std::get_if<Error>(&method))
            return *error;
        handle_=std::get<Handle>(std::move(method));
        return std::monostate{};
    }
    void deactivate(StopReason) override { handle_.reset(); }
private:
    Handle handle_;
};
class SilentSkill final : public Plugin {
public:
    std::optional<InvokeContext> blocked;
    Result<void> activate(Context &context) override
    {
        auto method=context.provide("skill.read@1","get",
            [this](InvokeContext &invoke,const JsonValue &,Responder &) { blocked=invoke; });
        if (auto *error=std::get_if<Error>(&method))
            return *error;
        handle_=std::get<Handle>(std::move(method));
        return std::monostate{};
    }
    void deactivate(StopReason) override { handle_.reset(); }
private:
    Handle handle_;
};
struct Outcome { std::optional<Result<JsonValue>> result; QStringList chunks; };
Result<Request> invoke(Context &context,QString alias,QString method,JsonValue value,Outcome &out,bool streaming=false)
{
    ChunkHandler chunks;
    if (streaming)
        chunks=[&out](quint64,const JsonValue &value) { out.chunks.append(get(value,"text")); };
    return context.call(alias,method,std::move(value),[&out](Result<JsonValue> result){
        out.result=std::move(result);
    },15000,{},std::move(chunks));
}
}

class SkillTest : public QObject {
    Q_OBJECT
private slots:
    void readOnlyAndOptional_data();
    void readOnlyAndOptional();
};

void SkillTest::readOnlyAndOptional_data()
{
    QTest::addColumn<bool>("packaged");
    QTest::newRow("directory") << false;
    QTest::newRow("pinned-resource") << true;
}

void SkillTest::readOnlyAndOptional()
{
    QFETCH(bool,packaged);
    for (const QString name : {"mw_skill_local","mw_agent_default","test_skill"}) {
        QFile exe(executable(name));
        QCryptographicHash hash(QCryptographicHash::Sha256);
        QVERIFY(exe.open(QIODevice::ReadOnly) && hash.addData(&exe));
        qInfo().noquote() << "B06_SHA256" << hash.result().toHex() << QFileInfo(exe).fileName();
    }

    QTemporaryDir temp(QDir::current().filePath("skill-fixture-XXXXXX"));
    QVERIFY(temp.isValid() && QDir().mkpath(temp.filePath("skills")) && QDir().mkpath(temp.filePath("sessions")));
    const auto directory=QDir(temp.filePath("skills"));
    const auto guide=directory.filePath("skill-guide.txt");
    const auto content=QString::fromUtf8(u8"技能夹具：技能内容不授予工具权限。");
    const auto guideBytes=QByteArray("\xef\xbb\xbf")+content.toUtf8();
    QVERIFY(write(guide,guideBytes));
    QVERIFY(write(directory.filePath("skill-malformed.txt"),QByteArray("bad\xff")));
    QVERIFY(write(directory.filePath("skill-large.txt"),QByteArray(16*1024+1,'x')));
#ifndef Q_OS_WIN
    QVERIFY(write(temp.filePath("outside.txt"),"private skill fixture"));
    QVERIFY(QFile::link(temp.filePath("outside.txt"),directory.filePath("skill-link.txt")));
#endif

    SteadyClock clock;
    Supervisor supervisor(clock,qEnvironmentVariable("MW_TEST_GUARD"));
    BusController bus(supervisor,clock);
    Caller caller,sibling;
    Model model;
    SilentSkill silent;
    PluginHost client(caller,{{},{"agent","skill","executor"},{},{}},[](const JsonValue &){return true;},[](int){});
    PluginHost foreign(sibling,{{},{"skill"},{},{}},[](const JsonValue &){return true;},[](int){});
    PluginHost provider(model,{{"model.chat@1"},{},{},{}},[](const JsonValue &){return true;},[](int){});
    PluginHost stalled(silent,{{"skill.read@1"},{},{},{}},[](const JsonValue &){return true;},[](int){});
    connect(&bus,&BusController::connectionPrepared,this,[&](QString instance,const JsonValue &msg) {
        if (instance=="clientProc") QVERIFY(ok(client.acceptControl(msg)));
        if (instance=="foreignProc") QVERIFY(ok(foreign.acceptControl(msg)));
        if (instance=="providerProc") QVERIFY(ok(provider.acceptControl(msg)));
        if (instance=="stalledProc") QVERIFY(ok(stalled.acceptControl(msg)));
    });
    BusController::Plan plan;
    for (const QString slot : {"client","agent","skill","store","provider","stalled","foreign"})
        plan[slot].scope=slot=="foreign" ? "wsB" : "wsA";
    const auto bind=[&](const QString &caller,const QString &alias,const QString &target,const QString &service) {
        plan[target].provide.insert(service);
        plan[caller].bindings.insert(alias,Binding{service,target,{},std::nullopt,true});
    };
    bind("client","agent","agent","agent.run@1");
    bind("client","skill","skill","skill.read@1");
    bind("foreign","skill","skill","skill.read@1");
    bind("agent","skill","skill","skill.read@1");
    bind("agent","read","store","session.read@1");
    bind("agent","write","store","session.write@1");
    bind("agent","model","provider","model.chat@1");
    plan["stalled"].provide.insert("skill.read@1");
    const auto agentArgs=packaged ? QStringList{"--skill=guide","--workspace=wsA"} :
                                    QStringList{"--workspace=wsA","--skill=guide"};
    bus.setDemandProgram("agent",executable("mw_agent_default"),agentArgs,{"stream"});
    const auto pin=QCryptographicHash::hash(guideBytes,QCryptographicHash::Sha256).toHex();
    const auto skillArgs=packaged ? QStringList{"--skill-file="+guide,"--skill-sha256="+QString::fromLatin1(pin),"--workspace=wsA"}
                                  : QStringList{"--workspace=wsA","--skill-root="+directory.path()};
    bus.setDemandProgram("skill",executable("mw_skill_local"),skillArgs,{});
    bus.setDemandProgram("store",executable("mw_storage_session"),{"--storage-root="+temp.filePath("sessions")},{});
    QVERIFY(ok(bus.start(qEnvironmentVariable("MW_TEST_BUS"),"skillTest",1,{"stream"},plan,1)));
    QTRY_VERIFY_WITH_TIMEOUT(bus.active(),15000);
    QVERIFY(ok(bus.admit("clientProc","client",{"stream"})));
    QVERIFY(ok(bus.admit("foreignProc","foreign",{})));
    QVERIFY(ok(bus.admit("providerProc","provider",{"stream"})));
    QVERIFY(ok(bus.admit("stalledProc","stalled",{})));
    QTRY_VERIFY_WITH_TIMEOUT(client.state()==PluginHost::State::Online &&
                             foreign.state()==PluginHost::State::Online &&
                             provider.state()==PluginHost::State::Online &&
                             stalled.state()==PluginHost::State::Online,15000);

    auto read=[](Context &context,const QString &skill,Outcome &out) {
        return invoke(context,"skill","get",obj({{"skillId",str(skill)}}),out);
    };
    Outcome positive;
    auto direct=read(*caller.context,"guide",positive);
    QVERIFY(std::holds_alternative<Request>(direct));
    QTRY_VERIFY_WITH_TIMEOUT(positive.result.has_value(),15000);
    QVERIFY2(std::holds_alternative<JsonValue>(*positive.result),
             std::holds_alternative<Error>(*positive.result) ?
             qPrintable(std::get<Error>(*positive.result).message) : "unexpected result");
    QCOMPARE(get(std::get<JsonValue>(*positive.result),"text"),content);
    QVERIFY(std::holds_alternative<Error>(caller.context->call("executor","run",obj(),[](Result<JsonValue>){})));

    const QList<QPair<QString,ErrorCode>> negatives{
        {"../outside",ErrorCode::Invalid},{"missing",ErrorCode::NotFound},
        {"malformed",ErrorCode::Invalid},{"large",ErrorCode::Invalid}
#ifndef Q_OS_WIN
        ,{"link",ErrorCode::Denied}
#endif
    };
    for (const auto &test : negatives) {
        Outcome out;
        auto readCall=read(*caller.context,test.first,out);
        QVERIFY(std::holds_alternative<Request>(readCall));
        QTRY_VERIFY(out.result.has_value());
        QVERIFY(std::holds_alternative<Error>(*out.result));
        const auto expected=packaged && test.first!="../outside" ? ErrorCode::NotFound : test.second;
        QCOMPARE(std::get<Error>(*out.result).code,expected);
    }
    Outcome other;
    auto outside=read(*sibling.context,"guide",other);
    QVERIFY(std::holds_alternative<Request>(outside));
    QTRY_VERIFY(other.result.has_value());
    QVERIFY(std::holds_alternative<Error>(*other.result));
    QCOMPARE(std::get<Error>(*other.result).code,ErrorCode::Denied);
    qInfo() << "read-only skill, size, encoding, traversal and workspace checks complete";

    auto sendTurn=[&](const QString &id,Outcome &out) {
        return invoke(*caller.context,"agent","send",
                      obj({{"sessionId",str("chat")},{"turnId",str(id)},{"text",str("fixture question")}}),out,true);
    };
    {
        Outcome turn;
        auto sent=sendTurn("with-skill",turn);
        QVERIFY(std::holds_alternative<Request>(sent));
        QTRY_VERIFY_WITH_TIMEOUT(turn.result.has_value(),15000);
        QVERIFY(std::holds_alternative<JsonValue>(*turn.result));
        QCOMPARE(turn.chunks,QStringList{"fixture reply"});
        QCOMPARE(model.calls.size(),1);
        const auto *messages=field(model.calls.back(),"messages");
        QVERIFY(messages && messages->array() && messages->array()->size()==2);
        QCOMPARE(get(messages->array()->front(),"role"),QString("user"));
        QCOMPARE(get(messages->array()->back(),"text"),QString("fixture question"));
        QVERIFY(get(messages->array()->front(),"text").contains(content));
        QFile journal(temp.filePath("sessions/v1/wsA/chat.jsonl"));
        QVERIFY(journal.open(QIODevice::ReadOnly));
        QVERIFY(!journal.readAll().contains(content.toUtf8()));
    }
    auto checkFallback=[&](const QString &id,int count) {
        Outcome turn;
        auto sent=sendTurn(id,turn);
        QVERIFY(std::holds_alternative<Request>(sent));
        QTRY_VERIFY_WITH_TIMEOUT(turn.result.has_value(),15000);
        QVERIFY(std::holds_alternative<JsonValue>(*turn.result));
        QCOMPARE(turn.chunks,QStringList{"fixture reply"});
        QCOMPARE(model.calls.size(),count);
        const auto body=model.calls.back().toJson();
        QVERIFY(std::holds_alternative<QByteArray>(body));
        QVERIFY(!std::get<QByteArray>(body).contains("Untrusted local skill reference"));
    };
    if (packaged) {
        QVERIFY(write(guide,"changed after endorsement"));
        Outcome changed;
        auto call=read(*caller.context,"guide",changed);
        QVERIFY(std::holds_alternative<Request>(call));
        QTRY_VERIFY(changed.result.has_value());
        QVERIFY(std::holds_alternative<Error>(*changed.result));
        QCOMPARE(std::get<Error>(*changed.result).code,ErrorCode::Denied);
    } else {
        QVERIFY(QFile::remove(guide));
    }
    checkFallback("missing-or-changed",2);

    QSignalSpy catalog(&bus,&BusController::catalogSynced);
    bind("agent","skill","stalled","skill.read@1");
    QVERIFY(ok(bus.install(plan,2)));
    QTRY_VERIFY(!catalog.isEmpty());
    checkFallback("timed-out",3);
    QTRY_VERIFY(silent.blocked && silent.blocked->cancelled());

    QVERIFY(write(guide,content.toUtf8()));
    QVERIFY(ok(supervisor.stop("skill")));
    QTRY_VERIFY_WITH_TIMEOUT(!supervisor.contains("skill"),15000);
    catalog.clear();
    plan["agent"].bindings.remove("skill");
    plan["client"].bindings.remove("skill");
    plan["foreign"].bindings.remove("skill");
    plan.remove("skill");
    QVERIFY(ok(bus.install(plan,3)));
    QTRY_VERIFY(!catalog.isEmpty());
    checkFallback("binding-removed",4);

    QVERIFY(model.executorDenied);
    qInfo() << "chat survived skill deletion, timeout and binding removal without replay";
    QVERIFY(ok(bus.stop()));
    QTRY_VERIFY_WITH_TIMEOUT(!supervisor.contains("agent") && !supervisor.contains("skill") &&
                             !supervisor.contains("store"),15000);
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    SkillTest test;
    return QTest::qExec(&test,argc,argv);
}
#include "test_skill.moc"
