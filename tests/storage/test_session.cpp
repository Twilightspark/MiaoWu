#include "plugins/storage/session/session_log.h"

#include "kernel/bus_controller.h"
#include "kernel/supervisor.h"
#include "core/clock.h"
#include "sdk/plugin_host.h"

#include <QCryptographicHash>
#include <QDir>
#include <QElapsedTimer>
#include <QFile>
#include <QFileInfo>
#include <QProcess>
#include <QSignalSpy>
#include <QTemporaryDir>
#include <QThread>
#include <QtTest>
#include <cstdio>
#include <limits>
#include <optional>
#include <utility>

using namespace mw::core;
using namespace mw::sdk;
using namespace mw::kernel;
using namespace mw::storage::session;

namespace {
#define REQUIRE_ERROR(expression, expected) \
    do { \
        const auto _result = (expression); \
        QVERIFY2(std::holds_alternative<Error>(_result), #expression " must return an error"); \
        QVERIFY2(std::get<Error>(_result).code == (expected), \
                 qPrintable(std::get<Error>(_result).message)); \
    } while (false)

#define GOOD(result) (!std::holds_alternative<Error>(result))
#define ERROR_OF(result) (std::get<Error>(result))

const JsonValue *field(const JsonValue &value, const char *key)
{
    const auto *object = value.object();
    if (!object)
        return nullptr;
    const auto it = object->find(QString::fromLatin1(key));
    return it == object->end() ? nullptr : &it->second;
}

QString text(const JsonValue &value, const char *key)
{
    const auto *entry = field(value, key);
    return entry && entry->string() ? *entry->string() : QString();
}

JsonValue object(JsonValue::Object values)
{
    return JsonValue(std::move(values));
}

JsonValue params(const char *session, const char *operation, const char *expected,
                 const char *turn, const char *kind, const char *value)
{
    return object({{"sessionId", JsonValue(QString::fromUtf8(session))},
                   {"operationId", JsonValue(QString::fromUtf8(operation))},
                   {"expectedSeq", JsonValue(QString::fromUtf8(expected))},
                   {"turnId", JsonValue(QString::fromUtf8(turn))},
                   {"kind", JsonValue(QString::fromUtf8(kind))},
                   {"text", JsonValue(QString::fromUtf8(value))}});
}

JsonValue params(const char *session, const char *operation, const char *expected,
                 const char *turn, const char *kind, const QString &value)
{
    return object({{"sessionId", JsonValue(QString::fromUtf8(session))},
                   {"operationId", JsonValue(QString::fromUtf8(operation))},
                   {"expectedSeq", JsonValue(QString::fromUtf8(expected))},
                   {"turnId", JsonValue(QString::fromUtf8(turn))},
                   {"kind", JsonValue(QString::fromUtf8(kind))},
                   {"text", JsonValue(value)}});
}

JsonValue listParams(const char *session, const char *after, int limit)
{
    return object({{"sessionId", JsonValue(QString::fromUtf8(session))},
                   {"after", JsonValue(QString::fromUtf8(after))},
                   {"limit", JsonValue::fromInteger(limit)}});
}

AppendInput appendInput(const QString &session, const QString &operation, int expected,
                        const QString &turn, const QString &kind, const QString &value)
{
    return {session, operation, QString::number(expected), turn, kind, value};
}

QByteArray readBytes(const QString &path)
{
    QFile file(path);
    return file.open(QIODevice::ReadOnly) ? file.readAll() : QByteArray{};
}

QByteArray digest(const QByteArray &bytes)
{
    return QCryptographicHash::hash(bytes, QCryptographicHash::Sha256).toHex();
}

bool writeBytes(const QString &path, const QByteArray &bytes)
{
    QFile file(path);
    return file.open(QIODevice::WriteOnly | QIODevice::Truncate) &&
        file.write(bytes) == bytes.size() && file.flush();
}

QByteArray record(const char *session, const char *operation, const char *turn,
                  const char *kind, const char *textValue, const char *seq)
{
    const JsonValue value(object({{"sessionId", JsonValue(QString::fromUtf8(session))},
                                  {"operationId", JsonValue(QString::fromUtf8(operation))},
                                  {"turnId", JsonValue(QString::fromUtf8(turn))},
                                  {"kind", JsonValue(QString::fromUtf8(kind))},
                                  {"text", JsonValue(QString::fromUtf8(textValue))},
                                  {"seq", JsonValue(QString::fromUtf8(seq))}}));
    const auto encoded = value.toJson();
    return std::get<QByteArray>(encoded) + '\n';
}

QStringList eventSequences(const JsonValue &result)
{
    QStringList sequences;
    const auto *events = field(result, "events");
    if (!events || !events->array())
        return sequences;
    for (const auto &event : *events->array())
        sequences.append(text(event, "seq"));
    return sequences;
}

int lineCount(const QString &path)
{
    return readBytes(path).count('\n');
}

class CallerPlugin final : public Plugin {
public:
    Result<void> activate(Context &context) override
    {
        context_ = &context;
        return std::monostate{};
    }
    void deactivate(StopReason) override { context_ = nullptr; }
    Context *context_ = nullptr;
};

Result<JsonValue> callSync(Context &context, const QString &alias, const QString &method,
                           const JsonValue &value, int timeoutMs = 15000)
{
    bool done = false;
    Result<JsonValue> reply = Error{ErrorCode::Timeout, QStringLiteral("Test call timed out")};
    auto submitted = context.call(alias, method, value, [&](Result<JsonValue> result) {
        reply = std::move(result);
        done = true;
    }, timeoutMs);
    if (const auto *error = std::get_if<Error>(&submitted))
        return *error;
    auto &request = std::get<Request>(submitted);
    Q_UNUSED(request)
    QElapsedTimer elapsed;
    elapsed.start();
    while (!done && elapsed.elapsed() < timeoutMs + 2000)
        QTest::qWait(5);
    if (!done)
        return Error{ErrorCode::Timeout, QStringLiteral("Test call did not complete")};
    return reply;
}

QString pluginPath()
{
    QString path = QCoreApplication::applicationDirPath() + QStringLiteral("/mw_storage_session");
#ifdef Q_OS_WIN
    path += QStringLiteral(".exe");
#endif
    return path;
}

int writerProcess(const QStringList &arguments)
{
    if (arguments.size() < 9)
        return 2;
    SessionLog log(arguments.at(0));
    const auto opened = log.open();
    if (const auto *error = std::get_if<Error>(&opened)) {
        std::fprintf(stderr, "writer open failed: %s\n", qPrintable(error->message));
        return 3;
    }
    AppendInput input{arguments.at(2), arguments.at(3), arguments.at(7),
                      arguments.at(4), arguments.at(5), arguments.at(6)};
    const QString stage = arguments.at(8);
    const auto observer = [stage](SessionLog::AppendStage point) {
        const char *name = point == SessionLog::AppendStage::BeforeWrite ? "before"
            : point == SessionLog::AppendStage::Written ? "written" : "persisted";
        if (stage == QLatin1String(name)) {
            std::fputs("CHECKPOINT\n", stdout);
            std::fflush(stdout);
            QThread::sleep(60);
        }
    };
    const auto result = log.append(arguments.at(1), input, observer);
    if (const auto *error = std::get_if<Error>(&result)) {
        std::fprintf(stderr, "writer append failed: %s\n", qPrintable(error->message));
        return 1;
    }
    std::printf("SEQ=%s\n", qPrintable(std::get<QString>(result)));
    std::fflush(stdout);
    return 0;
}

int holdProcess(const QString &root)
{
    SessionLog log(root);
    const auto opened = log.open();
    if (const auto *error = std::get_if<Error>(&opened)) {
        std::fprintf(stderr, "hold open failed: %s\n", qPrintable(error->message));
        return 3;
    }
    std::fputs("LOCKED\n", stdout);
    std::fflush(stdout);
    QThread::sleep(60);
    return 0;
}
} // namespace

class SessionTest : public QObject {
    Q_OBJECT
private slots:
    void directContract();
    void retryDirectorySync();
    void singleWriterLock();
    void corruptionIsolation();
    void interruptedWriter();
    void realPluginThroughBus();
};

void SessionTest::retryDirectorySync()
{
    for (int failure : {1,2,3}) {
        QTemporaryDir root(QDir::current().filePath("sync-XXXXXX"));
        QVERIFY(root.isValid());
        SessionLog log(root.path());
        QVERIFY(GOOD(log.open()));
        int calls = 0;
        log.setDirectorySyncHook([&](const QString &) -> Result<void> {
            if (++calls == failure)
                return Error{ErrorCode::Unavailable, QStringLiteral("injected directory failure")};
            return std::monostate{};
        });
        const auto input = appendInput("s","t-user",0,"t","user","hello");
        auto failed = log.append("wsA",input);
        REQUIRE_ERROR(failed,ErrorCode::Unavailable);
        QCOMPARE(calls,failure);
        auto retry = log.append("wsA",input);
        QVERIFY(GOOD(retry));
        QCOMPARE(std::get<QString>(retry),QStringLiteral("1"));
        QCOMPARE(calls,4);
        QCOMPARE(lineCount(root.filePath("v1/wsA/s.jsonl")),1);
        QCOMPARE(log.indexStats().incrementalUpdates,quint64(1));
        QVERIFY(log.indexStats().cacheHits > 0);
        auto tooLarge = appendInput("s","t-end",1,"t","assistant",QString(180000,QChar(1)));
        auto rejected = log.append("wsA",tooLarge);
        REQUIRE_ERROR(rejected,ErrorCode::Invalid);
        QCOMPARE(lineCount(root.filePath("v1/wsA/s.jsonl")),1);
    }
}

void SessionTest::directContract()
{
    QTemporaryDir dir(QDir::current().filePath("session-direct-XXXXXX"));
    QVERIFY(dir.isValid());
    const QString root = dir.filePath("store");
    QVERIFY(QDir().mkpath(root));
    SessionLog log(root);
    QVERIFY2(GOOD(log.open()), "SessionLog open failed");

    const QString sessionFile = root + "/v1/wsA/s1.jsonl";
    auto emptyList = log.list("wsA", "empty", "0", 100);
    QVERIFY(GOOD(emptyList));
    const auto &emptyValue = std::get<JsonValue>(emptyList);
    QCOMPARE(eventSequences(emptyValue), QStringList{});
    QCOMPARE(*field(emptyValue, "more")->boolean(), false);
    auto missing = log.lookup("wsA", "empty", "turn1-user");
    QVERIFY(GOOD(missing));
    QCOMPARE(*field(std::get<JsonValue>(missing), "found")->boolean(), false);

    const AppendInput first = appendInput("s1", "turn1-user", 0, "turn1", "user",
                                          QString::fromUtf8(u8"你好，世界"));
    auto appended = log.append("wsA", first);
    QVERIFY2(GOOD(appended), "First append failed");
    QCOMPARE(std::get<QString>(appended), QStringLiteral("1"));
    const QByteArray original = readBytes(sessionFile);
    QVERIFY(original.endsWith('\n') && !original.startsWith(QByteArray("\xEF\xBB\xBF", 3)));

    auto looked = log.lookup("wsA", "s1", "turn1-user");
    QVERIFY(GOOD(looked));
    const auto &lookupValue = std::get<JsonValue>(looked);
    QCOMPARE(*field(lookupValue, "found")->boolean(), true);
    const auto *event = field(lookupValue, "event");
    QVERIFY(event && event->object() && event->object()->size() == 6);
    QVERIFY(!field(*event, "expectedSeq"));
    QCOMPARE(text(*event, "sessionId"), QStringLiteral("s1"));
    QCOMPARE(text(*event, "operationId"), QStringLiteral("turn1-user"));
    QCOMPARE(text(*event, "turnId"), QStringLiteral("turn1"));
    QCOMPARE(text(*event, "kind"), QStringLiteral("user"));
    QCOMPARE(text(*event, "text"), QString::fromUtf8(u8"你好，世界"));
    QCOMPARE(text(*event, "seq"), QStringLiteral("1"));

    auto duplicate = log.append("wsA", first);
    QVERIFY(GOOD(duplicate));
    QCOMPARE(std::get<QString>(duplicate), QStringLiteral("1"));
    AppendInput stale = first;
    stale.expectedSeq = QStringLiteral("42");
    auto staleResult = log.append("wsA", stale);
    QVERIFY(GOOD(staleResult));
    QCOMPARE(std::get<QString>(staleResult), QStringLiteral("1"));
    QCOMPARE(readBytes(sessionFile), original);

    AppendInput conflict = first;
    conflict.text = QString::fromUtf8(u8"异内容");
    REQUIRE_ERROR(log.append("wsA", conflict), ErrorCode::Conflict);
    conflict = first;
    conflict.kind = QStringLiteral("assistant");
    REQUIRE_ERROR(log.append("wsA", conflict), ErrorCode::Conflict);
    AppendInput early = appendInput("s1", "turn1-end", 0, "turn1", "assistant",
                                    QString::fromUtf8(u8"回复"));
    REQUIRE_ERROR(log.append("wsA", early), ErrorCode::Conflict);
    QCOMPARE(readBytes(sessionFile), original);

    early.expectedSeq = QStringLiteral("2");
    REQUIRE_ERROR(log.append("wsA", early), ErrorCode::Conflict);
    early.expectedSeq = QStringLiteral("1");
    auto secondEvent = log.append("wsA", early);
    QVERIFY(GOOD(secondEvent));
    QCOMPARE(std::get<QString>(secondEvent), QStringLiteral("2"));

    auto otherSession = log.append("wsA", appendInput("s2", "turn1-user", 0, "turn1", "user",
                                                      QString::fromUtf8(u8"另一会话")));
    QVERIFY(GOOD(otherSession));
    QCOMPARE(std::get<QString>(otherSession), QStringLiteral("1"));
    auto otherScope = log.append("wsB", appendInput("s1", "turn1-user", 0, "turn1", "user",
                                                    QString::fromUtf8(u8"乙域同号")));
    QVERIFY(GOOD(otherScope));
    QCOMPARE(std::get<QString>(otherScope), QStringLiteral("1"));

    auto scopeBList = log.list("wsB", "s1", "0", 100);
    QVERIFY(GOOD(scopeBList));
    const auto *scopeBEvents = field(std::get<JsonValue>(scopeBList), "events");
    QVERIFY(scopeBEvents && scopeBEvents->array() && scopeBEvents->array()->size() == 1);
    QCOMPARE(text(scopeBEvents->array()->front(), "text"), QString::fromUtf8(u8"乙域同号"));

    log.close();
    QVERIFY(!log.isOpen());
    SessionLog reopened(root);
    QVERIFY(GOOD(reopened.open()));
    auto restored = reopened.list("wsA", "s1", "0", 100);
    QVERIFY(GOOD(restored));
    const auto &restoredValue = std::get<JsonValue>(restored);
    QCOMPARE(eventSequences(restoredValue), (QStringList{"1", "2"}));
    const auto *restoredEvents = field(restoredValue, "events");
    QVERIFY(restoredEvents && restoredEvents->array());
    QCOMPARE(text(restoredEvents->array()->at(0), "text"), QString::fromUtf8(u8"你好，世界"));
    QCOMPARE(text(restoredEvents->array()->at(1), "text"), QString::fromUtf8(u8"回复"));

    for (int index = 1; index <= 4; ++index) {
        const auto appendedPage = reopened.append("wsA", appendInput(
            "pages", QStringLiteral("p%1").arg(index), index - 1, QStringLiteral("turn"),
            "user", QStringLiteral("line%1").arg(index)));
        QVERIFY(GOOD(appendedPage));
        QCOMPARE(std::get<QString>(appendedPage), QString::number(index));
    }
    auto page = reopened.list("wsA", "pages", "0", 1);
    QVERIFY(GOOD(page));
    QCOMPARE(eventSequences(std::get<JsonValue>(page)), QStringList{"1"});
    QCOMPARE(*field(std::get<JsonValue>(page), "more")->boolean(), true);
    page = reopened.list("wsA", "pages", "1", 2);
    QVERIFY(GOOD(page));
    QCOMPARE(eventSequences(std::get<JsonValue>(page)), (QStringList{"2", "3"}));
    QCOMPARE(*field(std::get<JsonValue>(page), "more")->boolean(), true);
    page = reopened.list("wsA", "pages", "3", 100);
    QVERIFY(GOOD(page));
    QCOMPARE(eventSequences(std::get<JsonValue>(page)), QStringList{"4"});
    QCOMPARE(*field(std::get<JsonValue>(page), "more")->boolean(), false);
    page = reopened.list("wsA", "pages", "4", 1);
    QVERIFY(GOOD(page));
    QCOMPARE(eventSequences(std::get<JsonValue>(page)), QStringList{});
    QCOMPARE(*field(std::get<JsonValue>(page), "more")->boolean(), false);
    page = reopened.list("wsA", "pages", "999", 1);
    QVERIFY(GOOD(page));
    QCOMPARE(eventSequences(std::get<JsonValue>(page)), QStringList{});
    REQUIRE_ERROR(reopened.list("wsA", "pages", "0", 0), ErrorCode::Invalid);
    REQUIRE_ERROR(reopened.list("wsA", "pages", "0", 101), ErrorCode::Invalid);
    REQUIRE_ERROR(reopened.list("wsA", "pages", "0", -1), ErrorCode::Invalid);
    REQUIRE_ERROR(reopened.list("wsA", "pages", "01", 1), ErrorCode::Invalid);
    REQUIRE_ERROR(reopened.list("wsA", "pages", "abc", 1), ErrorCode::Invalid);
    REQUIRE_ERROR(reopened.list("wsA", "pages", "18446744073709551616", 1), ErrorCode::Invalid);
    page = reopened.list("wsA", "pages", "0", 100);
    QVERIFY(GOOD(page));
    QCOMPARE(eventSequences(std::get<JsonValue>(page)), (QStringList{"1", "2", "3", "4"}));
    QCOMPARE(*field(std::get<JsonValue>(page), "more")->boolean(), false);

    for (int index = 1; index <= 101; ++index) {
        const auto appendedMany = reopened.append("wsA", appendInput(
            "many", QStringLiteral("m%1").arg(index), index - 1, QStringLiteral("turn"),
            "user", QStringLiteral("v%1").arg(index)));
        QVERIFY(GOOD(appendedMany));
        QCOMPARE(std::get<QString>(appendedMany), QString::number(index));
    }
    auto manyPage = reopened.list("wsA", "many", "0", 100);
    QVERIFY(GOOD(manyPage));
    QCOMPARE(eventSequences(std::get<JsonValue>(manyPage)).size(), 100);
    QCOMPARE(eventSequences(std::get<JsonValue>(manyPage)).first(), QStringLiteral("1"));
    QCOMPARE(eventSequences(std::get<JsonValue>(manyPage)).last(), QStringLiteral("100"));
    QCOMPARE(*field(std::get<JsonValue>(manyPage), "more")->boolean(), true);
    auto manyTail = reopened.list("wsA", "many", "100", 100);
    QVERIFY(GOOD(manyTail));
    QCOMPARE(eventSequences(std::get<JsonValue>(manyTail)), QStringList{"101"});
    QCOMPARE(*field(std::get<JsonValue>(manyTail), "more")->boolean(), false);

    const QString chunk(128 * 1024, QLatin1Char('x'));
    for (int index = 1; index <= 4; ++index) {
        const auto appendedChunk = reopened.append("wsA", appendInput(
            "big", QStringLiteral("big%1").arg(index), index - 1, QStringLiteral("turn"),
            "assistant", chunk));
        QVERIFY(GOOD(appendedChunk));
    }
    const auto fifth = reopened.append("wsA", appendInput("big", "big5", 4, "turn", "assistant", "z"));
    QVERIFY(GOOD(fifth));
    QCOMPARE(std::get<QString>(fifth), QStringLiteral("5"));
    auto bigPage = reopened.list("wsA", "big", "0", 100);
    QVERIFY(GOOD(bigPage));
    QCOMPARE(eventSequences(std::get<JsonValue>(bigPage)), (QStringList{"1", "2", "3", "4"}));
    QCOMPARE(*field(std::get<JsonValue>(bigPage), "more")->boolean(), true);
    auto bigTail = reopened.list("wsA", "big", "4", 100);
    QVERIFY(GOOD(bigTail));
    QCOMPARE(eventSequences(std::get<JsonValue>(bigTail)), QStringList{"5"});
    QCOMPARE(*field(std::get<JsonValue>(bigTail), "more")->boolean(), false);

    const AppendInput oversized = appendInput("huge", "huge-op", 0, "turn", "assistant",
                                              QString(SessionLog::pageBytes + 1, QLatin1Char('x')));
    REQUIRE_ERROR(reopened.append("wsA", oversized), ErrorCode::Invalid);
    QVERIFY(!QFileInfo::exists(root + "/v1/wsA/huge.jsonl"));

    const QByteArray beforeInvalid = readBytes(sessionFile);
    AppendInput bad = first;
    bad.sessionId = QStringLiteral("../escape");
    REQUIRE_ERROR(reopened.append("wsA", bad), ErrorCode::Invalid);
    bad = first;
    bad.sessionId = QStringLiteral("bad/id");
    REQUIRE_ERROR(reopened.append("wsA", bad), ErrorCode::Invalid);
    bad = first;
    bad.operationId = QStringLiteral("bad.op");
    REQUIRE_ERROR(reopened.append("wsA", bad), ErrorCode::Invalid);
    bad = first;
    bad.turnId = QString(81, QLatin1Char('a'));
    REQUIRE_ERROR(reopened.append("wsA", bad), ErrorCode::Invalid);
    bad = first;
    bad.kind = QStringLiteral("system");
    REQUIRE_ERROR(reopened.append("wsA", bad), ErrorCode::Invalid);
    bad = first;
    bad.expectedSeq = QStringLiteral("01");
    REQUIRE_ERROR(reopened.append("wsA", bad), ErrorCode::Invalid);
    bad = first;
    bad.operationId = QStringLiteral("new-op");
    bad.expectedSeq = QStringLiteral("18446744073709551616");
    REQUIRE_ERROR(reopened.append("wsA", bad), ErrorCode::Invalid);
    REQUIRE_ERROR(reopened.append("../wsB", first), ErrorCode::Invalid);
    QCOMPARE(readBytes(sessionFile), beforeInvalid);

    QVERIFY(SessionLog::validId(QStringLiteral("CON")));
    auto deviceSession = reopened.append("wsA", appendInput("CON", "device-op", 0, "turn", "user", "device"));
    QVERIFY(GOOD(deviceSession));
    QCOMPARE(std::get<QString>(deviceSession), QStringLiteral("1"));
    QVERIFY(!QFileInfo::exists(root + "/v1/wsA/CON.jsonl"));
    QVERIFY(QFileInfo::exists(root + "/v1/wsA/_CON.jsonl"));
    auto deviceLookup = reopened.lookup("wsA", "CON", "device-op");
    QVERIFY(GOOD(deviceLookup));
    QCOMPARE(*field(std::get<JsonValue>(deviceLookup), "found")->boolean(), true);
    auto deviceScope = reopened.append("CON", appendInput("s", "scope-op", 0, "turn", "user", "x"));
    QVERIFY(GOOD(deviceScope));
    QVERIFY(QFileInfo::exists(root + "/v1/_CON/s.jsonl"));

    const AppendInput caseSensitive = appendInput("CaseSession", "case-op", 0, "turn", "user", "x");
    auto upper = reopened.append("wsCase", caseSensitive);
    QVERIFY(GOOD(upper));
    REQUIRE_ERROR(reopened.append("wscase", caseSensitive), ErrorCode::Invalid);
    REQUIRE_ERROR(reopened.append("wsA", appendInput("S1", "case-op", 0, "turn", "user", "x")),
                  ErrorCode::Invalid);

    QCOMPARE(SessionLog::sequence(9007199254740993ULL), QStringLiteral("9007199254740993"));
    QCOMPARE(SessionLog::sequence(std::numeric_limits<quint64>::max()),
             QStringLiteral("18446744073709551615"));
    QVERIFY(SessionLog::sequence(9007199254740992ULL) !=
            SessionLog::sequence(9007199254740993ULL));
    quint64 parsed = 0;
    QVERIFY(SessionLog::validSequence(QStringLiteral("9007199254740993"), &parsed));
    QCOMPARE(parsed, quint64(9007199254740993ULL));
    QVERIFY(!SessionLog::validSequence(QStringLiteral("9007199254740993x")));
    QVERIFY(!SessionLog::validSequence(QStringLiteral("18446744073709551616")));
    AppendInput high = appendInput("precision", "precision-op", 0, "turn", "user", "x");
    high.expectedSeq = QStringLiteral("9007199254740993");
    REQUIRE_ERROR(reopened.append("wsA", high), ErrorCode::Conflict);
    QVERIFY(!QFileInfo::exists(root + "/v1/wsA/precision.jsonl"));

    SessionLog contender(root);
    REQUIRE_ERROR(contender.open(), ErrorCode::Busy);
    reopened.close();
    QVERIFY(GOOD(contender.open()));
    SessionLog third(root);
    REQUIRE_ERROR(third.open(), ErrorCode::Busy);
    contender.close();
}

void SessionTest::singleWriterLock()
{
    QTemporaryDir dir(QDir::current().filePath("session-lock-XXXXXX"));
    QVERIFY(dir.isValid());
    QProcess holder;
    holder.start(QCoreApplication::applicationFilePath(), {"--hold", dir.path()});
    QVERIFY(holder.waitForStarted(5000));
    QByteArray output;
    QElapsedTimer elapsed;
    elapsed.start();
    while (!output.contains("LOCKED") && elapsed.elapsed() < 10000) {
        holder.waitForReadyRead(50);
        output += holder.readAllStandardOutput();
        if (holder.state() == QProcess::NotRunning)
            break;
    }
    QVERIFY2(output.contains("LOCKED"), holder.readAllStandardError());
    SessionLog competitor(dir.path());
    REQUIRE_ERROR(competitor.open(), ErrorCode::Busy);
    holder.kill();
    QVERIFY(holder.waitForFinished(5000));
    QVERIFY(GOOD(competitor.open()));
    competitor.close();
}

void SessionTest::corruptionIsolation()
{
    QTemporaryDir dir(QDir::current().filePath("session-corrupt-XXXXXX"));
    QVERIFY(dir.isValid());
    const QString root = dir.filePath("store");
    QVERIFY(QDir().mkpath(root));
    SessionLog log(root);
    QVERIFY(GOOD(log.open()));
    QVERIFY(GOOD(log.append("wsA", appendInput("good", "good-1", 0, "turn", "user", "a"))));
    QVERIFY(GOOD(log.append("wsA", appendInput("good", "good-2", 1, "turn", "assistant", "b"))));
    const QString scopeDir = root + "/v1/wsA";
    QVERIFY(QDir().mkpath(scopeDir));

    struct Case { QString session; QByteArray bytes; int offset; QString reason; };
    QList<Case> cases;

    const QByteArray firstLine = record("trunc", "trunc-1", "turn", "user", "a", "1");
    const QByteArray secondLine = record("trunc", "trunc-2", "turn", "user", "b", "2");
    cases.append({"trunc", firstLine + secondLine.left(secondLine.size() - 1),
                  firstLine.size(), QStringLiteral("Truncated")});

    const QByteArray utfFirst = record("utf8", "utf8-1", "turn", "user", "a", "1");
    const QByteArray utfPrefix =
        "{\"sessionId\":\"utf8\",\"operationId\":\"utf8-2\",\"turnId\":\"turn\","
        "\"kind\":\"user\",\"text\":\"";
    const QByteArray utfSuffix = "\",\"seq\":\"2\"}\n";
    cases.append({"utf8", utfFirst + utfPrefix + QByteArray(1, char(0xFF)) + utfSuffix,
                  utfFirst.size() + utfPrefix.size(), QStringLiteral("Invalid JSON record")});

    const QByteArray duplicateFirst = record("dup-op", "same-op", "turn", "user", "a", "1");
    const QByteArray duplicateSecond = record("dup-op", "same-op", "turn", "user", "b", "2");
    cases.append({"dup-op", duplicateFirst + duplicateSecond, duplicateFirst.size(),
                  QStringLiteral("Duplicate operationId")});

    const QByteArray gapFirst = record("gap", "gap-1", "turn", "user", "a", "1");
    const QByteArray gapSecond = record("gap", "gap-2", "turn", "user", "b", "3");
    cases.append({"gap", gapFirst + gapSecond, gapFirst.size(),
                  QStringLiteral("Sequence gap or duplicate")});

    const QByteArray duplicateSeqFirst = record("dup-seq", "dup-seq-1", "turn", "user", "a", "1");
    const QByteArray duplicateSeqSecond = record("dup-seq", "dup-seq-2", "turn", "user", "b", "1");
    cases.append({"dup-seq", duplicateSeqFirst + duplicateSeqSecond, duplicateSeqFirst.size(),
                  QStringLiteral("Sequence gap or duplicate")});

    QList<QString> digests;
    for (const auto &entry : cases) {
        const QString path = scopeDir + "/" + entry.session + ".jsonl";
        QVERIFY2(writeBytes(path, entry.bytes), qPrintable(path));
        const QByteArray before = readBytes(path);
        auto listing = log.list("wsA", entry.session, "0", 100);
        const Error error = ERROR_OF(listing);
        QCOMPARE(error.code, ErrorCode::Internal);
        QCOMPARE(error.byteOffset, entry.offset);
        QVERIFY2(error.message.contains(QStringLiteral("byte offset %1").arg(entry.offset)),
                 qPrintable(error.message));
        QVERIFY2(error.message.contains(entry.reason), qPrintable(error.message));
        REQUIRE_ERROR(log.append("wsA", appendInput(entry.session, "retry-op", 0, "turn",
                                                    "user", "x")), ErrorCode::Internal);
        auto lookup = log.lookup("wsA", entry.session, "retry-op");
        REQUIRE_ERROR(lookup, ErrorCode::Internal);
        QCOMPARE(readBytes(path), before);
        digests.append(QString::fromLatin1(digest(before)));
    }
    const auto goodAppend = log.append("wsA", appendInput("good", "good-3", 2, "turn",
                                                          "user", "c"));
    QVERIFY(GOOD(goodAppend));
    QCOMPARE(std::get<QString>(goodAppend), QStringLiteral("3"));
    auto goodList = log.list("wsA", "good", "0", 100);
    QVERIFY(GOOD(goodList));
    QCOMPARE(eventSequences(std::get<JsonValue>(goodList)), (QStringList{"1", "2", "3"}));
    log.close();

    SessionLog reopened(root);
    QVERIFY(GOOD(reopened.open()));
    for (int index = 0; index < cases.size(); ++index) {
        const auto &entry = cases.at(index);
        auto listing = reopened.list("wsA", entry.session, "0", 100);
        const Error error = ERROR_OF(listing);
        QCOMPARE(error.code, ErrorCode::Internal);
        QCOMPARE(error.byteOffset, entry.offset);
        QCOMPARE(QString::fromLatin1(digest(readBytes(scopeDir + "/" + entry.session + ".jsonl"))),
                 digests.at(index));
    }
    auto afterReopen = reopened.list("wsA", "good", "0", 100);
    QVERIFY(GOOD(afterReopen));
    QCOMPARE(eventSequences(std::get<JsonValue>(afterReopen)), (QStringList{"1", "2", "3"}));
}

void SessionTest::interruptedWriter()
{
    for (const char *stage : {"before", "written", "persisted"}) {
        for (int attempt = 1; attempt <= 3; ++attempt) {
            QTemporaryDir dir(QDir::current().filePath("session-cut-XXXXXX"));
            QVERIFY(dir.isValid());
            const QString root = dir.filePath("store");
            QVERIFY(QDir().mkpath(root));
            {
                SessionLog seed(root);
                QVERIFY(GOOD(seed.open()));
                auto seeded = seed.append("wsA", appendInput("recover", "seed-op", 0,
                                                             "seed", "assistant", "seed"));
                QVERIFY(GOOD(seeded));
                QCOMPARE(std::get<QString>(seeded), QStringLiteral("1"));
            }
            const QString sessionFile = root + "/v1/wsA/recover.jsonl";
            const QByteArray seedBytes = readBytes(sessionFile);
            QProcess child;
            child.start(QCoreApplication::applicationFilePath(),
                        {"--writer", root, "wsA", "recover", "next-op", "turn2", "user",
                         QString::fromUtf8(u8"下一记录"), "1", QString::fromLatin1(stage)});
            QVERIFY(child.waitForStarted(5000));
            QByteArray output;
            QElapsedTimer elapsed;
            elapsed.start();
            while (!output.contains("CHECKPOINT") && elapsed.elapsed() < 10000) {
                child.waitForReadyRead(50);
                output += child.readAllStandardOutput();
                if (child.state() == QProcess::NotRunning)
                    break;
            }
            QVERIFY2(output.contains("CHECKPOINT"),
                     qPrintable(QString::fromUtf8(child.readAllStandardError())));
            SessionLog competitor(root);
            REQUIRE_ERROR(competitor.open(), ErrorCode::Busy);
            child.kill();
            QVERIFY(child.waitForFinished(5000));

            SessionLog reopened(root);
            QVERIFY(GOOD(reopened.open()));
            QStringList syncedDirs;
            reopened.setDirectorySyncHook([&](const QString &directory) -> Result<void> {
                syncedDirs.append(QFileInfo(directory).canonicalFilePath());
                return std::monostate{};
            });
            const bool beforeWrite = QString::fromLatin1(stage) == QStringLiteral("before");
            if (beforeWrite) {
                QCOMPARE(readBytes(sessionFile), seedBytes);
                auto looked = reopened.lookup("wsA", "recover", "next-op");
                QVERIFY(GOOD(looked));
                QCOMPARE(*field(std::get<JsonValue>(looked), "found")->boolean(), false);
                auto retried = reopened.append("wsA", appendInput("recover", "next-op", 1,
                                                                  "turn2", "user",
                                                                  QString::fromUtf8(u8"下一记录")));
                QVERIFY(GOOD(retried));
                QCOMPARE(std::get<QString>(retried), QStringLiteral("2"));
            } else {
                auto looked = reopened.lookup("wsA", "recover", "next-op");
                QVERIFY(GOOD(looked));
                QCOMPARE(*field(std::get<JsonValue>(looked), "found")->boolean(), true);
                QCOMPARE(text(*field(std::get<JsonValue>(looked), "event"), "seq"), QStringLiteral("2"));
                auto retried = reopened.append("wsA", appendInput("recover", "next-op", 1,
                                                                  "turn2", "user",
                                                                  QString::fromUtf8(u8"下一记录")));
                QVERIFY(GOOD(retried));
                QCOMPARE(std::get<QString>(retried), QStringLiteral("2"));
                QCOMPARE(lineCount(sessionFile), 2);
            }
            QVERIFY(syncedDirs.contains(QFileInfo(root + "/v1/wsA").canonicalFilePath()));
            QVERIFY(syncedDirs.contains(QFileInfo(root + "/v1").canonicalFilePath()));
            QVERIFY(syncedDirs.contains(QFileInfo(root).canonicalFilePath()));
            auto restored = reopened.list("wsA", "recover", "0", 100);
            QVERIFY(GOOD(restored));
            QCOMPARE(eventSequences(std::get<JsonValue>(restored)), (QStringList{"1", "2"}));
            const auto secondEvent = field(std::get<JsonValue>(restored), "events")->array()->at(1);
            QCOMPARE(text(secondEvent, "text"), QString::fromUtf8(u8"下一记录"));
            qInfo().noquote() << "writer cut" << stage << "attempt" << attempt
                              << "recovered seq 2";
        }
    }
}

void SessionTest::realPluginThroughBus()
{
    const QString busPath = qEnvironmentVariable("MW_TEST_BUS");
    QVERIFY(!busPath.isEmpty());
    QVERIFY2(QFileInfo::exists(pluginPath()), qPrintable(pluginPath()));
    QTemporaryDir dir(QDir::current().filePath("session-bus-XXXXXX"));
    QVERIFY(dir.isValid());
    const QString root = dir.filePath("store");
    QVERIFY(QDir().mkpath(root));

    SteadyClock clock;
    Supervisor supervisor(clock, qEnvironmentVariable("MW_TEST_GUARD"));
    BusController bus(supervisor, clock);
    QSignalSpy failures(&supervisor, &Supervisor::failed);
    connect(&supervisor, &Supervisor::failed, this,
            [](const QString &slot, const QString &code, const QString &reason) {
        qInfo().noquote() << "session supervisor" << slot << code << reason;
    });
    connect(&bus, &BusController::failed, this, [](const QString &reason) {
        qInfo().noquote() << "session bus" << reason;
    });
    QSignalSpy revoked(&bus, &BusController::revoked);
    QSignalSpy stopped(&bus, &BusController::stopped);
    CallerPlugin pluginA;
    CallerPlugin pluginB;
    PluginHost hostA(pluginA, {{}, {"read", "write"}, {}, {}},
                     [](const JsonValue &) { return true; }, [](int) {});
    PluginHost hostB(pluginB, {{}, {"read", "write"}, {}, {}},
                     [](const JsonValue &) { return true; }, [](int) {});
    bool connectedA = false;
    bool connectedB = false;
    connect(&bus, &BusController::connectionPrepared, this,
            [&](const QString &instance, const JsonValue &message) {
        if (instance == QStringLiteral("clientA"))
            connectedA = std::holds_alternative<std::monostate>(hostA.acceptControl(message));
        else if (instance == QStringLiteral("clientB"))
            connectedB = std::holds_alternative<std::monostate>(hostB.acceptControl(message));
    });
    BusController::Plan plan;
    for (const auto &name : {QStringLiteral("clientA"), QStringLiteral("clientB")}) {
        auto &slot = plan[name];
        slot.scope = name.endsWith(QLatin1Char('A')) ? QStringLiteral("wsA") : QStringLiteral("wsB");
        slot.bindings.insert(QStringLiteral("read"),
            Binding{QStringLiteral("session.read@1"), QStringLiteral("storage"), {},
                    std::nullopt, true});
        slot.bindings.insert(QStringLiteral("write"),
            Binding{QStringLiteral("session.write@1"), QStringLiteral("storage"), {},
                    std::nullopt, true});
    }
    plan[QStringLiteral("storage")].scope = QStringLiteral("user");
    plan[QStringLiteral("storage")].provide =
        {QStringLiteral("session.read@1"), QStringLiteral("session.write@1")};
    bus.setDemandProgram(QStringLiteral("storage"), pluginPath(),
                         {QStringLiteral("--storage-root=") + root}, {});
    QVERIFY2(GOOD(bus.start(busPath, QStringLiteral("sessionRun"), 1, {}, plan, 1)),
             "Bus start failed");
    QTRY_VERIFY_WITH_TIMEOUT(bus.active(), 15000);
    QVERIFY(GOOD(bus.admit(QStringLiteral("clientA"), QStringLiteral("clientA"), {})));
    QVERIFY(GOOD(bus.admit(QStringLiteral("clientB"), QStringLiteral("clientB"), {})));
    QTRY_VERIFY_WITH_TIMEOUT(hostA.state() == PluginHost::State::Online, 15000);
    QTRY_VERIFY_WITH_TIMEOUT(hostB.state() == PluginHost::State::Online, 15000);
    QVERIFY(connectedA && connectedB);
    QVERIFY(pluginA.context_ && pluginB.context_);

    const QString pathA = root + "/v1/wsA/s1.jsonl";
    QElapsedTimer firstCall;
    firstCall.start();
    auto first = callSync(*pluginA.context_, "write", "append",
                          params("s1", "turn1-user", "0", "turn1", "user", "你好，世界"));
    qInfo() << "first append elapsed_ms" << firstCall.elapsed()
            << "storage supervised" << supervisor.contains(QStringLiteral("storage"));
    QVERIFY2(GOOD(first), GOOD(first) ? "" : qPrintable(ERROR_OF(first).message));
    QCOMPARE(text(std::get<JsonValue>(first), "seq"), QStringLiteral("1"));
    const QByteArray once = readBytes(pathA);
    auto repeated = callSync(*pluginA.context_, "write", "append",
                             params("s1", "turn1-user", "7", "turn1", "user", "你好，世界"));
    QVERIFY(GOOD(repeated));
    QCOMPARE(text(std::get<JsonValue>(repeated), "seq"), QStringLiteral("1"));
    QCOMPARE(readBytes(pathA), once);

    auto lookup = callSync(*pluginA.context_, "read", "lookup",
                           object({{"sessionId", JsonValue(QStringLiteral("s1"))},
                                   {"operationId", JsonValue(QStringLiteral("turn1-user"))}}));
    QVERIFY(GOOD(lookup));
    QCOMPARE(*field(std::get<JsonValue>(lookup), "found")->boolean(), true);
    QCOMPARE(text(*field(std::get<JsonValue>(lookup), "event"), "text"),
             QString::fromUtf8(u8"你好，世界"));
    auto missingLookup = callSync(*pluginA.context_, "read", "lookup",
                                  object({{"sessionId", JsonValue(QStringLiteral("s1"))},
                                          {"operationId", JsonValue(QStringLiteral("absent"))}}));
    QVERIFY(GOOD(missingLookup));
    QCOMPARE(*field(std::get<JsonValue>(missingLookup), "found")->boolean(), false);

    auto conflict = callSync(*pluginA.context_, "write", "append",
                             params("s1", "turn1-user", "1", "turn1", "user", "异内容"));
    REQUIRE_ERROR(conflict, ErrorCode::Conflict);
    QCOMPARE(readBytes(pathA), once);
    auto second = callSync(*pluginA.context_, "write", "append",
                           params("s1", "turn1-end", "1", "turn1", "assistant", "回复"));
    QVERIFY(GOOD(second));
    QCOMPARE(text(std::get<JsonValue>(second), "seq"), QStringLiteral("2"));
    auto listed = callSync(*pluginA.context_, "read", "list", listParams("s1", "0", 100));
    QVERIFY(GOOD(listed));
    QCOMPARE(eventSequences(std::get<JsonValue>(listed)), (QStringList{"1", "2"}));
    QCOMPARE(*field(std::get<JsonValue>(listed), "more")->boolean(), false);
    auto listedPage = callSync(*pluginA.context_, "read", "list", listParams("s1", "1", 1));
    QVERIFY(GOOD(listedPage));
    QCOMPARE(eventSequences(std::get<JsonValue>(listedPage)), QStringList{"2"});
    auto emptyPage = callSync(*pluginA.context_, "read", "list", listParams("s1", "2", 1));
    QVERIFY(GOOD(emptyPage));
    QCOMPARE(eventSequences(std::get<JsonValue>(emptyPage)), QStringList{});
    QCOMPARE(*field(std::get<JsonValue>(emptyPage), "more")->boolean(), false);

    auto otherDomain = callSync(*pluginB.context_, "write", "append",
                                params("s1", "turn1-user", "0", "turn1", "user", "乙域同号"));
    QVERIFY(GOOD(otherDomain));
    QCOMPARE(text(std::get<JsonValue>(otherDomain), "seq"), QStringLiteral("1"));
    auto domainAList = callSync(*pluginA.context_, "read", "list", listParams("s1", "0", 100));
    QVERIFY(GOOD(domainAList));
    QCOMPARE(eventSequences(std::get<JsonValue>(domainAList)), (QStringList{"1", "2"}));
    auto domainBList = callSync(*pluginB.context_, "read", "list", listParams("s1", "0", 100));
    QVERIFY(GOOD(domainBList));
    QCOMPARE(eventSequences(std::get<JsonValue>(domainBList)), QStringList{"1"});
    const QByteArray domainB = readBytes(root + "/v1/wsB/s1.jsonl");
    QVERIFY(!domainB.isEmpty());

    QByteArray beforeReject = readBytes(pathA);
    REQUIRE_ERROR(callSync(*pluginA.context_, "write", "append",
                           params("s1", "bad-kind", "2", "turn1", "system", "x")),
                  ErrorCode::Invalid);
    REQUIRE_ERROR(callSync(*pluginA.context_, "write", "append",
                           params("../escape", "bad-path", "2", "turn1", "user", "x")),
                  ErrorCode::Invalid);
    auto withScope = object({{"sessionId", JsonValue(QStringLiteral("s1"))},
                             {"operationId", JsonValue(QStringLiteral("bad-scope"))},
                             {"expectedSeq", JsonValue(QStringLiteral("2"))},
                             {"turnId", JsonValue(QStringLiteral("turn1"))},
                             {"kind", JsonValue(QStringLiteral("user"))},
                             {"text", JsonValue(QStringLiteral("x"))},
                             {"scope", JsonValue(QStringLiteral("wsB"))}});
    REQUIRE_ERROR(callSync(*pluginA.context_, "write", "append", withScope), ErrorCode::Invalid);
    REQUIRE_ERROR(callSync(*pluginA.context_, "read", "list", listParams("s1", "0", 0)),
                  ErrorCode::Invalid);
    REQUIRE_ERROR(callSync(*pluginA.context_, "read", "list", listParams("s1", "0", 101)),
                  ErrorCode::Invalid);
    REQUIRE_ERROR(callSync(*pluginA.context_, "read", "list", listParams("s1", "xx", 1)),
                  ErrorCode::Invalid);
    const QByteArray longTurn(81, 'a');
    REQUIRE_ERROR(callSync(*pluginA.context_, "write", "append",
                           params("s1", "bad-turn", "2", longTurn.constData(), "user", "x")),
                  ErrorCode::Invalid);
    QCOMPARE(readBytes(pathA), beforeReject);
    QCOMPARE(readBytes(root + "/v1/wsB/s1.jsonl"), domainB);

    QVERIFY(GOOD(supervisor.stop(QStringLiteral("storage"))));
    QTRY_COMPARE_WITH_TIMEOUT(revoked.size(), 1, 15000);
    QTRY_VERIFY_WITH_TIMEOUT(!supervisor.contains(QStringLiteral("storage")), 15000);
    auto afterRestart = callSync(*pluginA.context_, "read", "list", listParams("s1", "0", 100));
    QVERIFY2(GOOD(afterRestart), GOOD(afterRestart) ? "" : qPrintable(ERROR_OF(afterRestart).message));
    QCOMPARE(eventSequences(std::get<JsonValue>(afterRestart)), (QStringList{"1", "2"}));
    auto third = callSync(*pluginA.context_, "write", "append",
                          params("s1", "turn2-user", "2", "turn2", "user", "第三"));
    QVERIFY(GOOD(third));
    QCOMPARE(text(std::get<JsonValue>(third), "seq"), QStringLiteral("3"));
    auto finalList = callSync(*pluginA.context_, "read", "list", listParams("s1", "0", 100));
    QVERIFY(GOOD(finalList));
    QCOMPARE(eventSequences(std::get<JsonValue>(finalList)), (QStringList{"1", "2", "3"}));
    QCOMPARE(text(field(std::get<JsonValue>(finalList), "events")->array()->at(0), "text"),
             QString::fromUtf8(u8"你好，世界"));
    QCOMPARE(text(field(std::get<JsonValue>(finalList), "events")->array()->at(2), "text"),
             QString::fromUtf8(u8"第三"));

    const QString largeText(100000, QChar(0x0001));
    auto escapeFirst = callSync(*pluginA.context_, "write", "append",
                                params("escape", "esc-1", "0", "turn1", "user", largeText));
    QVERIFY2(GOOD(escapeFirst), GOOD(escapeFirst) ? "" : qPrintable(ERROR_OF(escapeFirst).message));
    QCOMPARE(text(std::get<JsonValue>(escapeFirst), "seq"), QStringLiteral("1"));
    auto escapeSecond = callSync(*pluginA.context_, "write", "append",
                                 params("escape", "esc-2", "1", "turn1", "assistant", largeText));
    QVERIFY(GOOD(escapeSecond));
    auto escapePage = callSync(*pluginA.context_, "read", "list", listParams("escape", "0", 2));
    QVERIFY2(GOOD(escapePage), GOOD(escapePage) ? "" : qPrintable(ERROR_OF(escapePage).message));
    QCOMPARE(eventSequences(std::get<JsonValue>(escapePage)), QStringList{"1"});
    QCOMPARE(*field(std::get<JsonValue>(escapePage), "more")->boolean(), true);
    auto escapeTail = callSync(*pluginA.context_, "read", "list", listParams("escape", "1", 2));
    QVERIFY(GOOD(escapeTail));
    QCOMPARE(eventSequences(std::get<JsonValue>(escapeTail)), QStringList{"2"});
    QCOMPARE(*field(std::get<JsonValue>(escapeTail), "more")->boolean(), false);
    auto afterBig = callSync(*pluginA.context_, "read", "list", listParams("s1", "0", 100));
    QVERIFY(GOOD(afterBig));
    QCOMPARE(eventSequences(std::get<JsonValue>(afterBig)), (QStringList{"1", "2", "3"}));

    QVERIFY(GOOD(bus.stop()));
    QTRY_COMPARE_WITH_TIMEOUT(stopped.size(), 1, 15000);
    QTRY_VERIFY_WITH_TIMEOUT(!supervisor.contains(QStringLiteral("storage")), 15000);
    QCOMPARE(failures.size(), 0);
}

int main(int argc, char **argv)
{
    QCoreApplication app(argc, argv);
    const auto arguments = app.arguments();
    if (arguments.value(1) == QStringLiteral("--writer"))
        return writerProcess(arguments.mid(2));
    if (arguments.value(1) == QStringLiteral("--hold"))
        return holdProcess(arguments.value(2));
    SessionTest test;
    return QTest::qExec(&test, argc, argv);
}

#include "test_session.moc"
