#include "test_sdk.h"

#include "kernel/bus_controller.h"
#include "kernel/generation_controller.h"
#include "platform/local_endpoint.h"
#include "protocol/frame_encoder.h"
#include "sdk/context_runtime.h"
#include "sdk/plugin_host.h"

#include <QFile>
#include <QCryptographicHash>
#include <QDir>
#include <QLocalSocket>
#include <QJsonDocument>
#include <QJsonObject>
#include <QTemporaryDir>
#include <QtTest>
#include <stdexcept>

using namespace mw::core;
using namespace mw::sdk;
using namespace mw::kernel;
using namespace mw::protocol;

namespace {
bool success(const Result<void> &value)
{
    return std::holds_alternative<std::monostate>(value);
}

Handler handler()
{
    return [](InvokeContext &, const JsonValue &, Responder &) {};
}

QByteArray lines(const QString &path)
{
    QFile file(path);
    if (!file.open(QIODevice::ReadOnly))
        return {};
    return file.readAll();
}

class FixturePlugin final : public Plugin {
public:
    explicit FixturePlugin(QString evidence = {}) : evidence_(std::move(evidence)) {}

    Result<void> activate(Context &context) override
    {
        ++activations;
        this->context = &context;
        auto result = context.provide("demo.page@1","open",handler());
        if (const auto *error = std::get_if<Error>(&result))
            return *error;
        method_ = std::get<Handle>(std::move(result));
        record("activate");
        return std::monostate{};
    }
    void deactivate(StopReason) override
    {
        ++deactivations;
        record("deactivate");
    }

    Context *context = nullptr;
    int activations = 0;
    int deactivations = 0;

private:
    void record(const QByteArray &action) const
    {
        if (evidence_.isEmpty())
            return;
        QFile file(evidence_);
        if (!file.open(QIODevice::WriteOnly | QIODevice::Append) ||
            file.write(action + '\n') != action.size() + 1 || !file.flush())
            throw std::runtime_error("fixture evidence write failed");
    }

    QString evidence_;
    Handle method_;
};

class EchoPlugin : public Plugin {
public:
    explicit EchoPlugin(QString file) : file_(std::move(file)) {}
    Result<void> activate(Context &context) override
    {
        QFile file(file_);
        if (!file.open(QIODevice::WriteOnly | QIODevice::Append) || file.write("init\n") != 5)
            return Error{ErrorCode::Internal,"Cannot record start"};
        for (const auto &method : {QString("echo"),QString("slow"),QString("stream")}) {
            auto result = context.provide("demo.echo@1",method,
                [method](InvokeContext &ctx,const JsonValue &params,Responder &reply) {
                    auto body = *params.object();
                    body.emplace("caller",JsonValue(ctx.caller));
                    body.emplace("scope",JsonValue(ctx.scope));
                    if (method == "stream") {
                        reply.chunk(params);
                        reply.chunk(params);
                    }
                    auto send = [reply,body] { reply.result(JsonValue(body)); };
                    if (method == "slow")
                        QTimer::singleShot(300,QCoreApplication::instance(),send);
                    else
                        send();
                },method == "stream");
            if (auto *error = std::get_if<Error>(&result))
                return *error;
            handles_.push_back(std::get<Handle>(std::move(result)));
        }
        return std::monostate{};
    }
    void deactivate(StopReason) override {}
private:
    QString file_;
    std::vector<Handle> handles_;
};

class RecoveryPlugin final : public Plugin {
public:
    RecoveryPlugin(QString dir,bool provider) : dir_(std::move(dir)),provider_(provider) {}
    Result<void> activate(Context &context) override
    {
        mark(QByteArray("pid:")+QByteArray::number(QCoreApplication::applicationPid()));
        if (provider_) {
            for (const auto &method : {QString("echo"),QString("hold")}) {
                auto registered = context.provide("demo.echo@1",method,
                    [this,method](InvokeContext &,const JsonValue &params,Responder &reply) {
                        mark(method.toLatin1());
                        if (method == "echo")
                            reply.result(params);
                        else if (QFile::exists(dir_+"/hold-completion"))
                            held_ = reply;
                    });
                if (auto error = std::get_if<Error>(&registered))
                    return *error;
                handles_.push_back(std::get<Handle>(std::move(registered)));
            }
            if (QFile::exists(dir_+"/hold-completion")) {
                QObject::connect(&timer_,&QTimer::timeout,&timer_,[this] {
                    if (held_ && QFile::exists(dir_+"/release")) {
                        held_->result(JsonValue(JsonValue::Object{}));
                        held_.reset();
                    }
                });
                timer_.start(10);
            }
        } else {
            auto subscription = context.subscribe("demo.recovery",[this](const JsonValue &) { mark("event"); });
            if (auto error = std::get_if<Error>(&subscription))
                return *error;
            handles_.push_back(std::get<Handle>(std::move(subscription)));
            handles_.push_back(context.watch("echo",[this](bool available) { available_ = available; }));
            QObject::connect(&timer_,&QTimer::timeout,&timer_,[this,&context] {
                if (!probed_ && QFile::exists(dir_+"/probe")) {
                    probed_ = true;
                    const auto reply = [this](Result<JsonValue> result) {
                        const auto *error = std::get_if<Error>(&result);
                        mark(error && error->code == ErrorCode::Unavailable ? "quiesced" : "unexpected-probe");
                    };
                    auto request = context.call("echo","echo",JsonValue(JsonValue::Object{}),reply);
                    if (const auto *error = std::get_if<Error>(&request))
                        reply(*error);
                    else
                        retain(std::move(request));
                }
                const auto command = lines(dir_+"/command").trimmed().toInt();
                if (!available_ || command != round_+1)
                    return;
                round_ = command;
                const auto data = JsonValue(JsonValue::Object{});
                auto event = context.publish("demo.recovery",data,[this](Result<JsonValue> status) {
                    if (std::holds_alternative<Error>(status))
                        mark("unexpected-event-error");
                });
                retain(std::move(event));
                retain(context.call("echo","echo",data,[this,&context,data](Result<JsonValue> result) {
                    if (std::holds_alternative<Error>(result)) {
                        mark("unexpected-echo-error");
                        return;
                    }
                    mark("echo");
                    if (round_ <= 20)
                        retain(context.call("echo","hold",data,[this](Result<JsonValue> pending) {
                            const auto *error = std::get_if<Error>(&pending);
                            if (!error)
                                mark("completed");
                            else if (error->code == ErrorCode::Timeout)
                                mark("timed-out");
                            else
                                mark(error && error->code == ErrorCode::UnknownOutcome ? "unknown" : "unexpected-hold");
                        }));
                }));
            });
            timer_.start(10);
        }
        return std::monostate{};
    }
    void deactivate(StopReason) override { timer_.stop(); }
private:
    void mark(const QByteArray &value)
    {
        QFile file(dir_+(provider_ ? "/provider" : "/caller"));
        if (file.open(QIODevice::WriteOnly | QIODevice::Append))
            file.write(value+'\n');
    }
    void retain(Result<Request> status)
    {
        if (auto request = std::get_if<Request>(&status))
            requests_.push_back(std::move(*request));
        else
            mark("unexpected-submit-error");
    }
    QString dir_;
    bool provider_;
    bool probed_ = false;
    std::optional<Responder> held_;
    bool available_ = false;
    int round_ = 0;
    QTimer timer_;
    std::vector<Handle> handles_;
    std::vector<Request> requests_;
};

class SwapFixture final : public Plugin {
public:
    SwapFixture(QString root,QString version) : root_(std::move(root)),version_(std::move(version)) {}
    Result<void> activate(Context &context) override
    {
        if (!version_.isEmpty()) {
            for (const auto &method : {QString("version"),QString("hold")}) {
                auto registered = context.provide("demo.echo@1",method,
                    [this,method](InvokeContext &,const JsonValue &,Responder &reply) {
                        append(version_+".dispatch",method.toUtf8());
                        if (method == "hold")
                            held_ = reply;
                        else
                            respond(reply);
                    });
                if (const auto *error = std::get_if<Error>(&registered))
                    return *error;
                handlers_.push_back(std::get<Handle>(std::move(registered)));
            }
            QObject::connect(&timer_,&QTimer::timeout,&timer_,[this] {
                if (held_ && QFile::exists(root_+"/release")) {
                    respond(*held_);
                    held_.reset();
                }
            });
        } else {
            QObject::connect(&timer_,&QTimer::timeout,&timer_,[this,&context] {
                const auto data = lines(root_+"/call-"+QString::number(serial_+1));
                if (data.isEmpty())
                    return;
                const auto id = ++serial_;
                const auto reply = [this,id](Result<JsonValue> result) {
                    const auto *value = std::get_if<JsonValue>(&result);
                    const auto text = value ? value->object()->at("version").string()->toUtf8() :
                        QByteArray(errorCodeName(std::get<Error>(result).code));
                    append("responses",QByteArray::number(id)+":"+text);
                };
                auto call = context.call("echo",QString::fromUtf8(data),JsonValue(JsonValue::Object{}),reply,30000);
                if (const auto *error = std::get_if<Error>(&call))
                    reply(*error);
                else
                    requests_.push_back(std::get<Request>(std::move(call)));
            });
        }
        timer_.start(10);
        return std::monostate{};
    }
    void deactivate(StopReason) override { timer_.stop(); }

private:
    void respond(const Responder &reply) const
    {
        reply.result(JsonValue(JsonValue::Object{{"version",JsonValue(version_)}}));
    }
    void append(const QString &name,const QByteArray &record) const
    {
        QFile file(root_+"/"+name);
        if (file.open(QIODevice::WriteOnly | QIODevice::Append))
            file.write(record+'\n');
    }
    QString root_,version_;
    QTimer timer_;
    int serial_ = 0;
    std::optional<Responder> held_;
    std::vector<Handle> handlers_;
    std::vector<Request> requests_;
};

Limits pluginLimits()
{
    return {{"demo.page@1"},{"echo"},{"demo.event"},{"demo.event"}};
}
} // namespace

