#include "protocol/envelope.h"

#include <QRegularExpression>
#include <QSet>
#include <initializer_list>

namespace mw::protocol {
using namespace core;
namespace {
constexpr unsigned mask(Direction direction)
{
    switch (direction) {
    case Direction::KernelToBus: return 1u << 0;
    case Direction::BusToKernel: return 1u << 1;
    case Direction::KernelToPlugin: return 1u << 2;
    case Direction::PluginToKernel: return 1u << 3;
    case Direction::PluginToBus: return 1u << 4;
    case Direction::BusToPlugin: return 1u << 5;
    }
    return 0;
}

constexpr unsigned KB = mask(Direction::KernelToBus);
constexpr unsigned BK = mask(Direction::BusToKernel);
constexpr unsigned KP = mask(Direction::KernelToPlugin);
constexpr unsigned PK = mask(Direction::PluginToKernel);
constexpr unsigned PB = mask(Direction::PluginToBus);
constexpr unsigned BP = mask(Direction::BusToPlugin);

enum class Kind { Id, Sequence, Token, Topic, Service, Message, Timeout, Object, Ids, Services, Topics, Routes, Bind, Swap };

struct Field {
    const char *name;
    Kind kind;
    bool required = true;
};

struct Message {
    const char *name;
    unsigned directions;
    std::initializer_list<Field> fields;
};

// 字段和方向对应冻结的 frame Schema 与方向表。
const Message messages[] = {
    {"boot", KB, {{"runId", Kind::Id}, {"epoch", Kind::Sequence}, {"endpoint", Kind::Id}, {"features", Kind::Ids}}},
    {"catalog", KB, {{"revision", Kind::Sequence}, {"routes", Kind::Routes}, {"swap", Kind::Swap, false}}},
    {"admit", KB, {{"instance", Kind::Id}, {"slot", Kind::Id}, {"token", Kind::Token}}},
    {"activate", KB, {{"epoch", Kind::Sequence}}},
    {"revoke", KB, {{"instance", Kind::Id}}},
    {"awake", KB, {{"id", Kind::Id}, {"instance", Kind::Id}}},
    {"wakeError", KB, {{"id", Kind::Id}, {"code", Kind::Id}}},
    {"listening", BK, {{"epoch", Kind::Sequence}}},
    {"synced", BK, {{"revision", Kind::Sequence}}},
    {"admitted", BK, {{"instance", Kind::Id}}},
    {"online", BK, {{"instance", Kind::Id}}},
    {"revoked", BK, {{"instance", Kind::Id}}},
    {"wake", BK, {{"id", Kind::Id}, {"slot", Kind::Id}}},
    {"active", BK, {{"epoch", Kind::Sequence}}},
    {"connect", KP, {{"runId", Kind::Id}, {"epoch", Kind::Sequence}, {"endpoint", Kind::Id}, {"instance", Kind::Id}, {"slot", Kind::Id}, {"token", Kind::Token}, {"features", Kind::Ids}}},
    {"ping", KB | KP, {{"id", Kind::Id}}},
    {"drain", KB | KP, {{"id", Kind::Id}, {"timeoutMs", Kind::Timeout}}},
    {"stop", KB | KP, {{"timeoutMs", Kind::Timeout}}},
    {"pong", BK | PK, {{"id", Kind::Id}}},
    {"drained", BK | PK, {{"id", Kind::Id}}},
    {"hello", PB, {{"runId", Kind::Id}, {"epoch", Kind::Sequence}, {"instance", Kind::Id}, {"token", Kind::Token}, {"features", Kind::Ids}}},
    {"ready", PB, {{"services", Kind::Services}}},
    {"call", PB, {{"id", Kind::Id}, {"alias", Kind::Id}, {"method", Kind::Id}, {"params", Kind::Object}, {"timeoutMs", Kind::Timeout}, {"parent", Kind::Id, false}}},
    {"sub", PB, {{"id", Kind::Id}, {"topic", Kind::Topic}}},
    {"unsub", PB, {{"id", Kind::Id}, {"topic", Kind::Topic}}},
    {"publish", PB, {{"id", Kind::Id}, {"topic", Kind::Topic}, {"data", Kind::Object}}},
    {"welcome", BP, {{"connection", Kind::Id}, {"features", Kind::Ids}}},
    {"bindings", BP, {{"revision", Kind::Sequence}, {"available", Kind::Ids}}},
    {"readyAck", BP, {{"instance", Kind::Id}}},
    {"invoke", BP, {{"id", Kind::Id}, {"caller", Kind::Id}, {"scope", Kind::Id}, {"service", Kind::Service}, {"method", Kind::Id}, {"params", Kind::Object}, {"timeoutMs", Kind::Timeout}}},
    {"event", BP, {{"topic", Kind::Topic}, {"source", Kind::Id}, {"data", Kind::Object}}},
    {"chunk", PB | BP, {{"id", Kind::Id}, {"seq", Kind::Sequence}, {"data", Kind::Object}}},
    {"result", PB | BP, {{"id", Kind::Id}, {"data", Kind::Object}}},
    {"error", PB | BP, {{"id", Kind::Id}, {"code", Kind::Id}, {"message", Kind::Message}}},
    {"cancel", PB | BP, {{"id", Kind::Id}}},
};

bool validId(const QString &text)
{
    static const QRegularExpression pattern(QStringLiteral("\\A[A-Za-z][A-Za-z0-9_-]*\\z"));
    return text.size() <= 96 && pattern.match(text).hasMatch();
}

bool valid(Kind kind, const JsonValue &value);

bool validFields(const JsonValue::Object &object, std::initializer_list<Field> fields, std::size_t fixed = 0)
{
    for (const auto &field : fields) {
        const auto it = object.find(QString::fromLatin1(field.name));
        if (it == object.end()) {
            if (field.required)
                return false;
        } else {
            if (!valid(field.kind, it->second))
                return false;
            ++fixed;
        }
    }
    return fixed == object.size();
}

bool validList(const JsonValue &value, Kind itemKind)
{
    const auto *items = value.array();
    if (!items)
        return false;
    QSet<QString> seen;
    for (const auto &item : *items) {
        if (!valid(itemKind, item) || seen.contains(*item.string()))
            return false;
        seen.insert(*item.string());
    }
    return true;
}

bool validRoutes(const JsonValue &value)
{
    const auto *items = value.array();
    if (!items)
        return false;
    QSet<QByteArray> seen;
    for (const auto &item : *items) {
        const auto *object = item.object();
        if (!object || !validFields(*object, {{"slot", Kind::Id}, {"scope", Kind::Id},
                {"provide", Kind::Services}, {"bind", Kind::Bind},
                {"publish", Kind::Topics}, {"subscribe", Kind::Topics}}))
            return false;
        const auto canonical = item.toJson();
        const auto *bytes = std::get_if<QByteArray>(&canonical);
        if (!bytes || seen.contains(*bytes))
            return false;
        seen.insert(*bytes);
    }
    return true;
}

bool validBindings(const JsonValue &value)
{
    const auto *object = value.object();
    if (!object)
        return false;
    for (const auto &binding : *object) {
        const auto *entry = binding.second.object();
        if (!validId(binding.first) || !entry ||
            !validFields(*entry, {{"service", Kind::Service}, {"target", Kind::Id}}))
            return false;
    }
    return true;
}

bool validText(Kind kind, const QString &text)
{
    static const QRegularExpression sequence(QStringLiteral("\\A(?:0|[1-9][0-9]*)\\z"));
    static const QRegularExpression token(QStringLiteral("\\A[0-9a-f]{64}\\z"));
    static const QRegularExpression topic(QStringLiteral("\\A[a-z][a-z0-9]*(?:[.][a-z][a-z0-9]*)+\\z"));
    static const QRegularExpression service(QStringLiteral("\\A[a-z][a-z0-9]*(?:[.][a-z][a-z0-9]*)+@[1-9][0-9]*\\z"));
    if (kind == Kind::Message) {
        // Schema 的长度按 Unicode 码点计数，QString 的 size 按 UTF-16 单元计数。
        return text.size() <= 512 && text.toUcs4().size() <= 256;
    }
    if (text.size() > 96)
        return false;
    switch (kind) {
    case Kind::Id: return validId(text);
    case Kind::Sequence:
        return text.size() <= 20 && sequence.match(text).hasMatch() &&
               (text.size() < 20 || text <= QStringLiteral("18446744073709551615"));
    case Kind::Token: return token.match(text).hasMatch();
    case Kind::Topic: return topic.match(text).hasMatch();
    case Kind::Service: return service.match(text).hasMatch();
    default: return false;
    }
}

bool valid(Kind kind, const JsonValue &value)
{
    switch (kind) {
    case Kind::Object: return value.object() != nullptr;
    case Kind::Timeout: return value.boundedInteger(1, 300000).has_value();
    case Kind::Ids: return validList(value, Kind::Id);
    case Kind::Services: return validList(value, Kind::Service);
    case Kind::Topics: return validList(value, Kind::Topic);
    case Kind::Routes: return validRoutes(value);
    case Kind::Bind: return validBindings(value);
    case Kind::Swap:
        return value.object() && validFields(*value.object(),
            {{"from",Kind::Id},{"to",Kind::Id},{"timeoutMs",Kind::Timeout}});
    default:
        const auto *text = value.string();
        return text && validText(kind, *text);
    }
}
} // namespace

Result<void> Envelope::validate(const JsonValue &message, Direction direction)
{
    const auto *object = message.object();
    if (!object)
        return Error{ErrorCode::Protocol, QStringLiteral("MW/2 envelope must be an object")};
    const auto version = object->find(QStringLiteral("v"));
    const auto type = object->find(QStringLiteral("t"));
    if (version == object->end() || !version->second.boundedInteger(2, 2) ||
        type == object->end() || !type->second.string())
        return Error{ErrorCode::Protocol, QStringLiteral("Invalid MW/2 envelope version or type")};

    for (const auto &spec : messages) {
        if (*type->second.string() != QLatin1String(spec.name))
            continue;
        if (!(spec.directions & mask(direction)))
            return Error{ErrorCode::Protocol, QStringLiteral("MW/2 message not allowed in this direction")};
        if (!validFields(*object, spec.fields, 2))
            return Error{ErrorCode::Protocol, QStringLiteral("Invalid MW/2 envelope fields")};
        return std::monostate{};
    }
    return Error{ErrorCode::Protocol, QStringLiteral("Unknown MW/2 message type")};
}
} // namespace mw::protocol
