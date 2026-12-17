#pragma once

#include "core/error.h"
#include <QByteArray>

namespace mw::snapshot {
constexpr int byteLimit = 16 * 1024;
bool validPath(const QString &path);
core::Result<QByteArray> readFile(const QString &path);
}
