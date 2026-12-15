#include "test_bus.h"

#include "kernel/bus_controller.h"
#include "plugins/system/bus/router.h"
#include "protocol/frame_decoder.h"
#include "protocol/frame_encoder.h"

#include <QLocalSocket>
#include <QtTest>
#include <deque>

using namespace mw::core;
using namespace mw::kernel;
using namespace mw::protocol;

namespace {
using namespace std::chrono_literals;

class ManualClock : public Clock {
public:
    TimePoint now() const override { return time; }
    TimePoint time{};
};

JsonValue json(const QByteArray &bytes)
{
    return std::get<JsonValue>(JsonValue::parse(bytes));
}

bool success(const Result<void> &value)
{
    return std::holds_alternative<std::monostate>(value);
}

const JsonValue &get(const JsonValue &message, const QString &key)
{
    return message.object()->at(key);
}

QString text(const JsonValue &message, const QString &key)
{
    return *get(message,key).string();
}

JsonValue control(QString type, JsonValue::Object fields)
{
    fields.emplace(QStringLiteral("v"),JsonValue::fromInteger(2));
    fields.emplace(QStringLiteral("t"),JsonValue(type));
    return JsonValue(std::move(fields));
}

JsonValue hello(const JsonValue &connection, QString epoch = {})
{
    auto fields = *connection.object();
    fields.erase(QStringLiteral("endpoint"));
    fields.erase(QStringLiteral("slot"));
    fields[QStringLiteral("t")] = JsonValue(QStringLiteral("hello"));
    if (!epoch.isEmpty())
        fields[QStringLiteral("epoch")] = JsonValue(epoch);
    return JsonValue(std::move(fields));
}

JsonValue boot()
{
    return json(R"({"v":2,"t":"boot","runId":"runA","epoch":"2","endpoint":"testBus","features":["stream"]})");
}

JsonValue catalog()
{
    return json(R"({"v":2,"t":"catalog","revision":"1","routes":[
        {"slot":"page","scope":"wsA","provide":["demo.page@1"],"bind":{"echo":{"target":"echo","service":"demo.echo@1"}},"publish":[],"subscribe":[]},
        {"slot":"echo","scope":"wsA","provide":["demo.echo@1"],"bind":{},"publish":[],"subscribe":[]}]})");
}

JsonValue admission(const QString &instance, QChar digit)
{
    return control("admit",{{"slot",JsonValue(QStringLiteral("page"))},{"instance",JsonValue(instance)},
                             {"token",JsonValue(QString(64,digit))}});
}

JsonValue request(const JsonValue &admit)
{
    return control("hello",{{"runId",JsonValue(QStringLiteral("runA"))},{"epoch",JsonValue(QStringLiteral("2"))},
        {"instance",get(admit,"instance")},{"token",get(admit,"token")},{"features",JsonValue(JsonValue::Array{})}});
}

JsonValue ready()
{
    return json(R"({"v":2,"t":"ready","services":["demo.page@1"]})");
}

class Client {
public:
    QLocalSocket socket;

    bool open(const QString &endpoint)
    {
        socket.connectToServer(endpoint);
        return socket.waitForConnected(5000);
    }

    bool send(const JsonValue &value)
    {
        const auto frame = FrameEncoder::encode(value, Direction::PluginToBus);
        const auto *packet = std::get_if<QByteArray>(&frame);
        if (!packet || socket.write(*packet) != packet->size())
            return false;
        while (socket.bytesToWrite())
            if (!socket.waitForBytesWritten(5000))
                return false;
        return true;
    }

    std::optional<JsonValue> receive()
    {
        QDeadlineTimer deadline(5000);
        for (;;) {
            const auto read = decoder_.feed(socket.readAll(), [this](const JsonValue &value) { queue_.push_back(value); });
            if (!success(read))
                return {};
            if (!queue_.empty()) {
                auto value = queue_.front();
                queue_.pop_front();
                return value;
            }
            if (deadline.hasExpired() || !socket.waitForReadyRead(int(deadline.remainingTime())))
                return {};
        }
    }

private:
    FrameDecoder decoder_{Direction::BusToPlugin};
    std::deque<JsonValue> queue_;
};
} // namespace

