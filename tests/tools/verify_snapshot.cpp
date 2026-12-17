#include "kernel/bus_controller.h"
#include "protocol/frame_decoder.h"
#include "sdk/plugin_host.h"

#include <QCoreApplication>
#include <QCryptographicHash>
#include <QDir>
#include <QFile>
#include <QProcess>
#include <QSaveFile>
#include <QSignalSpy>
#include <QTemporaryDir>
#include <QtEndian>
#include <QtTest>
#ifdef Q_OS_WIN
#include <windows.h>
#else
#include <sys/stat.h>
#include <unistd.h>
#endif

namespace {
using namespace mw::core;
using namespace mw::kernel;
using namespace mw::sdk;
const QString service = "tool.snapshot@1";
const QByteArray sample = u8"季度一\n收入,120\n";
const QString pinned = "3b0be8a0a704f1f075957cf112a276597c788e70d57ca9764c9da6e971836140";
bool ok(const Result<void> &r) { return std::holds_alternative<std::monostate>(r); }
QString digest(const QByteArray &b) { return QCryptographicHash::hash(b, QCryptographicHash::Sha256).toHex(); }
JsonValue str(const QString &s) { return JsonValue(s); }
JsonValue callParams(const QString &hash, const QString &resource = "quarter")
{
    return JsonValue(JsonValue::Object{{"operationId", str("op1")}, {"resourceId", str(resource)}, {"sha256", str(hash)}});
}
QByteArray expectation(const QString &hash, const QByteArray &raw, const QString &decoded)
{
    auto fields = *callParams(hash).object();
    fields.emplace("bytes", JsonValue::fromInteger(raw.size()));
    fields.emplace("text", str(decoded));
    return std::get<QByteArray>(JsonValue(std::move(fields)).toJson());
}
bool write(const QString &path, const QByteArray &data)
{
    QSaveFile file(path);
    return file.open(QIODevice::WriteOnly) && file.write(data) == data.size() && file.commit();
}
QString executable(const QString &name)
{
    return QCoreApplication::applicationDirPath() + "/" + name
#ifdef Q_OS_WIN
        + ".exe"
#endif
        ;
}
QString scratchTemplate()
{
#ifdef Q_OS_WIN
    return QDir::current().filePath("snapshot-XXXXXX");
#else
    return QDir::temp().filePath("snapshot-XXXXXX");
#endif
}
QStringList options(const QString &path, const QString &hash)
{
    return {"--workspace=wsA", "--manager=manager", "--resource=quarter", "--digest=" + hash, "--file=" + path};
}
bool isError(const std::optional<Result<JsonValue>> &result, ErrorCode code)
{
    return result && std::holds_alternative<Error>(*result) && std::get<Error>(*result).code == code;
}

class Client final : public Plugin {
public:
    Result<void> activate(Context &ctx) override { context = &ctx; return std::monostate{}; }
    void deactivate(StopReason) override { context = nullptr; }
    Context *context = nullptr;
};

class Rig {
    SteadyClock clock_;
    Client client_;
    PluginHost host_{client_, {{}, {"snapshot"}, {}, {}},
        [](const JsonValue &) { return true; }, [](int) {}};
public:
    Supervisor supervisor{clock_, qEnvironmentVariable("MW_TEST_GUARD")};
    BusController bus{supervisor, clock_};
    BusController::Plan plan;
    Rig(const QString &path, const QString &hash, bool bound = true, const QString &scope = "wsA")
    {
        plan["client"].scope = scope;
        plan["snapshot"].scope = "wsA";
        plan["snapshot"].provide.insert(service);
        if (bound)
            plan["client"].bindings.insert("snapshot", Binding{service,"snapshot",{},std::nullopt,true});
        bus.setDemandProgram("snapshot", executable("mw_tool_snapshot"), options(path, hash));
        QObject::connect(&bus, &BusController::connectionPrepared, &host_,
            [this](const QString &instance, const JsonValue &message) {
                if (!instance.startsWith("demand-"))
                    QVERIFY(ok(host_.acceptControl(message)));
            });
    }
    bool start() { return ok(bus.start(executable("mw_system_bus"), "snapshot-test", 1, {}, plan, 1)); }
    bool online() const { return host_.state() == PluginHost::State::Online; }
    auto call(JsonValue params, std::optional<Result<JsonValue>> &result, int *replies = nullptr)
    {
        return client_.context->call("snapshot","read",std::move(params),[&result,replies](Result<JsonValue> value) {
            if (replies)
                ++*replies;
            result = std::move(value);
        }, 5000);
    }
};

// 作为受信 profile 的独立入口，核对运行时从描述符装配的真实调用。
class ProfileProbe final : public Plugin {
public:
    explicit ProfileProbe(QString receipt) : receipt_(std::move(receipt)) {}
    Result<void> activate(Context &ctx) override
    {
        context_ = &ctx;
        watch_ = ctx.watch("snapshot", [this](bool available) {
            if (!available || started_)
                return;
            started_ = true;
            call();
        });
        QTimer::singleShot(14000, QCoreApplication::instance(), [] { QCoreApplication::exit(1); });
        return std::monostate{};
    }
    void deactivate(StopReason) override { context_ = nullptr; watch_.reset(); pending_.reset(); }
private:
    void call()
    {
        if (!context_)
            return;
        ++attempts_;
        auto request = context_->call("snapshot", "read", callParams(pinned),
            [this](Result<JsonValue> result) { finish(result); }, 5000);
        if (auto *pending = std::get_if<Request>(&request))
            pending_.emplace(std::move(*pending));
        else
            finish(std::get<Error>(request));
    }

