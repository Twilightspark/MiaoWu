#pragma once

#include "kernel/catalog.h"

#include <optional>

namespace mw::kernel {
struct ScopeGrants {
    QSet<QString> callServices;
    QSet<QString> provide;
    QSet<QString> publish;
    QSet<QString> subscribe;
};

struct Policy {
    QMap<QString, Grants> bySlot;
    QMap<QString, ScopeGrants> byScope;
    QSet<QString> disabled;
    QSet<QString> enabledManual;
};

struct Binding {
    QString service;
    QString target;
    QStringList candidates;
    std::optional<core::ErrorCode> error;
    bool required = false;
};

struct ResolvedSlot {
    QString scope;
    std::optional<core::ErrorCode> error;
    QSet<QString> provide;
    QSet<QString> publish;
    QSet<QString> subscribe;
    QMap<QString, Binding> bindings;
    QStringList cycle;
};

class Resolver {
public:
    static QMap<QString, ResolvedSlot> resolve(const Catalog &catalog, const Policy &policy);
};
} // namespace mw::kernel
