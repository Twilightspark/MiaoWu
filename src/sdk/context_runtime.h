#pragma once

#include "sdk/context.h"

#include <QObject>
#include <QMap>
#include <QTimer>
#include <optional>
#include <set>
#include <vector>

namespace mw::sdk::detail {
class ContextRuntime;

struct Resource {
    quint64 id = 0;
    bool active = true;
    std::function<void()> cleanup;
    void release() noexcept;
};

struct Scope {
    enum class State { Active, Closing, Disposed };
    State state = State::Active;
    Limits limits;
    std::weak_ptr<ContextRuntime> runtime;
    std::vector<std::weak_ptr<Scope>> children;
    std::map<quint64, std::shared_ptr<Resource>> resources;
    void dispose() noexcept;
};

class ContextRuntime : public QObject, public std::enable_shared_from_this<ContextRuntime> {
public:
    ContextHandle root(const Limits &limits);
    void setBindings(QSet<QString> available);
    void disconnect();
    QSet<QString> registeredServices() const;
    QSet<QString> subscriptionTopics() const;
    bool receiveRpc(const core::JsonValue &message);
    std::function<bool(const core::JsonValue &)> sendRpc;
    void endRpc();
    void syncSubscriptions(bool refresh = false);
    QSet<QString> features;
    bool busyRpc() const { return !outgoing_.isEmpty() || !incoming_.isEmpty(); }
    bool draining = false;

private:
    friend class ::mw::sdk::Context;
    struct Watch {
        QString alias;
        BindingHandler callback;
        std::weak_ptr<Resource> resource;
        std::optional<bool> lastDelivered;
    };
    void notify(quint64 id, bool available);
    void scheduleSubscriptions();

    void finishRpc(const QString &id, core::Result<core::JsonValue> result, bool cancel);
    bool queueDelivery(const core::JsonValue &, std::function<void()>);
    QSet<QString> remoteTopics_;
    qsizetype queuedDeliveryBytes_ = 0;
    int queuedDeliveries_ = 0;
    struct Outgoing {
        ReplyHandler callback;
        QTimer *timer;
        std::weak_ptr<Resource> resource;
        ChunkHandler chunk;
        quint64 sequence = 0;
        bool exhausted = false;
    };
    struct Incoming {
        std::shared_ptr<bool> cancelled;
        QTimer *timer;
        quint64 sequence = 0;
        bool exhausted = false;
    };
    QMap<QString, Outgoing> outgoing_;
    QMap<QString, Incoming> incoming_;
    quint64 nextRpc_ = 0;
    quint64 next_ = 0;
    quint64 generation_ = 0;
    QSet<QString> available_;
    std::map<std::pair<QString,QString>, Handler> methods_;
    std::set<std::pair<QString,QString>> streamMethods_;
    QMap<QString, QMap<quint64, EventHandler>> subscriptions_;
    QMap<quint64, Watch> watchers_;
    QMap<quint64,std::function<void()>> disconnectObservers_;
    QSet<QString> lastSubscriptionTopics_;
    bool subscriptionsQueued_ = false;

public:
    // A09 接入总线时使用去重后的订阅意图。
    std::function<void(const QSet<QString> &)> subscriptionsChanged;
};
} // namespace mw::sdk::detail
