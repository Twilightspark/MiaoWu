#include <QCoreApplication>
#include <QCryptographicHash>
#include <QDir>
#include <QFile>
#include <QProcess>
#include <QSet>
#include <QTemporaryDir>
#include <QUuid>
#include <QElapsedTimer>
#include <cstdio>

static QByteArray readFile(const QString &name)
{
    QFile file(name);
    if (!file.open(QIODevice::ReadOnly))
        return {};
    return file.readAll();
}

static bool checkFiles()
{
    QSet<QByteArray> expected{"MiaoWu.exe","mw_kernel.exe","mw_system_bus.exe","mw_process_guard.exe",
        "Qt5Core.dll","Qt5Network.dll","Qt5Test.dll","libgcc_s_seh-1.dll","libstdc++-6.dll",
        "libwinpthread-1.dll","test_guard_win.exe","test_core.exe","test_protocol.exe",
        "test_catalog.exe","test_supervisor.exe","test_bus.exe","test_sdk.exe","run-w04.cmd",
        "verify_w04.exe","launcher-version.txt","mw_desktop.exe","test_surface.exe","test_update.exe",
        "Qt5Gui.dll","Qt5Widgets.dll","platforms/qwindows.dll","mw_demo_page.exe","mw_demo_echo.exe"};
    for (const auto &name : QDir().entryList({"*.dll","*.exe"}, QDir::Files | QDir::Hidden))
        if (!expected.contains(name.toUtf8()))
            return false;
    for (const auto &name : QDir("platforms").entryList(QDir::Files | QDir::Hidden))
        if (!expected.contains("platforms/"+name.toUtf8()))
            return false;
    for (auto row : readFile("SHA256.txt").split('\n')) {
        row = row.trimmed();
        if (row.isEmpty())
            continue;
        const auto name = row.mid(66);
        if (row.mid(64,2) != "  " || !expected.remove(name))
            return false;
        QFile file(QString::fromUtf8(name));
        QCryptographicHash hash(QCryptographicHash::Sha256);
        if (!file.open(QIODevice::ReadOnly) || !hash.addData(&file))
            return false;
        auto actual = hash.result().toHex().toUpper();
        std::printf("SHA256 %s  %s\n", actual.constData(), name.constData());
        if (actual != row.left(64))
            return false;
    }
    return expected.isEmpty();
}

