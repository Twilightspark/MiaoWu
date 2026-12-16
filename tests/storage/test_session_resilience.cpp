#include "plugins/storage/session/session_log.h"

#include "protocol/frame_encoder.h"

#include <QDir>
#include <QElapsedTimer>
#include <QFile>
#include <QFileInfo>
#include <QTemporaryDir>
#include <QtTest>
#include <utility>

using namespace mw::core;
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

JsonValue object(JsonValue::Object values) { return JsonValue(std::move(values)); }

QStringList eventSequences(const JsonValue &result)
{
    QStringList sequences;
    const auto *events = field(result, "events");
    if (!events || !events->array())
        return sequences;
    for (const auto &event : *events->array()) {
        const auto *entry = field(event, "seq");
        sequences.append(entry && entry->string() ? *entry->string() : QString());
    }
    return sequences;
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

bool writeBytes(const QString &path, const QByteArray &bytes)
{
    QFile file(path);
    return file.open(QIODevice::WriteOnly | QIODevice::Truncate) &&
        file.write(bytes) == bytes.size() && file.flush();
}

QByteArray recordText(const char *session, const char *operation, const char *turn,
                      const char *kind, const QString &textValue, const char *seq)
{
    const JsonValue value(object({{"sessionId", JsonValue(QString::fromUtf8(session))},
                                  {"operationId", JsonValue(QString::fromUtf8(operation))},
                                  {"turnId", JsonValue(QString::fromUtf8(turn))},
                                  {"kind", JsonValue(QString::fromUtf8(kind))},
                                  {"text", JsonValue(textValue)},
                                  {"seq", JsonValue(QString::fromUtf8(seq))}}));
    const auto encoded = value.toJson();
    return std::get<QByteArray>(encoded) + '\n';
}

bool encodable(const JsonValue &data)
{
    const JsonValue frame(object({{"v", JsonValue::fromInteger(2)},
                                  {"t", JsonValue(QStringLiteral("result"))},
                                  {"id", JsonValue(QStringLiteral("rpc-1"))},
                                  {"data", data}}));
    return std::holds_alternative<QByteArray>(
        mw::protocol::FrameEncoder::encode(frame, mw::protocol::Direction::PluginToBus));
}

int lineCount(const QString &path) { return readBytes(path).count('\n'); }
} // namespace

class SessionResilienceTest : public QObject {
    Q_OBJECT
private slots:
    void encodedFrameBudget();
    void directoryPersistence();
    void incrementalIndex();
};

void SessionResilienceTest::encodedFrameBudget()
{
    QTemporaryDir dir(QDir::current().filePath("session-frame-XXXXXX"));
    QVERIFY(dir.isValid());
    const QString root = dir.filePath("store");
    QVERIFY(QDir().mkpath(root));
    SessionLog log(root);
    QVERIFY(GOOD(log.open()));
    const QString large(100000, QChar(0x0001));
    QVERIFY(GOOD(log.append("wsA", appendInput("escape", "escape-1", 0, "turn", "user", large))));
    QVERIFY(GOOD(log.append("wsA", appendInput("escape", "escape-2", 1, "turn", "assistant", large))));
    auto one = log.list("wsA", "escape", "0", 1);
    QVERIFY(GOOD(one));
    QCOMPARE(eventSequences(std::get<JsonValue>(one)), QStringList{"1"});
    QVERIFY(encodable(std::get<JsonValue>(one)));
    auto two = log.list("wsA", "escape", "0", 2);
    QVERIFY(GOOD(two));
    QCOMPARE(eventSequences(std::get<JsonValue>(two)), QStringList{"1"});
    QCOMPARE(*field(std::get<JsonValue>(two), "more")->boolean(), true);
    QVERIFY(encodable(std::get<JsonValue>(two)));
    auto tail = log.list("wsA", "escape", "1", 2);
    QVERIFY(GOOD(tail));
    QCOMPARE(eventSequences(std::get<JsonValue>(tail)), QStringList{"2"});
    QCOMPARE(*field(std::get<JsonValue>(tail), "more")->boolean(), false);
    QVERIFY(encodable(std::get<JsonValue>(tail)));
    auto looked = log.lookup("wsA", "escape", "escape-1");
    QVERIFY(GOOD(looked));
    QVERIFY(encodable(std::get<JsonValue>(looked)));
    auto third = log.append("wsA", appendInput("escape", "escape-3", 2, "turn", "user", "tail"));
    QVERIFY(GOOD(third));
    auto after = log.list("wsA", "escape", "2", 100);
    QVERIFY(GOOD(after));
    QCOMPARE(eventSequences(std::get<JsonValue>(after)), QStringList{"3"});

    const QString impossible(512 * 1024, QChar(0x0001));
    REQUIRE_ERROR(log.append("wsA", appendInput("impossible", "imp-1", 0, "turn", "user", impossible)),
                  ErrorCode::Invalid);
    QVERIFY(!QFileInfo::exists(root + "/v1/wsA/impossible.jsonl"));
    QVERIFY(writeBytes(root + "/v1/wsA/crafted.jsonl",
                       recordText("crafted", "crafted-1", "turn", "user", impossible, "1")));
    REQUIRE_ERROR(log.lookup("wsA", "crafted", "crafted-1"), ErrorCode::Internal);
    REQUIRE_ERROR(log.list("wsA", "crafted", "0", 100), ErrorCode::Internal);
}