void SdkTest::nestedDisposalAndLimits()
{
    auto runtime = std::make_shared<detail::ContextRuntime>();
    auto root = runtime->root(pluginLimits());
    auto child = std::get<ContextHandle>(root->fork({{"demo.page@1","extra.service@1"},{"extra"},{"demo.event"}}));
    auto grandchild = std::get<ContextHandle>(child->fork({{}, {}, {"demo.event"}}));
    QStringList cleanup;
    auto first = std::get<Handle>(root->onDispose([&] { cleanup.append("root1"); }));
    auto second = std::get<Handle>(root->onDispose([&] { cleanup.append("root2"); throw 1; }));
    auto nested = std::get<Handle>(child->onDispose([&] { cleanup.append("child"); }));
    auto deepest = std::get<Handle>(grandchild->onDispose([&] { cleanup.append("grandchild"); }));
    const auto denied = child->provide("extra.service@1","test",handler());
    QVERIFY(std::get<Error>(denied).code == ErrorCode::Denied);
    QVERIFY(!child->watch("extra",[](bool) {}));

    auto method = std::get<Handle>(child->provide("demo.page@1","open",handler()));
    const auto duplicate = root->provide("demo.page@1","open",handler());
    QVERIFY(std::get<Error>(duplicate).code == ErrorCode::Conflict);
    QCOMPARE(runtime->registeredServices().size(),1);
    root->dispose();
    root->dispose();
    QCOMPARE(cleanup, (QStringList{"grandchild","child","root2","root1"}));
    QVERIFY(!first && !second && !nested && !deepest && !method);
    QVERIFY(runtime->registeredServices().isEmpty());
    QVERIFY(std::holds_alternative<Error>(child->fork({})));
}

void SdkTest::subscriptionIntentIsDeduplicated()
{
    auto runtime = std::make_shared<detail::ContextRuntime>();
    auto root = runtime->root(pluginLimits());
    auto child = std::get<ContextHandle>(root->fork(pluginLimits()));
    QList<QSet<QString>> events;
    runtime->subscriptionsChanged = [&](const QSet<QString> &topics) { events.append(topics); };

    auto first = std::get<Handle>(root->subscribe("demo.event",[](const JsonValue &) {}));
    auto second = std::get<Handle>(child->subscribe("demo.event",[](const JsonValue &) {}));
    QCOMPARE(events.size(),0);
    QTRY_COMPARE(events.size(),1);
    QCOMPARE(events.first(), QSet<QString>{"demo.event"});
    runtime->disconnect();
    QCOMPARE(runtime->subscriptionTopics(), QSet<QString>{"demo.event"});
    child->dispose();
    QVERIFY(!second);
    QCoreApplication::processEvents();
    QCOMPARE(events.size(),1);
    auto moved = std::move(first);
    QVERIFY(!first && moved);
    moved.reset();
    QTRY_COMPARE(events.size(),2);
    QVERIFY(events.last().isEmpty());
}

