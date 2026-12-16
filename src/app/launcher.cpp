#include "launcher.h"

#include "build_info.h"
#include "kernel/update_transaction.h"

#include <QCoreApplication>
#include <QTimer>
#include <QProcess>
#include <QFileInfo>
#include <QDir>
#include <QTemporaryDir>

#include <cstdio>

namespace mw::app {
namespace {
constexpr int invalidArguments = 2;
constexpr int kernelUnavailable = 3;

int smoke()
{
    // 通过事件队列实际启动并退出 Qt Core 事件循环。
    QTimer::singleShot(0, [] { QCoreApplication::quit(); });
    const auto result = QCoreApplication::exec();
    if (result == 0)
        std::puts("MiaoWu smoke test passed");
    return result;
}
int launchKernel(const QString &kernel,const QStringList &args)
{
    QProcess process;
    process.setProcessChannelMode(QProcess::ForwardedChannels);
    int status = kernelUnavailable;
    QObject::connect(&process,QOverload<int,QProcess::ExitStatus>::of(&QProcess::finished),
                     &process,[&](int code,QProcess::ExitStatus exitStatus) {
        status = exitStatus == QProcess::NormalExit ? code : kernelUnavailable;
        QCoreApplication::exit(status);
    });
    process.start(kernel,args);
    if (!process.waitForStarted(5000)) {
        std::fputs("MiaoWu: cannot start kernel.\n",stderr);
        return kernelUnavailable;
    }
    return process.state() == QProcess::NotRunning ? status : QCoreApplication::exec();
}
core::Result<void> verifyStagedDemo(const QString &root,const kernel::Release &row)
{
#ifdef Q_OS_WIN
    QTemporaryDir trial(root+"/trial-XXXXXX");
#else
    // 保持 UNIX 本地总线端点地址短于 sockaddr_un 的路径上限。
    QTemporaryDir trial(QStringLiteral("/tmp/mw-trial-XXXXXX"));
#endif
    if (!trial.isValid())
        return core::Error{core::ErrorCode::Unavailable,QStringLiteral("Cannot isolate demo verification")};
    QProcess process;
    auto environment = QProcessEnvironment::systemEnvironment();
    for (const auto &key : {"HOME","USERPROFILE","APPDATA","LOCALAPPDATA","XDG_CONFIG_HOME","XDG_DATA_HOME",
                             "XDG_CACHE_HOME","XDG_STATE_HOME","XDG_RUNTIME_DIR","TMP","TEMP","TMPDIR"})
        environment.insert(QString::fromLatin1(key),trial.path());
    environment.remove("QT_PLUGIN_PATH");
    environment.remove("QT_QPA_PLATFORM_PLUGIN_PATH");
    process.setProcessEnvironment(environment);
    process.setWorkingDirectory(trial.path());
    process.setStandardInputFile(QProcess::nullDevice());
    process.setStandardOutputFile(QProcess::nullDevice());
    process.setStandardErrorFile(QProcess::nullDevice());
    process.start(root+"/bundles/"+row.id+"/"+row.entry,{"--check-demo"});
    if (!process.waitForStarted(5000) || !process.waitForFinished(100000)) {
        if (process.state() != QProcess::NotRunning) {
            process.kill();
            process.waitForFinished(5000);
        }
        return core::Error{core::ErrorCode::Unavailable,QStringLiteral("Staged demo verification did not finish")};
    }
    if (process.exitStatus() != QProcess::NormalExit || process.exitCode())
        return core::Error{core::ErrorCode::Unavailable,QStringLiteral("Staged demo verification failed")};
    return std::monostate{};
}
} // namespace

int Launcher::run(const QStringList &arguments) const
{
    if (arguments.isEmpty()) {
        std::fputs("MiaoWu: kernel is not installed.\n", stderr);
        return kernelUnavailable;
    }
    const auto mode = arguments.first();
    if ((arguments.size() == 3 && (mode == "--installed" || mode == "--rollback-installed")) ||
        (arguments.size() == 4 && mode == "--activate-installed")) {
        const auto root = QDir(arguments[1]).absolutePath();
        const auto fail = [](const core::Error &error) {
            std::fprintf(stderr,"MiaoWu: %s\n",qPrintable(error.message));
            return kernelUnavailable;
        };
        auto approved = kernel::readPinnedReleaseIndex(root+"/release-index.json",arguments[2].toLatin1());
        if (const auto *error = std::get_if<core::Error>(&approved))
            return fail(*error);
        kernel::UpdateTransaction transaction(root,kernel::hostReleasePlatform(),"demo-v1",
                                               std::get<QMap<QString,kernel::Release>>(std::move(approved)));
        if (auto result = transaction.acquire(); const auto *error = std::get_if<core::Error>(&result))
            return fail(*error);
        QLockFile writer(root+"/runtime.lock");
        writer.setStaleLockTime(0);
        if (!writer.tryLock(0))
            return fail({core::ErrorCode::Busy,QStringLiteral("Previous kernel still holds the runtime lock")});
        if (mode != "--installed") {
            // 此入口只维护已停机的内置演示组合，受管启动全程持有同一安装锁。
            const auto offline = []()->core::Result<void> {return std::monostate{};};
            const kernel::Maintenance maintenance{
                [offline](const QStringList &) {return offline();},
                [root](const kernel::Release &row) {return verifyStagedDemo(root,row);},
                offline,{}};
            const auto selected = mode == "--rollback-installed" ? transaction.rollback(maintenance) :
                transaction.update(arguments[3],{"desktopA","pageA","echoA","desktopB","pageB","echoB"},maintenance);
            if (const auto *error = std::get_if<core::Error>(&selected))
                return fail(*error);
            const auto &slot = std::get<kernel::Selection>(selected);
            std::printf("Active generation %llu\n",static_cast<unsigned long long>(slot.generation));
            return 0;
        }
        const auto selection = transaction.recover();
        if (const auto *error = std::get_if<core::Error>(&selection))
            return fail(*error);
        const auto program = transaction.executable(std::get<kernel::Selection>(selection));
        if (const auto *error = std::get_if<core::Error>(&program))
            return fail(*error);
        writer.unlock();
        return launchKernel(std::get<QString>(program),{QStringLiteral("--installed-demo"),root});
    }
    if (arguments.size() == 3 && (mode == "--profile" || mode == "--check-profile")) {
        auto kernel = QCoreApplication::applicationDirPath()+QStringLiteral("/mw_kernel");
#ifdef Q_OS_WIN
        kernel += QStringLiteral(".exe");
#endif
        return launchKernel(kernel,arguments);
    }
    if (arguments == QStringList{QStringLiteral("--demo")} ||
        arguments == QStringList{QStringLiteral("--check-demo")}) {
        auto kernel = QCoreApplication::applicationDirPath()+QStringLiteral("/mw_kernel");
#ifdef Q_OS_WIN
        kernel += QStringLiteral(".exe");
#endif
        if (!QFileInfo(kernel).isExecutable()) {
            std::fputs("MiaoWu: demo kernel is not installed.\n",stderr);
            return kernelUnavailable;
        }
        return launchKernel(kernel,arguments);
    }
    if (arguments.size() == 1) {
        const auto &option = arguments.first();
        if (option == QStringLiteral("--version") || option == QStringLiteral("-v")) {
            std::printf("MiaoWu %s %s\n", version, channel);
            return 0;
        }
        if (option == QStringLiteral("--help") || option == QStringLiteral("-h")) {
            std::puts("Usage: MiaoWu [--help | --version | --smoke-test | --demo | --installed ROOT INDEX_SHA256]\n"
                      "  -h, --help    Show this help.\n"
                      "  -v, --version Print the application version.\n"
                      "  --smoke-test  Start and stop the Qt Core event loop.\n"
                      "  --profile NAME SHA256  Launch an approved installed profile.\n"
                      "  --demo        Open the two-workspace echo demo.\n"
                      "  --activate-installed ROOT INDEX_SHA256 RELEASE\n"
                      "  --rollback-installed ROOT INDEX_SHA256");
            return 0;
        }
        if (option == QStringLiteral("--smoke-test"))
            return smoke();
    }
    std::fputs("MiaoWu: invalid arguments. See --help.\n", stderr);
    return invalidArguments;
}
} // namespace mw::app
