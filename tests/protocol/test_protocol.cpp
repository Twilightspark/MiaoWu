#include "test_protocol.h"

#include "protocol/frame_decoder.h"
#include "protocol/frame_encoder.h"

#include <QtEndian>
#include <QtTest>

using namespace mw::core;
using namespace mw::protocol;

namespace {
JsonValue parse(const QByteArray &bytes)
{
    return std::get<JsonValue>(JsonValue::parse(bytes));
}

bool ok(const Result<void> &result)
{
    return std::holds_alternative<std::monostate>(result);
}

QByteArray header(quint32 length)
{
    QByteArray bytes(frameHeaderBytes, '\0');
    qToBigEndian(length, bytes.data());
    return bytes;
}

QByteArray wire(const QByteArray &body)
{
    return header(quint32(body.size())) + body;
}

constexpr Direction client = Direction::PluginToBus;
constexpr Direction bus = Direction::BusToPlugin;
const QByteArray reply = R"json({"v":2,"t":"result","id":"callA","data":{"integer":18446744073709551615}})json";
} // namespace

void ProtocolTest::allEnvelopes()
{
    // 每种冻结消息一条样例，对照方向表检查六个方向。
    const struct { const char *direction; const char *json; } cases[] = {
        {"K>B", R"json({"v":2,"t":"boot","runId":"X","epoch":"1","endpoint":"X","features":["X"]})json"},
        {"K>B", R"json({"v":2,"t":"catalog","revision":"1","routes":[{"slot":"X","scope":"X","provide":["demo.echo@1"],"bind":{"echo":{"service":"demo.echo@1","target":"X"}},"publish":["demo.event"],"subscribe":[]}]})json"},
        {"K>B", R"json({"v":2,"t":"admit","instance":"X","slot":"X","token":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"})json"},
        {"K>B", R"json({"v":2,"t":"activate","epoch":"1"})json"},
        {"K>B", R"json({"v":2,"t":"revoke","instance":"X"})json"},
        {"K>B", R"json({"v":2,"t":"awake","id":"X","instance":"X"})json"},
        {"K>B", R"json({"v":2,"t":"wakeError","id":"X","code":"X"})json"},
        {"B>K", R"json({"v":2,"t":"listening","epoch":"1"})json"},
        {"B>K", R"json({"v":2,"t":"synced","revision":"1"})json"},
        {"B>K", R"json({"v":2,"t":"admitted","instance":"X"})json"},
        {"B>K", R"json({"v":2,"t":"online","instance":"X"})json"},
        {"B>K", R"json({"v":2,"t":"revoked","instance":"X"})json"},
        {"B>K", R"json({"v":2,"t":"wake","id":"X","slot":"X"})json"},
        {"B>K", R"json({"v":2,"t":"active","epoch":"1"})json"},
        {"K>P", R"json({"v":2,"t":"connect","runId":"X","epoch":"1","endpoint":"X","instance":"X","slot":"X","token":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","features":["X"]})json"},
        {"K>X", R"json({"v":2,"t":"ping","id":"X"})json"},
        {"K>X", R"json({"v":2,"t":"drain","id":"X","timeoutMs":1})json"},
        {"K>X", R"json({"v":2,"t":"stop","timeoutMs":1})json"},
        {"X>K", R"json({"v":2,"t":"pong","id":"X"})json"},
        {"X>K", R"json({"v":2,"t":"drained","id":"X"})json"},
        {"P>B", R"json({"v":2,"t":"hello","runId":"X","epoch":"1","instance":"X","token":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","features":["X"]})json"},
        {"P>B", R"json({"v":2,"t":"ready","services":["demo.echo@1"]})json"},
        {"P>B", R"json({"v":2,"t":"call","id":"X","alias":"X","method":"X","params":{},"timeoutMs":1})json"},
        {"P>B", R"json({"v":2,"t":"sub","id":"X","topic":"demo.event"})json"},
        {"P>B", R"json({"v":2,"t":"unsub","id":"X","topic":"demo.event"})json"},
        {"P>B", R"json({"v":2,"t":"publish","id":"X","topic":"demo.event","data":{}})json"},
        {"B>P", R"json({"v":2,"t":"welcome","connection":"X","features":["X"]})json"},
        {"B>P", R"json({"v":2,"t":"bindings","revision":"1","available":["X"]})json"},
        {"B>P", R"json({"v":2,"t":"readyAck","instance":"X"})json"},
        {"B>P", R"json({"v":2,"t":"invoke","id":"X","caller":"X","scope":"X","service":"demo.echo@1","method":"X","params":{},"timeoutMs":1})json"},
        {"B>P", R"json({"v":2,"t":"event","topic":"demo.event","source":"X","data":{}})json"},
        {"P>B>P", R"json({"v":2,"t":"chunk","id":"X","seq":"0","data":{}})json"},
        {"P>B>P", R"json({"v":2,"t":"result","id":"X","data":{}})json"},
        {"P>B>P", R"json({"v":2,"t":"error","id":"X","code":"X","message":"X"})json"},
        {"P>B>P", R"json({"v":2,"t":"cancel","id":"X"})json"},
    };
    const struct { Direction direction; const char *tag; } directions[] = {
        {Direction::KernelToBus, "K>B"}, {Direction::BusToKernel, "B>K"},
        {Direction::KernelToPlugin, "K>P"}, {Direction::PluginToKernel, "P>K"},
        {Direction::PluginToBus, "P>B"}, {Direction::BusToPlugin, "B>P"}
    };
    auto permits = [](const QByteArray &tag, const QByteArray &direction) {
        return tag == direction ||
            (tag == "K>X" && (direction == "K>B" || direction == "K>P")) ||
            (tag == "X>K" && (direction == "B>K" || direction == "P>K")) ||
            (tag == "P>B>P" && (direction == "P>B" || direction == "B>P"));
    };
    for (const auto &item : cases) {
        const auto message = parse(item.json);
        for (const auto &direction : directions) {
            const bool allowed = permits(item.direction, direction.tag);
            const auto valid = Envelope::validate(message, direction.direction);
            QVERIFY2(ok(valid) == allowed, item.json);
            const auto encoded = FrameEncoder::encode(message, direction.direction);
            QVERIFY(std::holds_alternative<QByteArray>(encoded) == allowed);
            if (!allowed)
                continue;
            auto fields = *message.object();
            fields.emplace(QStringLiteral("unexpected"), JsonValue(true));
            QVERIFY(!ok(Envelope::validate(JsonValue(fields), direction.direction)));
            for (const auto &field : *message.object()) {
                fields = *message.object();
                fields.erase(field.first);
                QVERIFY2(!ok(Envelope::validate(JsonValue(fields), direction.direction)), item.json);
                fields = *message.object();
                fields[field.first] = JsonValue{};
                QVERIFY2(!ok(Envelope::validate(JsonValue(fields), direction.direction)), item.json);
            }
        }
    }
}

