#pragma once

#include "core/error.h"
#include <QJsonObject>
#include <QMap>
#include <QSet>

namespace mw::team {
struct ConversationAccess {
    QString role;
    bool root=false;
    QMap<QString,QString> resources;
    QMap<QString,QMap<QString,QString>> recipients;
    QSet<QString> historical;
};

class Conversation {
public:
    explicit Conversation(QString state={});
    core::Result<QJsonObject> open(const QString &task,const QString &question,const QJsonObject &limits);
    core::Result<QJsonObject> run(const QString &method,const ConversationAccess &actor,
                                  const QJsonObject &request);
    core::Result<int> modelUse();
    bool active() const;
    int modelRemaining() const;
    int elapsedLimitMs() const;
private:
    QString state_,path_;
    QJsonObject data_;
    bool save(const QJsonObject &next);
};
}
