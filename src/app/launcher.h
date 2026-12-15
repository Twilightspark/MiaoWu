#pragma once

#include <QStringList>

namespace mw::app {
class Launcher {
public:
    int run(const QStringList &arguments) const;
};
}
