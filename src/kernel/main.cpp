#include "kernel/generation_controller.h"
#include "kernel/demo.h"
#include "kernel/profile.h"

#include <QCoreApplication>
#include <QLockFile>

#include <cstdio>

int main(int argc, char **argv)
{
    QCoreApplication app(argc, argv);
    const auto args = app.arguments().mid(1);
#ifdef Q_OS_WIN
    if (args.size() == 4 && !args[3].isEmpty() &&
        (args.first() == "--online-profile" || args.first() == "--check-online"))
        return mw::kernel::runProfile(args[1],args[2].toLatin1(),args.first() == "--check-online",args[3]);
#endif
    if (args.size() == 3 && (args.first() == "--profile" || args.first() == "--check-profile"))
        return mw::kernel::runProfile(args[1],args[2].toLatin1(),args.first() == "--check-profile");
    if (args.size() == 2 && args.first() == "--installed-demo") {
        QLockFile runtime(args[1]+"/runtime.lock");
        runtime.setStaleLockTime(0);
        if (!runtime.tryLock(0)) {
            std::fputs("Cannot acquire installed kernel runtime lock\n",stderr);
            return 3;
        }
        return mw::kernel::runDemo(false);
    }
    if (args == QStringList{"--demo-panels"})
        return mw::kernel::runDemo(false,false,true);
    if (args == QStringList{"--check-rebuild"})
        return mw::kernel::runDemo(true,true);
    if (args == QStringList{"--demo"} || args == QStringList{"--check-demo"})
        return mw::kernel::runDemo(args.first() == "--check-demo");
    if (args != QStringList{QStringLiteral("--check-bus")}) {
        std::fputs("Usage: mw_kernel [--check-bus | --demo | --demo-panels | --check-demo]\n", stderr);
        return 2;
    }

    mw::core::SteadyClock clock;
    mw::kernel::Supervisor supervisor(clock);
    mw::kernel::GenerationController bus(supervisor, clock, 0);
    bool checked = false;
    bool failed = false;
    QObject::connect(&bus, &mw::kernel::GenerationController::activated, &app, [&] {
        checked = true;
        bus.stop();
    });
    QObject::connect(&bus, &mw::kernel::GenerationController::failed, &app, [&](const QString &reason) {
        failed = true;
        std::fprintf(stderr, "Bus check failed: %s\n", qPrintable(reason));
    });
    QObject::connect(&bus, &mw::kernel::GenerationController::stopped, &app, [&] {
        app.exit(checked && !failed ? 0 : 1);
    });
    QString executable = app.applicationDirPath() + QStringLiteral("/mw_system_bus");
#ifdef Q_OS_WIN
    executable += QStringLiteral(".exe");
#endif
    const auto started = bus.start(executable, QStringLiteral("kernel-check"), {}, {}, 1);
    if (std::holds_alternative<mw::core::Error>(started)) {
        std::fputs("Cannot start supervised bus\n", stderr);
        return 1;
    }
    QTimer::singleShot(20000, &app, [&] { app.exit(1); });
    const int result = app.exec();
    if (result == 0)
        std::puts("MW/2 supervised bus check passed");
    return result;
}
