#include "platform/process_tree.h"

#include <QCoreApplication>
#include <QDir>
#include <QElapsedTimer>
#include <QFile>
#include <QTemporaryDir>
#include <windows.h>
#include <cstdio>

namespace {
int fault = 0;
}

namespace mw::platform {
// 仅独立测试目标编入此观察点。外部观察者先打开句柄，再中断监管进程。
bool emulateSingleJob() { return fault == 4; }

void observeLaunch(int phase, DWORD guard, DWORD target)
{
    if (fault != phase && !(fault == 4 && phase == 1))
        return;
    std::printf("%lu %lu\n", guard, target);
    std::fflush(stdout);
    if (fault == 4) {
        std::getchar();
        return;
    }
    Sleep(10000);
    ExitProcess(91);
}
}

int main(int argc, char **argv)
{
    QCoreApplication app(argc, argv);
    const auto args = app.arguments();
    if (args.value(1) == "--mark") {
        QFile marker(args.value(2));
        return marker.open(QIODevice::WriteOnly) ? 42 : 43;
    }
    if (args.value(1) == "--owner") {
        fault = args.value(2).toInt();
        // 创建真实外层 Job，现代系统在该用例中强制执行 Win7 单 Job 判定。
        if (fault == 4) {
            HANDLE outer = CreateJobObjectW(nullptr, nullptr);
            JOBOBJECT_BASIC_UI_RESTRICTIONS restrictions{JOB_OBJECT_UILIMIT_HANDLES};
            if (!outer || !SetInformationJobObject(outer, JobObjectBasicUIRestrictions,
                    &restrictions, sizeof(restrictions)) ||
                !AssignProcessToJobObject(outer, GetCurrentProcess()))
                return 44;
        }
        mw::platform::ProcessTree tree(args.value(3));
        auto result = tree.start(app.applicationFilePath(), {"--mark", args.value(4)});
        if (const auto *err = std::get_if<mw::core::Error>(&result)) {
            std::fprintf(stderr, "%s\n", qPrintable(err->message));
            return fault == 4 && err->message.contains("guard assign") ? 0 : 45;
        }
        return 46;
    }

    QTemporaryDir dir(QDir::current().filePath("W02 guard-XXXXXX"));
    if (!dir.isValid())
        return 1;
    const QString guard = QFileInfo(args.value(1)).absoluteFilePath();
    const QString marker = dir.filePath("target ran");
    for (int phase = 1; phase <= 4; ++phase) {
        QProcess owner;
        owner.setProcessChannelMode(QProcess::ForwardedErrorChannel);
        owner.start(app.applicationFilePath(), {"--owner", QString::number(phase), guard, marker});
        if (!owner.waitForStarted(5000) || !owner.waitForReadyRead(5000) || !owner.canReadLine()) {
            std::fprintf(stderr, "phase %d did not reach barrier\n", phase);
            return 2;
        }
        const auto ids = owner.readLine().trimmed().split(' ');
        HANDLE helper = OpenProcess(SYNCHRONIZE, FALSE, ids.value(0).toUInt());
        HANDLE child = phase == 3 ? OpenProcess(SYNCHRONIZE, FALSE, ids.value(1).toUInt()) : nullptr;
        if (!helper || (phase == 3 && !child))
            return 3;
        QElapsedTimer timer;
        timer.start();
        if (phase == 4) {
            owner.write("\n");
            owner.closeWriteChannel();
        } else {
            owner.kill();
        }
        HANDLE observed[] = {helper, child};
        if (!owner.waitForFinished(5000) || (phase == 4 && owner.exitCode() != 0) ||
            WaitForMultipleObjects(child ? 2 : 1, observed, TRUE, 5000) != WAIT_OBJECT_0 ||
            timer.elapsed() > 5000 || QFile::exists(marker))
            return 4;
        CloseHandle(helper);
        if (child)
            CloseHandle(child);
        std::printf("phase=%d guard=%u target=%u elapsed=%lldms residual=0 markers=0\n",
                    phase, ids.value(0).toUInt(), ids.value(1).toUInt(), timer.elapsed());
    }
    mw::platform::ProcessTree normal(guard);
    auto result = normal.start(app.applicationFilePath(), {"--mark", marker});
    if (std::holds_alternative<mw::core::Error>(result) ||
        (normal.process().state() != QProcess::NotRunning && !normal.process().waitForFinished(5000)) ||
        normal.process().exitCode() != 42 || !QFile::exists(marker))
        return 5;
    std::puts("guard control: exit=42 markers=1");
    return 0;
}
