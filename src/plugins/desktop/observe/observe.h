#pragma once

#include "plugins/desktop/target/target.h"
#include <QImage>
#include <QJsonArray>
#include <QRect>
#include <optional>

namespace mw::desktop {

struct Snapshot {
    QJsonArray controls;
    QRect client;
    int dpi=0;
};

std::optional<Snapshot> observeControls(const WindowIdentity &window);
std::optional<QImage> captureRegion(const WindowIdentity &window,const QRect &local);

}
