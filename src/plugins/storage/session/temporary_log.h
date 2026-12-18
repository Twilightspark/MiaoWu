#pragma once

#include "session_log.h"
#include <QTimer>

namespace mw::storage::session {
class TemporaryLog {
public:
    explicit TemporaryLog(QString ignored);
    core::Result<void> open();
    void close();
    core::Result<QString> append(const QString &scope,const AppendInput &input);
    core::Result<core::JsonValue> lookup(const QString &scope,const QString &session,const QString &operation);
    core::Result<core::JsonValue> list(const QString &scope,const QString &session,const QString &after,int limit);
private:
    struct Event {
        AppendInput input;
        QString seq;
        int bytes=0;
        core::JsonValue view() const;
    };
    QMap<QString,QVector<Event>> sessions_;
    QTimer idle_;
    int bytes_=0, events_=0;
    bool open_=false;
    void discard();
    void touch();
};
}
