#pragma once

#include "core/error.h"

#include <QByteArray>
#include <QMap>
#include <QSet>
#include <QStringList>

namespace mw::kernel {
enum class Platform { Windows, Linux };
enum class Role { Bus, Host, View, Service };
enum class Activation { Startup, View, Manual, Demand };
enum class ScopeKind { System, User, Workspace };

struct Grants {
    QSet<QString> call;
    QSet<QString> provide;
    QSet<QString> publish;
    QSet<QString> subscribe;
};

struct VerifiedPackage {
    QString plugin;
    QString version;
    Platform platform;
    QByteArray manifest;
    Grants ceiling;
};

struct Need {
    QString service;
    bool required;
    QSet<QString> features;
};

struct Manifest {
    QString plugin;
    QString version;
    QString entry;
    Role role;
    Activation activation;
    int idleMs;
    QSet<int> wire;
    QSet<QString> features;
    QSet<QString> provides;
    QMap<QString, Need> needs;
    QSet<QString> publish;
    QSet<QString> subscribe;
};

struct Scope {
    ScopeKind kind;
    QString parent;
};

struct Slot {
    QString plugin;
    QString version;
    QString scope;
    int priority;
    bool share;
    QMap<QString, QString> bindings;
};

class Catalog {
public:
    using Key = QPair<QString, QString>;

    // 文件校验和安装索引是上游的信任边界。这里只消费已验证的清单字节。
    static core::Result<Catalog> load(const QByteArray &lock, const QList<VerifiedPackage> &packages,
                                      Platform platform);
    quint64 generation() const { return generation_; }
    const Manifest &bus() const { return bus_; }
    const QMap<QString, Scope> &scopes() const { return scopes_; }
    const QMap<QString, Slot> &deployment() const { return deployment_; }
    const Manifest *manifest(const Slot &slot) const;
    const Grants *ceiling(const Slot &slot) const;
    const QMap<Key, core::Error> &rejectedPackages() const { return rejected_; }

private:
    Catalog() = default;

    quint64 generation_ = 0;
    Manifest bus_{};
    QMap<QString, Scope> scopes_;
    QMap<QString, Slot> deployment_;
    QMap<Key, Manifest> manifests_;
    QMap<Key, Grants> ceilings_;
    QMap<Key, core::Error> rejected_;
};
} // namespace mw::kernel