void SdkTest::queuedCallbacksExpire()
{
    auto runtime = std::make_shared<detail::ContextRuntime>();
    auto root = runtime->root(pluginLimits());
    QList<bool> seen;
    auto watch = root->watch("echo",[&](bool ready) { seen.append(ready); });
    QVERIFY(seen.isEmpty());
    QTRY_COMPARE(seen, QList<bool>{false});
    runtime->setBindings({"echo"});
    runtime->disconnect();
    QCoreApplication::processEvents();
    // 排队中的旧连接可用状态已失效。
    QCOMPARE(seen, QList<bool>{false});
    runtime->setBindings({"echo"});
    QTRY_COMPARE(seen, (QList<bool>{false,true}));
    auto child = std::get<ContextHandle>(root->fork(pluginLimits()));
    int stale = 0;
    auto nested = child->watch("echo",[&](bool) { ++stale; });
    child->dispose();
    QCoreApplication::processEvents();
    QCOMPARE(stale,0);
    QVERIFY(!nested);
    watch.reset();
    runtime->disconnect();
    QCoreApplication::processEvents();
    QCOMPARE(seen, (QList<bool>{false,true}));
}

void SdkTest::rejectsIncorrectWelcome()
{
    FixturePlugin plugin;
    PluginHost host(plugin,pluginLimits(),[](const JsonValue &) {return true;},[](int) {});
    mw::platform::LocalEndpoint endpoint;
    const auto id = std::get<QString>(endpoint.listen());
    const auto connect = JsonValue(JsonValue::Object{{"v",JsonValue::fromInteger(2)},
        {"t",JsonValue(QStringLiteral("connect"))},{"runId",JsonValue(QStringLiteral("testrun"))},
        {"epoch",JsonValue(QStringLiteral("2"))},{"endpoint",JsonValue(id)},
        {"instance",JsonValue(QStringLiteral("pageProc"))},{"slot",JsonValue(QStringLiteral("page"))},
        {"token",JsonValue(QString(64,QLatin1Char('a')))},
        {"features",JsonValue(JsonValue::Array{JsonValue(QStringLiteral("events"))})}});
    QVERIFY(success(host.acceptControl(connect)));
    QTRY_VERIFY(endpoint.server().hasPendingConnections());
    auto *socket = endpoint.server().nextPendingConnection();
    QTRY_VERIFY(socket->bytesAvailable() > 0);
    const auto welcome = std::get<JsonValue>(JsonValue::parse(
        R"({"v":2,"t":"welcome","connection":"cn1","features":["stream"]})"));
    const auto frame = std::get<QByteArray>(FrameEncoder::encode(welcome,Direction::BusToPlugin));
    QCOMPARE(socket->write(frame), qint64(frame.size()));
    QTRY_VERIFY(host.state() == PluginHost::State::Reconnecting);
    QCOMPARE(plugin.activations,0);
    QVERIFY(!success(host.acceptControl(connect)));
    auto reassigned = *connect.object();
    reassigned.at("epoch") = JsonValue(QStringLiteral("3"));
    QVERIFY(!success(host.acceptControl(JsonValue(reassigned))));
    reassigned.at("token") = JsonValue(QString(64,QLatin1Char('b')));
    reassigned.at("endpoint") = JsonValue(mw::platform::LocalEndpoint::uniqueName());
    QVERIFY(success(host.acceptControl(JsonValue(reassigned))));
    reassigned.at("epoch") = JsonValue(QStringLiteral("2"));
    reassigned.at("token") = JsonValue(QString(64,QLatin1Char('c')));
    QVERIFY(!success(host.acceptControl(JsonValue(reassigned))));
}

void SdkTest::exitsOnControlEof()
{
    for (const bool partial : {false, true}) {
        QProcess peer;
        peer.start(QCoreApplication::applicationFilePath(), {"--plugin"});
        QVERIFY(peer.waitForStarted(5000));
        if (partial)
            QCOMPARE(peer.write(QByteArray(2, '\0')), qint64(2));
        peer.closeWriteChannel();
        QVERIFY(peer.waitForFinished(5000));
        QCOMPARE(peer.exitStatus(), QProcess::NormalExit);
        QCOMPARE(peer.exitCode(), partial ? 2 : 0);
    }
}

void SdkTest::activatesOnceAcrossRealBusReconnect()
{
    QTemporaryDir dir(QDir::current().filePath(QStringLiteral("sdk-fixture-XXXXXX")));
    QVERIFY(dir.isValid());
    const auto evidence = dir.filePath("lifecycle.log");
    SteadyClock clock;
    Supervisor supervisor(clock,qEnvironmentVariable("MW_TEST_GUARD"));
    BusController bus(supervisor,clock);
    QSignalSpy ready(&bus,&BusController::activated);
    QSignalSpy online(&bus,&BusController::online);
    QSignalSpy stopped(&bus,&BusController::stopped);
    QSignalSpy failures(&supervisor,&Supervisor::failed);
    bool connectSent = false;
    connect(&bus,&BusController::connectionPrepared,this,[&](const QString &instance, const JsonValue &message) {
        connectSent = success(supervisor.send(instance,message));
    });
    BusController::Plan plan;
    plan["page"].scope = "wsA";
    plan["page"].provide.insert("demo.page@1");
    const auto binary = qEnvironmentVariable("MW_TEST_BUS");
    QVERIFY(success(supervisor.start("pageProc",Supervisor::Role::Plugin,
              QCoreApplication::applicationFilePath(),{"--plugin",evidence})));

    QVERIFY(success(bus.start(binary,"testRun",1,{"events"},plan,1)));
    QTRY_COMPARE(ready.size(),1);
    QVERIFY(success(bus.admit("pageProc","page",{"events"})));
    QTRY_COMPARE(online.size(),1);
    QVERIFY(connectSent);
    QCOMPARE(lines(evidence),QByteArray("activate\n"));
    QVERIFY(success(bus.stop()));
    QTRY_COMPARE(stopped.size(),1);
    QVERIFY(supervisor.contains("pageProc"));

    connectSent = false;
    QVERIFY(success(bus.start(binary,"testRun",2,{"events"},plan,1)));
    QTRY_COMPARE(ready.size(),2);
    QVERIFY(success(bus.admit("pageProc","page",{"events"})));
    QTRY_COMPARE(online.size(),2);
    QVERIFY(connectSent);
    QCOMPARE(lines(evidence),QByteArray("activate\n"));
    QVERIFY(success(supervisor.stop("pageProc")));
    QTRY_VERIFY(!supervisor.contains("pageProc"));
    QCOMPARE(lines(evidence),QByteArray("activate\ndeactivate\n"));
    QCOMPARE(failures.size(),0);
    QVERIFY(success(bus.stop()));
    QTRY_COMPARE(stopped.size(),2);
}

