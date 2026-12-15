#include "platform/process_tree.h"

#include <QCoreApplication>
#include <QFileInfo>
#include <signal.h>
#include <utility>

namespace mw::platform {
using namespace core;
struct ProcessTree::Native {};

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
    if (guardPath_.isEmpty())
        guardPath_ = QCoreApplication::applicationDirPath() + QStringLiteral("/mw_process_guard");
    const QFileInfo guard(guardPath_);
    if (!guard.isAbsolute() || !guard.isFile() || !guard.isExecutable())
        return Error{ErrorCode::Unavailable, QStringLiteral("Linux process guard unavailable")};
    QStringList command{QString::number(QCoreApplication::applicationPid()), program};
    command.append(arguments);
    process_.start(guardPath_, command);
    if (!process_.waitForStarted(5000))
        return Error{ErrorCode::Unavailable, QStringLiteral("Cannot start Linux process guard")};
    return std::monostate{};
}

void ProcessTree::stopNative()
{
    const auto pid = process_.processId();
    if (pid > 0)
        ::kill(pid_t(pid), SIGTERM);
}
} // namespace mw::platform
