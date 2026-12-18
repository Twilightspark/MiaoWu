#pragma once

#include <QDir>
#include <QJsonObject>
#include <QStringList>
#include <optional>

namespace mw::headless {

bool requestId(const QString &value);
bool workspaceId(const QString &value);
int exitCode(const QString &phase);

class Mailbox {
public:
    explicit Mailbox(QString directory);
    bool valid() const;
    bool initialize();
    QStringList pending() const;
    std::optional<QJsonObject> request(const QString &id) const;
    bool enqueue(const QJsonObject &request);
    std::optional<QJsonObject> latest(const QString &id,bool &valid) const;
    std::optional<QJsonObject> append(const QString &id,const QString &task,const QString &phase,
                                      const QString &reason,const QJsonObject &details={});
    bool writeControl(const QString &name,const QJsonObject &record);
    QJsonObject readControl(const QString &name) const;
    const QDir &directory() const {return directory_;}

private:
    QDir directory_;
    QByteArray key() const;
};

}
