#pragma once

#include "core/error.h"
#include <QJsonObject>
#include <functional>

namespace mw::code::runner {
using Cancellation=std::function<bool()>;
struct Settings {
    QString backendConfig, approvedConfig, sourceRoot, outputRoot;
};
core::Result<QJsonObject> inspect(const Settings &settings);
core::Result<QJsonObject> run(const Settings &settings,const QJsonObject &request,int timeout,
                             const Cancellation &cancelled);
}
