#include "target.h"
#include <QCoreApplication>
#include <QUuid>

#ifdef Q_OS_WIN
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#endif

namespace mw::desktop {

bool WindowIdentity::operator==(const WindowIdentity &other) const
{
    return window==other.window && pid==other.pid && thread==other.thread && session==other.session &&
            processStarted==other.processStarted && windowClass==other.windowClass;
}

QJsonObject nativeTarget(const WindowIdentity &id)
{
    return {{"nativeWindow",QString::number(id.window,16)},{"processCreated",QString::number(id.processStarted,16)},
            {"classAtom",int(id.windowClass)},{"pid",double(id.pid)},{"session",double(id.session)},{"thread",double(id.thread)}};
}

std::optional<WindowIdentity> nativeTarget(const QJsonObject &data)
{
    bool windowOk=false,processOk=false;
    const auto window=data["nativeWindow"].toString().toULongLong(&windowOk,16);
    const auto created=data["processCreated"].toString().toULongLong(&processOk,16);
    if (!windowOk || !processOk || !window || !created)
        return {};
    return WindowIdentity{quintptr(window),static_cast<quint32>(data["pid"].toDouble()),
                          static_cast<quint32>(data["thread"].toDouble()),static_cast<quint32>(data["session"].toDouble()),
                          quint64(created),static_cast<quint16>(data["classAtom"].toInt())};
}

#ifdef Q_OS_WIN
namespace {
Targets *watcher=nullptr;

QString desktopName(HDESK desktop)
{
    wchar_t buffer[256]={};
    DWORD bytes=0;
    if (!desktop || !GetUserObjectInformationW(desktop,UOI_NAME,buffer,sizeof(buffer),&bytes) ||
        bytes<sizeof(wchar_t) || bytes>sizeof(buffer))
        return {};
    return QString::fromWCharArray(buffer);
}

void CALLBACK windowEvent(HWINEVENTHOOK,DWORD event,HWND window,LONG object,LONG child,DWORD,DWORD)
{
    if (!watcher)
        return;
    if (event==EVENT_SYSTEM_DESKTOPSWITCH) {
        watcher->stop();
    } else if (object==OBJID_WINDOW && child==CHILDID_SELF &&
               (event==EVENT_OBJECT_CREATE || event==EVENT_OBJECT_DESTROY || event==EVENT_OBJECT_HIDE)) {
        watcher->forgetWindow(reinterpret_cast<quintptr>(window));
    }
}

BOOL CALLBACK visitWindow(HWND window,LPARAM context)
{
    auto &list=*reinterpret_cast<QList<WindowChoice> *>(context);
    if (list.size()>=64)
        return FALSE;
    const auto id=identifyWindow(reinterpret_cast<quintptr>(window));
    if (!id)
        return TRUE;
    wchar_t title[257]={};
    const int size=GetWindowTextW(window,title,257);
    if (size>0)
        list.append(WindowChoice{*id,QString::fromWCharArray(title,size)});
    return TRUE;
}
}
#endif

bool onInputDesktop()
{
#ifdef Q_OS_WIN
    const auto input=OpenInputDesktop(0,FALSE,DESKTOP_READOBJECTS);
    if (!input)
        return false;
    const auto visible=desktopName(input);
    CloseDesktop(input);
    const auto current=desktopName(GetThreadDesktop(GetCurrentThreadId()));
    return !visible.isEmpty() && visible==current && current.compare(QStringLiteral("Default"),Qt::CaseInsensitive)==0;
#else
    return false;
#endif
}

std::optional<WindowIdentity> identifyWindow(quintptr raw)
{
#ifdef Q_OS_WIN
    const auto window=reinterpret_cast<HWND>(raw);
    if (!window || !onInputDesktop() || !IsWindowVisible(window) || IsIconic(window) ||
        GetAncestor(window,GA_ROOT)!=window)
        return {};
    DWORD pid=0,session=0,ownSession=0;
    const auto thread=GetWindowThreadProcessId(window,&pid);
    if (!thread || !pid || !ProcessIdToSessionId(pid,&session) ||
        !ProcessIdToSessionId(GetCurrentProcessId(),&ownSession) || session!=ownSession)
        return {};
    const auto process=OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION,FALSE,pid);
    if (!process)
        return {};
    FILETIME created{},exited{},kernel{},user{};
    DWORD status=0;
    const bool readable=GetProcessTimes(process,&created,&exited,&kernel,&user) &&
                        GetExitCodeProcess(process,&status) && status==STILL_ACTIVE;
    CloseHandle(process);
    const auto atom=static_cast<quint16>(GetClassLongPtrW(window,GCW_ATOM));
    DWORD currentPid=0;
    if (!readable || !atom || GetWindowThreadProcessId(window,&currentPid)!=thread || currentPid!=pid)
        return {};
    return WindowIdentity{raw,pid,thread,session,(quint64(created.dwHighDateTime)<<32)|created.dwLowDateTime,atom};
#else
    Q_UNUSED(raw)
    return {};
#endif
}

