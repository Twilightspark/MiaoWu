#pragma once

#include "catalog.h"

namespace mw::workbench {
struct Preferences {
    QString state, workspace;
    const Catalog &catalog;
    Access access;
    core::Result<void> bind(bool profileStartup=false) const;
    core::Result<QJsonObject> show() const;
    core::Result<QJsonObject> plan(const QJsonObject &request) const;
    core::Result<QJsonObject> apply(const QJsonObject &request,const QString &approval) const;
};

struct Recent {
    QString registry, state;
    core::Result<QJsonObject> show() const;
    core::Result<QJsonObject> select(const QString &directory) const;
};
}
