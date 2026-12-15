#include "platform/process_tree.h"

#include <QCoreApplication>
#include <QDir>
#include <QElapsedTimer>
#include <QOperatingSystemVersion>
#include <windows.h>
#include <utility>

namespace mw::platform {
using namespace core;

#ifdef MW_GUARD_TEST
bool emulateSingleJob();
void observeLaunch(int phase, DWORD guard, DWORD target);
#endif

struct ProcessTree::Native {
    DWORD targetPid = 0;
    HANDLE job = nullptr;
    HANDLE handles[3]{};
    STARTUPINFOEXW startup{};
    bool initialized = false;

    ~Native()
    {
        if (initialized)
            DeleteProcThreadAttributeList(startup.lpAttributeList);
        if (startup.lpAttributeList)
            HeapFree(GetProcessHeap(), 0, startup.lpAttributeList);
        if (job)
            CloseHandle(job);
    }
};

ProcessTree::ProcessTree(QString guardPath)
    : native_(std::make_unique<Native>()), guardPath_(std::move(guardPath))
{
}

ProcessTree::~ProcessTree()
{
    stopNative();
    if (process_.state() != QProcess::NotRunning)
        process_.waitForFinished(2000);
}

Result<void> ProcessTree::startNative(const QString &program, const QStringList &arguments)
{
    const Error unavailable{ErrorCode::Unavailable, QStringLiteral("Windows process job unavailable")};
    auto &state = *native_;
    state.job = CreateJobObjectW(nullptr, nullptr);
    JOBOBJECT_EXTENDED_LIMIT_INFORMATION limit{};
    limit.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
    if (!state.job || !SetInformationJobObject(state.job, JobObjectExtendedLimitInformation, &limit, sizeof(limit)))
        return unavailable;

    const int major = QOperatingSystemVersion::current().majorVersion();
    if (major < 6)
        return unavailable;
    // 显式可信助手路径供验收程序复测兼容路径。
    const bool legacy = major < 10 || !guardPath_.isEmpty();
    SIZE_T bytes = 0;
    InitializeProcThreadAttributeList(nullptr, 2, 0, &bytes);
    if (!bytes)
        return unavailable;
    state.startup.lpAttributeList = static_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(
        HeapAlloc(GetProcessHeap(), 0, bytes));
    if (!state.startup.lpAttributeList ||
        !InitializeProcThreadAttributeList(state.startup.lpAttributeList, 2, 0, &bytes))
        return unavailable;
    state.initialized = true;

    // MinGW 8.1 的头文件缺少 Windows SDK 的 JobList 名称。
    constexpr DWORD_PTR jobList = ProcThreadAttributeValue(13, FALSE, TRUE, FALSE);
    if (!legacy && !UpdateProcThreadAttribute(state.startup.lpAttributeList, 0, jobList, &state.job, sizeof(HANDLE),
                                   nullptr, nullptr))
        return unavailable;

    process_.setCreateProcessArgumentsModifier([&state](QProcess::CreateProcessArguments *args) {
        state.startup.StartupInfo = *args->startupInfo;
        state.startup.StartupInfo.cb = sizeof(state.startup);
        state.handles[0] = args->startupInfo->hStdInput;
        state.handles[1] = args->startupInfo->hStdOutput;
        state.handles[2] = args->startupInfo->hStdError;
        const bool ready = UpdateProcThreadAttribute(state.startup.lpAttributeList, 0,
            PROC_THREAD_ATTRIBUTE_HANDLE_LIST, state.handles, sizeof(state.handles), nullptr, nullptr);
        // 启动属性构造失败时，让 CreateProcess 失败，禁止在 Job 之外启动目标。
        if (!ready) {
            args->applicationName = L"";
            return;
        }
        args->startupInfo = &state.startup.StartupInfo;
        // Managed processes communicate through inherited pipes, without a private console.
        args->flags &= ~CREATE_NEW_CONSOLE;
        args->flags |= EXTENDED_STARTUPINFO_PRESENT | DETACHED_PROCESS;
    });
    if (legacy) {
        if (guardPath_.isEmpty())
            guardPath_ = QCoreApplication::applicationDirPath() + QStringLiteral("/mw_process_guard.exe");
        if (!QDir::isAbsolutePath(guardPath_))
            return unavailable;
        QStringList command{QDir::toNativeSeparators(program)};
        command.append(arguments);
        process_.start(guardPath_, command);
    } else {
        process_.start(program, arguments);
    }
    if (!process_.waitForStarted(5000))
        return unavailable;
    if (!legacy) {
        state.targetPid = DWORD(process_.processId());
        return std::monostate{};
    }

    auto reject = [&](const char *stage, DWORD error) -> Result<void> {
        stopNative();
        if (process_.state() != QProcess::NotRunning) {
            process_.kill();
            process_.waitForFinished(2000);
        }
        return Error{ErrorCode::Unavailable, QStringLiteral("Windows guard %1 failed (%2)")
            .arg(QString::fromLatin1(stage)).arg(error)};
    };
#ifdef MW_GUARD_TEST
    observeLaunch(1, DWORD(process_.processId()), 0);
#endif
    HANDLE guard = OpenProcess(PROCESS_SET_QUOTA | PROCESS_TERMINATE | PROCESS_QUERY_INFORMATION,
                               FALSE, DWORD(process_.processId()));
    if (!guard)
        return reject("open", GetLastError());
    BOOL managed = FALSE;
    // Win7 不支持嵌套 Job。若助手已继承外层 Job，禁止尝试脱离。
    bool singleJob = major < 10;
#ifdef MW_GUARD_TEST
    singleJob = singleJob || emulateSingleJob();
#endif
    if (singleJob && (!IsProcessInJob(guard, nullptr, &managed) || managed)) {
        const DWORD reason = managed ? ERROR_ACCESS_DENIED : GetLastError();
        CloseHandle(guard);
        return reject("assign outer job", reason);
    }
    const bool assigned = AssignProcessToJobObject(state.job, guard)
        && IsProcessInJob(guard, state.job, &managed) && managed;
    const DWORD assignmentError = assigned ? 0 : GetLastError();
    CloseHandle(guard);
    if (!assigned)
        return reject("assign", assignmentError);

#ifdef MW_GUARD_TEST
    observeLaunch(2, DWORD(process_.processId()), 0);
#endif
    auto authorize = [&](char byte) {
        return process_.write(&byte, 1) == 1 &&
            (!process_.bytesToWrite() || process_.waitForBytesWritten(5000));
    };
    if (!authorize('C'))
        return reject("create", ERROR_BROKEN_PIPE);
    DWORD reply[2]{};
    QElapsedTimer timer;
    timer.start();
    while (process_.bytesAvailable() < qint64(sizeof(reply))) {
        const int remaining = 5000 - int(timer.elapsed());
        if (remaining <= 0 || !process_.waitForReadyRead(remaining))
            return reject("reply", process_.state() == QProcess::NotRunning ? ERROR_BROKEN_PIPE : WAIT_TIMEOUT);
    }
    if (process_.read(reinterpret_cast<char *>(reply), sizeof(reply)) != sizeof(reply) || !reply[0])
        return reject("target", reply[1]);
    HANDLE target = OpenProcess(PROCESS_QUERY_INFORMATION, FALSE, reply[0]);
    if (!target)
        return reject("open target", GetLastError());
    managed = FALSE;
    const bool verified = IsProcessInJob(target, state.job, &managed) && managed;
    const DWORD verifyError = verified ? 0 : GetLastError();
    CloseHandle(target);
    if (!verified)
        return reject("verify", verifyError);
    state.targetPid = reply[0];
#ifdef MW_GUARD_TEST
    observeLaunch(3, DWORD(process_.processId()), state.targetPid);
#endif
    if (!authorize('R'))
        return reject("resume", ERROR_BROKEN_PIPE);
    return std::monostate{};
}

void ProcessTree::stopNative()
{
    if (native_->job)
        TerminateJobObject(native_->job, 1);
}
} // namespace mw::platform