void SdkTest::coldRpcAndCancellation()
{
    QTemporaryDir dir(QDir::current().filePath("rpc-fixture-XXXXXX"));
    QVERIFY(dir.isValid());
    const auto path = dir.filePath("starts");
    SteadyClock clock;
    Supervisor supervisor(clock,qEnvironmentVariable("MW_TEST_GUARD"));
    BusController bus(supervisor,clock);
    FixturePlugin plugin;
    PluginHost host(plugin,pluginLimits(),[](const JsonValue &) {return true;},[](int) {});
    connect(&bus,&BusController::connectionPrepared,this,[&](const QString &id,const JsonValue &msg) {
        if (id == "pageProc")
            QVERIFY(success(host.acceptControl(msg)));
    });
    BusController::Plan plan;
    plan["page"].scope = "wsA";
    plan["page"].provide.insert("demo.page@1");
    plan["page"].publish.insert("demo.event");
    plan["page"].subscribe.insert("demo.event");
    plan["page"].bindings.insert("echo",Binding{"demo.echo@1","echoA",{},std::nullopt,true});
    plan["echoA"].scope = "wsA";
    plan["echoA"].provide.insert("demo.echo@1");
    bus.setDemandProgram("echoA",QCoreApplication::applicationFilePath(),{"--echo-plugin",path},{"stream"});
    QVERIFY(success(bus.start(qEnvironmentVariable("MW_TEST_BUS"),"rpcTest",1,{"stream","events"},plan,1)));
    QTRY_VERIFY(bus.active());
    QVERIFY(success(bus.admit("pageProc","page",{"stream","events"})));
    QTRY_VERIFY(host.state() == PluginHost::State::Online);
    auto &ctx = *plugin.context;
    const auto params = std::get<JsonValue>(JsonValue::parse(R"({"text":"echo","n":18446744073709551615})"));
    int seenFirst = 0, seenSecond = 0, accepted = 0;
    auto firstSub = ctx.subscribe("demo.event",[&](const JsonValue &event) {
        QCOMPARE(*event.object()->at("source").string(),QString("pageProc"));
        ++seenFirst;
    });
    auto secondSub = ctx.subscribe("demo.event",[&](const JsonValue &) { ++seenSecond; });
    QVERIFY(std::holds_alternative<Handle>(firstSub) && std::holds_alternative<Handle>(secondSub));
    auto sendEvent = [&] {
        QCoreApplication::processEvents();
        return ctx.publish("demo.event",params,[&](Result<JsonValue> result) {
            QVERIFY(std::holds_alternative<JsonValue>(result));
            ++accepted;
        });
    };
    auto firstEvent = sendEvent();
    QVERIFY(std::holds_alternative<Request>(firstEvent));
    QTRY_COMPARE(accepted,1);
    QCOMPARE(seenFirst,1);
    QCOMPARE(seenSecond,1);
    std::get<Handle>(firstSub).reset();
    auto secondEvent = sendEvent();
    QVERIFY(std::holds_alternative<Request>(secondEvent));
    QTRY_COMPARE(accepted,2);
    QCOMPARE(seenFirst,1);
    QCOMPARE(seenSecond,2);
    std::get<Handle>(secondSub).reset();
    auto thirdEvent = sendEvent();
    QVERIFY(std::holds_alternative<Request>(thirdEvent));
    QTRY_COMPARE(accepted,3);
    QCOMPARE(seenSecond,2);
    QList<Result<JsonValue>> replies;
    auto reply = [&](Result<JsonValue> value) { replies.append(std::move(value)); };
    auto first = ctx.call("echo","echo",params,reply);
    auto second = ctx.call("echo","echo",params,reply);
    auto abandoned = ctx.call("echo","slow",params,reply);
    QVERIFY(std::holds_alternative<Request>(first) && std::holds_alternative<Request>(second)
            && std::holds_alternative<Request>(abandoned));
    std::get<Request>(abandoned).cancel();
    QTRY_COMPARE(replies.size(),3);
    QCOMPARE(lines(path),QByteArray("init\n"));
    int results = 0;
    for (const auto &result : replies) {
        if (const auto *value = std::get_if<JsonValue>(&result)) {
            QCOMPARE(*value->object()->at("caller").string(),QString("pageProc"));
            QCOMPARE(*value->object()->at("scope").string(),QString("wsA"));
            QCOMPARE(*value->object()->at("n").numberLexeme(),*params.object()->at("n").numberLexeme());
            ++results;
        } else
            QVERIFY(std::get<Error>(result).code == ErrorCode::Cancelled);
    }
    QCOMPARE(results,2);
    auto slow = ctx.call("echo","slow",params,reply,60);
    QVERIFY(std::holds_alternative<Request>(slow));
    QTRY_COMPARE(replies.size(),4);
    QVERIFY(std::get<Error>(replies.last()).code == ErrorCode::Timeout);
    QTest::qWait(400);
    QCOMPARE(replies.size(),4);
    auto missing = ctx.call("echo","missing",params,reply);
    QVERIFY(std::holds_alternative<Request>(missing));
    QTRY_COMPARE(replies.size(),5);
    QVERIFY(std::get<Error>(replies.last()).code == ErrorCode::NotFound);
    QList<quint64> sequences;
    auto stream = ctx.call("echo","stream",params,[&](Result<JsonValue> result) {
        QCOMPARE(sequences,(QList<quint64>{0,1}));
        reply(std::move(result));
    },30000,{},[&](quint64 seq,const JsonValue &body) {
        QVERIFY(body.object()->count("text"));
        sequences.append(seq);
    });
    QVERIFY(std::holds_alternative<Request>(stream));
    QTRY_COMPARE(replies.size(),6);
    QVERIFY(std::holds_alternative<JsonValue>(replies.last()));
    auto pending = ctx.call("echo","slow",params,reply);
    QVERIFY(std::holds_alternative<Request>(pending));
    QVERIFY(success(bus.stop()));
    QTRY_COMPARE(replies.size(),7);
    QVERIFY(std::get<Error>(replies.last()).code == ErrorCode::UnknownOutcome);
}