int main(int argc, char **argv)
{
    QCoreApplication app(argc, argv);
    std::setvbuf(stdout, nullptr, _IONBF, 0);
    if (!checkFiles()) {
        std::puts("FAIL: manifest or file hash mismatch");
        return 1;
    }
    // Keep lock, flush and rename tests off the package transfer volume.
    QTemporaryDir scratch(QDir::temp().filePath("mw-check-XXXXXX"));
    const bool useTemp = scratch.isValid() && scratch.path().size() < 100;
    QDir work(useTemp ? scratch.path() : QDir::current().filePath(
        "run-" + QUuid::createUuid().toString(QUuid::WithoutBraces)));
    if (!useTemp && !QDir().mkdir(work.path()))
        return 2;
    std::printf("Test workspace source=%s volume=%s\n",useTemp ? "temp" : "package",
                qPrintable(work.path().left(2)));
    if (!work.mkdir("cwd"))
        return 2;
    const QStringList vars{"HOME","USERPROFILE","APPDATA","LOCALAPPDATA","TEMP","TMP","TMPDIR",
        "XDG_CONFIG_HOME","XDG_DATA_HOME","XDG_CACHE_HOME","XDG_STATE_HOME","XDG_RUNTIME_DIR"};
    auto env = QProcessEnvironment::systemEnvironment();
    for (const auto &key : vars) {
        if (!work.mkdir(key))
            return 2;
        env.insert(key,work.filePath(key));
    }
    env.insert("QT_QPA_PLATFORM","offscreen");
    QByteArray out, err;
    auto run = [&](QString exe, QStringList args, int code, int timeout) {
        std::printf("RUN %s %s\n", qPrintable(exe), qPrintable(args.join(' ')));
        QProcess p;
        auto processEnv = env;
        if (exe == "mw_desktop.exe" || exe == "test_surface.exe" || args.contains("--check-demo") || args.contains("--check-rebuild")) {
            processEnv.insert("QT_QPA_PLATFORM","windows");
            processEnv.remove("QT_PLUGIN_PATH");
            processEnv.remove("QT_QPA_PLATFORM_PLUGIN_PATH");
        }
        p.setProcessEnvironment(processEnv);
        p.setWorkingDirectory(work.filePath("cwd"));
        p.start(QDir::current().filePath(exe),args);
        if (!p.waitForStarted(10000) || !p.waitForFinished(timeout)) {
            std::printf("FAIL %s\n", qPrintable(p.errorString()));
            p.kill();
            p.waitForFinished(5000);
            return false;
        }
        out = p.readAllStandardOutput().replace("\r\n","\n");
        err = p.readAllStandardError().replace("\r\n","\n");
        std::printf("exit=%d stdout=[%s] stderr=[%s]\n", p.exitCode(),out.constData(),err.constData());
        return p.exitStatus() == QProcess::NormalExit && p.exitCode() == code;
    };
    const auto version = readFile("launcher-version.txt").trimmed();
    for (auto arg : {"--version","-v"})
        if (!run("MiaoWu.exe",{arg},0,10000) || out != "MiaoWu "+version+"\n" || !err.isEmpty())
            return 3;
    for (auto arg : {"--help","-h"})
        if (!run("MiaoWu.exe",{arg},0,10000) || !out.startsWith("Usage: MiaoWu") || !err.isEmpty())
            return 3;
    if (!run("MiaoWu.exe",{"--smoke-test"},0,10000) || out != "MiaoWu smoke test passed\n" || !err.isEmpty())
        return 3;
    if (!run("MiaoWu.exe",{},3,10000) || !out.isEmpty() || err != "MiaoWu: kernel is not installed.\n")
        return 3;
    for (auto args : {QStringList{"--invalid"},QStringList{"--smoke-test","--version"}})
        if (!run("MiaoWu.exe",args,2,10000) || !out.isEmpty() || !err.startsWith("MiaoWu: invalid arguments"))
            return 3;
    const auto flags = QDir::AllEntries | QDir::Hidden | QDir::System | QDir::NoDotAndDotDot;
    if (work.entryList(flags).size() != vars.size()+1)
        return 4;
    for (const auto &name : vars + QStringList{"cwd"}) {
        QDir dir(work.filePath(name));
        if (!dir.exists() || !dir.entryList(flags).isEmpty())
            return 4;
    }
    std::puts("Launcher 8/8 isolation PASS");
    if (!run("mw_kernel.exe",{"--check-bus"},0,30000) || !out.contains("MW/2 supervised bus check passed"))
        return 5;
    if (!run("test_guard_win.exe",{QDir::current().filePath("mw_process_guard.exe")},0,90000)
        || out.count("residual=0 markers=0") != 4 || !out.contains("guard control: exit=42 markers=1"))
        return 6;
    if (!run("mw_desktop.exe",{"--check-surface"},0,15000) ||
        !out.contains("Surface Widgets smoke passed (windows)") || !out.contains("Surface Chinese glyphs: 2/2"))
        return 7;
    const bool demoOk = run("MiaoWu.exe",{"--check-demo"},0,120000) &&
        out.contains("independent Chinese echo in wsA and wsB") && out.contains("wsA reaped, wsB echoed again");
    if (!demoOk)
        std::puts("FAIL demo (continuing independent suites)");
    const bool rebuilt = run("mw_kernel.exe",{"--check-rebuild"},0,120000) &&
        out.contains("A14 rebuilt: both new views restored draft and answer") && out.contains("wsA reaped, wsB echoed again");
    env.insert("MW_TEST_LAUNCHER",QDir::current().filePath("MiaoWu.exe"));
    bool suitesOk = true;
    for (auto suite : {"update","core","protocol","catalog","supervisor","bus","sdk","surface"}) {
        const QString log = QString(suite)+".txt";
        // 18 independent durable crash/recovery cycles plus four launcher runs.
        const int limit = log == "update.txt" ? 600000 : 180000;
        QElapsedTimer elapsed;
        elapsed.start();
        bool ok = run(QString("test_")+suite+".exe",{"-o",log+",txt"},0,limit);
        std::printf("suite=%s elapsed_ms=%lld limit_ms=%d\n",suite,
                    static_cast<long long>(elapsed.elapsed()),limit);
        auto data = readFile(work.filePath("cwd/"+log));
        std::puts(data.constData());
        if (!ok || !data.contains(" passed, 0 failed, 0 skipped, 0 blacklisted"))
            suitesOk = false;
    }
    if (!suitesOk)
        return 7;
    return demoOk && rebuilt ? 0 : 8;
}
