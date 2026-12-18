#pragma once

#include "catalog.h"
#include <QMap>

namespace mw::workbench {
struct Options {
    QString config, registry, state, workspace, project, owner, coordinator, initialIndex;
    QSet<QString> permissions, topics;
    QMap<QString,QString> bindings;
    Catalog catalog;
    bool profileStartup=false;
    static core::Result<Options> read(const QString &config,const QString &runtimeState={},
        const QString &runtimeRegistry={},const QString &runtimeIndex={});
    Access declared() const;
};
}
