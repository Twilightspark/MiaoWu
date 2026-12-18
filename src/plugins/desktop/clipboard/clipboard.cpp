#include "clipboard.h"

#ifdef Q_OS_WIN
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#include <algorithm>
#include <cstring>
#endif

namespace mw::desktop {
#ifdef Q_OS_WIN
namespace {
constexpr int limit=4096;
class OpenClipboardGuard {
public:
    explicit OpenClipboardGuard(HWND owner)
        : open_(owner && GetWindowThreadProcessId(owner,&pid_) && pid_==GetCurrentProcessId() && OpenClipboard(owner)) {}
    ~OpenClipboardGuard() {if (open_) CloseClipboard();}
    bool active() const {return open_;}
private:
    DWORD pid_=0;
    bool open_;
};

bool current(const WindowIdentity &target)
{
    const auto id=identifyWindow(target.window);
    return id && *id==target && GetForegroundWindow()==reinterpret_cast<HWND>(target.window);
}
}
#endif

quint32 clipboardVersion()
{
#ifdef Q_OS_WIN
    return onInputDesktop() ? GetClipboardSequenceNumber() : 0;
#else
    return 0;
#endif
}

std::optional<QString> readClipboard(quintptr owner,const WindowIdentity &target,quint32 expected)
{
#ifdef Q_OS_WIN
    if (!expected || !current(target))
        return {};
    OpenClipboardGuard open(reinterpret_cast<HWND>(owner));
    if (!open.active() || GetClipboardSequenceNumber()!=expected || !current(target))
        return {};
    const auto memory=GetClipboardData(CF_UNICODETEXT);
    if (!memory)
        return {};
    const auto length=std::min<std::size_t>(GlobalSize(memory)/sizeof(wchar_t),limit+1);
    const auto *value=static_cast<const wchar_t *>(GlobalLock(memory));
    if (!value)
        return {};
    const auto *end=std::find(value,value+length,L'\0');
    const auto text=end!=value+length ? std::optional<QString>(QString::fromWCharArray(value,int(end-value))) : std::nullopt;
    GlobalUnlock(memory);
    return GetClipboardSequenceNumber()==expected && current(target) ? text : std::nullopt;
#else
    Q_UNUSED(owner)
    Q_UNUSED(target)
    Q_UNUSED(expected)
    return {};
#endif
}

ClipboardResult writeClipboard(quintptr owner,const WindowIdentity &target,quint32 expected,const QString &value)
{
#ifdef Q_OS_WIN
    if (!expected || value.isEmpty() || value.size()>limit || value.contains(QChar::Null) || !current(target))
        return ClipboardResult::Denied;
    const auto size=std::size_t(value.size()+1)*sizeof(wchar_t);
    auto memory=GlobalAlloc(GMEM_MOVEABLE,size);
    if (!memory)
        return ClipboardResult::Unavailable;
    auto *out=GlobalLock(memory);
    if (!out) {
        GlobalFree(memory);
        return ClipboardResult::Unavailable;
    }
    std::memcpy(out,value.utf16(),size);
    GlobalUnlock(memory);
    OpenClipboardGuard open(reinterpret_cast<HWND>(owner));
    auto status=ClipboardResult::Unavailable;
    if (open.active() && !current(target)) {
        status=ClipboardResult::Denied;
    } else if (open.active() && GetClipboardSequenceNumber()!=expected) {
        status=ClipboardResult::Changed;
    } else if (open.active() && EmptyClipboard()) {
        if (SetClipboardData(CF_UNICODETEXT,memory)) {
            memory=nullptr;
            status=ClipboardResult::Applied;
        } else {
            status=ClipboardResult::NeedsReview;
        }
    }
    if (memory) GlobalFree(memory);
    return status;
#else
    Q_UNUSED(owner)
    Q_UNUSED(target)
    Q_UNUSED(expected)
    Q_UNUSED(value)
    return ClipboardResult::Denied;
#endif
}
}
