#include "control.h"
#include "plugins/desktop/guard/lease.h"
#include <QCryptographicHash>
#include <QJsonDocument>
#include <QJsonObject>
#include <QRegularExpression>

#ifdef Q_OS_WIN
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#endif

namespace mw::desktop {
namespace {
const QRegularExpression operationPattern(R"(\Aop-[0-9a-f]{32}\z)");

#ifdef Q_OS_WIN
std::optional<QString> editorText(const WindowIdentity &selected,quintptr raw,bool requireFocus)
{
    const auto top=reinterpret_cast<HWND>(selected.window);
    const auto editor=reinterpret_cast<HWND>(raw);
    const auto actual=identifyWindow(selected.window);
    wchar_t controlClass[16]={};
    if (!actual || !(*actual==selected) || selected.pid!=GetCurrentProcessId() ||
        selected.thread!=GetCurrentThreadId() || !editor || !IsChild(top,editor) || !IsWindowVisible(editor) ||
        !IsWindowEnabled(editor) || GetWindowThreadProcessId(editor,nullptr)!=selected.thread ||
        !GetClassNameW(editor,controlClass,16) || QString::fromWCharArray(controlClass).compare("edit",Qt::CaseInsensitive)!=0 ||
        (GetWindowLongPtrW(editor,GWL_STYLE)&(ES_PASSWORD|ES_READONLY|ES_MULTILINE)))
        return {};
    if (requireFocus) {
        GUITHREADINFO state{};
        state.cbSize=sizeof(state);
        if (!GetGUIThreadInfo(selected.thread,&state) || state.hwndActive!=top || state.hwndFocus!=editor ||
            GetForegroundWindow()!=top || (state.flags&(GUI_INMENUMODE|GUI_SYSTEMMENUMODE|GUI_POPUPMENUMODE|GUI_INMOVESIZE)))
            return {};
    }
    const int length=GetWindowTextLengthW(editor);
    if (length<0 || length>1536)
        return {};
    wchar_t value[1537]={};
    const int copied=GetWindowTextW(editor,value,1537);
    if (copied!=length)
        return {};
    return QString::fromWCharArray(value,copied);
}

QString makeObservation(const WindowIdentity &selected,quintptr editor,const QString &text)
{
    DWORD start=0,end=0;
    SendMessageW(reinterpret_cast<HWND>(editor),EM_GETSEL,reinterpret_cast<WPARAM>(&start),reinterpret_cast<LPARAM>(&end));
    const auto data=QJsonDocument(QJsonObject{{"window",QString::number(selected.window,16)},
       {"editor",QString::number(editor,16)},{"created",QString::number(selected.processStarted,16)},
       {"start",int(start)},{"end",int(end)},{"text",text}}).toJson(QJsonDocument::Compact);
    return QString::fromLatin1(QCryptographicHash::hash(data,QCryptographicHash::Sha256).toHex());
}
#endif
}

SemanticControl::SemanticControl(quintptr editor,QString directory,QString scope)
    : editor_(editor),leaseDirectory_(std::move(directory)),scope_(std::move(scope)) {}

QString SemanticControl::observe(const WindowIdentity &selected) const
{
#ifdef Q_OS_WIN
    if (const auto content=editorText(selected,editor_,true))
        return makeObservation(selected,editor_,*content);
#else
    Q_UNUSED(selected)
#endif
    return {};
}

QByteArray SemanticControl::digest(const WindowIdentity &selected,const DesktopAction &action) const
{
    const auto statement=QJsonDocument(QJsonObject{{"scope",scope_},{"id",action.operationId},{"action",action.action},
        {"text",action.text},{"observation",action.observation},{"generation",action.generation},
        {"window",QString::number(selected.window,16)},{"editor",QString::number(editor_,16)},
        {"processCreated",QString::number(selected.processStarted,16)},{"deadline",QString::number(action.deadline)}});
    return QCryptographicHash::hash(statement.toJson(QJsonDocument::Compact),QCryptographicHash::Sha256).toHex();
}

ActionStatus SemanticControl::execute(const WindowIdentity &selected,const DesktopAction &action,const QByteArray &approval)
{
    if (!operationPattern.match(action.operationId).hasMatch() || approval!=digest(selected,action) ||
        (action.action!="selectAll" && action.action!="insert") || action.deadline<=desktopClock() ||
        action.deadline-desktopClock()>10000 || action.observation.size()!=64 || action.text.size()>512 ||
        (action.action=="selectAll" && !action.text.isEmpty()) ||
        (action.action=="insert" && (action.text.isEmpty() || action.text.contains(QChar::Null) ||
                                     action.text.contains('\r') || action.text.contains('\n'))))
        return ActionStatus::Denied;
    if (entered_.contains(action.operationId))
        return ActionStatus::Duplicate;
    if (entered_.size()>=256 || !guardAllows(leaseDirectory_,scope_,action.generation))
        return ActionStatus::Denied;
#ifdef Q_OS_WIN
    const auto before=editorText(selected,editor_,true);
    if (!before || makeObservation(selected,editor_,*before)!=action.observation)
        return ActionStatus::Changed;
    const auto editor=reinterpret_cast<HWND>(editor_);
    DWORD start=0,end=0;
    SendMessageW(editor,EM_GETSEL,reinterpret_cast<WPARAM>(&start),reinterpret_cast<LPARAM>(&end));
    if (end>DWORD(before->size()) || start>end)
        return ActionStatus::Changed;
    if (!guardAllows(leaseDirectory_,scope_,action.generation) || action.deadline<=desktopClock())
        return ActionStatus::Denied;
    if (GetForegroundWindow()!=reinterpret_cast<HWND>(selected.window) || GetFocus()!=editor)
        return ActionStatus::Changed;
    entered_.insert(action.operationId);
    if (action.action=="selectAll") {
        SendMessageW(editor,EM_SETSEL,0,-1);
        DWORD first=1,last=0;
        SendMessageW(editor,EM_GETSEL,reinterpret_cast<WPARAM>(&first),reinterpret_cast<LPARAM>(&last));
        return first==0 && last==DWORD(before->size()) ? ActionStatus::Applied : ActionStatus::NeedsReview;
    }
    const auto expected=before->left(int(start))+action.text+before->mid(int(end));
    SendMessageW(editor,EM_REPLACESEL,TRUE,reinterpret_cast<LPARAM>(action.text.utf16()));
    const auto reviewed=editorText(selected,editor_,true);
    return reviewed && *reviewed==expected ? ActionStatus::Applied : ActionStatus::NeedsReview;
#else
    return ActionStatus::Denied;
#endif
}
}
