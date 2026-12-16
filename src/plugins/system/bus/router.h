#pragma once
#include "core/clock.h"
#include "core/json_value.h"

#include <QMap>
#include <QSet>

namespace mw::bus {
struct Binding {
    QString service;
    QString target;
    bool operator==(const Binding &other) const { return service == other.service && target == other.target; }
};
struct Route {
    QString scope;
    QSet<QString> provide;
    QMap<QString, Binding> bind;
    QSet<QString> publish;
    QSet<QString> subscribe;
    bool operator==(const Route &other) const
    {
        return scope == other.scope && provide == other.provide && bind == other.bind &&
            publish == other.publish && subscribe == other.subscribe;
    }
};
struct CatalogChange {
    QStringList closed;
    QStringList bindingsChanged;
};

class Router {
public:
    explicit Router(const core::Clock &clock) : clock_(clock) {}

    core::Result<void> boot(const core::JsonValue &message);
    core::Result<CatalogChange> install(const core::JsonValue &message);
    core::Result<void> admit(const core::JsonValue &message);
    core::Result<QString> authenticate(const core::JsonValue &message);
    core::Result<void> ready(const QString &instance, const core::JsonValue &message);
    void revoke(const QString &instance);
    bool activate(const QString &epoch);
    bool active() const { return active_; }
    QString slot(const QString &instance) const;
    Route route(const QString &instance) const;
    QString provider(const QString &slot) const;
    quint64 revision() const { return revision_; }
    QStringList available(const QString &instance) const;

private:
    struct Admission {
        QString slot;
        QByteArray tokenDigest;
        core::Clock::TimePoint expires;
        bool consumed = false;
        bool ready = false;
    };

    const core::Clock &clock_;
    QString run_;
    QString epoch_;
    QSet<QString> features_;
    QMap<QString, Route> routes_;
    QMap<QString, Admission> admissions_;
    QSet<QByteArray> issued_;
    quint64 revision_ = 0;
    bool installed_ = false;
    bool active_ = false;
};
} // namespace mw::bus
