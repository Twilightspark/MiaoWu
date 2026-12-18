#pragma once

#include "core/error.h"
#include "conversation.h"
#include <QDeadlineTimer>
#include <QJsonObject>
#include <QMap>
#include <QSet>
#include <optional>
#include <utility>

namespace mw::team {
struct Grants {
    QSet<QString> models,skills,actions;
    QMap<QString,QString> resources;
    static std::optional<Grants> parse(const QJsonObject &);
    bool includes(const Grants &) const;
    QJsonObject view() const;
};

class Policy {
public:
    Policy(QString coordinator,QString reader,QSet<QString> workers,Grants ceiling,QString state={})
        : coordinator_(std::move(coordinator)), reader_(std::move(reader)), workers_(std::move(workers)), ceiling_(std::move(ceiling)), state_(std::move(state)) {}
    core::Result<QJsonObject> invoke(const QString &caller,const QString &method,const QJsonObject &);
    bool valid(const QString &caller,const QJsonObject &proof) const;
    void clear();
private:
    struct Role {
        QString id,parent,actor,lease,model,description;
        Grants grant;
        bool revoked=false;
        QString predecessor;
    };
    struct Read {
        QString caller,resource,revision;
        QJsonObject proof;
    };
    struct Task {
        QString id,root,question;
        QDeadlineTimer deadline;
        int version=1;
        Conversation conversation;
        QMap<QString,Role> roles;
        QMap<QString,Read> pending;
        QMap<QString,QSet<QString>> links;
        bool stopped=false;
    };
    QString coordinator_,reader_;
    QSet<QString> workers_;
    Grants ceiling_;
    QString state_;
    QMap<QString,Task> tasks_;
    const Role *authorize(const Task &,const QString &,const QJsonObject &) const;
    void sweep();
};
}