void BusTest::catalogIsAtomic()
{
    ManualClock clock;
    mw::bus::Router router(clock);
    QVERIFY(success(router.boot(boot())));
    QVERIFY(std::holds_alternative<mw::bus::CatalogChange>(router.install(catalog())));
    const auto grant = admission("pageProc", QLatin1Char('a'));
    QVERIFY(success(router.admit(grant)));
    QVERIFY(std::holds_alternative<QString>(router.authenticate(request(grant))));
    QVERIFY(success(router.ready("pageProc", ready())));

    const auto missing = json(R"({"v":2,"t":"catalog","revision":"2","routes":[
      {"slot":"page","scope":"wsA","provide":["demo.page@1"],"bind":{"echo":{"target":"gone","service":"demo.echo@1"}},"publish":[],"subscribe":[]} ]})");
    QVERIFY(std::holds_alternative<Error>(router.install(missing)));
    QCOMPARE(router.revision(), quint64(1));
    QCOMPARE(router.available("pageProc"), QStringList{"echo"});
    QVERIFY(std::holds_alternative<Error>(router.install(catalog())));

    const auto valid = json(R"({"v":2,"t":"catalog","revision":"2","routes":[
      {"slot":"page","scope":"wsA","provide":["demo.page@1"],"bind":{},"publish":[],"subscribe":[]} ]})");
    const auto changed = router.install(valid);
    const auto *result = std::get_if<mw::bus::CatalogChange>(&changed);
    QVERIFY(result);
    QCOMPARE(result->bindingsChanged, QStringList{"pageProc"});
    QVERIFY(router.available("pageProc").isEmpty());
}

void BusTest::credentialExpiresAndCannotBeReused()
{
    ManualClock clock;
    mw::bus::Router router(clock);
    QVERIFY(success(router.boot(boot())));
    QVERIFY(std::holds_alternative<mw::bus::CatalogChange>(router.install(catalog())));

    const auto expired = admission("expired",QLatin1Char('a'));
    QVERIFY(success(router.admit(expired)));
    clock.time += 10s;
    QVERIFY(std::holds_alternative<Error>(router.authenticate(request(expired))));
    const auto revoked = admission("revoked",QLatin1Char('b'));
    QVERIFY(success(router.admit(revoked)));
    router.revoke("revoked");
    QVERIFY(std::holds_alternative<Error>(router.authenticate(request(revoked))));

    const auto single = admission("single",QLatin1Char('c'));
    QVERIFY(success(router.admit(single)));
    auto previous = *request(single).object();
    previous[QStringLiteral("epoch")] = JsonValue(QStringLiteral("1"));
    QVERIFY(std::holds_alternative<Error>(router.authenticate(JsonValue(previous))));
    QVERIFY(std::holds_alternative<QString>(router.authenticate(request(single))));
    QVERIFY(std::holds_alternative<Error>(router.authenticate(request(single))));
    router.revoke("single");
    QVERIFY(!success(router.admit(single)));

    mw::bus::Router next(clock);
    auto nextBoot = *boot().object();
    nextBoot.at("epoch") = JsonValue(QStringLiteral("3"));
    QVERIFY(success(next.boot(JsonValue(nextBoot))));
    QVERIFY(std::holds_alternative<mw::bus::CatalogChange>(next.install(catalog())));
    const auto fresh = admission("single",QLatin1Char('d'));
    QVERIFY(success(next.admit(fresh)));
    QVERIFY(std::holds_alternative<Error>(next.authenticate(request(fresh))));
    auto staleToken = *request(single).object();
    staleToken.at("epoch") = JsonValue(QStringLiteral("3"));
    QVERIFY(std::holds_alternative<Error>(next.authenticate(JsonValue(staleToken))));
    auto current = *request(fresh).object();
    current.at("epoch") = JsonValue(QStringLiteral("3"));
    QVERIFY(std::holds_alternative<QString>(next.authenticate(JsonValue(current))));
}