void SdkTest::recoversTwentyBusFailures()
{
    QTemporaryDir dir(QDir::current().filePath("generation fixture-XXXXXX"));
    QVERIFY(dir.isValid());
    SteadyClock clock;
    Supervisor supervisor(clock,qEnvironmentVariable("MW_TEST_GUARD"));
    GenerationController generation(supervisor,clock,20,std::chrono::minutes(5));
    QSignalSpy active(&generation,&GenerationController::activated);
    QSignalSpy failures(&generation,&GenerationController::failed);
    QSignalSpy reconnected(&generation,&GenerationController::peerReconnected);
    BusController::Plan plan;
    plan["client"].scope = "wsA";
    plan["client"].bindings["echo"] = {"demo.echo@1","server",{},{},true};
    plan["client"].subscribe.insert("demo.recovery");
    plan["client"].publish.insert("demo.recovery");
    plan["server"].scope = "wsA";
    plan["server"].provide.insert("demo.echo@1");
    const auto exe = QCoreApplication::applicationFilePath();
    QVERIFY(success(generation.start(qEnvironmentVariable("MW_TEST_BUS"),"crashTest",{"events"},plan,1,{
        {"client","callerProc",exe,{"--recovery-client",dir.path()},{"events"},true},
        {"server","providerProc",exe,{"--recovery-provider",dir.path()},{},true}
    })));
    QTRY_COMPARE(active.size(),1);
    const auto callerFile = dir.filePath("caller");
    const auto serverFile = dir.filePath("provider");
    const auto callerPid = lines(callerFile).split('\n').first();
    const auto providerPid = lines(serverFile).split('\n').first();
    QVERIFY(callerPid.startsWith("pid:") && providerPid.startsWith("pid:") && callerPid != providerPid);
    qInfo() << "retained processes" << callerPid << providerPid;
    auto command = [&](int round) {
        QFile trigger(dir.filePath("command"));
        return trigger.open(QIODevice::WriteOnly | QIODevice::Truncate) &&
            trigger.write(QByteArray::number(round)) > 0 && trigger.flush();
    };
    for (int round=1; round<=21; ++round) {
        QVERIFY(command(round));
        QTRY_COMPARE(lines(callerFile).count("echo\n"),round);
        QTRY_COMPARE(lines(callerFile).count("event\n"),round);
        QTRY_COMPARE(lines(serverFile).count("echo\n"),round);
        if (round == 21)
            break;
        QTRY_COMPARE(lines(serverFile).count("hold\n"),round);
        QElapsedTimer elapsed;
        elapsed.start();
        supervisor.terminate("system.bus");
        QTRY_COMPARE(active.size(),round+1);
        QTRY_COMPARE(lines(callerFile).count("unknown\n"),round);
        QCOMPARE(active.last().at(0).toULongLong(),quint64(round+1));
        QCOMPARE(lines(callerFile).count("pid:"),1);
        QCOMPARE(lines(serverFile).count("pid:"),1);
        QVERIFY(lines(callerFile).startsWith(callerPid) && lines(serverFile).startsWith(providerPid));
        qInfo().nospace() << "round=" << round << " epoch=" << generation.epoch()
            << " recovery_ms=" << elapsed.elapsed() << " dispatches=" << round*2;
    }
    QCOMPARE(lines(serverFile).count("hold\n"),20);
    QCOMPARE(lines(serverFile).count("echo\n"),21);
    QCOMPARE(lines(callerFile).count("unknown\n"),20);
    qInfo() << "crash recovery: 41 dispatches, 20 unknown outcomes, 21 deliveries";
    QVERIFY(success(generation.reconnect("client")));
    QTRY_COMPARE(reconnected.size(),1);
    QCOMPARE(reconnected.first().at(0).toString(),QString("client"));
    QCOMPARE(generation.epoch(),quint64(21));
    QVERIFY(command(22));
    QTRY_COMPARE(lines(callerFile).count("event\n"),22);
    QTRY_COMPARE(lines(callerFile).count("echo\n"),22);
    QCOMPARE(lines(callerFile).count("pid:"),1);
    QVERIFY(!lines(callerFile).contains("unexpected"));
    QCOMPARE(failures.size(),0);
    supervisor.terminate("system.bus");
    QTRY_COMPARE(failures.size(),1);
    QVERIFY(failures.first().at(0).toString().contains("budget"));
    QCOMPARE(active.size(),21);
}

void SdkTest::handoverRuns_data()
{
    QTest::addColumn<int>("interrupt");
    using Phase = GenerationController::HandoverPhase;
    QTest::newRow("completion") << -1;
    QTest::newRow("drain-deadline") << -2;
    QTest::newRow("prepare") << int(Phase::Prepare);
    QTest::newRow("quiesce") << int(Phase::Quiesce);
    QTest::newRow("fence") << int(Phase::Fence);
    QTest::newRow("rebind") << int(Phase::Rebind);
    QTest::newRow("commit") << int(Phase::Commit);
    QTest::newRow("resync") << int(Phase::Resync);
    QTest::newRow("emergency") << -3;
}

