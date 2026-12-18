#pragma once

#include "core/error.h"
#include <QJsonObject>

namespace mw::development {
core::Result<QJsonObject> publishDraft(const QString &scaffold,const QString &proposal,
                                      const QString &approved,const QString &target);
}