void BusTest::supervisesRealBus()
{
    SteadyClock clock;
    Supervisor supervisor(clock, qEnvironmentVariable("MW_TEST_GUARD"));
    BusController controller(supervisor,clock);
    QSignalSpy activated(&controller,&BusController::activated);
    QSignalSpy synced(&controller,&BusController::catalogSynced);
    QSignalSpy failures(&controller,&BusController::failed);
    QSignalSpy online(&controller,&BusController::online);
    QSignalSpy revoked(&controller,&BusController::revoked);
    QSignalSpy stopped(&controller,&BusController::stopped);
    JsonValue connectMessage;
    int prepared = 0;
    connect(&controller,&BusController::connectionPrepared,this,
        [&](const QString &, const JsonValue &value) { connectMessage = value; ++prepared; });

    BusController::Plan plan;
    plan["page"].scope = "wsA";
    plan["page"].provide.insert("demo.page@1");
    plan["echo"].scope = "wsA";
    plan["echo"].provide.insert("demo.echo@1");
    plan["page"].bindings["echo"] = {"demo.echo@1","echo",{}, {},true};
    QVERIFY(success(controller.start(qEnvironmentVariable("MW_TEST_BUS"),"runA",2,{"stream"},plan,1)));
    QTRY_COMPARE(activated.size(),1);
    QCOMPARE(synced.size(),1);
    QVERIFY(success(controller.admit("pageProc","page",{"stream","events"})));
    QTRY_COMPARE(prepared,1);
    QVERIFY(text(connectMessage,"token").size() == 64);
    QCOMPARE(int(get(connectMessage,"features").array()->size()),1);
    const auto endpoint = text(connectMessage,"endpoint");

    Client stale;
    QVERIFY(stale.open(endpoint));
    QVERIFY(stale.send(hello(connectMessage,"1")));
    QTRY_COMPARE(stale.socket.state(),QLocalSocket::UnconnectedState);
    QVERIFY(stale.socket.readAll().isEmpty());

    Client client;
    QVERIFY(client.open(endpoint));
    QVERIFY(client.send(hello(connectMessage)));
    const auto welcome = client.receive();
    QVERIFY(welcome && text(*welcome,"t") == QStringLiteral("welcome"));
    QVERIFY(client.send(ready()));
    auto bindings = client.receive();
    QVERIFY(bindings && text(*bindings,"t") == QStringLiteral("bindings"));
    QCOMPARE(int(get(*bindings,"available").array()->size()),1);
    const auto readyAck = client.receive();
    QVERIFY(readyAck && text(*readyAck,"t") == QStringLiteral("readyAck"));
    QTRY_COMPARE(online.size(),1);

    Client replay;
    QVERIFY(replay.open(endpoint));
    QVERIFY(replay.send(hello(connectMessage)));
    QTRY_COMPARE(replay.socket.state(),QLocalSocket::UnconnectedState);
    QVERIFY(replay.socket.readAll().isEmpty());
    QCOMPARE(client.socket.state(),QLocalSocket::ConnectedState);

    plan["page"].bindings.clear();
    QVERIFY(success(controller.install(plan,2)));
    // 等待内核事件循环把目录写入子进程私有管道，再读取业务连接。
    QTRY_COMPARE(synced.size(),2);
    bindings = client.receive();
    QVERIFY(bindings && text(*bindings,"revision") == QStringLiteral("2"));
    QVERIFY(get(*bindings,"available").array()->empty());
    QVERIFY(!success(controller.install(plan,2)));

    QVERIFY(success(controller.revoke("pageProc")));
    QTRY_COMPARE(revoked.size(),1);
    QTRY_COMPARE(client.socket.state(),QLocalSocket::UnconnectedState);

    // 一条不满足目录引用的快照必须使总线退出，不能被确认。
    plan["page"].bindings["bad"] = {"demo.echo@1","missing",{}, {},true};
    QVERIFY(success(controller.install(plan,3)));
    QTRY_COMPARE(failures.size(),1);
    QTRY_COMPARE(stopped.size(),1);
    QCOMPARE(synced.size(),2);
}