void SdkTest::handoverRuns()
{
    QFETCH(int,interrupt);
    using Phase = GenerationController::HandoverPhase;
    QTemporaryDir dir(QDir::current().filePath("handover-XXXXXX"));
    QVERIFY(dir.isValid());
    const auto original = qEnvironmentVariable("MW_TEST_BUS");
    const auto replacement = QDir(QCoreApplication::applicationDirPath()).absoluteFilePath(
        QStringLiteral("candidate-%1-%2").arg(QCoreApplication::applicationPid()).arg(QFileInfo(original).fileName()));
    QFile::remove(replacement);
    QVERIFY(QFile::copy(original,replacement));
    struct Cleanup {
        QString file;
        ~Cleanup() { QFile::remove(file); }
    } cleanup{replacement};
    if (interrupt == -1) {
        for (const auto &path : {original,QCoreApplication::applicationFilePath()}) {
            QFile file(path);
            QVERIFY(file.open(QIODevice::ReadOnly));
            QCryptographicHash digest(QCryptographicHash::Sha256);
            QVERIFY(digest.addData(&file));
            qInfo().noquote() << "B07_SHA256" << digest.result().toHex() << QFileInfo(path).fileName();
        }
        QFile complete(dir.filePath("hold-completion"));
        QVERIFY(complete.open(QIODevice::WriteOnly));
    }
    const auto selection = dir.filePath("selection.json");
    SteadyClock clock;
    Supervisor supervisor(clock,qEnvironmentVariable("MW_TEST_GUARD"));
    GenerationController generation(supervisor,clock);
    QSignalSpy active(&generation,&GenerationController::activated);
    QSignalSpy failed(&generation,&GenerationController::failed);
    QSignalSpy aborted(&generation,&GenerationController::handoverFailed);
    BusController::Plan plan;
    plan["client"].scope = "wsA";
    plan["client"].bindings["echo"] = {"demo.echo@1","server",{},{},true};
    plan["client"].subscribe.insert("demo.recovery");
    plan["client"].publish.insert("demo.recovery");
    plan["server"].scope = "wsA";
    plan["server"].provide.insert("demo.echo@1");
    plan["revocable"].scope = "wsB";
    const auto exe = QCoreApplication::applicationFilePath();
    QVERIFY(success(generation.configureHandover(selection,{original,replacement})));
    QList<GenerationController::PeerSpec> peers{
        {"client","callerProc",exe,{"--recovery-client",dir.path()},{"events"},true}
    };
    if (interrupt == -1)
        generation.setDemandProgram("server",exe,{"--recovery-provider",dir.path()},{},true);
    else
        peers.append({"server","providerProc",exe,{"--recovery-provider",dir.path()},{},true});
    QVERIFY(success(generation.start(original,"handoverTest",{"events","handover"},plan,1,peers)));
    QTRY_COMPARE(active.size(),1);
    QVERIFY(!success(generation.replaceBus(dir.filePath("unknown"),100)));
    const auto writeCommand = [&](int round) {
        QFile file(dir.filePath("command"));
        const auto text = QByteArray::number(round);
        return file.open(QIODevice::WriteOnly | QIODevice::Truncate) &&
            file.write(text) == text.size() && file.flush();
    };
    const auto caller = dir.filePath("caller");
    const auto provider = dir.filePath("provider");
    // Keep drain pending until the injected Quiesce failure. An idle bus
    // can otherwise acknowledge drain before its termination takes effect.
    const bool held = interrupt == -1 || interrupt == -2 || interrupt == int(Phase::Quiesce);
    if (held) {
        QVERIFY(writeCommand(1));
        QTRY_COMPARE(lines(provider).count("hold\n"),1);
    }
    QList<Phase> phases;
    bool dualDispatch = false;
    bool blockedMutation = false;
    connect(&generation,&GenerationController::handoverPhaseChanged,this,[&](Phase phase) {
        phases.append(phase);
        if (phase == Phase::Prepare)
            blockedMutation = !success(generation.closeWorkspace("wsB")) &&
                !success(generation.reconnect("client")) && !success(generation.replaceBus(replacement,100));
        if (phase == Phase::Rebind || phase == Phase::Commit || phase == Phase::Resync)
            dualDispatch |= supervisor.contains("system.bus");
        if (interrupt == -3 && phase == Phase::Prepare)
            QVERIFY(success(generation.revokeWorkspace("wsB")));
        if (int(phase) == interrupt)
            supervisor.terminate(phase == Phase::Quiesce ? "system.bus" : "system.bus.next");
    });
    connect(&supervisor,&Supervisor::messageReceived,this,[&](const QString &slot,const JsonValue &message) {
        if (!message.object() || *message.object()->at("t").string() != "active")
            return;
        const auto other = slot == "system.bus" ? "system.bus.next" : "system.bus";
        dualDispatch |= supervisor.contains(other);
    });
    QVERIFY(success(generation.replaceBus(replacement,interrupt == -1 ? 10000 : 500)));
    if (interrupt == -1) {
        QTRY_VERIFY(phases.contains(Phase::Quiesce));
        QTest::qWait(100);
        {
            QFile probe(dir.filePath("probe"));
            QVERIFY(probe.open(QIODevice::WriteOnly));
        }
        QTRY_COMPARE(lines(caller).count("quiesced\n"),1);
        QCOMPARE(active.size(),1);
        {
            QFile release(dir.filePath("release"));
            QVERIFY(release.open(QIODevice::WriteOnly));
        }
        QTRY_COMPARE(lines(caller).count("completed\n"),1);
    }
    if (interrupt == -2)
        QTRY_COMPARE(lines(caller).count("timed-out\n"),1);
    const bool accepted = interrupt == -1 || interrupt == -2 || interrupt == int(Phase::Resync);
    if (!accepted)
        QTRY_COMPARE(aborted.size(),1);
    const bool early = interrupt == int(Phase::Prepare);
    const bool resync = interrupt == int(Phase::Resync);
    QTRY_COMPARE(active.size(), early ? 1 : (resync ? 3 : 2));
    QCOMPARE(failed.size(),0);
    QCOMPARE(generation.epoch(),quint64(early ? 1 : (interrupt == -1 || interrupt == -2 ? 2 : 3)));
    QVERIFY(blockedMutation);
    QVERIFY(!dualDispatch);
    if (accepted)
        QCOMPARE(phases,(QList<Phase>{Phase::Prepare,Phase::Quiesce,Phase::Fence,
                                      Phase::Rebind,Phase::Commit,Phase::Resync}));
    else if (interrupt >= 0)
        QCOMPARE(int(phases.last()),interrupt);
    const auto saved = QJsonDocument::fromJson(lines(selection)).object();
    QCOMPARE(saved.value("program").toString(),accepted ? replacement : original);
    QCOMPARE(saved.value("epoch").toString(),QString::number(generation.epoch()));
    const int round = held ? 2 : 1;
    QVERIFY(writeCommand(round));
    QTRY_COMPARE(lines(caller).count("echo\n"),round);
    QTRY_COMPARE(lines(caller).count("event\n"),round);
    QCOMPARE(lines(provider).count("echo\n"),round);
    QCOMPARE(lines(caller).count("pid:"),1);
    QCOMPARE(lines(provider).count("pid:"),1);
    QVERIFY(!lines(caller).contains("unexpected"));
    qInfo() << "phase evidence" << phases.size() << "epoch" << generation.epoch()
            << "dispatches" << lines(provider).count("echo\n") << "single dispatch bus" << !dualDispatch;
    QSignalSpy stopped(&generation,&GenerationController::stopped);
    QVERIFY(success(generation.stop()));
    QTRY_COMPARE(stopped.size(),1);
    if (interrupt == -1) {
        Supervisor newSupervisor(clock,qEnvironmentVariable("MW_TEST_GUARD"));
        GenerationController restarted(newSupervisor,clock);
        QSignalSpy restored(&restarted,&GenerationController::activated);
        QVERIFY(success(restarted.configureHandover(selection,{original,replacement})));
        QVERIFY(success(restarted.start(original,"newRun",{"handover"},plan,1)));
        QTRY_COMPARE(restored.size(),1);
        QCOMPARE(restarted.epoch(),quint64(3));
        QCOMPARE(QJsonDocument::fromJson(lines(selection)).object().value("program").toString(),replacement);
        QSignalSpy ended(&restarted,&GenerationController::stopped);
        QVERIFY(success(restarted.stop()));
        QTRY_COMPARE(ended.size(),1);
    }
}