    void finish(const Result<JsonValue> &result)
    {
        pending_.reset();
        if (const auto *error = std::get_if<Error>(&result)) {
            QFile trace(receipt_ + "-trace");
            if (trace.open(QIODevice::WriteOnly | QIODevice::Append))
                trace.write(QByteArray(errorCodeName(error->code)) + '\n');
            // The binding may arrive before the bus activation acknowledgement.
            if (error->code == ErrorCode::Unavailable && attempts_ < 5) {
                QTimer::singleShot(250, QCoreApplication::instance(), [this] { call(); });
                return;
            }
            QCoreApplication::exit(1);
            return;
        }
        const auto &value = std::get<JsonValue>(result);
        const bool correct = std::get<QByteArray>(value.toJson()) == expectation(pinned, sample, QString::fromUtf8(sample));
        QCoreApplication::exit(correct && write(receipt_, "F01 profile snapshot PASS\n") ? 0 : 1);
    }

    QString receipt_;
    Context *context_ = nullptr;
    Handle watch_;
    std::optional<Request> pending_;
    int attempts_ = 0;
    bool started_ = false;
};

class Test final : public QObject {
    Q_OBJECT
private slots:
    void payloads_data();
    void payloads();
    void authorization_data();
    void authorization();
    void runtimeChanges();
    void unsafePaths();
    void rejectedStartup();
    void duplicateJsonKey();
};

void Test::payloads_data()
{
    QTest::addColumn<QByteArray>("raw");
    QTest::addColumn<QByteArray>("decoded");
    QTest::addColumn<bool>("valid");
    QTest::newRow("01-chinese") << sample << sample << true;
    QTest::newRow("02-empty") << QByteArray() << QByteArray() << true;
    QTest::newRow("03-exact-max") << QByteArray(16384,'a') << QByteArray(16384,'a') << true;
    QTest::newRow("04-bom-crlf") << QByteArray("\xef\xbb\xbf" "\xef\xbb\xbf" "line\r\n")
        << QByteArray("\xef\xbb\xbf" "line\r\n") << true;
    QTest::newRow("05-oversized") << QByteArray(16385,'a') << QByteArray() << false;
    QTest::newRow("06-invalid-utf8") << QByteArray("\xc0\xaf") << QByteArray() << false;
    QTest::newRow("06-nul") << QByteArray("a\0b",3) << QByteArray() << false;
}

void Test::payloads()
{
    QFETCH(QByteArray, raw);
    QFETCH(QByteArray, decoded);
    QFETCH(bool, valid);
    QTemporaryDir temp(scratchTemplate());
    QVERIFY(temp.isValid());
    const auto path = temp.filePath("snapshot.txt");
    QVERIFY(write(path, raw));
    const auto hash = digest(raw);
    Rig rig(path, hash);
    QVERIFY(rig.start());
    QTRY_VERIFY(rig.bus.active());
    QVERIFY(ok(rig.bus.admit("manager", "client", {})));
    QTRY_VERIFY(rig.online());
    QVERIFY(!rig.supervisor.contains("snapshot"));
    std::optional<Result<JsonValue>> reply;
    auto request = rig.call(callParams(hash), reply);
    QVERIFY(std::holds_alternative<Request>(request));
    QTRY_VERIFY(reply.has_value());
    if (valid) {
        QVERIFY(std::holds_alternative<JsonValue>(*reply));
        const auto text = QString::fromUtf8((QByteArray("x") + decoded).constData(), 1 + decoded.size()).mid(1);
        QCOMPARE(std::get<QByteArray>(std::get<JsonValue>(*reply).toJson()), expectation(hash, raw, text));
    } else {
        QVERIFY(isError(reply, ErrorCode::Invalid));
    }
    QFile original(path);
    QVERIFY(original.open(QIODevice::ReadOnly));
    QCOMPARE(original.readAll(), raw);
    QCOMPARE(QDir(temp.path()).entryList(QDir::AllEntries | QDir::NoDotAndDotDot), QStringList{"snapshot.txt"});
    QVERIFY(ok(rig.bus.stop()));
    QTRY_VERIFY(!rig.supervisor.contains("system.bus") && !rig.supervisor.contains("snapshot"));
}

void Test::authorization_data()
{
    QTest::addColumn<bool>("bound");
    QTest::addColumn<QString>("caller");
    QTest::addColumn<QString>("scope");
    QTest::newRow("08-unbound-page") << false << QString("page") << QString("wsA");
    QTest::newRow("09-wrong-instance") << true << QString("replacement") << QString("wsA");
    QTest::newRow("10-wrong-workspace") << true << QString("manager") << QString("wsB");
}

void Test::authorization()
{
    QFETCH(bool, bound);
    QFETCH(QString, caller);
    QFETCH(QString, scope);
    QTemporaryDir temp(scratchTemplate());
    QVERIFY(temp.isValid());
    // A read attempt would return NOT_FOUND. Bad identity must be denied first.
    Rig rig(temp.filePath("snapshot.txt"), pinned, bound, scope);
    QVERIFY(rig.start());
    QTRY_VERIFY(rig.bus.active());
    QVERIFY(ok(rig.bus.admit(caller, "client", {})));
    QTRY_VERIFY(rig.online());
    std::optional<Result<JsonValue>> reply;
    auto request = rig.call(callParams(pinned), reply);
    if (!bound) {
        QVERIFY(std::holds_alternative<Error>(request));
        QVERIFY(!rig.supervisor.contains("snapshot"));
    } else {
        QVERIFY(std::holds_alternative<Request>(request));
        QTRY_VERIFY(reply);
        QVERIFY(isError(reply, ErrorCode::Denied));
        QVERIFY(rig.supervisor.contains("snapshot"));
    }
}

void Test::runtimeChanges()
{
    QTemporaryDir temp(scratchTemplate());
    QVERIFY(temp.isValid());
    const auto path = temp.filePath("snapshot.txt");
    QVERIFY(write(path, sample));
    QCOMPARE(digest(sample), pinned);
    Rig rig(path, pinned);
    QVERIFY(rig.start());
    QTRY_VERIFY(rig.bus.active());
    QVERIFY(ok(rig.bus.admit("manager", "client", {})));
    QTRY_VERIFY(rig.online());
    const auto invoke = [&](JsonValue params, std::optional<ErrorCode> error = {}) {
        std::optional<Result<JsonValue>> reply;
        auto request = rig.call(std::move(params), reply);
        QVERIFY(std::holds_alternative<Request>(request));
        QTRY_VERIFY(reply);
        if (error)
            QVERIFY(isError(reply, *error));
        else {
            QVERIFY(std::holds_alternative<JsonValue>(*reply));
            QCOMPARE(std::get<QByteArray>(std::get<JsonValue>(*reply).toJson()),
                     expectation(pinned, sample, QString::fromUtf8(sample)));
        }
    };
    for (const QString key : {"path", "scope", "caller", "extra"}) {
        auto args = *callParams(pinned).object();
        args.emplace(key, str("bad"));
        invoke(JsonValue(std::move(args)), ErrorCode::Invalid);
    }
    auto args = *callParams(pinned).object();
    args.at("operationId") = JsonValue::fromInteger(1);
    invoke(JsonValue(std::move(args)), ErrorCode::Invalid);
    invoke(callParams(pinned, "other"), ErrorCode::Denied);
    invoke(callParams(QString(64,'0')), ErrorCode::Conflict);
    invoke(callParams(pinned));
    invoke(callParams(pinned));
    QVERIFY(write(path, "replacement"));
    invoke(callParams(pinned), ErrorCode::Conflict);
    QVERIFY(QFile::remove(path));
    invoke(callParams(pinned), ErrorCode::NotFound);
    QVERIFY(QDir().mkdir(path));
    invoke(callParams(pinned), ErrorCode::Denied);
    QVERIFY(QDir().rmdir(path));
    QVERIFY(write(path, sample));

    std::optional<Result<JsonValue>> cancelled;
    int replies = 0;
    auto request = rig.call(callParams(pinned), cancelled, &replies);
    QVERIFY(std::holds_alternative<Request>(request));
    std::get<Request>(request).cancel();
    QTRY_VERIFY(isError(cancelled, ErrorCode::Cancelled));
    invoke(callParams(pinned));
    QCOMPARE(replies, 1);

    QSignalSpy revoked(&rig.bus, &BusController::revoked);
    QTRY_VERIFY_WITH_TIMEOUT(!rig.supervisor.contains("snapshot") && !revoked.isEmpty(), 19000);
    invoke(callParams(pinned));
    QVERIFY(rig.supervisor.contains("snapshot"));
    rig.plan["client"].bindings.clear();
    rig.plan.remove("snapshot");
    QSignalSpy synced(&rig.bus, &BusController::catalogSynced);
    QVERIFY(ok(rig.bus.install(rig.plan, 2)));
    QTRY_VERIFY(!synced.isEmpty());
    std::optional<Result<JsonValue>> unused;
    QTRY_VERIFY(([&] {
        return std::holds_alternative<Error>(rig.call(callParams(pinned), unused));
    })());
    QVERIFY(ok(rig.bus.stop()));
    QTRY_VERIFY(!rig.supervisor.contains("snapshot") && !rig.supervisor.contains("system.bus"));
}

void Test::unsafePaths()
{
    QTemporaryDir temp(scratchTemplate());
    QVERIFY(temp.isValid());
    const auto path = temp.filePath("snapshot.txt"), other = temp.filePath("other.txt");
    QVERIFY(write(other, sample));
    Rig rig(path, pinned);
    QVERIFY(rig.start());
    QTRY_VERIFY(rig.bus.active());
    QVERIFY(ok(rig.bus.admit("manager", "client", {})));
    QTRY_VERIFY(rig.online());
    const auto verifyDenied = [&] {
        std::optional<Result<JsonValue>> reply;
        auto pending = rig.call(callParams(pinned), reply);
        QVERIFY(std::holds_alternative<Request>(pending));
        QTRY_VERIFY(reply);
        QVERIFY(isError(reply, ErrorCode::Denied));
    };
#ifdef Q_OS_WIN
    const auto source = QDir::toNativeSeparators(other);
    const auto target = QDir::toNativeSeparators(path);
    const auto *from = reinterpret_cast<LPCWSTR>(source.utf16());
    const auto *to = reinterpret_cast<LPCWSTR>(target.utf16());
    QVERIFY(CreateHardLinkW(to, from, nullptr));
#else
    const auto from = QFile::encodeName(other);
    const auto to = QFile::encodeName(path);
    QCOMPARE(::link(from.constData(), to.constData()), 0);
#endif
    verifyDenied();
    QVERIFY(QFile::remove(path));
#ifdef Q_OS_WIN
    if (!CreateSymbolicLinkW(to, from, 2) && !CreateSymbolicLinkW(to, from, 0))
        QSKIP("Symbolic link creation unavailable. Hard link rejection checked.");
#else
    QCOMPARE(::mkfifo(to.constData(), 0600), 0);
    verifyDenied();
    QVERIFY(QFile::remove(path));
    QCOMPARE(::symlink(from.constData(), to.constData()), 0);
#endif
    verifyDenied();
}

void Test::rejectedStartup()
{
    auto valid = options(QDir::temp().filePath("snapshot.txt"), pinned);
    const QList<QStringList> invalid{valid.mid(1), valid + QStringList{"--workspace=wsA"},
        valid + QStringList{"--unknown=value"}, options(QDir::temp().filePath("x/../snapshot.txt"), pinned),
        options(QDir::temp().filePath("snapshot.txt"), QString(64, 'Z'))};
    for (const auto &arguments : invalid) {
        QProcess process;
        process.start(executable("mw_tool_snapshot"), arguments);
        QVERIFY(process.waitForFinished(5000));
        QCOMPARE(process.exitCode(), 2);
        QCOMPARE(process.readAllStandardOutput(), QByteArray());
        QCOMPARE(process.readAllStandardError().trimmed(), QByteArray("Snapshot startup: INVALID options"));
    }
}

void Test::duplicateJsonKey()
{
    const QByteArray body = R"({"v":2,"t":"call","id":"q1","alias":"snapshot","method":"read","timeoutMs":5000,"params":{"operationId":"op1","operationId":"op2"}})";
    QByteArray frame(4, '\0');
    qToBigEndian(quint32(body.size()), frame.data());
    frame += body;
    mw::protocol::FrameDecoder decoder(mw::protocol::Direction::PluginToBus);
    bool delivered = false;
    QVERIFY(std::holds_alternative<Error>(decoder.feed(frame, [&](const JsonValue &) { delivered = true; })));
    QVERIFY(!delivered);
}
}

int main(int argc, char **argv)
{
    QCoreApplication app(argc, argv);
    const auto args = app.arguments();
    if (args.size() == 2 && args.at(1).startsWith("--receipt=")) {
        ProfileProbe probe(args.at(1).mid(10));
        return runPlugin(probe, {{}, {"snapshot"}, {}, {}});
    }
    Test test;
    return QTest::qExec(&test, argc, argv);
}

#include "verify_snapshot.moc"