void BusTest::eventIsolationAndStreamOrder()
{
    SteadyClock clock;
    Supervisor supervisor(clock,qEnvironmentVariable("MW_TEST_GUARD"));
    BusController bus(supervisor,clock);
    QMap<QString,JsonValue> connects;
    connect(&bus,&BusController::connectionPrepared,this,[&](const QString &id,const JsonValue &msg) {
        connects.insert(id,msg);
    });
    BusController::Plan plan;
    for (const auto &slot : {"caller","provider","sibling","slow","plain"}) {
        plan[slot].scope = QStringLiteral("wsA");
        plan[slot].subscribe.insert("demo.event");
    }
    plan["sibling"].scope = "wsB";
    plan["provider"].publish.insert("demo.event");
    plan["provider"].provide.insert("demo.echo@1");
    plan["caller"].bindings["echo"] = {"demo.echo@1","provider",{},{},true};
    QVERIFY(success(bus.start(qEnvironmentVariable("MW_TEST_BUS"),"eventsTest",1,{"events","stream"},plan,1)));
    QTRY_VERIFY(bus.active());

    auto join = [&](Client &client, const QString &slot, const QSet<QString> &features) {
        const QString id = slot+"Proc";
        if (!success(bus.admit(id,slot,features)))
            return false;
        QDeadlineTimer deadline(5000);
        while (!connects.contains(id) && !deadline.hasExpired())
            QTest::qWait(10);
        if (!connects.contains(id) || !client.open(text(connects[id],"endpoint")) ||
            !client.send(hello(connects[id])))
            return false;
        auto welcome = client.receive();
        if (!welcome || text(*welcome,"t") != "welcome")
            return false;
        auto readyFrame = slot == "provider" ? json(R"({"v":2,"t":"ready","services":["demo.echo@1"]})")
            : json(R"({"v":2,"t":"ready","services":[]})");
        if (!client.send(readyFrame))
            return false;
        auto bindings = client.receive();
        auto ack = client.receive();
        return bindings && text(*bindings,"t") == "bindings" && ack && text(*ack,"t") == "readyAck";
    };

    Client caller, provider, sibling, slow, plain;
    QVERIFY(join(caller,"caller",{"events","stream"}));
    QVERIFY(join(provider,"provider",{"events","stream"}));
    QVERIFY(join(sibling,"sibling",{"events"}));
    QVERIFY(join(slow,"slow",{"events"}));
    QVERIFY(join(plain,"plain",{}));
    const auto subscription = json(R"({"v":2,"t":"sub","id":"sub1","topic":"demo.event"})");
    for (auto *client : {&caller,&sibling,&slow}) {
        QVERIFY(client->send(subscription));
        auto reply = client->receive();
        QVERIFY(reply && text(*reply,"t") == "result");
    }
    QVERIFY(plain.send(subscription));
    auto unsupported = plain.receive();
    QVERIFY(unsupported && text(*unsupported,"code") == "UNSUPPORTED");
    auto publish = [](int id, QString payload) {
        return control("publish",{{"id",JsonValue(QStringLiteral("pub-")+QString::number(id))},
            {"topic",JsonValue(QStringLiteral("demo.event"))},
            {"data",JsonValue(JsonValue::Object{{"body",JsonValue(payload)}})}});
    };

    QVERIFY(provider.send(publish(0,QStringLiteral("first"))));
    auto ack = provider.receive();
    QVERIFY(ack && text(*ack,"t") == "result");
    for (auto *client : {&caller,&slow}) {
        auto event = client->receive();
        QVERIFY(event && text(*event,"t") == "event");
        QCOMPARE(text(*event,"source"),QString("providerProc"));
    }
    QTest::qWait(50);
    QCOMPARE(sibling.socket.bytesAvailable(),qint64(0));

    slow.socket.setReadBufferSize(1);
    const QString large(700000,QLatin1Char('x'));
    for (int i=1; i<=16; ++i) {
        QVERIFY(provider.send(publish(i,large)));
        ack = provider.receive();
        QVERIFY(ack && text(*ack,"t") == "result");
        auto healthy = caller.receive();
        QVERIFY(healthy && text(*healthy,"t") == "event");
    }
    slow.socket.setReadBufferSize(0);
    // Windows 的命名管道在读完已交付字节后才可能报告对端关闭。
    QDeadlineTimer disconnectDeadline(5000);
    qint64 retained = 0;
    while (slow.socket.state() != QLocalSocket::UnconnectedState && !disconnectDeadline.hasExpired()) {
        retained += slow.socket.readAll().size();
        if (slow.socket.state() != QLocalSocket::UnconnectedState)
            slow.socket.waitForReadyRead(50);
    }
    qInfo() << "Slow peer bytes retained after disconnect:" << retained;
    QCOMPARE(slow.socket.state(),QLocalSocket::UnconnectedState);
    QCOMPARE(caller.socket.state(),QLocalSocket::ConnectedState);
    QCOMPARE(sibling.socket.bytesAvailable(),qint64(0));

    plan["caller"].subscribe.clear();
    QSignalSpy synced(&bus,&BusController::catalogSynced);
    QVERIFY(success(bus.install(plan,2)));
    QTRY_COMPARE(synced.size(),1);
    auto bindings = caller.receive();
    QVERIFY(bindings && text(*bindings,"t") == "bindings");
    QVERIFY(provider.send(publish(17,QStringLiteral("revoked"))));
    ack = provider.receive();
    QVERIFY(ack && text(*ack,"t") == "result");
    QTest::qWait(50);
    QCOMPARE(caller.socket.bytesAvailable(),qint64(0));

    QVERIFY(caller.send(json(R"({"v":2,"t":"call","id":"q","alias":"echo","method":"echo","params":{},"timeoutMs":4000})")));
    auto invoke = provider.receive();
    QVERIFY(invoke && text(*invoke,"t") == "invoke");
    auto chunk = [&](QString seq) {
        return control("chunk",{{"id",get(*invoke,"id")},{"seq",JsonValue(seq)},{"data",JsonValue(JsonValue::Object{})}});
    };
    QVERIFY(provider.send(chunk("0")));
    auto first = caller.receive();
    QVERIFY(first && text(*first,"t") == "chunk");
    QCOMPARE(text(*first,"id"),QString("q"));
    QVERIFY(provider.send(chunk("2")));
    auto terminal = caller.receive();
    QVERIFY(terminal && text(*terminal,"t") == "error");
    QCOMPARE(text(*terminal,"code"),QString("UNKNOWN_OUTCOME"));
    QTRY_COMPARE(provider.socket.state(),QLocalSocket::UnconnectedState);
}

QTEST_GUILESS_MAIN(BusTest)
