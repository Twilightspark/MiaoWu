#include "plugins/system/bus/router.h"

#include "protocol/envelope.h"

#include <QCryptographicHash>

namespace mw::bus {
using namespace core;
using protocol::Direction;
namespace {
const JsonValue &field(const JsonValue &value, const QString &name) { return value.object()->at(name); }
QString string(const JsonValue &value, const QString &name) { return *field(value, name).string(); }

QSet<QString> strings(const JsonValue &value)
{
    QSet<QString> out;
    for (const auto &item : *value.array())
        out.insert(*item.string());
    return out;
}

QByteArray digest(const QString &token)
{
    return QCryptographicHash::hash(token.toLatin1(), QCryptographicHash::Sha256);
}

bool verified(const JsonValue &message, Direction direction, const QString &type)
{
    return std::holds_alternative<std::monostate>(protocol::Envelope::validate(message, direction))
        && string(message, "t") == type;
}

Error violation(const char *message) { return {ErrorCode::Protocol, QString::fromLatin1(message)}; }
} // namespace

Result<void> Router::boot(const JsonValue &message)
{
    if (!run_.isEmpty() || !verified(message, Direction::KernelToBus, "boot"))
        return violation("Unexpected bus boot");
    const QSet<QString> supported{"stream", "events", "handover", "slot-swap"};
    const auto features = strings(field(message, "features"));
    if (!supported.contains(features))
        return violation("Unsupported bus feature");
    run_ = string(message, "runId");
    epoch_ = string(message, "epoch");
    features_ = features;
    return std::monostate{};
}

Result<CatalogChange> Router::install(const JsonValue &message)
{
    if (run_.isEmpty() || !verified(message, Direction::KernelToBus, "catalog"))
        return violation("Unexpected catalog snapshot");
    const auto revision = string(message, "revision").toULongLong();
    if (installed_ && revision <= revision_)
        return violation("Catalog revision must increase");

    QMap<QString, Route> candidate;
    for (const auto &entry : *field(message, "routes").array()) {
        const auto slot = string(entry, "slot");
        const auto publish = strings(field(entry, "publish"));
        for (const auto &topic : publish)
            if (topic.startsWith(QStringLiteral("system.")))
                return violation("Catalog contains reserved publication topic");
        if (candidate.contains(slot))
            return violation("Duplicate catalog slot");
        Route route{string(entry, "scope"), strings(field(entry, "provide")), {}, publish,
                    strings(field(entry, "subscribe"))};
        for (const auto &alias : *field(entry, "bind").object())
            route.bind.insert(alias.first, {string(alias.second, "service"), string(alias.second, "target")});
        candidate.insert(slot, route);
    }
    for (const auto &route : candidate) {
        for (const auto &binding : route.bind) {
            const auto target = candidate.constFind(binding.target);
            if (target == candidate.cend() || !target->provide.contains(binding.service))
                return violation("Invalid catalog binding reference");
        }
    }

    const auto swap = message.object()->find("swap");
    if (swap != message.object()->end()) {
        const auto from = string(swap->second,"from");
        const auto to = string(swap->second,"to");
        const auto old = routes_.value(from);
        if (!active_ || !features_.contains("slot-swap") || from == to || old.provide.isEmpty() ||
            !old.bind.isEmpty() || !old.publish.isEmpty() || !old.subscribe.isEmpty() ||
            !(old == routes_.value(to)) || provider(from).isEmpty() || provider(to).isEmpty())
            return violation("Invalid stateless swap");
        auto expected = routes_;
        bool changed = false;
        for (auto &route : expected)
            for (auto &binding : route.bind) {
                if (binding.target == to)
                    return violation("Candidate already bound");
                if (binding.target == from) {
                    binding.target = to;
                    changed = true;
                }
            }
        if (!changed || expected != candidate)
            return violation("Swap must only move bindings to the warmed slot");
    }

    CatalogChange change;
    // 结构和引用全部校验完成后才替换。作用域或提供服务变化必须重新认证。
    for (auto it = admissions_.cbegin(); it != admissions_.cend(); ++it) {
        const auto previous = routes_.constFind(it->slot);
        const auto next = candidate.constFind(it->slot);
        if (next == candidate.cend() || previous->scope != next->scope || previous->provide != next->provide)
            change.closed.append(it.key());
        else if (it->ready && (previous->bind != next->bind || previous->subscribe != next->subscribe))
            change.bindingsChanged.append(it.key());
    }
    routes_.swap(candidate);
    revision_ = revision;
    installed_ = true;
    for (const auto &instance : change.closed)
        revoke(instance);
    return change;
}

Result<void> Router::admit(const JsonValue &message)
{
    using namespace std::chrono_literals;
    if (!installed_ || !verified(message, Direction::KernelToBus, "admit"))
        return violation("Unexpected admission");
    const auto instance = string(message, "instance");
    const auto slot = string(message, "slot");
    const auto fingerprint = digest(string(message, "token"));
    if (!routes_.contains(slot) || admissions_.contains(instance) || issued_.contains(fingerprint))
        return violation("Invalid or repeated admission");
    issued_.insert(fingerprint);
    admissions_.insert(instance, {slot, fingerprint, clock_.now() + 10s});
    return std::monostate{};
}

Result<QString> Router::authenticate(const JsonValue &message)
{
    const Error denied{ErrorCode::Denied, QStringLiteral("Bus authentication refused")};
    if (!installed_ || !verified(message, Direction::PluginToBus, "hello"))
        return denied;
    const auto instance = string(message, "instance");
    const auto entry = admissions_.find(instance);
    if (entry == admissions_.end() || entry->consumed || clock_.now() >= entry->expires ||
        string(message, "runId") != run_ || string(message, "epoch") != epoch_ ||
        !features_.contains(strings(field(message, "features"))) ||
        digest(string(message, "token")) != entry->tokenDigest)
        return denied;

    entry->consumed = true;
    entry->tokenDigest.clear();
    return instance;
}

Result<void> Router::ready(const QString &instance, const JsonValue &message)
{
    const auto entry = admissions_.find(instance);
    if (entry == admissions_.end() || !entry->consumed || entry->ready ||
        !verified(message, Direction::PluginToBus, "ready") ||
        strings(field(message, "services")) != routes_.constFind(entry->slot)->provide)
        return violation("Invalid plugin ready declaration");
    entry->ready = true;
    return std::monostate{};
}

QString Router::slot(const QString &instance) const
{
    return admissions_.value(instance).slot;
}

Route Router::route(const QString &instance) const
{
    return routes_.value(slot(instance));
}

QString Router::provider(const QString &slot) const
{
    for (auto it = admissions_.cbegin(); it != admissions_.cend(); ++it)
        if (it->slot == slot && it->ready)
            return it.key();
    return {};
}

void Router::revoke(const QString &instance)
{
    admissions_.remove(instance);
}

bool Router::activate(const QString &epoch)
{
    if (!installed_ || active_ || epoch != epoch_)
        return false;
    active_ = true;
    return true;
}

QStringList Router::available(const QString &instance) const
{
    const auto entry = admissions_.constFind(instance);
    return entry == admissions_.cend() ? QStringList{} : routes_.constFind(entry->slot)->bind.keys();
}
} // namespace mw::bus