void ProtocolTest::nestedAndNumericFields()
{
    QVERIFY(ok(Envelope::validate(parse(
        R"json({"v":2.0,"t":"call","id":"c","alias":"a","method":"m","params":{},"timeoutMs":3.00000e5,"parent":"p"})json"), client)));
    const QList<QByteArray> badCalls{
        "0", "300001", "1.0000000000000000001", "1e-10000000", "1e10000000", "-1"
    };
    for (const auto &timeout : badCalls) {
        const auto json = QByteArray(R"json({"v":2,"t":"call","id":"c","alias":"a","method":"m","params":{},"timeoutMs":)json") + timeout + '}';
        QVERIFY2(!ok(Envelope::validate(parse(json), client)), timeout.constData());
    }
    const auto largest = parse(R"json({"v":2,"t":"chunk","id":"c","seq":"18446744073709551615","data":{}})json");
    QVERIFY(ok(Envelope::validate(largest, bus)));
    const auto overflow = parse(R"json({"v":2,"t":"chunk","id":"c","seq":"18446744073709551616","data":{}})json");
    QVERIFY(!ok(Envelope::validate(overflow, bus)));
    const auto duplicate = parse(R"json({"v":2,"t":"ready","services":["demo.echo@1","demo.echo@1"]})json");
    QVERIFY(!ok(Envelope::validate(duplicate, client)));
    const auto invalidRoute = parse(R"json({"v":2,"t":"catalog","revision":"1","routes":[
        {"slot":"P","scope":"S","provide":[],"bind":{"alias":{"service":"demo.echo@1","target":"X","extra":true}},
         "publish":[],"subscribe":[]}]})json");
    QVERIFY(!ok(Envelope::validate(invalidRoute, Direction::KernelToBus)));
}

