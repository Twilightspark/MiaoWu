#pragma once

#include <QJsonObject>
#include <QProcess>

namespace mw::workbench {

class ProviderChat final {
public:
    ProviderChat();
    ~ProviderChat();
    bool available() const;
    bool running() const;
    QProcess &process() { return process_; }
    bool start(const QJsonObject &route, const QByteArray &key, const QString &stateDirectory);

private:
    void clearConnection();
    QString connection_;
    QString profileName_;
    QProcess process_;
};

}
