#pragma once

#include "core/error.h"
#include <QJsonObject>
#include <functional>

namespace mw::backup {
struct Bundle {
    QString legacyExecutable;
    core::Result<QJsonObject> backup(const QString &kind,const QString &scope,const QString &profile,
        const QJsonObject &selection,const QString &output) const;
    core::Result<QJsonObject> restore(const QString &kind,const QString &scope,const QString &input,
        const QJsonObject &deployment,const QString &destination,bool publish,bool allowDisabled,
        qint64 budget=0,const std::function<bool()> &interrupted={}) const;
};
}
