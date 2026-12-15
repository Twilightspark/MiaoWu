#include "test_supervisor.h"

#include "kernel/supervisor.h"
#include "platform/local_endpoint.h"
#include "protocol/frame_decoder.h"
#include "protocol/frame_encoder.h"

#include <QElapsedTimer>
#include <QLocalSocket>
#include <QProcess>
#include <QtTest>
#include <QtEndian>
#include <cstdio>
#ifdef Q_OS_WIN
#include <fcntl.h>
#include <io.h>
#endif

using namespace mw::core;
using namespace mw::kernel;
using namespace mw::platform;
using namespace mw::protocol;

namespace {
using namespace std::chrono_literals;

class ManualClock : public Clock {
public:
    TimePoint now() const override { return time; }
    TimePoint time{};
};

JsonValue message(const QByteArray &json)
{
    return std::get<JsonValue>(JsonValue::parse(json));
}

QString guardPath()
{
    return qEnvironmentVariable("MW_TEST_GUARD");
}

bool ok(const Result<void> &result)
{
    return std::holds_alternative<std::monostate>(result);
}

std::optional<QByteArray> readFrame()
{
    QByteArray header(frameHeaderBytes, '\0');
    if (std::fread(header.data(), 1, header.size(), stdin) != std::size_t(header.size()))
        return std::nullopt;
    const auto size = qFromBigEndian<quint32>(header.constData());
    if (!size || size > maxBodyBytes)
        return std::nullopt;
    QByteArray body(int(size), '\0');
    if (std::fread(body.data(), 1, size, stdin) != size)
        return std::nullopt;
    return body;
}

QString stringField(const JsonValue &value, const QString &name)
{
    return *value.object()->at(name).string();
}

bool writeFrame(const JsonValue &value)
{
    const auto frame = FrameEncoder::encode(value, Direction::PluginToKernel);
    const auto *bytes = std::get_if<QByteArray>(&frame);
    return bytes && std::fwrite(bytes->constData(), 1, bytes->size(), stdout) == std::size_t(bytes->size())
        && std::fflush(stdout) == 0;
}

int runControlPeer(const QString &mode, const QString &label)
{
#ifdef Q_OS_WIN
    _setmode(_fileno(stdin), _O_BINARY);
    _setmode(_fileno(stdout), _O_BINARY);
#endif
    if (mode == QStringLiteral("truncated")) {
        std::fwrite("\0\0", 1, 2, stdout);
        std::fflush(stdout);
        return 0;
    }

    while (const auto bytes = readFrame()) {
        const auto value = message(*bytes);
        const auto type = stringField(value, QStringLiteral("t"));
        if (type == QStringLiteral("stop")) {
            if (mode != QStringLiteral("silent"))
                return 0;
        } else if (type == QStringLiteral("ping") && mode != QStringLiteral("silent")) {
            if (!writeFrame(JsonValue(JsonValue::Object{{"v",JsonValue::fromInteger(2)},
                {"t",JsonValue(QStringLiteral("pong"))},{"id",JsonValue(stringField(value,"id"))}})))
                return 2;
        } else if (type == QStringLiteral("drain")) {
            if (!writeFrame(JsonValue(JsonValue::Object{{"v",JsonValue::fromInteger(2)},
                {"t",JsonValue(QStringLiteral("drained"))},{"id",JsonValue(label)}})))
                return 2;
        }
    }
    return 0;
}

bool connectWitness(QLocalSocket &socket, const QString &endpoint, const QByteArray &tag)
{
    socket.connectToServer(endpoint);
    if (!socket.waitForConnected(5000) || socket.write(tag) != tag.size())
        return false;
    while (socket.bytesToWrite())
        if (!socket.waitForBytesWritten(5000))
            return false;
    return true;
}

int runTree(const QString &mode, const QString &endpoint)
{
    QLocalSocket witness;
    const bool root = mode == QStringLiteral("--tree");
    if (!connectWitness(witness, endpoint, root ? QByteArray("root") : QByteArray("leaf")))
        return 2;
    QProcess leaf;
    if (root) {
        leaf.start(QCoreApplication::applicationFilePath(), {"--leaf", endpoint});
        if (!leaf.waitForStarted(5000))
            return 2;
    }
    // 保持长寿命，且不依赖 stdin EOF 配合退出，用于核验操作系统回收。
    return QCoreApplication::exec();
}
} // namespace

void SupervisorTest::privateEndpoint()
{
    LocalEndpoint left, right;
    const auto a = left.listen();
    const auto b = right.listen();
    QVERIFY(std::holds_alternative<QString>(a) && std::holds_alternative<QString>(b));
    QVERIFY(std::get<QString>(a) != std::get<QString>(b));
    QVERIFY(left.server().socketOptions().testFlag(QLocalServer::UserAccessOption));
    QVERIFY(std::holds_alternative<Error>(left.listen()));
    QLocalSocket socket;
    socket.connectToServer(std::get<QString>(a));
    QVERIFY(socket.waitForConnected(5000));
    QTRY_VERIFY(left.server().hasPendingConnections());
    QVERIFY(!right.server().hasPendingConnections());
}

