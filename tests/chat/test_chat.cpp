#include "kernel/bus_controller.h"
#include "plugins/model/stream_contract.h"
#include "plugins/ui/desktop/surface_host.h"
#include "sdk/plugin_host.h"
#include <QApplication>
#include <QCryptographicHash>
#include <QDir>
#include <QFile>
#include <QFileInfo>
#include <QLabel>
#include <QLineEdit>
#include <QPushButton>
#include <QTemporaryDir>
#include <QtTest>
#include <map>
#include <vector>

namespace {
using namespace mw::core;
using namespace mw::kernel;
using namespace mw::sdk;
using namespace mw::model;

JsonValue obj(JsonValue::Object data = {}) { return JsonValue(std::move(data)); }
JsonValue str(QString value) { return JsonValue(std::move(value)); }
bool ok(const Result<void> &value) { return std::holds_alternative<std::monostate>(value); }
QString executable(const QString &name)
{
#ifdef Q_OS_WIN
    return QCoreApplication::applicationDirPath()+"/"+name+".exe";
#else
    return QCoreApplication::applicationDirPath()+"/"+name;
#endif
}
QList<JsonValue> events(const QString &path)
{
    QFile file(path);
    QList<JsonValue> output;
    if (!file.open(QIODevice::ReadOnly))
        return output;
    while (!file.atEnd()) {
        const auto value = JsonValue::parse(file.readLine().trimmed());
        if (auto *entry = std::get_if<JsonValue>(&value))
            output.append(*entry);
    }
    return output;
}
QString get(const JsonValue &data,const QString &key)
{
    const auto *value = string(data,key);
    return value ? *value : QString{};
}

class Caller final : public Plugin {
public:
    Context *context = nullptr;
    Result<void> activate(Context &value) override { context=&value; return std::monostate{}; }
    void deactivate(StopReason) override { context=nullptr; }
};

class Model final : public Plugin {
public:
    struct Invocation { InvokeContext invoke; Responder reply; JsonValue data; };
    std::vector<Invocation> calls;
    Result<void> activate(Context &context) override
    {
        auto method = context.provide("model.chat@1","generate",[this](InvokeContext &invoke,const JsonValue &args,Responder &reply) {
            calls.push_back({invoke,reply,args});
        },true);
        if (auto *error = std::get_if<Error>(&method))
            return *error;
        method_ = std::get<Handle>(std::move(method));
        return std::monostate{};
    }
    void deactivate(StopReason) override { method_.reset(); }
private:
    Handle method_;
};

class Desktop final : public Plugin {
public:
    Desktop() : surface([this](const QString &,const QString &,const QString &view,const QString &action,JsonValue values) {
        const auto id=++serial_;
        auto operation=context->call("page","action",obj({{"viewId",str(view)},{"action",str(action)},
            {"values",std::move(values)}}),[this,id,action](Result<JsonValue> result) {
            pending_.erase(id);
            if (auto *error=std::get_if<Error>(&result))
                actionErrors.insert(action,error->code);
        });
        if (auto *request=std::get_if<Request>(&operation))
            pending_.emplace(id,std::move(*request));
    }) {}

    Result<void> activate(Context &value) override
    {
        context=&value;
        for (const QString method : {"capabilities","mount","patch","unmount"}) {
            auto registration=context->provide("ui.surface@1",method,
                [this,method](InvokeContext &invoke,const JsonValue &args,Responder &reply) {
                    const auto result=surface.invoke(invoke.scope,invoke.caller,method,args);
                    if (auto *error=std::get_if<Error>(&result))
                        reply.error(error->code,error->message);
                    else {
                        if (method=="patch")
                            ++patches;
                        reply.result(std::get<JsonValue>(result));
                    }
                });
            if (auto *error=std::get_if<Error>(&registration))
                return *error;
            handles_.push_back(std::get<Handle>(std::move(registration)));
        }
        return std::monostate{};
    }
    void deactivate(StopReason) override { pending_.clear(); handles_.clear(); context=nullptr; }

