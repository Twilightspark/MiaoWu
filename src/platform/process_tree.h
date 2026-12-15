#pragma once

#include "core/error.h"

#include <QProcess>
#include <memory>

namespace mw::platform {
class ProcessTree {
public:
    explicit ProcessTree(QString guardPath = {});
    ~ProcessTree();

    // 程序和 Linux 监管助手路径由可信上游指定。错误时不回退到普通进程。
    core::Result<void> start(const QString &program, const QStringList &arguments);
    void forceStop();
    QProcess &process() { return process_; }

private:
    struct Native;
    core::Result<void> startNative(const QString &program, const QStringList &arguments);
    void stopNative();

    std::unique_ptr<Native> native_;
    QProcess process_;
    QString guardPath_;
    bool used_ = false;
};
} // namespace mw::platform