void SupervisorTest::independentControlAndGracefulStop()
{
    ManualClock clock;
    Supervisor supervisor(clock, guardPath());
    const auto executable = QCoreApplication::applicationFilePath();
    QStringList observed;
    connect(&supervisor, &Supervisor::messageReceived, this, [&](const QString &slot, const JsonValue &value) {
        observed.append(slot + QStringLiteral("/") + stringField(value, "id"));
    });
    QSignalSpy failures(&supervisor, &Supervisor::failed);
    QVERIFY(ok(supervisor.start("left", Supervisor::Role::Plugin, executable, {"--peer","responsive","left"})));
    QVERIFY(ok(supervisor.start("right", Supervisor::Role::Plugin, executable, {"--peer","responsive","right"})));
    QVERIFY(!ok(supervisor.start("left", Supervisor::Role::Plugin, executable)));
    const auto drain = message(R"json({"v":2,"t":"drain","id":"test","timeoutMs":100})json");
    QVERIFY(ok(supervisor.send("left", drain)));
    QVERIFY(ok(supervisor.send("right", drain)));
    QTRY_COMPARE(observed.size(), 2);
    QVERIFY(observed.contains("left/left"));
    QVERIFY(observed.contains("right/right"));
    // drain 响应排在本轮 pong 之后，作为确定性的控制通道屏障。
    for (int probe = 0; probe < 4; ++probe) {
        clock.time += 5s;
        supervisor.poll();
        QVERIFY(ok(supervisor.send("left", drain)));
        QVERIFY(ok(supervisor.send("right", drain)));
        QTRY_COMPARE(observed.size(), 4 + 2 * probe);
    }
    QVERIFY(!ok(supervisor.send("left", message(R"json({"v":2,"t":"activate","epoch":"1"})json"))));
    QVERIFY(ok(supervisor.stop("left")));
    QVERIFY(ok(supervisor.stop("right")));
    QTRY_VERIFY(!supervisor.contains("left") && !supervisor.contains("right"));
    QCOMPARE(failures.size(), 0);
}

void SupervisorTest::rejectsTruncatedControl()
{
    ManualClock clock;
    Supervisor supervisor(clock, guardPath());
    QSignalSpy failures(&supervisor, &Supervisor::failed);
    QVERIFY(ok(supervisor.start("broken", Supervisor::Role::Plugin,
        QCoreApplication::applicationFilePath(), {"--peer","truncated"})));
    QTRY_VERIFY(!supervisor.contains("broken"));
    QCOMPARE(failures.size(), 1);
    QCOMPARE(failures.first().at(1).toString(), QStringLiteral("PROTOCOL"));
}

void SupervisorTest::heartbeatAndStopDeadlines()
{
    ManualClock clock;
    Supervisor supervisor(clock, guardPath());
    QSignalSpy failures(&supervisor, &Supervisor::failed);
    const auto executable = QCoreApplication::applicationFilePath();
    QVERIFY(ok(supervisor.start("misses", Supervisor::Role::Plugin, executable, {"--peer","silent"})));
    for (int interval = 1; interval <= 3; ++interval) {
        clock.time += 5s;
        supervisor.poll();
        QCoreApplication::processEvents();
        QCOMPARE(failures.size(), 0);
    }
    clock.time += 5s;
    supervisor.poll();
    QCOMPARE(failures.size(), 1);
    QCOMPARE(failures.first().at(1).toString(), QStringLiteral("TIMEOUT"));
    QTRY_VERIFY(!supervisor.contains("misses"));

    QVERIFY(ok(supervisor.start("stop", Supervisor::Role::Plugin, executable, {"--peer","silent"})));
    QVERIFY(ok(supervisor.stop("stop")));
    clock.time += 2s;
    supervisor.poll();
    QCOMPARE(failures.size(), 2);
    QCOMPARE(failures.last().at(1).toString(), QStringLiteral("TIMEOUT"));
    QTRY_VERIFY(!supervisor.contains("stop"));
}

void SupervisorTest::parentDeathReclaimsTree()
{
    LocalEndpoint endpoint;
    const auto name = std::get<QString>(endpoint.listen());
    QProcess owner;
    owner.start(QCoreApplication::applicationFilePath(), {"--owner",name});
    QVERIFY(owner.waitForStarted(5000));
    QList<QLocalSocket *> witnesses;
    for (int i = 0; i < 2; ++i) {
        QTRY_VERIFY(endpoint.server().hasPendingConnections());
        auto *socket = endpoint.server().nextPendingConnection();
        QTRY_VERIFY(socket->bytesAvailable() > 0);
        witnesses.append(socket);
    }
    QVERIFY((QSet<QByteArray>{witnesses[0]->readAll(), witnesses[1]->readAll()} ==
             QSet<QByteArray>{"root","leaf"}));
    owner.kill();
    QVERIFY(owner.waitForFinished(5000));
    for (auto *socket : witnesses)
        QTRY_COMPARE(socket->state(), QLocalSocket::UnconnectedState);
}

void SupervisorTest::controlEofEndsPeer()
{
    QProcess process;
    process.start(QCoreApplication::applicationFilePath(), {"--peer","responsive"});
    QVERIFY(process.waitForStarted(5000));
    process.closeWriteChannel();
    QVERIFY(process.waitForFinished(5000));
    QCOMPARE(process.exitCode(), 0);
}

int main(int argc, char **argv)
{
    QCoreApplication app(argc, argv);
    const auto args = app.arguments();
    const auto mode = args.value(1);
    if (mode == QStringLiteral("--peer"))
        return runControlPeer(args.value(2), args.value(3));
    if (mode == QStringLiteral("--tree") || mode == QStringLiteral("--leaf"))
        return runTree(mode, args.value(2));
    if (mode == QStringLiteral("--owner")) {
        SteadyClock clock;
        Supervisor supervisor(clock, guardPath());
        if (!ok(supervisor.start("tree", Supervisor::Role::Plugin, app.applicationFilePath(),
                                 {"--tree",args.value(2)})))
            return 2;
        return app.exec();
    }
    SupervisorTest test;
    return QTest::qExec(&test, argc, argv);
}
