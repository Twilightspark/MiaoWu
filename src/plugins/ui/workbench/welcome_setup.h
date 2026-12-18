#pragma once

#include <QString>
#include <QVector>

namespace mw::workbench {

struct WelcomeProvider {
    QString id;
    QString name;
    QString revision;
    QString model;
    QString endpoint;

    bool configuredPreset() const { return !model.isEmpty(); }
};

const QVector<WelcomeProvider> &welcomeProviders();

class WelcomeSetup final {
public:
    explicit WelcomeSetup(QString directory);
    QString defaultWorkspace() const { return directory_; }
    bool completed() const;
    static QString validateWorkspace(const QString &path, bool mustBeEmpty);
    QString save(const QString &workspace, const QString &providerId, const QString &key) const;

private:
    QString directory_;
};

}
