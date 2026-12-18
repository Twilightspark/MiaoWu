#pragma once

class QWindow;

namespace mw::platform {

enum class WindowBackdrop { None, SystemAcrylic, CompositorBlur };

WindowBackdrop updateWindowBackdrop(QWindow &window, bool requested, WindowBackdrop previous);

}
