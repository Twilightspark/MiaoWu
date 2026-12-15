#pragma once

#include "core/error.h"

#include <QLocalServer>

namespace mw::platform {
class LocalEndpoint {
public:
    core::Result<QString> listen();
    core::Result<QString> listen(const QString &name);
    static QString uniqueName();
    QLocalServer &server() { return server_; }

private:
    QLocalServer server_;
};
} // namespace mw::platform