void SdkTest::statelessSwap_data()
{
    QTest::addColumn<QString>("mode");
    for (const auto *mode : {"completion","deadline","failed-readiness","rollback","bus-loss","unnegotiated"})
        QTest::newRow(mode) << QString::fromLatin1(mode);
}

void SdkTest::statelessSwap()
{
    QFETCH(QString,mode);
    QTemporaryDir dir(QDir::current().filePath("slot-update-XXXXXX"));
    QVERIFY(dir.isValid());
    const auto root = QFileInfo(dir.path()).canonicalFilePath();
    const auto exe = QCoreApplication::applicationFilePath();
    const auto program = qEnvironmentVariable("MW_TEST_BUS");
    const auto entry = QFileInfo(exe).fileName();
    const auto platform = hostReleasePlatform();
    QVERIFY(!platform.isEmpty());
    const auto put = [&](const QString &path,const QByteArray &contents) {
        QFile file(path);
        return file.open(QIODevice::WriteOnly | QIODevice::Truncate) &&
            file.write(contents) == contents.size() && file.flush();
    };
    QMap<QString,Release> releases;
    for (const auto &version : {QString("old"),QString("next"),QString("wrong"),QString("tampered")}) {
        const auto folder = root+"/bundles/"+version;
        QVERIFY(QDir().mkpath(folder));
        QVERIFY(QFile::copy(exe,folder+"/"+entry));
        QVERIFY(put(folder+"/lock.json","{}"));
        QStringList files{entry,"lock.json"};
#ifdef Q_OS_WIN
        auto directories = qEnvironmentVariable("PATH").split(';');
        directories.prepend(QCoreApplication::applicationDirPath());
        for (const auto &dll : {"Qt5Core.dll","Qt5Network.dll","Qt5Test.dll","libgcc_s_seh-1.dll",
                               "libstdc++-6.dll","libwinpthread-1.dll"}) {
            bool copied = false;
            for (const auto &directory : directories)
                if (QFile::copy(QDir(directory).filePath(dll),folder+"/"+dll)) {
                    copied = true;
                    break;
                }
            QVERIFY2(copied,dll);
            files.append(dll);
        }
#endif
        Release release{version,version == "wrong" ? QString("unmatched-platform") : platform,
                        "stateless-v1",true,entry,{}};
        for (const auto &file : files)
            release.files.insert(file,QCryptographicHash::hash(lines(folder+"/"+file),QCryptographicHash::Sha256).toHex());
        releases.insert(version,release);
    }
    QVERIFY(put(root+"/bundles/tampered/lock.json","changed after release validation"));
    if (mode == "failed-readiness")
        QVERIFY(put(root+"/deny-start",{}));
    auto deployment = std::make_shared<UpdateTransaction>(root,platform,"stateless-v1",releases);
    QVERIFY(success(deployment->acquire()));
    Maintenance bootstrap;
    bootstrap.quiesce = [](const QStringList &) -> Result<void> { return std::monostate{}; };
    bootstrap.verifyIsolated = [](const Release &) -> Result<void> { return std::monostate{}; };
    const auto installed = deployment->update("old",{"server"},bootstrap);
    QVERIFY(std::holds_alternative<Selection>(installed));
    const auto oldEntry = std::get<QString>(deployment->executable(std::get<Selection>(installed)));
    if (mode == "completion")
        for (const auto &path : {exe,program})
            qInfo().noquote() << "B08_SHA256" << QCryptographicHash::hash(lines(path),QCryptographicHash::Sha256).toHex()
                              << QFileInfo(path).fileName();

    SteadyClock clock;
    Supervisor supervisor(clock,qEnvironmentVariable("MW_TEST_GUARD"));
    GenerationController controller(supervisor,clock);
    QSignalSpy active(&controller,&GenerationController::activated);
    QSignalSpy updated(&controller,&GenerationController::statelessUpdated);
    QSignalSpy rolledBack(&controller,&GenerationController::statelessUpdateFailed);
    QSignalSpy fatal(&controller,&GenerationController::failed);
    bool switched = false;
    connect(&supervisor,&Supervisor::messageReceived,this,[&](const QString &slot,const JsonValue &message) {
        const auto &fields = *message.object();
        if (slot == "system.bus" && *fields.at("t").string() == "synced" &&
            *fields.at("revision").string() == "3")
            switched = true;
    });
    BusController::Plan plan;
    plan["client"].scope = "wsA";
    plan["client"].bindings["echo"] = {"demo.echo@1","server",{},{},true};
    plan["server"].scope = "wsA";
    plan["server"].provide.insert("demo.echo@1");
    const auto features=mode=="unnegotiated" ? QSet<QString>{} : QSet<QString>{"slot-swap"};
    QVERIFY(success(controller.start(program,"slotUpdate",features,plan,1,{
        {"client","clientProc",exe,{"--swap-client",root},{},true},
        {"server","serverProc",oldEntry,{"--swap-server",root},{},true,true}
    })));
    QTRY_COMPARE(active.size(),1);
    QVERIFY(!success(controller.replaceStateless("server","wrong",deployment,1000)));
    QVERIFY(!success(controller.replaceStateless("server","tampered",deployment,1000)));
    QCOMPARE(std::get<Selection>(deployment->recover()).generation,quint64(1));

    const auto responses = root+"/responses";
    if (mode=="unnegotiated") {
        QVERIFY(!success(controller.replaceStateless("server","next",deployment,20000)));
        QVERIFY(put(root+"/call-1","version"));
        QTRY_VERIFY(lines(responses).contains("1:old\n"));
        QCOMPARE(std::get<Selection>(deployment->recover()).generation,quint64(1));
        QVERIFY(!switched && !QFile::exists(root+"/next.dispatch"));
        QCOMPARE(updated.size(),0);
        QCOMPARE(rolledBack.size(),0);
        QSignalSpy stopped(&controller,&GenerationController::stopped);
        QVERIFY(success(controller.stop()));
        QTRY_COMPARE(stopped.size(),1);
        return;
    }
    QVERIFY(put(root+"/call-1","hold"));
    QTRY_COMPARE(lines(root+"/old.dispatch"),QByteArray("hold\n"));
    const int timeout = mode == "deadline" ? 2000 : 20000;
    QVERIFY(success(controller.replaceStateless("server","next",deployment,timeout)));
    QVERIFY(!success(controller.closeWorkspace("wsA")));
    QVERIFY(!success(controller.reconnect("client")));
    const auto competing = deployment->update("next",{"server"},bootstrap);
    QVERIFY(std::get<Error>(competing).code == ErrorCode::Busy);
    if (mode == "failed-readiness") {
        QTRY_COMPARE(rolledBack.size(),1);
        QCOMPARE(std::get<Selection>(deployment->recover()).generation,quint64(1));
        QVERIFY(put(root+"/call-2","version"));
        QTRY_VERIFY(lines(responses).contains("2:old\n"));
        QVERIFY(put(root+"/release",{}));
        QTRY_VERIFY(lines(responses).contains("1:old\n"));
        QVERIFY(!QFile::exists(root+"/next.dispatch"));
    } else {
        QTRY_COMPARE(std::get<Selection>(deployment->recover()).generation,quint64(2));
        QTRY_VERIFY(switched);
        if (mode != "deadline") {
            QVERIFY(put(root+"/call-2","version"));
            QTRY_VERIFY(lines(responses).contains("2:next\n"));
            QVERIFY(!lines(responses).contains("1:"));
            QVERIFY(supervisor.contains("server"));
        }
        if (mode == "rollback" || mode == "bus-loss") {
            supervisor.terminate(mode == "bus-loss" ? "system.bus" : "upgrade-2");
            QTRY_COMPARE(rolledBack.size(),1);
            if (mode == "bus-loss")
                QTRY_COMPARE(active.size(),2);
            QCOMPARE(std::get<Selection>(deployment->recover()).generation,quint64(3));
            QVERIFY(put(root+"/call-3","version"));
            QTRY_VERIFY(lines(responses).contains("3:old\n"));
            if (mode == "bus-loss")
                QVERIFY(lines(responses).contains("1:UNKNOWN_OUTCOME\n"));
            else {
                QVERIFY(put(root+"/release",{}));
                QTRY_VERIFY(lines(responses).contains("1:old\n"));
            }
            QCOMPARE(lines(root+"/old.dispatch"),QByteArray("hold\nversion\n"));
        } else {
            if (mode == "completion")
                QVERIFY(put(root+"/release",{}));
            QTRY_COMPARE(updated.size(),1);
            const auto expected = mode == "completion" ? QByteArray("1:old\n") : QByteArray("1:TIMEOUT\n");
            QTRY_VERIFY(lines(responses).contains(expected));
            QVERIFY(!supervisor.contains("server"));
            if (mode == "deadline") {
                QVERIFY(put(root+"/call-2","version"));
                QTRY_VERIFY(lines(responses).contains("2:next\n"));
            }
            QCOMPARE(lines(root+"/old.dispatch"),QByteArray("hold\n"));
            QCOMPARE(lines(root+"/next.dispatch"),QByteArray("version\n"));
        }
    }
    QCOMPARE(fatal.size(),0);
    const auto final = std::get<Selection>(deployment->recover());
    qInfo().noquote() << "B08 evidence" << mode << final.release << final.generation;
    QSignalSpy stopped(&controller,&GenerationController::stopped);
    QVERIFY(success(controller.stop()));
    QTRY_COMPARE(stopped.size(),1);
}

