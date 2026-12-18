#include "../window_backdrop.h"

#include <QGuiApplication>
#include <QWindow>

#ifdef MW_HAVE_XCB_BACKDROP
#include <xcb/xcb.h>

#include <algorithm>
#include <cstdlib>
#include <memory>
#endif

namespace mw::platform {

#ifdef MW_HAVE_XCB_BACKDROP
namespace {

template<typename T>
using Reply = std::unique_ptr<T, decltype(&std::free)>;

xcb_atom_t findAtom(xcb_connection_t *connection, const QByteArray &name)
{
    const auto request = xcb_intern_atom(connection, true, name.size(), name.constData());
    const Reply<xcb_intern_atom_reply_t> reply(xcb_intern_atom_reply(connection, request, nullptr), &std::free);
    return reply ? reply->atom : xcb_atom_t(XCB_ATOM_NONE);
}

bool supportsBlur(xcb_connection_t *connection, xcb_window_t window, xcb_atom_t blur)
{
    const auto request = xcb_get_geometry(connection, window);
    const Reply<xcb_get_geometry_reply_t> geometry(xcb_get_geometry_reply(connection, request, nullptr), &std::free);
    if (!geometry || geometry->depth != 32)
        return false;

    int screen = 0;
    auto roots = xcb_setup_roots_iterator(xcb_get_setup(connection));
    for (; roots.rem && roots.data->root != geometry->root; xcb_screen_next(&roots))
        ++screen;
    if (!roots.rem)
        return false;
    const auto selection = findAtom(connection, QByteArrayLiteral("_NET_WM_CM_S") + QByteArray::number(screen));
    if (!selection)
        return false;
    const auto ownerRequest = xcb_get_selection_owner(connection, selection);
    const Reply<xcb_get_selection_owner_reply_t> owner(
        xcb_get_selection_owner_reply(connection, ownerRequest, nullptr), &std::free);
    if (!owner || !owner->owner)
        return false;

    const auto propertiesRequest = xcb_list_properties(connection, geometry->root);
    const Reply<xcb_list_properties_reply_t> properties(
        xcb_list_properties_reply(connection, propertiesRequest, nullptr), &std::free);
    if (!properties || !properties->atoms_len)
        return false;
    const auto atoms = xcb_list_properties_atoms(properties.get());
    return std::find(atoms, atoms + properties->atoms_len, blur) != atoms + properties->atoms_len;
}

}
#endif

WindowBackdrop updateWindowBackdrop(QWindow &window, bool requested, WindowBackdrop previous)
{
#ifdef MW_HAVE_XCB_BACKDROP
    if (QGuiApplication::platformName() != QStringLiteral("xcb"))
        return WindowBackdrop::None;
    const std::unique_ptr<xcb_connection_t, decltype(&xcb_disconnect)> connection(
        xcb_connect(nullptr, nullptr), &xcb_disconnect);
    auto *xcb = connection.get();
    if (!xcb || xcb_connection_has_error(xcb))
        return WindowBackdrop::None;
    const auto blur = findAtom(xcb, QByteArrayLiteral("_KDE_NET_WM_BLUR_BEHIND_REGION"));
    if (!blur)
        return WindowBackdrop::None;
    const auto xid = xcb_window_t(window.winId());
    if (!requested || !supportsBlur(xcb, xid, blur)) {
        if (previous == WindowBackdrop::CompositorBlur) {
            const auto change = xcb_delete_property_checked(xcb, xid, blur);
            const Reply<xcb_generic_error_t> error(xcb_request_check(xcb, change), &std::free);
        }
        return WindowBackdrop::None;
    }
    if (previous == WindowBackdrop::CompositorBlur)
        return previous;
    // A zero-length region requests blur for the entire window surface.
    const auto change = xcb_change_property_checked(xcb, XCB_PROP_MODE_REPLACE,
        xid, blur, XCB_ATOM_CARDINAL, 32, 0, nullptr);
    const Reply<xcb_generic_error_t> error(xcb_request_check(xcb, change), &std::free);
    if (!error)
        return WindowBackdrop::CompositorBlur;
#else
    Q_UNUSED(window)
    Q_UNUSED(requested)
    Q_UNUSED(previous)
#endif
    return WindowBackdrop::None;
}

}