    template<class Widget> Widget *widget(const QString &id) { return surface.findChild<Widget *>(id); }
    QString label(const QString &id)
    {
        if (auto *widget=surface.findChild<QLabel *>(id))
            return widget->text();
        return {};
    }
    Context *context = nullptr;
    mw::ui::SurfaceHost surface;
    QMap<QString,ErrorCode> actionErrors;
    int patches = 0;
private:
    std::vector<Handle> handles_;
    std::map<int,Request> pending_;
    int serial_ = 0;
};

struct TurnResult {
    std::optional<Result<JsonValue>> terminal;
    int chunks = 0;
    QString text;
};
Result<Request> send(Context &context,const QString &session,const QString &turn,const QString &text,
                     TurnResult &result,int timeoutMs = 20000)
{
    return context.call("agent","send",obj({{"sessionId",str(session)},{"turnId",str(turn)},{"text",str(text)}}),
        [&result](Result<JsonValue> value) { result.terminal = std::move(value); },timeoutMs,{},
        [&result](quint64,const JsonValue &value) { ++result.chunks; result.text+=get(value,"text"); });
}
}

class ChatTest : public QObject {
    Q_OBJECT
private slots:
    void widgetConversation();
    void cancelDuringAppend();
    void optionalUsageSkill_data();
    void optionalUsageSkill();
};

