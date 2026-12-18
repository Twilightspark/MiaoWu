#pragma once

#include "window_backdrop.h"

#include <functional>

namespace mw::workbench {

enum class MaterialState { InactiveSolid, ActiveSolid, SystemAcrylic, CompositorBlur };

class WindowMaterial {
public:
    using Backend = std::function<platform::WindowBackdrop(bool)>;

    MaterialState refresh(bool active, bool allowed, const Backend &backend);
    MaterialState state() const { return state_; }
    platform::WindowBackdrop backdrop() const { return backdrop_; }

private:
    MaterialState state_ = MaterialState::InactiveSolid;
    platform::WindowBackdrop backdrop_ = platform::WindowBackdrop::None;
};

}