int main(int argc, char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args = app.arguments();
    if (args.value(1) == "--swap-client" || args.value(1) == "--swap-server") {
        const bool provider = args.value(1) == "--swap-server";
        const auto version = provider ? QFileInfo(app.applicationDirPath()).fileName() : QString{};
        if (version == "next" && QFile::exists(args.value(2)+"/deny-start"))
            return 2;
        SwapFixture plugin(args.value(2),version);
        return runPlugin(plugin,provider ? Limits{{"demo.echo@1"},{},{}} : Limits{{},{"echo"},{},{}});
    }
    if (args.value(1) == "--recovery-client" || args.value(1) == "--recovery-provider") {
        const bool provider = args.value(1) == "--recovery-provider";
        RecoveryPlugin plugin(args.value(2),provider);
        return runPlugin(plugin,provider ? Limits{{"demo.echo@1"},{},{}} :
                                          Limits{{},{"echo"},{"demo.recovery"},{"demo.recovery"}});
    }
    if (args.value(1) == "--echo-plugin") {
        EchoPlugin plugin(args.value(2));
        return runPlugin(plugin,{{"demo.echo@1"},{},{}});
    }
    if (args.value(1) == QStringLiteral("--plugin")) {
        FixturePlugin plugin(args.value(2));
        return runPlugin(plugin,pluginLimits());
    }
    SdkTest test;
    return QTest::qExec(&test,argc,argv);
}
