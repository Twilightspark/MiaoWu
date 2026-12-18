#pragma once

#include "core/error.h"
#include <QByteArray>
#include <functional>

namespace mw::artifact {
struct ObservedFile {
    QString identity;
    QByteArray bytes;
};

bool validName(const QString &name);
QString directoryIdentity(const QString &directory);
core::Result<ObservedFile> inspect(const QString &directory, const QString &name, int maximum=8*1024*1024);
core::Result<void> publish(const QString &directory, const QString &expectedParent,
                           const QString &name, const QByteArray &bytes,
                           const std::function<bool(const QString &identity)> &intent, int maximum=8*1024*1024);
}