QList<WindowChoice> windowChoices()
{
    QList<WindowChoice> choices;
#ifdef Q_OS_WIN
    if (onInputDesktop())
        EnumWindows(visitWindow,reinterpret_cast<LPARAM>(&choices));
#endif
    return choices;
}

QJsonObject capabilities()
{
#ifdef Q_OS_WIN
    const bool ready=onInputDesktop();
    return {{"platform","windows"},{"backend","win32"},{"target",ready},
            {"reason",ready ? "available" : "desktopUnavailable"},{"wire","MW/2"}};
#else
    const auto wayland=qEnvironmentVariableIsSet("WAYLAND_DISPLAY") ||
                       qEnvironmentVariable("XDG_SESSION_TYPE")==QStringLiteral("wayland");
    const auto x11=qEnvironmentVariableIsSet("DISPLAY");
    return {{"platform","linux"},{"backend",wayland ? "wayland" : x11 ? "x11" : "headless"},
            {"target",false},{"reason",wayland ? "portalUnavailable" : x11 ? "atSpiUnavailable" : "noDisplay"},
            {"wire","MW/2"}};
#endif
}

Targets::Targets()
{
    elapsed_.start();
#ifdef Q_OS_WIN
    if (watcher || !onInputDesktop())
        return;
    const auto relevant=SetWinEventHook(EVENT_OBJECT_CREATE,EVENT_OBJECT_HIDE,nullptr,windowEvent,0,0,WINEVENT_OUTOFCONTEXT);
    const auto desktop=SetWinEventHook(EVENT_SYSTEM_DESKTOPSWITCH,EVENT_SYSTEM_DESKTOPSWITCH,nullptr,windowEvent,0,0,WINEVENT_OUTOFCONTEXT);
    if (relevant && desktop) {
        hook_=reinterpret_cast<quintptr>(relevant);
        desktopHook_=reinterpret_cast<quintptr>(desktop);
        watcher=this;
    } else {
        if (relevant) UnhookWinEvent(relevant);
        if (desktop) UnhookWinEvent(desktop);
    }
#endif
}

Targets::~Targets()
{
    stop();
#ifdef Q_OS_WIN
    if (watcher==this) {
        watcher=nullptr;
        UnhookWinEvent(reinterpret_cast<HWINEVENTHOOK>(hook_));
        UnhookWinEvent(reinterpret_cast<HWINEVENTHOOK>(desktopHook_));
    }
#endif
}

bool Targets::available() const
{
    return hook_ && desktopHook_ && onInputDesktop();
}

QString Targets::choose(const WindowIdentity &selected)
{
    if (!available())
        return {};
    const auto now=elapsed_.elapsed();
    for (auto it=leases_.begin();it!=leases_.end();) {
        if (it->expires<=now) it=leases_.erase(it);
        else ++it;
    }
    const auto live=identifyWindow(selected.window);
    if (!live || !(*live==selected) || leases_.size()>=16)
        return {};
    const auto token="target-"+QUuid::createUuid().toString(QUuid::Id128);
    leases_.insert(token,Lease{selected,now+30000});
    return token;
}

std::optional<WindowIdentity> Targets::inspect(const QString &reference)
{
    const auto it=leases_.find(reference);
    if (it==leases_.end())
        return {};
    if (available() && it->expires>elapsed_.elapsed()) {
        const auto live=identifyWindow(it->identity.window);
        if (live && *live==it->identity)
            return live;
    }
    leases_.erase(it);
    return {};
}

bool Targets::release(const QString &reference)
{
    return leases_.remove(reference)==1;
}

void Targets::forgetWindow(quintptr target)
{
    for (auto it=leases_.begin();it!=leases_.end();) {
        if (it->identity.window==target) it=leases_.erase(it);
        else ++it;
    }
}

void Targets::stop()
{
    leases_.clear();
}

}
