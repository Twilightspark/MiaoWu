#include "observe.h"
#include <QJsonObject>

#ifdef Q_OS_WIN
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#endif

namespace mw::desktop {
#ifdef Q_OS_WIN
namespace {
QRect rectangle(const RECT &r)
{
    return {int(r.left),int(r.top),int(r.right-r.left),int(r.bottom-r.top)};
}

QRect clientRectangle(HWND window)
{
    RECT bounds{};
    POINT origin{};
    if (!GetClientRect(window,&bounds) || !ClientToScreen(window,&origin))
        return {};
    return QRect(int(origin.x),int(origin.y),int(bounds.right),int(bounds.bottom));
}

int dpiFor(HWND window)
{
    using GetDpi=UINT (WINAPI *)(HWND);
    const auto fn=reinterpret_cast<GetDpi>(GetProcAddress(GetModuleHandleW(L"user32.dll"),"GetDpiForWindow"));
    if (fn)
        return int(fn(window));
    const auto dc=GetDC(window);
    const auto dpi=dc ? GetDeviceCaps(dc,LOGPIXELSX) : 0;
    if (dc) ReleaseDC(window,dc);
    return dpi;
}

struct Controls {
    QRect origin;
    QJsonArray summary;
    QRect requested;
    bool inspectCapture=false;
    bool known=true;
    bool obscured=false;
};

BOOL CALLBACK controls(HWND entry,LPARAM opaque)
{
    auto &out=*reinterpret_cast<Controls *>(opaque);
    if (!IsWindowVisible(entry))
        return TRUE;
    if (out.summary.size()>=64) {
        out.known=false;
        return FALSE;
    }
    wchar_t chars[64]={};
    RECT bounds{};
    if (!GetClassNameW(entry,chars,int(sizeof(chars)/sizeof(wchar_t))) || !GetWindowRect(entry,&bounds)) {
        out.known=false;
        return FALSE;
    }
    const auto kind=QString::fromWCharArray(chars).toLower();
    const bool password=kind=="edit" && (GetWindowLongPtrW(entry,GWL_STYLE)&ES_PASSWORD);
    const auto area=rectangle(bounds);
    const bool recognized=kind=="edit" || kind=="static" || kind=="button";
    const auto local=area.translated(-out.origin.topLeft());
    out.summary.append(QJsonObject{{"role",password ? "password" : recognized ? kind : "opaque"},
                                   {"sensitive",password || !recognized},{"enabled",IsWindowEnabled(entry)!=FALSE},
                                   {"x",local.x()},{"y",local.y()},{"width",local.width()},{"height",local.height()}});
    if (out.inspectCapture && area.intersects(out.requested) && (password || !recognized))
        out.obscured=true;
    return TRUE;
}

bool visibleAndInside(const WindowIdentity &id,const QRect &local,QRect &absolute)
{
    const auto current=identifyWindow(id.window);
    const auto native=reinterpret_cast<HWND>(id.window);
    if (!current || !(*current==id) || GetForegroundWindow()!=native || dpiFor(native)!=96 ||
        local.isEmpty() || local.width()>512 || local.height()>512)
        return false;
    const auto client=clientRectangle(native);
    if (!QRect(QPoint(),client.size()).contains(local))
        return false;
    absolute=local.translated(client.topLeft());
    auto rect=RECT{absolute.left(),absolute.top(),absolute.right()+1,absolute.bottom()+1};
    const auto monitor=MonitorFromRect(&rect,MONITOR_DEFAULTTONULL);
    MONITORINFO info{};
    info.cbSize=sizeof(info);
    if (!monitor || !GetMonitorInfoW(monitor,&info) || !rectangle(info.rcMonitor).contains(absolute))
        return false;
    for (auto above=GetWindow(native,GW_HWNDPREV);above;above=GetWindow(above,GW_HWNDPREV)) {
        RECT bounds{};
        if (IsWindowVisible(above) && !IsIconic(above) &&
            (!GetWindowRect(above,&bounds) || rectangle(bounds).intersects(absolute)))
            return false;
    }
    wchar_t windowClass[64]={};
    if (!GetClassNameW(native,windowClass,int(sizeof(windowClass)/sizeof(wchar_t))) ||
        QString::fromWCharArray(windowClass)!=QStringLiteral("MiaoWuSyntheticEditor"))
        return false;
    Controls summary{client,{},absolute,true};
    EnumChildWindows(native,controls,reinterpret_cast<LPARAM>(&summary));
    return summary.known && !summary.obscured && !summary.summary.isEmpty();
}
}
#endif

std::optional<Snapshot> observeControls(const WindowIdentity &id)
{
#ifdef Q_OS_WIN
    const auto current=identifyWindow(id.window);
    if (!current || !(*current==id))
        return {};
    const auto native=reinterpret_cast<HWND>(id.window);
    const auto client=clientRectangle(native);
    const auto dpi=dpiFor(native);
    if (client.isEmpty() || !dpi)
        return {};
    Controls summary{client,{},{}};
    EnumChildWindows(native,controls,reinterpret_cast<LPARAM>(&summary));
    const auto checked=identifyWindow(id.window);
    if (!summary.known || !checked || !(*checked==id) || clientRectangle(native)!=client)
        return {};
    return Snapshot{summary.summary,client,dpi};
#else
    Q_UNUSED(id)
    return {};
#endif
}

std::optional<QImage> captureRegion(const WindowIdentity &id,const QRect &local)
{
#ifdef Q_OS_WIN
    QRect absolute;
    if (!visibleAndInside(id,local,absolute))
        return {};
    const auto screen=GetDC(nullptr);
    if (!screen)
        return {};
    const auto memory=CreateCompatibleDC(screen);
    BITMAPINFO bitmap{};
    bitmap.bmiHeader.biSize=sizeof(bitmap.bmiHeader);
    bitmap.bmiHeader.biWidth=absolute.width();
    bitmap.bmiHeader.biHeight=-absolute.height();
    bitmap.bmiHeader.biPlanes=1;
    bitmap.bmiHeader.biBitCount=32;
    bitmap.bmiHeader.biCompression=BI_RGB;
    void *pixels=nullptr;
    const auto surface=CreateDIBSection(screen,&bitmap,DIB_RGB_COLORS,&pixels,nullptr,0);
    QImage copy;
    if (memory && surface && pixels) {
        const auto previous=SelectObject(memory,surface);
        if (previous && previous!=HGDI_ERROR &&
            BitBlt(memory,0,0,absolute.width(),absolute.height(),screen,absolute.x(),absolute.y(),SRCCOPY)) {
            GdiFlush();
            copy=QImage(static_cast<const uchar *>(pixels),absolute.width(),absolute.height(),QImage::Format_RGB32).copy();
            SelectObject(memory,previous);
        } else if (previous && previous!=HGDI_ERROR) {
            SelectObject(memory,previous);
        }
    }
    if (surface) DeleteObject(surface);
    if (memory) DeleteDC(memory);
    ReleaseDC(nullptr,screen);
    QRect after;
    if (copy.isNull() || !visibleAndInside(id,local,after) || absolute!=after)
        return {};
    return copy;
#else
    Q_UNUSED(id)
    Q_UNUSED(local)
    return {};
#endif
}
}
