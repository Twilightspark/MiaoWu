#pragma once

#ifdef Q_OS_WIN
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

class NativeEditor {
public:
    HWND window=nullptr,editor=nullptr,password=nullptr;
    explicit NativeEditor(int x=45,int y=55)
    {
        const auto instance=GetModuleHandleW(nullptr);
        WNDCLASSW type{};
        type.style=CS_HREDRAW|CS_VREDRAW;
        type.lpfnWndProc=DefWindowProcW;
        type.hInstance=instance;
        type.hbrBackground=reinterpret_cast<HBRUSH>(COLOR_WINDOW+1);
        type.lpszClassName=L"MiaoWuSyntheticEditor";
        RegisterClassW(&type);
        window=CreateWindowExW(0,type.lpszClassName,L"MiaoWu synthetic desktop editor",WS_OVERLAPPEDWINDOW,
                               x,y,330,250,nullptr,nullptr,instance,nullptr);
        if (!window)
            return;
        editor=CreateWindowExW(0,L"EDIT",L"first",WS_VISIBLE|WS_CHILD|WS_BORDER|ES_AUTOHSCROLL,
                               12,24,160,22,window,reinterpret_cast<HMENU>(101),instance,nullptr);
        password=CreateWindowExW(0,L"EDIT",L"test redaction",WS_VISIBLE|WS_CHILD|WS_BORDER|ES_PASSWORD,
                                 12,60,160,22,window,reinterpret_cast<HMENU>(102),instance,nullptr);
        ShowWindow(window,SW_SHOW);
        UpdateWindow(window);
    }
    NativeEditor(const NativeEditor &)=delete;
    ~NativeEditor() {if (window) DestroyWindow(window);}
    bool focus()
    {
        SetForegroundWindow(window);
        SetFocus(editor);
        return GetForegroundWindow()==window && GetFocus()==editor;
    }
};
#endif
