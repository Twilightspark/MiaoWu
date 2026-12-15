#include "test_core.h"

#include "core/clock.h"
#include "core/id_source.h"
#include "core/json_value.h"

#include <QtTest>
#include <limits>

using namespace mw::core;

void CoreTest::retainsNumericLexemes()
{
    const QByteArray input = "[-9007199254740993,18446744073709551615,-0,1.2300E+04,1e999]";
    const auto parsed = JsonValue::parse(input);
    const auto *value = std::get_if<JsonValue>(&parsed);
    QVERIFY(value && value->array());
    QCOMPARE(*value->array()->at(1).numberLexeme(), QByteArray("18446744073709551615"));
    QCOMPARE(std::get<QByteArray>(value->toJson()), input);
    QCOMPARE(std::get<QByteArray>(JsonValue::fromInteger(std::numeric_limits<qint64>::min()).toJson()),
             QByteArray("-9223372036854775808"));
}

void CoreTest::roundTripsUnicodeAndControls()
{
    const QByteArray input = R"json({"s":"\u55b5\uD83D\uDE00\u0000\b\f\n\r\t\/\\\"","a":[null,true,false]})json";
    const auto parsed = JsonValue::parse(input);
    const auto *value = std::get_if<JsonValue>(&parsed);
    QVERIFY(value && value->object());
    const auto *decoded = value->object()->at(QStringLiteral("s")).string();
    QVERIFY(decoded);
    auto expected = QString::fromUtf8(QByteArray::fromHex("e596b5f09f9880"));
    expected += QChar(ushort(0));
    expected += QStringLiteral("\b\f\n\r\t/\\\"");
    QCOMPARE(*decoded, expected);
    const auto encoded = std::get<QByteArray>(value->toJson());
    QVERIFY(encoded.contains("\\u0000"));
    QVERIFY(encoded.contains(QByteArray::fromHex("e596b5f09f9880")));
    const auto roundTrip = JsonValue::parse(encoded);
    const auto *roundValue = std::get_if<JsonValue>(&roundTrip);
    QVERIFY(roundValue && roundValue->object());
    QCOMPARE(*roundValue->object()->at(QStringLiteral("s")).string(), expected);
    const auto &array = *roundValue->object()->at(QStringLiteral("a")).array();
    QVERIFY(array.at(0).type() == JsonValue::Type::Null);
    QVERIFY(*array.at(1).boolean());
    QVERIFY(!*array.at(2).boolean());
}

void CoreTest::rejectsDuplicateDecodedKeys()
{
    const auto parsed = JsonValue::parse(R"json({"a":0,"\u0061":1})json");
    const auto *error = std::get_if<Error>(&parsed);
    QVERIFY(error);
    QVERIFY(error->code == ErrorCode::Invalid);
    QCOMPARE(error->byteOffset, 7);
    QVERIFY(!error->message.contains(QStringLiteral("0061")));

    const auto nested = JsonValue::parse(R"json({"outer":[{"key":1,"key":2}]})json");
    QVERIFY(std::holds_alternative<Error>(nested));
    const auto independent = JsonValue::parse(R"json([{"key":1},{"key":2}])json");
    QVERIFY(std::holds_alternative<JsonValue>(independent));
}

void CoreTest::rejectsMalformedInput_data()
{
    QTest::addColumn<QByteArray>("bytes");
    QTest::newRow("empty") << QByteArray();
    QTest::newRow("bom") << (QByteArray::fromHex("efbbbf") + "{}");
    QTest::newRow("trailing") << QByteArray("{} []");
    QTest::newRow("leading zero") << QByteArray("01");
    QTest::newRow("empty exponent") << QByteArray("1e+");
    QTest::newRow("empty fraction") << QByteArray("1.");
    QTest::newRow("nan") << QByteArray("NaN");
    QTest::newRow("infinity") << QByteArray("Infinity");
    QTest::newRow("object trailing comma") << QByteArray(R"json({"x":1,})json");
    QTest::newRow("array trailing comma") << QByteArray("[0,]");
    QTest::newRow("unknown escape") << QByteArray(R"json("\q")json");
    QTest::newRow("lone high surrogate") << QByteArray(R"json("\uD800")json");
    QTest::newRow("lone low surrogate") << QByteArray(R"json("\uDC00")json");
    QTest::newRow("invalid surrogate pair") << QByteArray(R"json("\uD800\u0041")json");
    QTest::newRow("invalid hex") << QByteArray(R"json("\u00xz")json");
    QTest::newRow("overlong UTF-8") << QByteArray::fromHex("22e0808022");
    QTest::newRow("invalid UTF-8 continuation") << QByteArray::fromHex("22e2418222");
    QTest::newRow("truncated UTF-8") << QByteArray::fromHex("22f09f");
    QTest::newRow("UTF-8 surrogate") << QByteArray::fromHex("22eda08022");
    QTest::newRow("UTF-8 outside Unicode") << QByteArray::fromHex("22f490808022");
    QTest::newRow("raw control byte") << QByteArray::fromHex("220022");
}

void CoreTest::rejectsMalformedInput()
{
    QFETCH(QByteArray, bytes);
    const auto result = JsonValue::parse(bytes);
    const auto *error = std::get_if<Error>(&result);
    QVERIFY(error);
    QVERIFY(error->code == ErrorCode::Invalid);
    QVERIFY(error->byteOffset >= 0 && error->byteOffset <= bytes.size());
}

void CoreTest::boundsDepthInBothDirections()
{
    const auto depth32 = QByteArray(31, '[') + "{}" + QByteArray(31, ']');
    const auto depth33 = "[" + depth32 + "]";
    const auto parsed = JsonValue::parse(depth32);
    const auto *value = std::get_if<JsonValue>(&parsed);
    QVERIFY(value);
    QCOMPARE(std::get<QByteArray>(value->toJson()), depth32);
    QVERIFY(std::holds_alternative<Error>(JsonValue::parse(depth33)));
    QVERIFY(std::holds_alternative<Error>(JsonValue(JsonValue::Array{*value}).toJson()));

    QString bad;
    bad.append(QChar(ushort(0xd800)));
    QVERIFY(std::holds_alternative<Error>(JsonValue(bad).toJson()));
    QVERIFY(std::holds_alternative<Error>(JsonValue(JsonValue::Object{{bad, JsonValue{}}}).toJson()));
}

void CoreTest::injectsTimeAndIdentifiers()
{
    class ManualClock : public Clock {
    public:
        TimePoint now() const override { return current; }
        TimePoint current{};
    } clock;
    class CounterIds : public IdSource {
    public:
        QString next() override { return QStringLiteral("fixture-") + QString::number(++count); }
        int count = 0;
    } ids;

    const auto newTicket = [](const Clock &source, IdSource &identifiers) {
        return std::make_pair(identifiers.next(), source.now() + std::chrono::milliseconds(5));
    };
    const auto first = newTicket(clock, ids);
    clock.current += std::chrono::milliseconds(7);
    const auto second = newTicket(clock, ids);
    QCOMPARE(first.first, QStringLiteral("fixture-1"));
    QCOMPARE(second.first, QStringLiteral("fixture-2"));
    QCOMPARE(std::chrono::duration_cast<std::chrono::milliseconds>(second.second - first.second).count(), 7);
    const SteadyClock steady;
    const auto before = steady.now();
    QVERIFY(steady.now() >= before);
    QCOMPARE(QByteArray(errorCodeName(ErrorCode::UnknownOutcome)), QByteArray("UNKNOWN_OUTCOME"));
}

QTEST_APPLESS_MAIN(CoreTest)
