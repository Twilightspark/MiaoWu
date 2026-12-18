#pragma once

#include "core/error.h"
#include <QJsonObject>

namespace mw::development {
core::Result<QJsonObject> sourceRelease(const QString &directory,const QString &approval,
                                       const QString &method,const QJsonObject &request);
}
