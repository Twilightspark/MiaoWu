#pragma once

#include "core/error.h"
#include <QJsonObject>

namespace mw::code {
struct Workspace {
    QString state, project, output, git;
    core::Result<QJsonObject> run(const QString &method,const QJsonObject &request) const;
};
bool validDirectory(const QString &path);
}
