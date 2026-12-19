#pragma once

#include "plugins/system/modelgateway/catalog_cache.h"

#include <QHash>
#include <QJsonObject>
#include <QString>
#include <QVector>

namespace mw::workbench {

struct WelcomeModel {
    QString id;
    QString endpoint;
    QString protocol;
    int maxOutput;
    int timeoutMs;
    int idleMs;
};

struct WelcomeProvider {
    QString id;
    QString name;
    QString revision;
    QString status;
    QVector<WelcomeModel> models;

    bool configuredPreset() const { return !models.isEmpty(); }
};

const QVector<WelcomeProvider> &welcomeProviders();

class WelcomeSetup final {
public:
    explicit WelcomeSetup(QString directory, std::unique_ptr<QNetworkAccessManager> network = {});
    QString defaultWorkspace() const { return directory_; }
    bool completed() const;
    QString savedWorkspace() const;
    QString savedProvider() const;
    QJsonObject activeChatRoute() const;
    QJsonObject providerConfiguration(const QString &providerId) const;
    QByteArray credential(const QString &providerId) const;
    mw::model::ModelCatalogClient &catalog() const { return catalog_; }
    mw::model::CatalogCache &catalogCache() const { return cache_; }
    void refreshModelLists() const;
    void refreshSavedModelList(const QString &providerId) const;
    static QString validateWorkspace(const QString &path, bool mustBeEmpty);
    QString save(const QString &workspace, const QString &providerId, const QString &key,
                 const QString &modelId = {}, const QString &authorizedListEndpoint = {}, bool editing = false) const;

private:
    QString directory_;
    mutable mw::model::ModelCatalogClient catalog_;
    mutable mw::model::CatalogCache cache_;
    mutable QHash<QString, QByteArray> sessionKeys_;
};

}
