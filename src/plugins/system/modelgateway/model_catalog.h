#pragma once

#include "core/error.h"
#include <QHash>
#include <QList>
#include <QNetworkAccessManager>
#include <QUrl>
#include <functional>
#include <memory>

namespace mw::model {

struct ListedModel {
    QString id;
    QString name;
    QString type;
};

// A trusted caller supplies the provider's current authorization and resolved credential.
// All methods and completions run on the owning Qt thread.
class ModelCatalogClient final : public QObject {
public:
    using Completion = std::function<void(core::Result<QList<ListedModel>>)>;

    explicit ModelCatalogClient(std::unique_ptr<QNetworkAccessManager> network = {});
    ~ModelCatalogClient() override;

    core::Result<quint64> refresh(const QString &provider, bool authorized, const QByteArray &credential,
                                 Completion complete, int timeoutMs = 15000);
    QUrl endpointFor(const QString &provider) const;
    void cancel(quint64 requestId);

private:
    struct Source {
        QUrl endpoint;
        bool account;
    };
    struct Pending;

    static QHash<QString, Source> loadSources();
    bool read(quint64 requestId);
    void finished(quint64 requestId);
    void complete(quint64 requestId, core::Result<QList<ListedModel>> result);

    std::unique_ptr<QNetworkAccessManager> network_;
    QHash<QString, Source> sources_;
    QHash<quint64, std::shared_ptr<Pending>> pending_;
    quint64 nextId_ = 0;
};

} // namespace mw::model
