#pragma once

#include "platform/local_endpoint.h"
#include "plugins/system/bus/router.h"
#include "plugins/system/bus/subscriber_table.h"

#include <QLocalSocket>
#include <memory>
#include <optional>

namespace mw::bus {
class BusHost : public QObject {
public:
    explicit BusHost(const core::Clock &clock);
    bool control(const core::JsonValue &message);
    void closeListener() { endpoint_.server().close(); }

private:
    struct Session;

    void accept();
    void read(QLocalSocket &socket, const std::shared_ptr<Session> &session);
    void receive(QLocalSocket &socket, Session &session, const core::JsonValue &message);
    bool frame(QLocalSocket &socket, const core::JsonValue &message);
    bool bindings(QLocalSocket &socket, const QString &instance);
    void close(const QString &instance);
    bool report(const core::JsonValue &message);

    struct Call {
        QString caller, id, alias, target, service, provider, parent;
        core::JsonValue request;
        core::Clock::TimePoint deadline;
        int depth = 1;
        int queuedBytes = 0;
        quint64 nextChunk = 0;
        bool streamExhausted = false;
    };
    void rpc(QLocalSocket &, Session &, const core::JsonValue &);
    void dispatch(const QString &);
    void finish(QString , QString code, const core::JsonValue *reply = nullptr);
    void send(const QString &, const core::JsonValue &);
    void purge();
    void lost(const QString &);
    void eventOperation(Session &, const QString &, const core::JsonValue &);
    SubscriberTable subscribers_;
    QMap<QString,QSet<QString>> connectionFeatures_;
    QMap<QString,QString> readySlots_;
    const core::Clock &clock_;
    QMap<QString, Call> calls_;
    QStringList order_;
    QMap<QString, QString> wakes_;
    quint64 serial_ = 0;
    QString drain_;
    bool drained_ = false;
    core::Clock::TimePoint drainDeadline_;
    struct Retirement {
        QString from, to, id;
        core::Clock::TimePoint deadline;
        bool notified = false;
    };
    std::optional<Retirement> retirement_;
    Router router_;
    platform::LocalEndpoint endpoint_;
    QMap<QString, QLocalSocket *> connections_;
};
} // namespace mw::bus
