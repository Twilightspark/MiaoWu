#pragma once

#include "plugins/desktop/target/target.h"
#include <QString>
#include <optional>

namespace mw::desktop {

enum class ClipboardResult { Applied, Denied, Changed, Unavailable, NeedsReview };

quint32 clipboardVersion();
std::optional<QString> readClipboard(quintptr owner,const WindowIdentity &target,quint32 expected);
ClipboardResult writeClipboard(quintptr owner,const WindowIdentity &target,quint32 expected,const QString &value);

}
