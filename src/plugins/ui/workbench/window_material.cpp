#include "window_material.h"

namespace mw::workbench {

MaterialState WindowMaterial::refresh(bool active, bool allowed, const Backend &backend)
{
    const bool requested = active && allowed;
    if (requested || backdrop_ != platform::WindowBackdrop::None)
        backdrop_ = backend(requested);
    if (!active)
        state_ = MaterialState::InactiveSolid;
    else if (backdrop_ == platform::WindowBackdrop::SystemAcrylic)
        state_ = MaterialState::SystemAcrylic;
    else if (backdrop_ == platform::WindowBackdrop::CompositorBlur)
        state_ = MaterialState::CompositorBlur;
    else
        state_ = MaterialState::ActiveSolid;
    return state_;
}

}
