#include <windows.h>
#include <string>
#include <vector>

namespace {
// 授权只占用目标启动前的两个字节，不向目标转发启动协议。
bool authorize(char expected)
{
    const HANDLE input = GetStdHandle(STD_INPUT_HANDLE);
    const auto start = GetTickCount64();
    while (GetTickCount64() - start < 5000) {
        DWORD available = 0;
        if (!PeekNamedPipe(input, nullptr, 0, nullptr, &available, nullptr))
            return false;
        if (available) {
            char byte = 0;
            DWORD read = 0;
            return ReadFile(input, &byte, 1, &read, nullptr) && read == 1 && byte == expected;
        }
        Sleep(5);
    }
    return false;
}

bool report(DWORD pid, DWORD error)
{
    DWORD reply[] = {pid, error};
    DWORD written = 0;
    return WriteFile(GetStdHandle(STD_OUTPUT_HANDLE), reply, sizeof(reply), &written, nullptr)
        && written == sizeof(reply);
}
}

int wmain(int argc, wchar_t **argv)
{
    if (argc < 2 || !authorize('C'))
        return 10;
    BOOL managed = FALSE;
    if (!IsProcessInJob(GetCurrentProcess(), nullptr, &managed) || !managed)
        return 11;

    // 保留 Qt 编码后的原始目标参数，包括空串、引号及末尾反斜杠。
    wchar_t *command = GetCommandLineW();
    bool quoted = false;
    while (*command && (quoted || (*command != L' ' && *command != L'\t'))) {
        if (*command == L'"')
            quoted = !quoted;
        ++command;
    }
    while (*command == L' ' || *command == L'\t')
        ++command;

    HANDLE handles[] = {GetStdHandle(STD_INPUT_HANDLE), GetStdHandle(STD_OUTPUT_HANDLE),
                        GetStdHandle(STD_ERROR_HANDLE)};
    SIZE_T size = 0;
    InitializeProcThreadAttributeList(nullptr, 1, 0, &size);
    std::vector<unsigned char> storage(size);
    STARTUPINFOEXW startup{};
    startup.StartupInfo.cb = sizeof(startup);
    startup.StartupInfo.dwFlags = STARTF_USESTDHANDLES;
    startup.StartupInfo.hStdInput = handles[0];
    startup.StartupInfo.hStdOutput = handles[1];
    startup.StartupInfo.hStdError = handles[2];
    startup.lpAttributeList = reinterpret_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(storage.data());
    if (!size || !InitializeProcThreadAttributeList(startup.lpAttributeList, 1, 0, &size)) {
        report(0, GetLastError());
        return 12;
    }
    PROCESS_INFORMATION child{};
    const bool created = UpdateProcThreadAttribute(startup.lpAttributeList, 0,
        PROC_THREAD_ATTRIBUTE_HANDLE_LIST, handles, sizeof(handles), nullptr, nullptr)
        && CreateProcessW(argv[1], command, nullptr, nullptr, TRUE,
            CREATE_SUSPENDED | CREATE_NO_WINDOW | EXTENDED_STARTUPINFO_PRESENT,
            nullptr, nullptr, &startup.StartupInfo, &child);
    const DWORD error = created ? 0 : GetLastError();
    DeleteProcThreadAttributeList(startup.lpAttributeList);
    if (!created) {
        report(0, error);
        return 13;
    }
    if (!report(child.dwProcessId, 0) || !authorize('R') || ResumeThread(child.hThread) != 1) {
        TerminateProcess(child.hProcess, 14);
        return 14;
    }
    CloseHandle(child.hThread);
    for (HANDLE h : handles)
        CloseHandle(h);
    DWORD code = 15;
    if (WaitForSingleObject(child.hProcess, INFINITE) == WAIT_OBJECT_0)
        GetExitCodeProcess(child.hProcess, &code);
    CloseHandle(child.hProcess);
    ExitProcess(code);
}
