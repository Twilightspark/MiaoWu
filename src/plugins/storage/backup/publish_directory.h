#pragma once

#include "core/error.h"

namespace mw::backup {
core::Result<void> publishDirectory(const QString &source,const QString &target);
}