void ProtocolTest::fragmentsAndCoalescing()
{
    const auto encoded = std::get<QByteArray>(FrameEncoder::encode(parse(reply), bus));
    QCOMPARE(qFromBigEndian<quint32>(encoded.constData()), quint32(encoded.size() - frameHeaderBytes));
    int messages = 0;
    auto receive = [&](const JsonValue &message) {
        ++messages;
        QCOMPARE(*message.object()->at(QStringLiteral("data")).object()->at(
            QStringLiteral("integer")).numberLexeme(), QByteArray("18446744073709551615"));
    };

    FrameDecoder decoder(bus);
    for (int i = 0; i < encoded.size() - 1; ++i) {
        QVERIFY(ok(decoder.feed(encoded.mid(i, 1), receive)));
        QCOMPARE(messages, 0);
    }
    QVERIFY(ok(decoder.feed(encoded.right(1) + encoded + encoded, receive)));
    QCOMPARE(messages, 3);
    QVERIFY(ok(decoder.finish()));

    FrameDecoder badTail(bus);
    QVERIFY(!ok(badTail.feed(encoded + header(0) + encoded, receive)));
    QCOMPARE(messages, 4);
    QVERIFY(!ok(badTail.feed(encoded, receive)));
    QCOMPARE(messages, 4);
}

void ProtocolTest::invalidLengthAndEof()
{
    int messages = 0;
    auto receive = [&](const JsonValue &) { ++messages; };
    for (quint32 length : {0u, quint32(maxBodyBytes + 1), 0xffffffffu}) {
        FrameDecoder decoder(bus);
        QVERIFY(!ok(decoder.feed(header(length), receive)));
        QVERIFY(!ok(decoder.finish()));
    }
    for (const auto &partial : {header(10).left(3), header(10), header(10) + "{"}) {
        FrameDecoder decoder(bus);
        QVERIFY(ok(decoder.feed(partial, receive)));
        QVERIFY(!ok(decoder.finish()));
    }
    QCOMPARE(messages, 0);
}

void ProtocolTest::bodyLimitAndInvalidBody()
{
    int messages = 0;
    auto receive = [&](const JsonValue &) { ++messages; };
    const QByteArray prefix = R"json({"v":2,"t":"result","id":"r","data":{"text":")json";
    const QByteArray suffix = "\"}}";
    const auto maximum = parse(prefix + QByteArray(maxBodyBytes - prefix.size() - suffix.size(), 'x') + suffix);
    const auto encoded = std::get<QByteArray>(FrameEncoder::encode(maximum, bus));
    QCOMPARE(encoded.size(), maxBodyBytes + frameHeaderBytes);
    FrameDecoder decoder(bus);
    QVERIFY(ok(decoder.feed(encoded, receive)));
    QVERIFY(ok(decoder.finish()));
    QCOMPARE(messages, 1);
    const auto oversized = parse(prefix + QByteArray(maxBodyBytes, 'x') + suffix);
    QVERIFY(std::holds_alternative<Error>(FrameEncoder::encode(oversized, bus)));
    for (const auto &body : {QByteArray("{}"), QByteArray("[]"), QByteArray("x"),
          QByteArray::fromHex("efbbbf") + reply, reply + "{}", QByteArray(R"json({"v":2,"v":2,"t":"cancel","id":"r"})json")}) {
        FrameDecoder invalid(bus);
        QVERIFY(!ok(invalid.feed(wire(body), receive)));
    }
    FrameDecoder wrongDirection(Direction::KernelToBus);
    QVERIFY(!ok(wrongDirection.feed(wire(reply), receive)));
    QCOMPARE(messages, 1);
}

void ProtocolTest::maintenanceVersionBoundary()
{
    const auto previous=QByteArray(R"({"v":2,"t":"catalog","revision":"1","routes":[]})");
    const auto mixed=QByteArray(R"({"v":3,"t":"catalog","revision":"2","routes":[],"swap":{"from":"a","to":"b","timeoutMs":500}})");
    FrameDecoder decoder(Direction::KernelToBus);
    int delivered=0;
    const auto receive=[&](const JsonValue &){++delivered;};
    QVERIFY(ok(decoder.feed(wire(previous),receive)));
    QVERIFY(!ok(decoder.feed(wire(mixed),receive)));
    QVERIFY(!ok(decoder.feed(wire(previous),receive)));
    QCOMPARE(delivered,1);
}

QTEST_APPLESS_MAIN(ProtocolTest)