void SessionResilienceTest::directoryPersistence()
{
    {
        QTemporaryDir dir(QDir::current().filePath("session-open-XXXXXX"));
        QVERIFY(dir.isValid());
        const QString root = dir.filePath("store");
        QVERIFY(QDir().mkpath(root));
        SessionLog log(root);
        bool failRoot = true;
        QStringList calls;
        log.setDirectorySyncHook([&](const QString &directory) -> Result<void> {
            calls.append(QFileInfo(directory).canonicalFilePath());
            if (failRoot && QFileInfo(directory).canonicalFilePath() == QFileInfo(root).canonicalFilePath())
                return Error{ErrorCode::Unavailable, QStringLiteral("Injected root sync failure")};
            return std::monostate{};
        });
        REQUIRE_ERROR(log.open(), ErrorCode::Unavailable);
        QVERIFY(QFileInfo::exists(root + "/v1"));
        failRoot = false;
        calls.clear();
        QVERIFY2(GOOD(log.open()), "open retry failed");
        QVERIFY(calls.contains(QFileInfo(root).canonicalFilePath()));
    }
    for (const auto &relative : {QStringLiteral(""), QStringLiteral("v1"), QStringLiteral("v1/ws")}) {
        QTemporaryDir dir(QDir::current().filePath("session-durable-XXXXXX"));
        QVERIFY(dir.isValid());
        const QString root = dir.filePath("store");
        QVERIFY(QDir().mkpath(root));
        const QString target = relative.isEmpty() ? root : root + "/" + relative;
        QStringList calls;
        bool fail = false;
        auto hook = [&](const QString &directory) -> Result<void> {
            calls.append(QFileInfo(directory).canonicalFilePath());
            if (fail && QFileInfo(directory).canonicalFilePath() == QFileInfo(target).canonicalFilePath())
                return Error{ErrorCode::Unavailable, QStringLiteral("Injected directory sync failure")};
            return std::monostate{};
        };
        SessionLog log(root);
        log.setDirectorySyncHook(hook);
        QVERIFY2(GOOD(log.open()), "open failed");
        QVERIFY(calls.contains(QFileInfo(root).canonicalFilePath()));
        calls.clear();
        fail = true;
        log.setDirectorySyncHook(hook);
        const AppendInput input = appendInput("s", "op", 0, "turn", "user", "x");
        REQUIRE_ERROR(log.append("ws", input), ErrorCode::Unavailable);
        QVERIFY(calls.contains(QFileInfo(target).canonicalFilePath()));
        const QString sessionFile = root + "/v1/ws/s.jsonl";
        QCOMPARE(lineCount(sessionFile), 1);
        calls.clear();
        fail = false;
        log.setDirectorySyncHook(hook);
        const auto retried = log.append("ws", input);
        QVERIFY2(GOOD(retried), GOOD(retried) ? "" : qPrintable(ERROR_OF(retried).message));
        QCOMPARE(std::get<QString>(retried), QStringLiteral("1"));
        QCOMPARE(lineCount(sessionFile), 1);
        QVERIFY(calls.contains(QFileInfo(root + "/v1/ws").canonicalFilePath()));
        QVERIFY(calls.contains(QFileInfo(root + "/v1").canonicalFilePath()));
        QVERIFY(calls.contains(QFileInfo(root).canonicalFilePath()));
        auto listing = log.list("ws", "s", "0", 100);
        QVERIFY(GOOD(listing));
        QCOMPARE(eventSequences(std::get<JsonValue>(listing)), QStringList{"1"});
    }
}

