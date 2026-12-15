#include "kernel/catalog.h"

#include "core/json_value.h"

#include <QRegularExpression>
#include <utility>

namespace mw::kernel {
using namespace core;
namespace {
using Object = JsonValue::Object;

const JsonValue &field(const Object &object, const char *name)
{
    return object.at(QString::fromLatin1(name));
}

bool fields(const Object *object, std::initializer_list<const char *> names)
{
    if (!object || object->size() != names.size())
        return false;
    for (const auto *name : names)
        if (!object->count(QString::fromLatin1(name)))
            return false;
    return true;
}

QString text(const Object &object, const char *name)
{
    const auto *value = field(object, name).string();
    return value ? *value : QString{};
}

bool matches(const QString &value, const QRegularExpression &pattern)
{
    return value.size() <= 96 && pattern.match(value).hasMatch();
}

bool id(const QString &value)
{
    static const QRegularExpression pattern(QStringLiteral("\\A[A-Za-z][A-Za-z0-9_-]*\\z"));
    return matches(value, pattern);
}

bool topic(const QString &value)
{
    static const QRegularExpression pattern(QStringLiteral("\\A[a-z][a-z0-9]*(?:[.][a-z][a-z0-9]*)+\\z"));
    return matches(value, pattern);
}

bool service(const QString &value)
{
    static const QRegularExpression pattern(QStringLiteral("\\A[a-z][a-z0-9]*(?:[.][a-z][a-z0-9]*)+@[1-9][0-9]*\\z"));
    return matches(value, pattern);
}

bool version(const QString &value)
{
    static const QRegularExpression pattern(QStringLiteral("\\A(?:0|[1-9][0-9]{0,4})(?:[.](?:0|[1-9][0-9]{0,4})){2}\\z"));
    if (!matches(value, pattern))
        return false;
    for (const auto &part : value.split(QLatin1Char('.')))
        if (part.toInt() > 65535)
            return false;
    return true;
}

bool entryName(const QString &value)
{
    static const QRegularExpression name(QStringLiteral("\\A[A-Za-z0-9][A-Za-z0-9._-]*\\z"));
    static const QRegularExpression device(QStringLiteral("\\A(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])\\z"),
                                           QRegularExpression::CaseInsensitiveOption);
    return matches(value, name) && !value.contains(QStringLiteral("..")) &&
           !value.endsWith(QLatin1Char('.')) && !device.match(value.section(QLatin1Char('.'), 0, 0)).hasMatch();
}

bool setOf(const JsonValue &source, QSet<QString> &target, bool (*accept)(const QString &))
{
    const auto *array = source.array();
    if (!array)
        return false;
    for (const auto &item : *array) {
        const auto *value = item.string();
        if (!value || !accept(*value) || target.contains(*value))
            return false;
        target.insert(*value);
    }
    return true;
}

Error invalid(const char *message)
{
    return {ErrorCode::Invalid, QString::fromLatin1(message)};
}

Result<Manifest> parseManifest(const QByteArray &bytes)
{
    if (bytes.size() > 64 * 1024)
        return invalid("Plugin manifest exceeds 64 KiB");
    const auto parsed = JsonValue::parse(bytes);
    if (const auto *error = std::get_if<Error>(&parsed))
        return *error;
    const auto *object = std::get<JsonValue>(parsed).object();
    if (!fields(object, {"manifest","plugin","version","entry","role","activation","idleMs",
                         "wire","features","provides","needs","publish","subscribe"}))
        return invalid("Invalid plugin manifest fields");
    if (!field(*object,"manifest").boundedInteger(2,2))
        return invalid("Unsupported plugin manifest version");

    Manifest out{};
    out.plugin = text(*object,"plugin");
    out.version = text(*object,"version");
    out.entry = text(*object,"entry");
    if (!topic(out.plugin) || !version(out.version) || !entryName(out.entry))
        return invalid("Invalid plugin identity, version or entry");

    static const QMap<QString, Role> roles{{"bus", Role::Bus}, {"host", Role::Host},
                                         {"view", Role::View}, {"service", Role::Service}};
    static const QMap<QString, Activation> actions{{"startup", Activation::Startup}, {"view", Activation::View},
                                                {"manual", Activation::Manual}, {"demand", Activation::Demand}};
    const auto role = roles.constFind(text(*object,"role"));
    const auto action = actions.constFind(text(*object,"activation"));
    const auto idle = field(*object,"idleMs").boundedInteger(0,3600000);
    if (role == roles.cend() || action == actions.cend() || !idle ||
        (*idle != 0 && (*action != Activation::Demand || *idle < 10000)))
        return invalid("Invalid plugin role, activation or idle time");
    out.role = *role;
    out.activation = *action;
    out.idleMs = *idle;

    const auto *wire = field(*object,"wire").array();
    if (!wire || wire->empty())
        return invalid("Missing plugin wire versions");
    for (const auto &item : *wire) {
        const auto supported = item.boundedInteger(2,255);
        if (!supported || out.wire.contains(*supported))
            return invalid("Invalid plugin wire versions");
        out.wire.insert(*supported);
    }

    if (!setOf(field(*object,"features"), out.features, id) ||
        out.features.contains(QStringLiteral("handover")) ||
        !setOf(field(*object,"provides"), out.provides, service) ||
        !setOf(field(*object,"publish"), out.publish, topic) ||
        !setOf(field(*object,"subscribe"), out.subscribe, topic))
        return invalid("Invalid plugin features, services or topics");
    const auto *needs = field(*object,"needs").object();
    if (!needs)
        return invalid("Invalid plugin dependencies");
    for (const auto &need : *needs) {
        const auto *entry = need.second.object();
        if (!id(need.first) || !fields(entry, {"service","required","features"}))
            return invalid("Invalid dependency fields");
        const auto *required = field(*entry,"required").boolean();
        Need dependency{text(*entry,"service"), required && *required, {}};
        if (!required || !service(dependency.service) ||
            !setOf(field(*entry,"features"), dependency.features, id))
            return invalid("Invalid dependency service or features");
        out.needs.insert(need.first, dependency);
    }
    const bool busName = out.plugin == QStringLiteral("system.bus");
    if (busName != (out.role == Role::Bus) ||
        (busName && (out.activation != Activation::Startup || !out.provides.isEmpty() || !out.needs.isEmpty())))
        return invalid("Invalid system.bus manifest");
    return out;
}

bool parseScopes(const JsonValue &value, QMap<QString, Scope> &out)
{
    const auto *scopes = value.object();
    if (!scopes)
        return false;
    int roots = 0;
    for (const auto &item : *scopes) {
        const auto *entry = item.second.object();
        if (!id(item.first) || !fields(entry, {"kind", "parent"}))
            return false;
        const auto kind = text(*entry, "kind");
        const auto &parent = field(*entry,"parent");
        if (kind == QStringLiteral("system")) {
            if (parent.type() != JsonValue::Type::Null)
                return false;
            out.insert(item.first, {ScopeKind::System, {}});
            ++roots;
        } else {
            if ((kind != QStringLiteral("user") && kind != QStringLiteral("workspace")) ||
                !parent.string() || !id(*parent.string()))
                return false;
            out.insert(item.first, {kind == QStringLiteral("user") ? ScopeKind::User : ScopeKind::Workspace,
                                    *parent.string()});
        }
    }
    if (roots != 1)
        return false;
    // 每条父边必须降一级，因而同时排除缺失父节点、自环和跨级环。
    for (auto it = out.cbegin(); it != out.cend(); ++it) {
        if (it->kind == ScopeKind::System)
            continue;
        const auto parent = out.constFind(it->parent);
        const auto expected = it->kind == ScopeKind::User ? ScopeKind::System : ScopeKind::User;
        if (parent == out.cend() || parent->kind != expected)
            return false;
    }
    return true;
}

bool parseDeployment(const JsonValue &value, const QMap<QString, Scope> &scopes, QMap<QString, Slot> &out)
{
    const auto *deployment = value.object();
    if (!deployment)
        return false;
    for (const auto &item : *deployment) {
        const auto *entry = item.second.object();
        if (!id(item.first) || !fields(entry, {"plugin","version","scope","priority","share","bindings"}))
            return false;
        const auto priority = field(*entry,"priority").boundedInteger(-1000,1000);
        const auto *share = field(*entry,"share").boolean();
        const auto *bindings = field(*entry,"bindings").object();
        if (!priority || !share || !bindings)
            return false;
        Slot slot{text(*entry,"plugin"), text(*entry,"version"), text(*entry,"scope"), *priority, *share, {}};
        if (!topic(slot.plugin) || slot.plugin == QStringLiteral("system.bus") ||
            !version(slot.version) || !scopes.contains(slot.scope))
            return false;
        for (const auto &binding : *bindings) {
            const auto *target = binding.second.string();
            if (!id(binding.first) || !target || !id(*target))
                return false;
            slot.bindings.insert(binding.first, *target);
        }
        out.insert(item.first, slot);
    }
    return true;
}
} // namespace

Result<Catalog> Catalog::load(const QByteArray &lock, const QList<VerifiedPackage> &packages, Platform platform)
{
    const auto parsed = JsonValue::parse(lock);
    if (const auto *error = std::get_if<Error>(&parsed))
        return *error;
    const auto *object = std::get<JsonValue>(parsed).object();
    if (!fields(object, {"format","generation","bus","scopes","slots"}) ||
        !field(*object,"format").boundedInteger(2,2))
        return invalid("Invalid deployment lock fields or version");

    Catalog catalog;
    const auto generation = text(*object,"generation");
    static const QRegularExpression decimal(QStringLiteral("\\A(?:0|[1-9][0-9]{0,19})\\z"));
    bool fits = false;
    catalog.generation_ = generation.toULongLong(&fits);
    const auto busVersion = text(*object,"bus");
    if (!fits || !decimal.match(generation).hasMatch() || !version(busVersion) ||
        !parseScopes(field(*object,"scopes"), catalog.scopes_) ||
        !parseDeployment(field(*object,"slots"), catalog.scopes_, catalog.deployment_))
        return invalid("Invalid deployment generation, bus version, scope or slot");

    QSet<Key> keys;
    for (const auto &package : packages) {
        if (package.platform != platform)
            continue;
        const Key key{package.plugin, package.version};
        if (!topic(key.first) || !version(key.second) || keys.contains(key))
            return invalid("Invalid or duplicate verified package identity");
        keys.insert(key);
        auto result = parseManifest(package.manifest);
        if (const auto *error = std::get_if<Error>(&result)) {
            catalog.rejected_.insert(key, *error);
            continue;
        }
        const auto &manifest = std::get<Manifest>(result);
        if (manifest.plugin != key.first || manifest.version != key.second) {
            catalog.rejected_.insert(key, invalid("Manifest identity differs from verified package"));
            continue;
        }
        catalog.manifests_.insert(key, manifest);
        catalog.ceilings_.insert(key, package.ceiling);
    }
    const auto bus = catalog.manifests_.constFind({QStringLiteral("system.bus"), busVersion});
    if (bus == catalog.manifests_.cend() || !bus->wire.contains(2))
        return Error{ErrorCode::Unavailable, QStringLiteral("Verified MW/2 bus unavailable")};
    catalog.bus_ = *bus;
    for (const auto &slot : std::as_const(catalog.deployment_)) {
        const auto *manifest = catalog.manifest(slot);
        if (!manifest)
            continue;
        for (auto it = slot.bindings.cbegin(); it != slot.bindings.cend(); ++it)
            if (!manifest->needs.contains(it.key()))
                return invalid("Binding is not declared by the plugin");
    }
    return catalog;
}

const Manifest *Catalog::manifest(const Slot &slot) const
{
    const auto it = manifests_.constFind({slot.plugin, slot.version});
    return it == manifests_.cend() ? nullptr : &it.value();
}

const Grants *Catalog::ceiling(const Slot &slot) const
{
    const auto it = ceilings_.constFind({slot.plugin, slot.version});
    return it == ceilings_.cend() ? nullptr : &it.value();
}
} // namespace mw::kernel
