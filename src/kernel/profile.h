#pragma once
#include <QString>

namespace mw::kernel {
int runProfile(const QString &name, const QByteArray &digest, bool check, const QString &onlineHome = {});
}
