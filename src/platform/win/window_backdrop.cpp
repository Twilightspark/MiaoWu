#include "../window_backdrop.h"

#include <QGuiApplication>
#include <QOperatingSystemVersion>
#include <QSettings>
#include <QWindow>

#include <windows.h>
#include <dwmapi.h>

namespace mw::platform {
namespace {

constexpr DWORD systemBackdropAttribute = 38;
constexpr DWORD cornerPreferenceAttribute = 33;
constexpr int noBackdrop = 1;
constexpr int desktopAcrylic = 3;
constexpr int roundCorners = 2;

struct DwmApi {
    const HMODULE module = LoadLibraryExW(L"dwmapi.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
    const decltype(&DwmIsCompositionEnabled) composition =
        resolve<decltype(&DwmIsCompositionEnabled)>("DwmIsCompositionEnabled");
    const decltype(&DwmSetWindowAttribute) set =
        resolve<decltype(&DwmSetWindowAttribute)>("DwmSetWindowAttribute");
    const decltype(&DwmExtendFrameIntoClientArea) extend =
        resolve<decltype(&DwmExtendFrameIntoClientArea)>("DwmExtendFrameIntoClientArea");

    template<typename Function>
    Function resolve(const char *name) const
    {
        return module ? reinterpret_cast<Function>(GetProcAddress(module, name)) : nullptr;
    }

    ~DwmApi()
    {
        if (module)
            FreeLibrary(module);
    }
};

bool transparencyAllowed()
{
    HIGHCONTRASTW contrast{};
    contrast.cbSize = sizeof(contrast);
    if (!SystemParametersInfoW(SPI_GETHIGHCONTRAST, sizeof(contrast), &contrast, 0)
        || (contrast.dwFlags & HCF_HIGHCONTRASTON))
        return false;
    const QSettings theme(QStringLiteral(
        "HKEY_CURRENT_USER\\Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\Personalize"),
        QSettings::NativeFormat);
    return theme.value(QStringLiteral("EnableTransparency"), true).toBool();
}

}

WindowBackdrop updateWindowBackdrop(QWindow &window, bool requested, WindowBackdrop previous)
{
    if (QGuiApplication::platformName() != QStringLiteral("windows"))
        return WindowBackdrop::None;
    const auto version = QOperatingSystemVersion::current();
    if (version.majorVersion() < 10 || (version.majorVersion() == 10 && version.microVersion() < 22621))
        return WindowBackdrop::None;

    static const DwmApi api;
    if (!api.composition || !api.set || !api.extend)
        return WindowBackdrop::None;
    const auto handle = reinterpret_cast<HWND>(window.winId());
    const auto clear = [&] {
        api.set(handle, systemBackdropAttribute, &noBackdrop, sizeof(noBackdrop));
        const MARGINS margins{};
        api.extend(handle, &margins);
    };
    BOOL composing = FALSE;
    if (!requested || !transparencyAllowed()
        || FAILED(api.composition(&composing)) || !composing) {
        if (previous == WindowBackdrop::SystemAcrylic)
            clear();
        return WindowBackdrop::None;
    }
    if (previous == WindowBackdrop::SystemAcrylic)
        return previous;

    const MARGINS margins{-1, -1, -1, -1};
    api.set(handle, cornerPreferenceAttribute, &roundCorners, sizeof(roundCorners));
    if (SUCCEEDED(api.extend(handle, &margins))
        && SUCCEEDED(api.set(handle, systemBackdropAttribute, &desktopAcrylic, sizeof(desktopAcrylic))))
        return WindowBackdrop::SystemAcrylic;
    clear();
    return WindowBackdrop::None;
}

}
