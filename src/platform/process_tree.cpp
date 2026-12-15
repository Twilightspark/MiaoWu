#include "platform/process_tree.h"

#include <QFileInfo>

namespace mw::platform {
core::Result<void> ProcessTree::start(const QString &program, const QStringList &arguments)
{
    using namespace core;
    if (used_)
        return Error{ErrorCode::Conflict, QStringLiteral("Process tree already used")};
    const QFileInfo executable(program);
    if (!executable.isAbsolute() || !executable.isFile() || !executable.isExecutable())
        return Error{ErrorCode::Unavailable, QStringLiteral("Managed executable is unavailable")};
    used_ = true;
    process_.setProcessChannelMode(QProcess::SeparateChannels);
    return startNative(program, arguments);
}

void ProcessTree::forceStop()
{
    stopNative();
}
} // namespace mw::platform
