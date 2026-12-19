#include "plugins/system/modelgateway/catalog_cache.h"
#include "plugins/model/stream_contract.h"

#include <QCryptographicHash>
#include <QDateTime>
#include <QDir>
#include <QFile>
#include <QFileInfo>
#include <QSaveFile>
#include <QSet>

namespace mw::model {
namespace {
using namespace mw::core;
constexpr int maxCacheBytes = 512 * 1024;

Error cacheError(ErrorCode code, const char *message)
{
    return {code, QString::fromLatin1(message)};
}

bool scopePart(const QString &value)
{
    static const QRegularExpression pattern(R"(\A[A-Za-z0-9][A-Za-z0-9._-]{0,127}\z)");
    return pattern.match(value).hasMatch();
}
} // namespace

bool CatalogSnapshot::isStale(qint64 nowMs, qint64 maxAgeMs) const
{
    return refreshFailed || fetchedAtMs <= 0 || nowMs < fetchedAtMs || nowMs - fetchedAtMs >= maxAgeMs;
}

QList<CatalogChoice> mergeCatalog(const QList<CatalogChoice> &builtin,
                                 const std::optional<CatalogSnapshot> &snapshot,
                                 const QString &selectedId, const QString &selectedProtocol)
{
    QList<CatalogChoice> choices;
    QSet<QString> listed;
    if (snapshot) {
        for (const auto &model : snapshot->models) {
            listed.insert(model.id);
            bool reviewed = false;
            for (auto choice : builtin) {
                if (choice.id != model.id)
                    continue;
                reviewed = true;
                choice.origin = CatalogChoice::Origin::Account;
                choice.name = model.name;
                choices.append(choice);
            }
            if (!reviewed)
                choices.append({model.id, model.name, {}, CatalogChoice::Origin::Account, false, false});
        }
    }
    bool selectedFound = selectedId.isEmpty();
    for (auto choice : builtin) {
        const bool selected = choice.id == selectedId && choice.protocol == selectedProtocol;
        selectedFound = selectedFound || selected;
        if (listed.contains(choice.id))
            continue;
        choice.origin = CatalogChoice::Origin::Builtin;
        choice.removed = selected && snapshot.has_value();
        choices.append(choice);
    }
    if (!selectedFound)
        choices.append({selectedId, selectedId, selectedProtocol, CatalogChoice::Origin::PreviousSelection, false,
                        snapshot && !listed.contains(selectedId)});
    return choices;
}

CatalogCache::CatalogCache(ModelCatalogClient &client, QString directory, Clock clock)
    : client_(client), directory_(QDir(std::move(directory)).absolutePath()),
      clock_(clock ? std::move(clock) : QDateTime::currentMSecsSinceEpoch)
{
}

CatalogCache::~CatalogCache()
{
    while (!pending_.isEmpty())
        client_.cancel(pending_.take(pending_.begin().key()).requestId);
}

QString CatalogCache::pathFor(const CatalogScope &scope) const
{
    const auto endpoint = client_.endpointFor(scope.provider);
    if (endpoint.isEmpty() || !scopePart(scope.region) || !scopePart(scope.credentialRevision))
        return {};
    const auto key = scope.provider.toUtf8() + '\n' + scope.region.toUtf8() + '\n' +
        endpoint.toEncoded() + '\n' + scope.credentialRevision.toUtf8();
    const auto digest = QCryptographicHash::hash(key, QCryptographicHash::Sha256).toHex();
    return QDir(directory_).filePath(QString::fromLatin1(digest) + ".json");
}

core::Result<std::optional<CatalogSnapshot>> CatalogCache::restore(const CatalogScope &scope) const
{
    const auto path = pathFor(scope);
    if (path.isEmpty())
        return cacheError(ErrorCode::Invalid, "Invalid model catalog cache identity");
    QFile file(path);
    const QFileInfo info(file);
    if (info.isSymLink())
        return cacheError(ErrorCode::Denied, "Model catalog cache link is not permitted");
    if (!info.exists())
        return std::nullopt;
    if (!info.isFile() || !file.open(QIODevice::ReadOnly))
        return cacheError(ErrorCode::Unavailable, "Cannot read model catalog cache");
    const auto bytes = file.read(maxCacheBytes + 1);
    const auto parsed = bytes.size() <= maxCacheBytes ? JsonValue::parse(bytes) :
        Result<JsonValue>(cacheError(ErrorCode::Protocol, "Model catalog cache exceeds its size limit"));
    const auto *root = std::get_if<JsonValue>(&parsed);
    const auto *format = root ? field(*root, "format") : nullptr;
    const auto *saved = root ? string(*root, "fetchedAtMs") : nullptr;
    const auto *key = root ? string(*root, "key") : nullptr;
    const auto *data = root ? field(*root, "models") : nullptr;
    bool validTime = false;
    const qint64 timestamp = saved ? saved->toLongLong(&validTime) : 0;
    if (!format || !format->boundedInteger(1, 1) || !key || *key != info.baseName()
        || !validTime || timestamp <= 0 || !data || !data->array() || data->array()->size() > 512)
        return cacheError(ErrorCode::Protocol, "Malformed model catalog cache");
    static const QRegularExpression validId(R"(\A[A-Za-z0-9][A-Za-z0-9._:/-]{0,127}\z)");
    CatalogSnapshot snapshot{{}, timestamp, failed_.contains(path)};
    QSet<QString> seen;
    for (const auto &row : *data->array()) {
        const auto *id = string(row, "id");
        const auto *name = string(row, "name");
        const auto *type = string(row, "type");
        if (!id || !validId.match(*id).hasMatch() || seen.contains(*id)
            || !name || name->size() > 128 || !type || type->size() > 32)
            return cacheError(ErrorCode::Protocol, "Malformed cached model entry");
        seen.insert(*id);
        snapshot.models.append({*id, *name, *type});
    }
    return std::optional<CatalogSnapshot>(std::move(snapshot));
}

core::Result<void> CatalogCache::persist(const QString &path, const CatalogSnapshot &snapshot) const
{
    JsonValue::Array models;
    for (const auto &model : snapshot.models)
        models.emplace_back(JsonValue::Object{{"id", JsonValue(model.id)}, {"name", JsonValue(model.name)},
                                              {"type", JsonValue(model.type)}});
    const auto encoded = JsonValue(JsonValue::Object{
        {"format", JsonValue::fromInteger(1)}, {"key", JsonValue(QFileInfo(path).baseName())},
        {"fetchedAtMs", JsonValue(QString::number(snapshot.fetchedAtMs))},
        {"models", JsonValue(std::move(models))}}).toJson();
    const auto *bytes = std::get_if<QByteArray>(&encoded);
    if (!bytes || bytes->size() > maxCacheBytes || !QDir().mkpath(directory_))
        return cacheError(ErrorCode::Unavailable, "Cannot prepare model catalog cache");
    QSaveFile file(path);
    if (QFileInfo(path).isSymLink() || !file.open(QIODevice::WriteOnly)
        || file.write(*bytes) != bytes->size() || !file.commit())
        return cacheError(ErrorCode::Unavailable, "Cannot save model catalog cache");
    return std::monostate{};
}

core::Result<void> CatalogCache::refresh(const CatalogScope &scope, bool authorized, const QByteArray &credential,
                                        Completion callback)
{
    const auto path = pathFor(scope);
    if (path.isEmpty() || !callback)
        return cacheError(ErrorCode::Invalid, "Invalid model catalog refresh");
    if (!authorized)
        return cacheError(ErrorCode::Denied, "Model list networking is not authorized");
    const auto active = pending_.find(scope.provider);
    if (active != pending_.end() && active->path == path) {
        active->callbacks.append(std::move(callback));
        return std::monostate{};
    }
    // Detach the previous request before cancellation. Its handler can no longer publish.
    auto previous = pending_.take(scope.provider);
    if (previous.requestId)
        client_.cancel(previous.requestId);
    auto started = client_.refresh(scope.provider, authorized, credential, [this, provider = scope.provider, path](
                                   core::Result<QList<ListedModel>> result) {
        finished(provider, path, std::move(result));
    });
    core::Result<void> result = std::monostate{};
    if (const auto *failure = std::get_if<Error>(&started))
        result = *failure;
    else
        pending_.insert(scope.provider, {path, std::get<quint64>(started), {std::move(callback)}});
    for (const auto &waiting : previous.callbacks)
        waiting(cacheError(ErrorCode::Cancelled, "Model list refresh superseded"));
    return result;
}

bool CatalogCache::refreshing(const CatalogScope &scope) const
{
    const auto active = pending_.constFind(scope.provider);
    return active != pending_.cend() && active->path == pathFor(scope);
}

void CatalogCache::finished(const QString &provider, const QString &path, core::Result<QList<ListedModel>> result)
{
    const auto active = pending_.constFind(provider);
    if (active == pending_.cend() || active->path != path)
        return;
    auto completed = pending_.take(provider);
    core::Result<CatalogSnapshot> outcome;
    if (const auto *error = std::get_if<Error>(&result)) {
        failed_.insert(path);
        outcome = *error;
    } else {
        CatalogSnapshot snapshot{std::get<QList<ListedModel>>(std::move(result)), clock_()};
        const auto saved = persist(path, snapshot);
        if (const auto *error = std::get_if<Error>(&saved)) {
            failed_.insert(path);
            outcome = *error;
        } else {
            failed_.remove(path);
            outcome = std::move(snapshot);
        }
    }
    for (const auto &callback : completed.callbacks)
        callback(outcome);
}

void CatalogCache::cancel(const QString &provider)
{
    if (!pending_.contains(provider))
        return;
    auto previous = pending_.take(provider);
    client_.cancel(previous.requestId);
    for (const auto &callback : previous.callbacks)
        callback(cacheError(ErrorCode::Cancelled, "Model list refresh cancelled"));
}

core::Result<void> CatalogCache::revoke(const CatalogScope &scope)
{
    const auto path = pathFor(scope);
    if (path.isEmpty())
        return cacheError(ErrorCode::Invalid, "Invalid model catalog cache identity");
    const bool refreshActive = pending_.value(scope.provider).path == path;
    failed_.remove(path);
    core::Result<void> result = std::monostate{};
    if (QFileInfo::exists(path) && !QFile::remove(path))
        result = cacheError(ErrorCode::Unavailable, "Cannot clear model catalog cache");
    if (refreshActive)
        cancel(scope.provider);
    return result;
}
} // namespace mw::model