void ChatTest::widgetConversation()
{
    qInfo().noquote() << "chat QPA" << QApplication::platformName();
    for (const QString name : {"mw_agent_default","mw_ui_chat","test_chat"}) {
        QFile binary(executable(name));
        QCryptographicHash hash(QCryptographicHash::Sha256);
        QVERIFY(binary.open(QIODevice::ReadOnly) && hash.addData(&binary));
        qInfo().noquote() << "B03_SHA256" << hash.result().toHex() << QFileInfo(binary).fileName();
    }
    QTemporaryDir temp(QDir::current().filePath("chat-XXXXXX"));
    QVERIFY(temp.isValid());
    const auto root=temp.filePath("store");
    QVERIFY(QDir().mkpath(root));
    const auto log=root+"/v1/wsA/chat.jsonl";
    SteadyClock clock;
    Supervisor supervisor(clock,qEnvironmentVariable("MW_TEST_GUARD"));
    BusController bus(supervisor,clock);
    Desktop desktop;
    Model model;
    Caller sibling;
    auto makeHost = [&] {
        return std::make_unique<PluginHost>(desktop,Limits{{"ui.surface@1"},{"page","agent","write"},{},{}},
                                           [](const JsonValue &){return true;},[](int){});
    };
    auto host = makeHost();
    PluginHost modelHost(model,{{"model.chat@1"},{},{},{}},[](const JsonValue &){return true;},[](int){});
    PluginHost outsider(sibling,{{},{"agent"},{},{}},[](const JsonValue &){return true;},[](int){});
    connect(&bus,&BusController::connectionPrepared,this,[&](QString instance,const JsonValue &message) {
        if (instance=="desktopProc" || instance=="desktopNext" || instance=="desktopRebuilt")
            QVERIFY(ok(host->acceptControl(message)));
        if (instance=="modelProc")
            QVERIFY(ok(modelHost.acceptControl(message)));
        if (instance=="siblingProc")
            QVERIFY(ok(outsider.acceptControl(message)));
    });

    BusController::Plan plan;
    for (const QString slot : {"desktop","page","agent","store","model"})
        plan[slot].scope="wsA";
    const auto bind=[&](const QString &caller,const QString &alias,const QString &target,const QString &service) {
        plan[target].provide.insert(service);
        plan[caller].bindings.insert(alias,Binding{service,target,{},std::nullopt,true});
    };
    bind("desktop","page","page","ui.view.chat@1");
    bind("page","surface","desktop","ui.surface@1");
    plan["page"].subscribe.insert("system.offline");
    bind("page","agent","agent","agent.run@1");
    bind("page","read","store","session.read@1");
    bind("agent","read","store","session.read@1");
    bind("agent","write","store","session.write@1");
    bind("agent","model","model","model.chat@1");
    bind("desktop","agent","agent","agent.run@1"); // Test-only driver for duplicate and conflict cases.
    plan["sibling"].scope="wsB";
    bind("sibling","agent","agent","agent.run@1"); // Deliberately misbound to exercise the workspace check.
    bus.setDemandProgram("page",executable("mw_ui_chat"),{"--workspace=wsA","--session=chat","--model=TEST-FIXTURE"},{"stream","events"});
    bus.setDemandProgram("agent",executable("mw_agent_default"),{"--workspace=wsA"},{"stream"});
    bus.setDemandProgram("store",executable("mw_storage_session"),{"--storage-root="+root},{});
    QVERIFY(ok(bus.start(qEnvironmentVariable("MW_TEST_BUS"),"chatTest",1,{"stream","events"},plan,1)));
    QTRY_VERIFY_WITH_TIMEOUT(bus.active(),15000);
    QVERIFY(ok(bus.admit("desktopProc","desktop",{"stream"})));
    QVERIFY(ok(bus.admit("modelProc","model",{"stream"})));
    QVERIFY(ok(bus.admit("siblingProc","sibling",{"stream"})));
    QTRY_VERIFY_WITH_TIMEOUT(outsider.state()==PluginHost::State::Online,15000);
    QTRY_VERIFY_WITH_TIMEOUT(host->state()==PluginHost::State::Online &&
                             modelHost.state()==PluginHost::State::Online,15000);
    auto forbidden=desktop.context->call("write","append",obj(),[](Result<JsonValue>){});
    QVERIFY(std::holds_alternative<Error>(forbidden));
    TurnResult siblingResult;
    auto siblingCall=send(*sibling.context,"chat","foreign-turn","cross workspace",siblingResult);
    QVERIFY(std::holds_alternative<Request>(siblingCall));
    QTRY_VERIFY_WITH_TIMEOUT(siblingResult.terminal.has_value(),15000);
    QVERIFY(std::holds_alternative<Error>(*siblingResult.terminal));
    QCOMPARE(std::get<Error>(*siblingResult.terminal).code,ErrorCode::Denied);
    QVERIFY(model.calls.empty() && !QFileInfo::exists(log));

    std::optional<Result<JsonValue>> opened;
    auto opening=desktop.context->call("page","open",obj(),[&](Result<JsonValue> result){opened=std::move(result);});
    QVERIFY(std::holds_alternative<Request>(opening));
    QTRY_VERIFY_WITH_TIMEOUT(opened.has_value(),15000);
    QVERIFY(std::holds_alternative<JsonValue>(*opened));
    QTRY_VERIFY(desktop.patches > 0);
    auto *input=desktop.widget<QLineEdit>("message");
    auto *sendButton=desktop.widget<QPushButton>("send");
    auto *cancelButton=desktop.widget<QPushButton>("cancel");
    QVERIFY(input && sendButton && cancelButton);
    QVERIFY(desktop.label("model").contains("TEST-FIXTURE"));
    const auto originalView = get(std::get<JsonValue>(*opened),"viewId");

    input->setText(QString(4097,QLatin1Char('x')));
    sendButton->click();
    QTRY_VERIFY(desktop.actionErrors.contains("send"));
    QCOMPARE(desktop.actionErrors.value("send"),ErrorCode::Invalid);
    QVERIFY(model.calls.empty() && !QFileInfo::exists(log));
    desktop.actionErrors.remove("send");

    const auto userText=QString::fromUtf8(u8"你好");
    const auto answer=QString::fromUtf8(u8"回答");
    input->setText(userText);
    sendButton->click();
    QTRY_COMPARE_WITH_TIMEOUT(int(model.calls.size()),1,15000);
    auto first=events(log);
    QCOMPARE(first.size(),1);
    QCOMPARE(get(first.first(),"kind"),QString("user"));
    QCOMPARE(get(first.first(),"text"),userText);
    const auto firstTurn=get(first.first(),"turnId");
    QTRY_VERIFY(desktop.label("status").contains(QString::fromUtf8(u8"预览")));
    const int before=desktop.patches;
    QVERIFY(model.calls[0].reply.chunk(obj({{"text",str(answer.left(1))}})));
    QVERIFY(model.calls[0].reply.chunk(obj({{"text",str(answer.mid(1))}})));
    QTRY_COMPARE(desktop.label("answer"),answer);
    QVERIFY(desktop.patches > before);
    QCOMPARE(events(log).size(),1);
    QVERIFY(desktop.label("status").contains(QString::fromUtf8(u8"预览")));
    sendButton->click();
    QTRY_VERIFY(desktop.actionErrors.contains("send"));
    QCOMPARE(desktop.actionErrors["send"],ErrorCode::Busy);
    QVERIFY(model.calls[0].reply.result(obj({{"finish",str("stop")}})));
    QTRY_COMPARE(desktop.label("status"),QString::fromUtf8(u8"已保存"));
    QCOMPARE(desktop.label("answer"),answer);
    QCOMPARE(events(log).size(),2);
    QCOMPARE(get(events(log).last(),"kind"),QString("assistant"));
    QCOMPARE(get(events(log).last(),"text"),answer);

    TurnResult replay, conflict;
    auto replayCall=send(*desktop.context,"chat",firstTurn,userText,replay);
    QVERIFY(std::holds_alternative<Request>(replayCall));
    QTRY_VERIFY(replay.terminal.has_value());
    QVERIFY(std::holds_alternative<JsonValue>(*replay.terminal));
    QCOMPARE(get(std::get<JsonValue>(*replay.terminal),"lastSeq"),QString("2"));
    QCOMPARE(replay.chunks,0);
    auto conflictCall=send(*desktop.context,"chat",firstTurn,"changed",conflict);
    QVERIFY(std::holds_alternative<Request>(conflictCall));
    QTRY_VERIFY(conflict.terminal.has_value());
    QVERIFY(std::holds_alternative<Error>(*conflict.terminal));
    QCOMPARE(std::get<Error>(*conflict.terminal).code,ErrorCode::Conflict);
    QCOMPARE(model.calls.size(),size_t(1));
    QCOMPARE(events(log).size(),2);
    qInfo() << "user persisted before model; preview displayed; committed turn replay checked";

    input->setText("cancel fixture");
    sendButton->click();
    QTRY_COMPARE_WITH_TIMEOUT(int(model.calls.size()),2,15000);
    const auto *messages=field(model.calls[1].data,"messages");
    QVERIFY(messages && messages->array());
    QCOMPARE(messages->array()->size(),size_t(3));
    QCOMPARE(get(messages->array()->at(0),"text"),userText);
    QCOMPARE(get(messages->array()->at(1),"text"),answer);
    QVERIFY(model.calls[1].reply.chunk(obj({{"text",str("temporary")}})));
    QTRY_COMPARE(desktop.label("answer"),QString("temporary"));
    cancelButton->click();
    QTRY_VERIFY(model.calls[1].invoke.cancelled());
    QTRY_COMPARE(events(log).size(),4);
    QCOMPARE(get(events(log).last(),"kind"),QString("cancelled"));
    QCOMPARE(get(events(log).last(),"text"),QString());
    QVERIFY(!model.calls[1].reply.chunk(obj({{"text",str("late")}})));
    QTRY_COMPARE(desktop.label("answer"),QString());

    const QString prefix(1023,QLatin1Char('x'));
    input->setText(prefix + QString::fromUtf8(u8"🙂 history"));
    sendButton->click();
    QTRY_COMPARE_WITH_TIMEOUT(int(model.calls.size()),3,15000);
    QVERIFY(model.calls[2].reply.error(ErrorCode::Unavailable,"fixture down"));
    QTRY_COMPARE(events(log).size(),6);
    QCOMPARE(get(events(log).last(),"kind"),QString("failed"));
    QTRY_VERIFY(desktop.label("status").contains("UNAVAILABLE"));
    QTRY_VERIFY(desktop.label("history").contains(prefix + QChar(0x2026)));

    const auto interrupted=QStringLiteral("interrupted-turn");
    QFile seed(root+"/v1/wsA/unfinished.jsonl");
    QVERIFY(seed.open(QIODevice::WriteOnly));
    const auto row=obj({{"sessionId",str("unfinished")},{"operationId",str(interrupted+"-user")},
        {"turnId",str(interrupted)},{"kind",str("user")},{"text",str("unfinished text")},{"seq",str("1")}});
    const auto data=std::get<QByteArray>(row.toJson())+'\n';
    QCOMPARE(seed.write(data),qint64(data.size()));
    seed.close();
    TurnResult unfinished;
    auto attempt=send(*desktop.context,"unfinished",interrupted,"unfinished text",unfinished);
    QVERIFY(std::holds_alternative<Request>(attempt));
    QTRY_VERIFY(unfinished.terminal.has_value());
    QVERIFY(std::holds_alternative<Error>(*unfinished.terminal));
    QCOMPARE(std::get<Error>(*unfinished.terminal).code,ErrorCode::Conflict);
    QCOMPARE(model.calls.size(),size_t(3));
    QCOMPARE(events(seed.fileName()).size(),1);
    QFile corrupt(root+"/v1/wsA/broken.jsonl");
    QVERIFY(corrupt.open(QIODevice::WriteOnly));
    QCOMPARE(corrupt.write("{"),qint64(1));
    corrupt.close();
    TurnResult broken;
    auto refused=send(*desktop.context,"broken","broken-turn","must not dispatch",broken);
    QVERIFY(std::holds_alternative<Request>(refused));
    QTRY_VERIFY(broken.terminal.has_value());
    QVERIFY(std::holds_alternative<Error>(*broken.terminal));
    QCOMPARE(std::get<Error>(*broken.terminal).code,ErrorCode::Internal);
    QCOMPARE(model.calls.size(),size_t(3));
    const auto secondText = QString::fromUtf8(u8"请继续介绍");
    input->setText(secondText);
    sendButton->click();
    QTRY_COMPARE_WITH_TIMEOUT(int(model.calls.size()),4,15000);
    QVERIFY(model.calls[3].reply.chunk(obj({{"text",str(answer)}})));
    QVERIFY(model.calls[3].reply.result(obj({{"finish",str("stop")}})));
    QTRY_COMPARE(events(log).size(),8);
    QTRY_COMPARE(desktop.label("status"),QString::fromUtf8(u8"已保存"));

    input->setText("cancel before first chunk");
    sendButton->click();
    QTRY_COMPARE_WITH_TIMEOUT(int(model.calls.size()),5,15000);
    cancelButton->click();
    QTRY_VERIFY(model.calls[4].invoke.cancelled());
    QTRY_COMPARE(events(log).size(),10);
    QCOMPARE(get(events(log).last(),"kind"),QString("cancelled"));
    QVERIFY(!model.calls[4].reply.chunk(obj({{"text",str("late")}})));
    auto *next = desktop.widget<QPushButton>("next");
    auto *refresh = desktop.widget<QPushButton>("refresh");
    QVERIFY(next && refresh);
    // The journal can commit before the cancellation patch reaches Widgets.
    // Consume it first so it cannot be mistaken for the refresh response.
    QTRY_COMPARE(desktop.label("status"),QString::fromUtf8(u8"已请求取消，可刷新历史核对结果"));
    const auto beforeRefresh = desktop.patches;
    refresh->click();
    QTRY_VERIFY(desktop.patches > beforeRefresh);
    next->click();
    QTRY_VERIFY(desktop.label("history").contains("cancel before first chunk"));

    const auto draft = QString::fromUtf8(u8"待发送的草稿");
    QSignalSpy acknowledged(input,&QLineEdit::textEdited);
    input->setText(draft);
    QVERIFY(QMetaObject::invokeMethod(input,"textEdited",Qt::DirectConnection,Q_ARG(QString,draft)));
    QCOMPARE(acknowledged.size(),1);
    // A subsequent action on the same connection is ordered after the change.
    auto confirmDraft = desktop.context->call("page","action",
        obj({{"viewId",str(originalView)},{"action",str("change")},
             {"values",obj({{"message",str(draft)}})}}),
        [&](Result<JsonValue> result) { opened=std::move(result); });
    opened.reset();
    QVERIFY(std::holds_alternative<Request>(confirmDraft));
    QTRY_VERIFY(opened.has_value() && std::holds_alternative<JsonValue>(*opened));
    QVERIFY(ok(bus.revoke("desktopProc")));
    QTRY_VERIFY(host->state()==PluginHost::State::Reconnecting);
    host->controlEof();
    host = makeHost();
    desktop.surface.resetViews();
    QVERIFY(ok(bus.admit("desktopNext","desktop",{"stream","events"})));
    QTRY_VERIFY_WITH_TIMEOUT(host->state()==PluginHost::State::Online,15000);
    opened.reset();
    auto reopened = desktop.context->call("page","open",obj(),
        [&](Result<JsonValue> result) { opened=std::move(result); });
    QVERIFY(std::holds_alternative<Request>(reopened));
    QTRY_VERIFY(opened.has_value());
    QVERIFY2(std::holds_alternative<JsonValue>(*opened),
             qPrintable(std::holds_alternative<Error>(*opened) ? std::get<Error>(*opened).message : QString{}));
    QVERIFY(get(std::get<JsonValue>(*opened),"viewId") != originalView);
    QCOMPARE(desktop.widget<QLineEdit>("message")->text(),draft);
    QTRY_VERIFY(desktop.label("history").contains(userText));
    opened.reset();
    auto stale = desktop.context->call("page","action",
        obj({{"viewId",str(originalView)},{"action",str("send")},
             {"values",obj({{"message",str("stale")}})}}),
        [&](Result<JsonValue> result) { opened=std::move(result); });
    QVERIFY(std::holds_alternative<Request>(stale));
    QTRY_VERIFY(opened.has_value());
    QVERIFY(std::holds_alternative<Error>(*opened));
    QCOMPARE(std::get<Error>(*opened).code,ErrorCode::Conflict);
    QCOMPARE(events(log).size(),10);

    QVERIFY(ok(bus.stop()));
    QTRY_VERIFY_WITH_TIMEOUT(!supervisor.contains("system.bus") && !supervisor.contains("page") &&
                             !supervisor.contains("agent") && !supervisor.contains("store"),15000);
    host->controlEof();
    host = makeHost();
    desktop.surface.resetViews();
    QVERIFY(ok(bus.start(qEnvironmentVariable("MW_TEST_BUS"),"chatTest",2,{"stream","events"},plan,2)));
    QTRY_VERIFY_WITH_TIMEOUT(bus.active(),15000);
    QVERIFY(ok(bus.admit("desktopRebuilt","desktop",{"stream","events"})));
    QTRY_VERIFY_WITH_TIMEOUT(host->state()==PluginHost::State::Online,15000);
    opened.reset();
    auto restored = desktop.context->call("page","open",obj(),
        [&](Result<JsonValue> result) { opened=std::move(result); });
    QVERIFY(std::holds_alternative<Request>(restored));
    QTRY_VERIFY(opened.has_value() && std::holds_alternative<JsonValue>(*opened));
    QTRY_VERIFY(desktop.label("history").contains(secondText));
    QCOMPARE(desktop.label("answer"),QString());
    QCOMPARE(events(log).size(),10);
    QVERIFY(ok(bus.stop()));
    QTRY_VERIFY_WITH_TIMEOUT(!supervisor.contains("system.bus") && !supervisor.contains("page") &&
                             !supervisor.contains("agent") && !supervisor.contains("store"),15000);
    qInfo() << "C03: two saved Chinese turns, cancellation, pagination, rejected old view and rebuilt history";
}
void ChatTest::cancelDuringAppend()
{
    class DelayedStorage final : public Plugin {
    public:
        int writes = 0;
        QStringList kinds;
        std::optional<JsonValue> user;
        std::optional<InvokeContext> first;
        std::optional<Responder> withheld;
        std::vector<Handle> handles;
        Result<void> activate(Context &ctx) override
        {
            auto list=ctx.provide("session.read@1","list",
                [](InvokeContext &,const JsonValue &,Responder &reply) {
                    reply.result(obj({{"events",JsonValue(JsonValue::Array{})},{"more",JsonValue(false)}}));
                });
            auto lookup=ctx.provide("session.read@1","lookup",
                [this](InvokeContext &,const JsonValue &args,Responder &reply) {
                    if (user && get(args,"operationId")==get(*user,"operationId"))
                        reply.result(obj({{"found",JsonValue(true)},{"event",*user}}));
                    else
                        reply.result(obj({{"found",JsonValue(false)}}));
                });
            auto append=ctx.provide("session.write@1","append",
                [this](InvokeContext &invoke,const JsonValue &args,Responder &reply) {
                    kinds.append(get(args,"kind"));
                    if (++writes==1) {
                        auto value=*args.object();
                        value.erase("expectedSeq");
                        value.emplace("seq",str("1"));
                        user=obj(std::move(value));
                        first=invoke;
                        withheld=reply;
                    } else {
                        QCOMPARE(get(args,"operationId"),QString("early-turn-end"));
                        QCOMPARE(get(args,"expectedSeq"),QString("1"));
                        reply.result(obj({{"seq",str("2")}}));
                    }
                });
            for (auto *r : {&list,&lookup,&append}) {
                if (auto *error=std::get_if<Error>(r))
                    return *error;
                handles.push_back(std::get<Handle>(std::move(*r)));
            }
            return std::monostate{};
        }
        void deactivate(StopReason) override { handles.clear(); }
    } storage;

    SteadyClock clock;
    Supervisor supervisor(clock,qEnvironmentVariable("MW_TEST_GUARD"));
    BusController bus(supervisor,clock);
    Caller caller;
    Model model;
    PluginHost client(caller,{{},{"agent"},{},{}},[](const JsonValue &){return true;},[](int){});
    PluginHost store(storage,{{"session.read@1","session.write@1"},{},{},{}},
                     [](const JsonValue &){return true;},[](int){});
    PluginHost modelHost(model,{{"model.chat@1"},{},{},{}},[](const JsonValue &){return true;},[](int){});
    connect(&bus,&BusController::connectionPrepared,this,[&](QString id,const JsonValue &message) {
        if(id=="clientProc") QVERIFY(ok(client.acceptControl(message)));
        if(id=="storeProc") QVERIFY(ok(store.acceptControl(message)));
        if(id=="modelProc") QVERIFY(ok(modelHost.acceptControl(message)));
    });
    BusController::Plan plan;
    for (const QString slot : {"client","agent","store","model"})
        plan[slot].scope="wsA";
    const auto bind=[&](const QString &caller,const QString &alias,const QString &target,const QString &service) {
        plan[target].provide.insert(service);
        plan[caller].bindings.insert(alias,Binding{service,target,{},std::nullopt,true});
    };
    bind("client","agent","agent","agent.run@1");
    bind("agent","read","store","session.read@1");
    bind("agent","write","store","session.write@1");
    bind("agent","model","model","model.chat@1");
    bus.setDemandProgram("agent",executable("mw_agent_default"),{"--workspace=wsA"},{"stream"});
    QVERIFY(ok(bus.start(qEnvironmentVariable("MW_TEST_BUS"),"cancelTest",1,{"stream"},plan,1)));
    QTRY_VERIFY_WITH_TIMEOUT(bus.active(),15000);
    QVERIFY(ok(bus.admit("clientProc","client",{"stream"})));
    QVERIFY(ok(bus.admit("storeProc","store",{})));
    QVERIFY(ok(bus.admit("modelProc","model",{"stream"})));
    QTRY_VERIFY_WITH_TIMEOUT(client.state()==PluginHost::State::Online && store.state()==PluginHost::State::Online &&
                             modelHost.state()==PluginHost::State::Online,15000);
    TurnResult outcome;
    auto sent=send(*caller.context,"chat","early-turn","fixture",outcome);
    QVERIFY(std::holds_alternative<Request>(sent));
    QTRY_COMPARE_WITH_TIMEOUT(storage.writes,1,15000);
    std::get<Request>(sent).cancel();
    QTRY_VERIFY(outcome.terminal.has_value());
    QVERIFY(std::holds_alternative<Error>(*outcome.terminal));
    QCOMPARE(std::get<Error>(*outcome.terminal).code,ErrorCode::Cancelled);
    QTRY_COMPARE_WITH_TIMEOUT(storage.writes,2,15000);
    QCOMPARE(storage.kinds,(QStringList{"user","cancelled"}));
    QVERIFY(model.calls.empty());
    QVERIFY(storage.first && storage.first->cancelled() && storage.withheld &&
            !storage.withheld->result(obj({{"seq",str("1")}})));
    QVERIFY(ok(bus.stop()));
    QTRY_VERIFY_WITH_TIMEOUT(!supervisor.contains("agent"),15000);
    qInfo() << "unconfirmed user append resolved by lookup; cancellation recorded once";
}

