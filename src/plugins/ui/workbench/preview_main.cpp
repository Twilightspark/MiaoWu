#include "shell_window.h"
#include "workbench_font.h"

#include <QApplication>
#include <QDir>
#include <QFontInfo>
#include <QIcon>
#include <QTemporaryDir>
#include <QTimer>

#include <algorithm>
#include <memory>

int main(int argc, char **argv)
{
    QApplication::setAttribute(Qt::AA_EnableHighDpiScaling);
    QApplication::setHighDpiScaleFactorRoundingPolicy(Qt::HighDpiScaleFactorRoundingPolicy::PassThrough);
    QApplication app(argc, argv);
    const auto arguments = app.arguments();
    const bool smokeTest = arguments.contains(QStringLiteral("--smoke-test"));
    app.setApplicationName(QStringLiteral("MiaoWu Workbench Preview"));
    const bool fontLoaded = mw::workbench::applyWorkbenchFont();
    if (smokeTest && (!fontLoaded || QFontInfo(app.font()).family() != QStringLiteral("MiSans")))
        return 1;
    std::unique_ptr<QTemporaryDir> smokeState;
    if (smokeTest) {
        smokeState = std::make_unique<QTemporaryDir>(QDir::tempPath() + QStringLiteral("/miaowu-preview-smoke-XXXXXX"));
        if (!smokeState->isValid())
            return 1;
    }
    const QString setupDirectory = smokeState ? smokeState->filePath(".miaowu") : QDir::home().filePath(".miaowu");
    mw::workbench::ShellWindow window(setupDirectory);
    window.show();

    if (smokeTest) {
        QTimer::singleShot(0, &window, [&] {
            const auto windows = QApplication::topLevelWidgets();
            const auto visible = std::count_if(windows.cbegin(), windows.cend(),
                [](const QWidget *widget) { return widget->isVisible(); });
            if (visible != 1 || !window.isVisible() || !window.windowHandle()
                || window.windowIcon().pixmap(32, 32).isNull() || !window.close()) {
                app.exit(1);
            }
        });
    }

    const int result = app.exec();
    if (smokeTest && window.isVisible())
        return 1;
    return result;
}
