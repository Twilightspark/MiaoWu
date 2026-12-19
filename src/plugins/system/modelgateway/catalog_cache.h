#pragma once

#include "plugins/system/modelgateway/model_catalog.h"
#include <QSet>
#include <optional>

namespace mw::model {

struct CatalogScope {
    QString provider;
    QString region;
    QString credentialRevision;
};

struct CatalogSnapshot {
    QList<ListedModel> models;
    qint64 fetchedAtMs;
    bool refreshFailed = false;

    bool isStale(qint64 nowMs, qint64 maxAgeMs) const;
};

struct CatalogChoice {
    enum class Origin { Account, Builtin, PreviousSelection };
    QString id;
    QString name;
    QString protocol;
    Origin origin;
    bool selectable;
    bool removed;
};

// Built-in entries carry the reviewed protocol. Account-only entries need a separate route review.
QList<CatalogChoice> mergeCatalog(const QList<CatalogChoice> &builtin,
                                  const std::optional<CatalogSnapshot> &snapshot,
                                  const QString &selectedId, const QString &selectedProtocol);

class CatalogCache final {
public:
    using Completion = std::function<void(core::Result<CatalogSnapshot>)>;
    using Clock = std::function<qint64()>;

    CatalogCache(ModelCatalogClient &client, QString directory, Clock clock = {});
    ~CatalogCache();
    CatalogCache(const CatalogCache &) = delete;
    CatalogCache &operator=(const CatalogCache &) = delete;

    core::Result<std::optional<CatalogSnapshot>> restore(const CatalogScope &scope) const;
    bool refreshing(const CatalogScope &scope) const;
    core::Result<void> refresh(const CatalogScope &scope, bool authorized, const QByteArray &credential,
                               Completion complete);
    void cancel(const QString &provider);
    core::Result<void> revoke(const CatalogScope &scope);

private:
    struct Refresh {
        QString path;
        quint64 requestId = 0;
        QList<Completion> callbacks;
    };

    QString pathFor(const CatalogScope &scope) const;
    core::Result<void> persist(const QString &path, const CatalogSnapshot &snapshot) const;
    void finished(const QString &provider, const QString &path, core::Result<QList<ListedModel>> result);

    ModelCatalogClient &client_;
    QString directory_;
    Clock clock_;
    QHash<QString, Refresh> pending_;
    QSet<QString> failed_;
};

} // namespace mw::model
