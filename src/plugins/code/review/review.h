#pragma once

#include "../workspace.h"
#include <functional>

namespace mw::code {
struct Review {
    Workspace workspace;
    QString runs, ledger, toolchain, branch;
    core::Result<QJsonObject> run(const QString &method, const QJsonObject &request,
        const QString &approved={}, const std::function<bool()> &interrupt={}) const;
    bool ready() const;
};
}