void ChatTest::optionalUsageSkill_data()
{
    QTest::addColumn<bool>("enabled");
    QTest::newRow("absent")<<false;
    QTest::newRow("enabled")<<true;
    QTest::newRow("withdrawn")<<false;
}

void ChatTest::optionalUsageSkill()
{
    QFETCH(bool,enabled);
    QTemporaryDir temp(QDir::current().filePath("usage-XXXXXX"));
    QVERIFY(temp.isValid());
    const auto root=temp.filePath("store");
    QVERIFY(QDir().mkpath(root));
    const QByteArray guide="MWTable fixture: first row is a header";
    QFile skill(temp.filePath("skill-mwtable-use.txt"));
    QVERIFY(skill.open(QIODevice::WriteOnly));
    QCOMPARE(skill.write(guide),qint64(guide.size()));
    skill.close();

    SteadyClock clock;
    Supervisor supervisor(clock,qEnvironmentVariable("MW_TEST_GUARD"));
    BusController bus(supervisor,clock);
    Caller caller;
    Model model;
    PluginHost client(caller,{{},{"agent"},{},{}},[](const JsonValue &){return true;},[](int){});
    PluginHost modelHost(model,{{"model.chat@1"},{},{},{}},[](const JsonValue &){return true;},[](int){});
    connect(&bus,&BusController::connectionPrepared,this,[&](QString id,const JsonValue &message) {
        if (id=="clientProc") QVERIFY(ok(client.acceptControl(message)));
        if (id=="modelProc") QVERIFY(ok(modelHost.acceptControl(message)));
    });
    BusController::Plan plan;
    for (const QString slot : {"client","agent","store","model"})
        plan[slot].scope="wsA";
    const auto bind=[&](const QString &source,const QString &alias,const QString &target,const QString &service) {
        plan[target].provide.insert(service);
        plan[source].bindings.insert(alias,Binding{service,target,{},std::nullopt,true});
    };
    bind("client","agent","agent","agent.run@1");
    bind("agent","read","store","session.read@1");
    bind("agent","write","store","session.write@1");
    bind("agent","model","model","model.chat@1");
    QStringList options{"--workspace=wsA"};
    if (enabled) {
        options<<"--skill=mwtable-use"<<"--skill-selection=viewer";
        plan["skill"].scope="wsA";
        bind("agent","skill","skill","skill.read@1");
        const auto digest=QCryptographicHash::hash(guide,QCryptographicHash::Sha256).toHex();
        bus.setDemandProgram("skill",executable("mw_skill_local"),
            {"--skill-file="+skill.fileName(),"--skill-sha256="+QString::fromLatin1(digest),"--workspace=wsA"},{});
    }
    bus.setDemandProgram("agent",executable("mw_agent_default"),options,{"stream"});
    bus.setDemandProgram("store",executable("mw_storage_session"),{"--storage-root="+root},{});
    QVERIFY(ok(bus.start(qEnvironmentVariable("MW_TEST_BUS"),"usageTest",1,{"stream"},plan,1)));
    QTRY_VERIFY_WITH_TIMEOUT(bus.active(),15000);
    QVERIFY(ok(bus.admit("clientProc","client",{"stream"})));
    QVERIFY(ok(bus.admit("modelProc","model",{"stream"})));
    QTRY_VERIFY_WITH_TIMEOUT(client.state()==PluginHost::State::Online && modelHost.state()==PluginHost::State::Online,15000);

    struct Sample { QString request, proposal; bool readsGuide, asksForFile; };
    const QList<Sample> samples{
        {"What is the MWTable format?","",true,false},
        {"Preview the .mwtable file","",false,true},
        {"Should I preview this .mwtable file or learn the format?","PREVIEW",false,true},
        {"Should I preview this .mwtable file or describe its columns?","FORMAT",true,false},
        {"Install the MWTable viewer","",false,false},
        {"Should I preview a .mwtable file or explain the format?","PREVIEW / FORMAT is invalid",false,false},
        {"Do not preview sales.mwtable now. Explain CSV instead.","",false,false},
        {"Explain CSV","",false,false},
    };
    size_t callIndex=0;
    int selected=0, displayedBytes=0, completed=0;
    for (const auto &sample : samples) {
        const auto id="sample-"+QString::number(++completed);
        TurnResult outcome;
        auto running=send(*caller.context,id,id,sample.request,outcome,120000);
        QVERIFY(std::holds_alternative<Request>(running));
        QElapsedTimer timer;
        timer.start();
        if (enabled && !sample.proposal.isEmpty()) {
            QTRY_COMPARE(model.calls.size(),callIndex+1);
            const auto &invocation=model.calls.at(callIndex++);
            const auto *messages=field(invocation.data,"messages")->array();
            QCOMPARE(messages->size(),size_t(7));
            QVERIFY(get(messages->back(),"text").contains(sample.request));
            QVERIFY(!get(messages->back(),"text").contains(QString::fromUtf8(guide)));
            QVERIFY(invocation.reply.chunk(obj({{"text",str(sample.proposal)}})));
            QVERIFY(invocation.reply.result(obj({{"finish",str("stop")}})));
        }
        if (enabled && (sample.asksForFile || sample.readsGuide)) {
            ++selected;
        } else {
            QTRY_COMPARE(model.calls.size(),callIndex+1);
            const auto &invocation=model.calls.at(callIndex++);
            const auto *messages=field(invocation.data,"messages")->array();
            QCOMPARE(get(messages->back(),"text"),sample.request);
            QCOMPARE(messages->size(),size_t(1));
            QVERIFY(invocation.reply.chunk(obj({{"text",str("Replay answer")}})));
            QVERIFY(invocation.reply.result(obj({{"finish",str("stop")}})));
        }
        QTRY_VERIFY(outcome.terminal.has_value());
        QVERIFY(std::holds_alternative<JsonValue>(*outcome.terminal));
        QCOMPARE(outcome.chunks,1);
        QCOMPARE(model.calls.size(),callIndex);
        if (enabled && sample.asksForFile)
            QVERIFY(outcome.text.contains(QString::fromUtf8(u8"选择本项目中已授权的文件")));
        else if (enabled && sample.readsGuide) {
            QCOMPARE(outcome.text,QString::fromUtf8(guide));
            displayedBytes+=guide.size();
        } else
            QCOMPARE(outcome.text,QString("Replay answer"));
        qInfo().noquote()<<"G10 replay"<<id<<"elapsedMs"<<timer.elapsed();
    }
    qInfo().noquote()<<"G10 replay tasks"<<completed<<"selected"<<selected<<"displayedGuideBytes"<<displayedBytes
                     <<"modelCalls"<<model.calls.size();
    QVERIFY(ok(bus.stop()));
    QTRY_VERIFY_WITH_TIMEOUT(!supervisor.contains("agent") && !supervisor.contains("skill"),15000);
}

int main(int argc,char **argv)
{
    QApplication app(argc,argv);
    ChatTest test;
    return QTest::qExec(&test,argc,argv);
}
#include "test_chat.moc"