void SessionResilienceTest::incrementalIndex()
{
    QTemporaryDir dir(QDir::current().filePath("session-index-XXXXXX"));
    QVERIFY(dir.isValid());
    const QString root = dir.filePath("store");
    QVERIFY(QDir().mkpath(root));
    SessionLog log(root);
    QVERIFY(GOOD(log.open()));
    log.resetIndexStats();
    const int count = 50;
    const QString chunk(16 * 1024, QLatin1Char('a'));
    QElapsedTimer elapsed;
    elapsed.start();
    for (int index = 1; index <= count; ++index) {
        const auto appended = log.append("wsA", appendInput(
            "long", QStringLiteral("op%1").arg(index), index - 1, "turn", "assistant", chunk));
        QVERIFY(GOOD(appended));
    }
    const qint64 appendMs = elapsed.elapsed();
    const QString sessionFile = root + "/v1/wsA/long.jsonl";
    const qint64 fileSize = QFileInfo(sessionFile).size();
    QVERIFY(fileSize > SessionLog::pageBytes);
    const auto stats = log.indexStats();
    QCOMPARE(stats.fullScans, quint64(0));
    QCOMPARE(stats.bytesRead, quint64(0));
    QCOMPARE(stats.incrementalUpdates, quint64(count));
    QCOMPARE(stats.cacheHits, quint64(count - 1));
    log.close();

    SessionLog reopened(root);
    QVERIFY(GOOD(reopened.open()));
    reopened.resetIndexStats();
    auto firstPage = reopened.list("wsA", "long", "0", 100);
    QVERIFY(GOOD(firstPage));
    const auto first = eventSequences(std::get<JsonValue>(firstPage));
    QCOMPARE(first.size(), 32);
    QVERIFY(*field(std::get<JsonValue>(firstPage), "more")->boolean());
    const auto scanned = reopened.indexStats();
    QCOMPARE(scanned.fullScans, quint64(1));
    QCOMPARE(scanned.bytesRead, quint64(fileSize));
    auto secondPage = reopened.list("wsA", "long", first.last(), 100);
    QVERIFY(GOOD(secondPage));
    const auto second = eventSequences(std::get<JsonValue>(secondPage));
    QCOMPARE(second.size(), 18);
    QVERIFY(!*field(std::get<JsonValue>(secondPage), "more")->boolean());
    const auto all = first + second;
    for (int i=0; i<count; ++i)
        QCOMPARE(all.at(i), QString::number(i+1));
    auto looked = reopened.lookup("wsA", "long", "op50");
    QVERIFY(GOOD(looked));
    QCOMPARE(*field(std::get<JsonValue>(looked), "found")->boolean(), true);
    QCOMPARE(reopened.indexStats().bytesRead, quint64(fileSize));

    QFile outside(sessionFile);
    QVERIFY(outside.open(QIODevice::WriteOnly | QIODevice::Append));
    const QByteArray extra = recordText("long", "external", "turn", "assistant", "outside", "51");
    QVERIFY(outside.write(extra) == extra.size());
    QVERIFY(outside.flush());
    outside.close();
    auto extended = reopened.list("wsA", "long", "50", 1);
    QVERIFY(GOOD(extended));
    QCOMPARE(eventSequences(std::get<JsonValue>(extended)), QStringList{"51"});
    QCOMPARE(reopened.indexStats().fullScans, quint64(2));
    qInfo().noquote() << "large log" << count << "events, append" << appendMs << "ms, full scan"
                      << scanned.bytesRead << "bytes";
    const qint64 badOffset = fileSize + extra.size();
    QFile corrupt(sessionFile);
    QVERIFY(corrupt.open(QIODevice::WriteOnly | QIODevice::Append));
    QVERIFY(corrupt.write("{\"bad\":") == 7);
    QVERIFY(corrupt.flush());
    corrupt.close();
    const Error error = ERROR_OF(reopened.list("wsA", "long", "0", 100));
    QCOMPARE(error.code, ErrorCode::Internal);
    QCOMPARE(error.byteOffset, int(badOffset));

}

int main(int argc, char **argv)
{
    QCoreApplication app(argc, argv);
    SessionResilienceTest test;
    return QTest::qExec(&test, argc, argv);
}

#include "test_session_resilience.moc"
