#include "shell_window.h"
#include "workbench_font.h"
#include "window_material.h"

#include <QApplication>
#include <QDir>
#include <QDialog>
#include <QImage>
#include <QMouseEvent>
#include <QRawFont>
#include <QScreen>
#include <QComboBox>
#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QLabel>
#include <QLineEdit>
#include <QNetworkReply>
#include <QPointer>
#include <QTemporaryDir>
#include <QToolButton>
#include <QtTest>
#include <algorithm>
#include <utility>

using mw::workbench::ShellWindow;
using mw::workbench::WelcomeSetup;

namespace {
class CatalogReply final : public QNetworkReply {
public:
    CatalogReply(const QNetworkRequest &request, QObject *parent)
        : QNetworkReply(parent)
    {
        setRequest(request);
        setUrl(request.url());
        open(QIODevice::ReadOnly);
    }

    void finish(const QByteArray &body, int status)
    {
        if (isFinished())
            return;
        contents_ = body;
        setAttribute(QNetworkRequest::HttpStatusCodeAttribute, status);
        setRawHeader("Content-Type", "application/json");
        setFinished(true);
        emit readyRead();
        emit finished();
    }
    void abort() override { finish({}, 0); }
    qint64 bytesAvailable() const override { return contents_.size() + QNetworkReply::bytesAvailable(); }

protected:
    qint64 readData(char *buffer, qint64 limit) override
    {
        if (contents_.isEmpty())
            return -1;
        const auto amount = static_cast<int>(qMin(limit, qint64(contents_.size())));
        std::copy_n(contents_.constData(), amount, buffer);
        contents_.remove(0, amount);
        return amount;
    }

private:
    QByteArray contents_;
};

class CatalogNetwork final : public QNetworkAccessManager {
public:
    QList<QNetworkRequest> requests;
    QList<Operation> operations;

    void reply(const QByteArray &body, int status = 200)
    {
        for (const auto &pending : std::exchange(pending_, {}))
            if (pending)
                pending->finish(body, status);
    }

protected:
    QNetworkReply *createRequest(Operation method, const QNetworkRequest &request, QIODevice *) override
    {
        requests.append(request);
        operations.append(method);
        auto *response = new CatalogReply(request, this);
        pending_.append(response);
        return response;
    }

private:
    QList<QPointer<CatalogReply>> pending_;
};

QToolButton *button(ShellWindow &window, const char *name)
{
    return window.findChild<QToolButton *>(QString::fromLatin1(name));
}

QWidget *panel(ShellWindow &window, const char *name)
{
    return window.findChild<QWidget *>(QString::fromLatin1(name));
}

void screenshot(QWidget &window, const QString &name)
{
    const auto folder = qEnvironmentVariable("MW_SHELL_SCREENSHOTS");
    if (!folder.isEmpty())
        QVERIFY(window.grab().save(QDir(folder).filePath(name + ".png")));
}

QJsonObject json(const QString &fileName)
{
    QFile file(fileName);
    if (!file.open(QIODevice::ReadOnly))
        return {};
    return QJsonDocument::fromJson(file.readAll()).object();
}

void verifyWelcomeCenter(ShellWindow &window, QWidget &card)
{
    QVERIFY(card.isVisible());
    QVERIFY(qAbs(2 * card.x() + card.width() - window.width()) <= 1);
    QVERIFY(qAbs(2 * card.y() + card.height() - window.height()) <= 1);
    QVERIFY(window.rect().contains(card.geometry()));
    QVERIFY(button(window, "enterWorkbench"));
}
}

class WorkbenchShellTest : public QObject {
    Q_OBJECT
private slots:
    void initTestCase();
    void firstLaunch();
    void setupFiles();
    void providerSettings();
    void startupCatalog();
    void legacySetup();
    void emptyPanel();
    void sidebarFold();
    void chromeMotion();
    void windowControls();
    void moveAndResize();
    void materialStates();
    void inactiveWindowColors();
    void desktopBackdrop();
};

void WorkbenchShellTest::initTestCase()
{
    QVERIFY(mw::workbench::applyWorkbenchFont());
    for (const int weight : {QFont::Normal, QFont::Bold}) {
        auto font = QApplication::font();
        font.setWeight(weight);
        const auto face = QRawFont::fromFont(font);
        QVERIFY(face.isValid());
        QCOMPARE(face.familyName(), QStringLiteral("MiSans"));
        QCOMPARE(face.weight(), weight);
        for (const auto glyph : QString::fromUtf8(u8"喵悟迪迪设置跳过ABC123")) {
            QVERIFY(face.supportsCharacter(glyph));
        }
    }
}

void WorkbenchShellTest::desktopBackdrop()
{
    const auto expectation = qEnvironmentVariable("MW_TEST_DESKTOP_BACKDROP");
    if (expectation.isEmpty())
        QSKIP("Requires an interactive desktop with a known backdrop capability");
    const auto area = QGuiApplication::primaryScreen()->availableGeometry();
    QWidget background;
    background.setGeometry(QRect(area.center() - QPoint(360, 230), QSize(720, 460)));
    background.setAutoFillBackground(true);
    const auto setBackground = [&](const QColor &color) {
        auto palette = background.palette();
        palette.setColor(QPalette::Window, color);
        background.setPalette(palette);
    };
    setBackground(QColor("#b44636"));
    background.show();
    QTemporaryDir dir;
    QVERIFY(dir.isValid());
    const auto state = dir.filePath(".miaowu");
    QVERIFY(WelcomeSetup(state).save(state, {}, {}).isEmpty());
    ShellWindow window(state);
    window.setGeometry(QRect(area.center() - QPoint(250, 165), QSize(500, 330)));
    window.show();
    window.raise();
    window.activateWindow();
    QTRY_VERIFY(window.isActiveWindow());
    QTest::keyClick(&window, Qt::Key_F2);
    auto *content = panel(window, "functionPanel");
    QVERIFY(content && content->isVisible());
    auto *didi = button(window, "didiButton");
    QVERIFY(didi);
    const QRect layout = content->geometry();
    const auto capture = [&](const QString &name) {
        QTest::qWait(500);
        const auto pos = window.mapToGlobal(QPoint());
        const auto pixmap = window.screen()->grabWindow(0, pos.x(), pos.y(), window.width(), window.height());
        const auto folder = qEnvironmentVariable("MW_SHELL_SCREENSHOTS");
        if (!folder.isEmpty() && !pixmap.save(QDir(folder).filePath(name + ".png")))
            qWarning() << "Could not save desktop evidence" << name;
        const auto image = pixmap.toImage();
        const auto scale = pixmap.devicePixelRatio();
        return qMakePair(image.pixelColor(QPoint(content->x() / 2, 160) * scale),
                         image.pixelColor(content->geometry().center() * scale));
    };
    const auto warm = capture(QStringLiteral("desktop-warm"));
    setBackground(QColor("#334fbb"));
    const auto cool = capture(QStringLiteral("desktop-cool"));
    qInfo() << "desktop backdrop warm" << warm.first.name() << "cool" << cool.first.name();
    QCOMPARE(warm.second, QColor(Qt::white));
    QCOMPARE(cool.second, QColor(Qt::white));
    if (expectation == QStringLiteral("blur")) {
        QVERIFY(warm.first.red() > cool.first.red() + 5);
        QVERIFY(cool.first.blue() > warm.first.blue() + 5);
    } else {
        QCOMPARE(warm.first, QColor("#e2e9eb"));
        QCOMPARE(cool.first, warm.first);
    }
    QWidget focusTarget;
    focusTarget.setGeometry(area.x() + 20, area.y() + 20, 110, 80);
    focusTarget.show();
    focusTarget.activateWindow();
    QTRY_VERIFY(focusTarget.isActiveWindow());
    const auto inactive = capture(QStringLiteral("desktop-inactive"));
    QCOMPARE(inactive.first, QColor("#eaf2f5"));
    QCOMPARE(inactive.second, QColor(Qt::white));
    window.activateWindow();
    QTRY_VERIFY(window.isActiveWindow());
    QTest::keyClick(&window, Qt::Key_F2);
    QTRY_VERIFY(didi->hasFocus());
    QCOMPARE(content->geometry(), layout);
    QCOMPARE(capture(QStringLiteral("desktop-reactivated")), cool);
}

void WorkbenchShellTest::materialStates()
{
    using mw::platform::WindowBackdrop;
    using mw::workbench::MaterialState;
    mw::workbench::WindowMaterial material;
    WindowBackdrop available = WindowBackdrop::None;
    bool enabled = false;
    const auto backend = [&](bool request) {
        enabled = request && available != WindowBackdrop::None;
        return enabled ? available : WindowBackdrop::None;
    };
    QCOMPARE(material.refresh(true, true, backend), MaterialState::ActiveSolid);
    available = WindowBackdrop::SystemAcrylic;
    QCOMPARE(material.refresh(true, true, backend), MaterialState::SystemAcrylic);
    QVERIFY(enabled);
    QCOMPARE(material.refresh(false, true, backend), MaterialState::InactiveSolid);
    QVERIFY(!enabled);
    QCOMPARE(material.refresh(true, false, backend), MaterialState::ActiveSolid);
    QVERIFY(!enabled);
    available = WindowBackdrop::CompositorBlur;
    QCOMPARE(material.refresh(true, true, backend), MaterialState::CompositorBlur);
    available = WindowBackdrop::None;
    QCOMPARE(material.refresh(true, true, backend), MaterialState::ActiveSolid);
    QVERIFY(!enabled);
}

void WorkbenchShellTest::inactiveWindowColors()
{
    QTemporaryDir dir;
    QVERIFY(dir.isValid());
    const auto state = dir.filePath(".miaowu");
    QVERIFY(WelcomeSetup(state).save(state, {}, {}).isEmpty());
    ShellWindow window(state, false);
    window.show();
    QTest::keyClick(&window, Qt::Key_Escape);
    QTest::keyClick(&window, Qt::Key_F2);
    auto *content = panel(window, "functionPanel");
    QVERIFY(content && content->isVisible());
    const auto color = [](QWidget &widget, QPoint point) {
        const auto image = widget.grab();
        return image.toImage().pixelColor(point * image.devicePixelRatio());
    };
    const auto bounds = content->geometry();
    QEvent activate(QEvent::WindowActivate);
    QApplication::sendEvent(&window, &activate);
    QCOMPARE(color(window, {10, 180}), QColor("#e2e9eb"));
    QCOMPARE(color(*content, content->rect().center()), QColor(Qt::white));
    screenshot(window, QStringLiteral("material-active-solid"));
    QEvent deactivate(QEvent::WindowDeactivate);
    QApplication::sendEvent(&window, &deactivate);
    QCOMPARE(color(window, {10, 180}), QColor("#eaf2f5"));
    QCOMPARE(color(*content, content->rect().center()), QColor(Qt::white));
    QCOMPARE(content->geometry(), bounds);
    screenshot(window, QStringLiteral("material-inactive"));
    QApplication::sendEvent(&window, &activate);
    QCOMPARE(color(*content, content->rect().center()), QColor(Qt::white));
    QCOMPARE(content->geometry(), bounds);
}

void WorkbenchShellTest::firstLaunch()
{
    QTemporaryDir dir;
    QVERIFY(dir.isValid());
    const auto root = dir.filePath(".miaowu");
    {
        ShellWindow discarded(root, false);
        discarded.show();
        QVERIFY(panel(discarded, "welcomeCard")->isVisible());
        QVERIFY(button(discarded, "closeButton")->isVisible());
        QVERIFY(!button(discarded, "foldButton")->isVisible());
        button(discarded, "closeButton")->click();
        QVERIFY(!QFileInfo::exists(root));
    }
    {
        ShellWindow window(root, false);
        window.show();
        auto *card = panel(window, "welcomeCard");
        QVERIFY(card);
        QCOMPARE(card->width(), 656);
        QVERIFY(!panel(window, "functionPanel")->isVisible());
        QCOMPARE(card->window(), &window);
        QCOMPARE(card->parentWidget(), &window);
        verifyWelcomeCenter(window, *card);
        screenshot(window, QStringLiteral("welcome"));
        QTest::keyClick(&window, Qt::Key_F2);
        verifyWelcomeCenter(window, *card);
        window.resize(1200, 800);
        verifyWelcomeCenter(window, *card);
        auto *provider = window.findChild<QComboBox *>("providers");
        QVERIFY(provider);
        QCOMPARE(provider->count(), 7);
        QCOMPARE(provider->itemText(2), QString::fromUtf8(u8"小米 MiMo"));
        QCOMPARE(provider->itemText(6), QStringLiteral("Kimi"));
        provider->setCurrentIndex(2);
        const auto bounds = card->geometry();
#ifdef Q_OS_WIN
        auto *key = window.findChild<QLineEdit *>("apiKey");
        QVERIFY(key && key->isVisible());
        key->setText("dummy-test-key");
        auto *eye = button(window, "showKey");
        eye->click();
        QCOMPARE(key->echoMode(), QLineEdit::Normal);
        eye->click();
        QCOMPARE(key->echoMode(), QLineEdit::Password);
#endif
        QCOMPARE(card->geometry(), bounds);
        screenshot(window, QStringLiteral("welcome-provider"));
        window.resize(320, 520);
        QCoreApplication::processEvents();
        verifyWelcomeCenter(window, *card);
        const auto labels = window.findChildren<QLabel *>(QString(), Qt::FindDirectChildrenOnly);
        QVERIFY(!labels.isEmpty());
        QCOMPARE(labels.first()->text(), QString::fromUtf8(u8"喵悟"));
        screenshot(window, QStringLiteral("welcome-narrow"));
        provider->setCurrentIndex(6);
        auto *enter = button(window, "enterWorkbench");
        QVERIFY(enter && enter->isVisible());
        enter->click();
        QVERIFY(!card->isVisible());
        QVERIFY(!panel(window, "functionPanel")->isVisible());
        QCOMPARE(json(root + "/config.json").value("activeProvider"), QJsonValue(QJsonValue::Null));
    }
    ShellWindow reopened(root);
    reopened.show();
    QVERIFY(!panel(reopened, "welcomeCard")->isVisible());
    QVERIFY(!panel(reopened, "functionPanel")->isVisible());
    const auto keyboardRoot = dir.filePath("keyboard");
    ShellWindow keyboardFirst(keyboardRoot);
    keyboardFirst.show();
    QTest::keyClick(button(keyboardFirst, "enterWorkbench"), Qt::Key_Space);
    QVERIFY(!panel(keyboardFirst, "welcomeCard")->isVisible());
    QVERIFY(WelcomeSetup(keyboardRoot).completed());
}

void WorkbenchShellTest::setupFiles()
{
    QTemporaryDir dir;
    QVERIFY(dir.isValid());
    const QString root = dir.filePath(".miaowu");
    const QString workspace = dir.filePath(QString::fromUtf8(u8"空白工作空间"));
    QVERIFY(QDir().mkpath(workspace));
    WelcomeSetup setup(root);
    QVERIFY(!setup.completed());
    QVERIFY(WelcomeSetup::validateWorkspace(workspace, true).isEmpty());
    {
        QFile stale(workspace + "/.hidden");
        QVERIFY(stale.open(QIODevice::WriteOnly));
    }
    QVERIFY(!setup.save(workspace, {}, {}).isEmpty());
    QVERIFY(!setup.completed());
    QVERIFY(QFile::remove(workspace + "/.hidden"));
    QVERIFY(!setup.save(workspace, "invented", "dummy-preview").isEmpty());
    QVERIFY(QDir().mkpath(root + "/config.json"));
    QVERIFY(!setup.save(workspace, {}, {}).isEmpty());
    QVERIFY(!setup.completed());
    QVERIFY(QDir().rmdir(root + "/config.json"));
    QVERIFY(QDir().mkpath(root + "/provider.json"));
    QVERIFY(!setup.save(workspace, {}, {}).isEmpty());
    QVERIFY(!QFileInfo::exists(root + "/config.json"));
    QVERIFY(QDir().rmdir(root + "/provider.json"));

    const QString secret = "test-key-is-not-a-real-secret";
    QVERIFY(setup.save(workspace, "xiaomi.mimo", secret).isEmpty());
    QVERIFY(setup.completed());
    const auto config = json(root + "/config.json");
    QCOMPARE(config.value("workspace").toString(), workspace);
    QCOMPARE(config.value("activeProvider").toString(), QStringLiteral("xiaomi.mimo"));
    const auto rows = json(root + "/provider.json").value("providers").toArray();
    QCOMPARE(rows.size(), 1);
    QCOMPARE(rows.at(0).toObject().value("id").toString(), QStringLiteral("xiaomi.mimo"));
    QCOMPARE(rows.at(0).toObject().value("model").toString(), QStringLiteral("mimo-v2.6-flash"));
    QVERIFY(!QJsonDocument(config).toJson().contains(secret.toUtf8()));
    QVERIFY(!QJsonDocument(rows).toJson().contains(secret.toUtf8()));
    const auto ref = rows.at(0).toObject().value("credentialRef").toString();
#ifdef Q_OS_WIN
    QVERIFY(ref.endsWith(".dpapi"));
    QFile blob(root + "/" + ref);
    QVERIFY(blob.open(QIODevice::ReadOnly));
    const auto bytes = blob.readAll();
    QVERIFY(!bytes.isEmpty() && !bytes.contains(secret.toUtf8()));
#else
    QVERIFY(ref.startsWith("session-"));
    QVERIFY(!QFileInfo::exists(root + "/" + ref));
#endif
    QVERIFY(setup.save(workspace, {}, {}).isEmpty());
    QCOMPARE(json(root + "/config.json"), config);
}

void WorkbenchShellTest::legacySetup()
{
    QTemporaryDir dir;
    QVERIFY(dir.isValid());
    const auto root = dir.filePath(".miaowu");
    const auto workspace = dir.filePath(".didi");
    QVERIFY(QDir().mkpath(root));
    QVERIFY(QDir().mkpath(workspace));
    WelcomeSetup setup(root);
    QFile file(root + "/config.json");
    const QByteArray legacy = R"({"schemaVersion":1,"firstLaunch":false,"ui":{"scale":1.5},"agent":{"items":[1,2]},"extra":true})";
    for (const auto &invalid : {QByteArray("{"), QByteArray(legacy).replace(":1,", ":2,"),
                               QByteArray(R"({"schemaVersion":1})")}) {
        QVERIFY(file.open(QIODevice::WriteOnly | QIODevice::Truncate));
        QCOMPARE(file.write(invalid), qint64(invalid.size()));
        file.close();
        QVERIFY(setup.save(workspace, {}, {}).contains("config.json"));
        QVERIFY(!QFileInfo::exists(root + "/provider.json"));
        QVERIFY(file.open(QIODevice::ReadOnly));
        QCOMPARE(file.readAll(), invalid);
        file.close();
    }
    QVERIFY(file.open(QIODevice::WriteOnly));
    QCOMPARE(file.write(legacy), qint64(legacy.size()));
    file.close();
    QVERIFY(!setup.completed());
    QVERIFY(setup.save(workspace, "deepseek", "synthetic-test").isEmpty());
    QVERIFY(setup.completed());
    const auto saved = json(file.fileName());
    const auto original = QJsonDocument::fromJson(legacy).object();
    for (const auto &key : original.keys())
        QCOMPARE(saved.value(key), original.value(key));
    QCOMPARE(saved.value("workspace").toString(), workspace);
    QCOMPARE(saved.value("activeProvider").toString(), QStringLiteral("deepseek"));
    QCOMPARE(json(root + "/provider.json").value("providers").toArray().size(), 1);
}

void WorkbenchShellTest::providerSettings()
{
    QTemporaryDir directory;
    QVERIFY(directory.isValid());
    const auto root = directory.path();
    WelcomeSetup setup(root);
    QVERIFY(setup.save(root, "deepseek", "synthetic-key", "deepseek-v4-flash").isEmpty());
    QCOMPARE(setup.providerConfiguration("deepseek").value("protocol").toString(), QString("chat-completions"));
    QCOMPARE(setup.credential("deepseek"), QByteArray("synthetic-key"));
    const auto before = json(root + "/provider.json");
    QVERIFY(!setup.save(root, "deepseek", {}, "unknown-model", {}, true).isEmpty());
    QCOMPARE(json(root + "/provider.json"), before);
    QVERIFY(!setup.save(root, "deepseek", {}, "deepseek-flash", "https://other.invalid/models", true).isEmpty());
    QCOMPARE(json(root + "/provider.json"), before);

    ShellWindow window(root, false);
    window.show();
    QTest::keyClick(&window, Qt::Key_F2);
    button(window, "settingsButton")->click();
    auto *dialog = window.findChild<QDialog *>("providerSettings");
    QVERIFY(dialog && dialog->isVisible());
    auto *models = dialog->findChild<QComboBox *>("providerModels");
    QVERIFY(models);
    QCOMPARE(models->currentText(), QString("deepseek-v4-flash"));
    models->setCurrentText("deepseek-flash");
#ifndef Q_OS_WIN
    dialog->findChild<QLineEdit *>("apiKey")->setText("synthetic-key");
#endif
    dialog->findChild<QToolButton *>("enterWorkbench")->click();
    QTRY_VERIFY(!window.findChild<QDialog *>("providerSettings"));
    QCOMPARE(setup.providerConfiguration("deepseek").value("model").toString(), QString("deepseek-flash"));
    QCOMPARE(setup.savedWorkspace(), root);

    // A no-model Kimi account can retain the list consent without activating chat.
    QVERIFY(setup.save(root, "kimi", "synthetic-kimi", {}, "https://api.moonshot.cn/v1/models", true).isEmpty());
    QCOMPARE(setup.providerConfiguration("kimi").value("listEndpoint").toString(), QString("https://api.moonshot.cn/v1/models"));
    QVERIFY(json(root + "/config.json").value("activeProvider").isNull());
    QVERIFY(!QJsonDocument(json(root + "/provider.json")).toJson().contains("synthetic"));
}

void WorkbenchShellTest::startupCatalog()
{
    using mw::model::CatalogSnapshot;
    QTemporaryDir folder;
    QVERIFY(folder.isValid());
    const auto root = folder.path();
    const auto original = QByteArray(R"({"object":"list","data":[{"id":"fixture-original","object":"model"}]})");
    const auto added = QByteArray(R"({"object":"list","data":[{"id":"fixture-added","object":"model"}]})");
    const auto deepSeek = QStringLiteral("https://api.deepseek.com/models");
    const auto kimi = QStringLiteral("https://api.moonshot.cn/v1/models");
    auto transport = std::make_unique<CatalogNetwork>();
    auto *probe = transport.get();
    WelcomeSetup setup(root, std::move(transport));
    setup.refreshModelLists();
    QVERIFY(probe->requests.isEmpty());
    QVERIFY(setup.save(root, "deepseek", "fake-deepseek", "deepseek-flash", deepSeek).isEmpty());
    QVERIFY(setup.save(root, "kimi", "fake-kimi", {}, kimi, true).isEmpty());
    QVERIFY(setup.save(root, "xiaomi.mimo", "fake-mimo", {}, {}, true).isEmpty());
    QVERIFY(setup.save(root, "glm", "fake-glm", {}, {}, true).isEmpty());
    const mw::model::CatalogScope scope{"deepseek", "default",
        setup.providerConfiguration("deepseek").value("credentialRef").toString()};
    const auto check = [&](const QString &id) {
        WelcomeSetup reader(root);
        const auto restored = reader.catalogCache().restore(scope);
        const auto *snapshot = std::get_if<std::optional<CatalogSnapshot>>(&restored);
        QVERIFY(snapshot && *snapshot);
        QCOMPARE((*snapshot)->models.at(0).id, id);
    };
#ifndef Q_OS_WIN
    // The live session can refresh, then a restarted Debian workbench has the snapshot and no key.
    setup.refreshModelLists();
    QCOMPARE(probe->requests.size(), 2);
    probe->reply(original);
    check("fixture-original");
#endif
    for (int launch = 0; launch < 2; ++launch) {
        auto network = std::make_unique<CatalogNetwork>();
        auto *observed = network.get();
        ShellWindow window(root, false, std::move(network));
        window.show();
        QVERIFY(window.isVisible());
        QVERIFY(observed->requests.isEmpty());
#ifdef Q_OS_WIN
        QTRY_COMPARE(observed->requests.size(), 2);
        QVERIFY(!window.findChild<QDialog *>("providerSettings"));
        for (const auto operation : observed->operations)
            QCOMPARE(operation, QNetworkAccessManager::GetOperation);
        QSet<QUrl> destinations;
        for (const auto &request : observed->requests)
            destinations.insert(request.url());
        QVERIFY(destinations == QSet<QUrl>({QUrl(deepSeek), QUrl(kimi)}));
        if (launch == 0) {
            observed->reply(original);
            check("fixture-original");
        } else {
            check("fixture-original");
            observed->reply(added);
            check("fixture-added");
        }
#else
        QCoreApplication::processEvents();
        QVERIFY(observed->requests.isEmpty());
        check("fixture-original");
#endif
    }
    const auto beforeError = probe->requests.size();
    setup.refreshModelLists();
    QCOMPARE(probe->requests.size(), beforeError + 2);
    probe->reply({}, 429);
#ifdef Q_OS_WIN
    check("fixture-added");
#else
    check("fixture-original");
#endif
    QVERIFY(setup.save(root, "deepseek", {}, "deepseek-flash", {}, true).isEmpty());
    const auto revoked = setup.catalogCache().restore(scope);
    QVERIFY(std::holds_alternative<std::optional<CatalogSnapshot>>(revoked));
    QVERIFY(!std::get<std::optional<CatalogSnapshot>>(revoked));
    const auto before = probe->requests.size();
    setup.refreshModelLists();
    QCOMPARE(probe->requests.size(), before + 1);
    QCOMPARE(probe->requests.last().url(), QUrl(kimi));
    probe->reply(added);
    const mw::model::CatalogScope kimiScope{"kimi", "default",
        setup.providerConfiguration("kimi").value("credentialRef").toString()};
    QVERIFY(setup.save(root, "kimi", {}, {}, {}, true).isEmpty());
    QVERIFY(setup.providerConfiguration("kimi").isEmpty());
    QVERIFY(setup.credential("kimi").isEmpty());
    QVERIFY(!std::get<std::optional<CatalogSnapshot>>(setup.catalogCache().restore(kimiScope)));
    setup.refreshModelLists();
    QCOMPARE(probe->requests.size(), before + 1);
}

void WorkbenchShellTest::emptyPanel()
{
    QTemporaryDir dir;
    QVERIFY(dir.isValid());
    const auto state = dir.filePath(".miaowu");
    QVERIFY(WelcomeSetup(state).save(state, {}, {}).isEmpty());
    ShellWindow window(state);
    window.show();
    QEvent activate(QEvent::WindowActivate);
    QApplication::sendEvent(&window, &activate);
    auto *content = panel(window, "functionPanel");
    auto *didi = button(window, "didiButton");
    auto *settings = button(window, "settingsButton");
    QVERIFY(content && didi && settings);
    QVERIFY(!didi->isVisible());
    QMouseEvent hover(QEvent::MouseMove, QPointF(window.width() / 2, 8),
                      Qt::NoButton, Qt::NoButton, Qt::NoModifier);
    QApplication::sendEvent(&window, &hover);
    QVERIFY(didi->isVisible());
    QTest::keyClick(&window, Qt::Key_F2);
    QVERIFY(didi->hasFocus() || !window.isActiveWindow());
    for (const auto &size : {QSize(820, 550), QSize(1200, 800)}) {
        window.resize(size);
        QCOMPARE(didi->geometry().top(), content->geometry().top());
        QCOMPARE(settings->geometry().bottom(), content->geometry().bottom());
        QTest::mouseClick(didi, Qt::LeftButton);
        QTest::keyClick(settings, Qt::Key_Space);
        if (auto *dialog = window.findChild<QDialog *>("providerSettings")) {
            QVERIFY(dialog->isVisible());
            dialog->reject();
            QCoreApplication::sendPostedEvents(nullptr, QEvent::DeferredDelete);
        }
        QVERIFY(content->children().isEmpty());
        QCOMPARE(content->grab().toImage().pixelColor(content->rect().center()
                 * content->devicePixelRatioF()), QColor(Qt::white));
        qInfo() << "window" << window.size() << "DPR" << window.devicePixelRatioF()
                << "top delta" << didi->y() - content->y()
                << "bottom delta" << settings->geometry().bottom() - content->geometry().bottom();
        screenshot(window, QStringLiteral("chrome-%1").arg(size.width()));
    }
    QTest::keyClick(&window, Qt::Key_Escape);
    QVERIFY(!content->isVisible());
    QTest::keyClick(&window, Qt::Key_Escape);
    QVERIFY(content->isVisible());
}

void WorkbenchShellTest::windowControls()
{
    QTemporaryDir dir;
    QVERIFY(dir.isValid());
    const auto state = dir.filePath(".miaowu");
    QVERIFY(WelcomeSetup(state).save(state, {}, {}).isEmpty());
    ShellWindow window(state);
    window.show();
    QTest::keyClick(&window, Qt::Key_F2);
    auto *maximize = button(window, "maximizeButton");
    QVERIFY(maximize);
    const auto rounded = window.grab().toImage().pixelColor(0, 0);
    QCOMPARE(rounded.alpha(), 0);
    QTest::mouseClick(maximize, Qt::LeftButton);
    QTRY_VERIFY(window.isMaximized());
    screenshot(window, QStringLiteral("maximized"));
    QCOMPARE(window.grab().toImage().pixelColor(0, 0).alpha(), 255);
    QCOMPARE(button(window, "didiButton")->geometry().top(),
             panel(window, "functionPanel")->geometry().top());
    QCOMPARE(button(window, "settingsButton")->geometry().bottom(),
             panel(window, "functionPanel")->geometry().bottom());
    QTest::mouseDClick(&window, Qt::LeftButton, Qt::NoModifier, QPoint(250, 25));
    QTRY_VERIFY(!window.isMaximized());
    QTest::mouseClick(button(window, "minimizeButton"), Qt::LeftButton);
    QTRY_VERIFY(window.isMinimized());
    window.showNormal();
    QTest::mouseClick(button(window, "closeButton"), Qt::LeftButton);
    QTRY_VERIFY(!window.isVisible());
}

void WorkbenchShellTest::sidebarFold()
{
    QTemporaryDir dir;
    QVERIFY(dir.isValid());
    const auto state = dir.filePath(".miaowu");
    QVERIFY(WelcomeSetup(state).save(state, {}, {}).isEmpty());
    ShellWindow window(state, false);
    window.show();
    QTest::keyClick(&window, Qt::Key_F2);
    auto *fold = button(window, "foldButton");
    auto *content = panel(window, "functionPanel");
    auto *didi = button(window, "didiButton");
    auto *settings = button(window, "settingsButton");
    QVERIFY(fold && fold->isVisible());
    const int expanded = content->x();
    QVERIFY(expanded >= 180);
    QTest::mouseClick(fold, Qt::LeftButton);
    QTRY_COMPARE(content->x(), 64);
    QCOMPARE(fold->toolTip(), QString::fromUtf8(u8"展开左侧栏"));
    QCOMPARE(didi->width(), 44);
    QCOMPARE(didi->x(), 10);
    QCOMPARE(didi->y(), content->y());
    QCOMPARE(settings->geometry().bottom(), content->geometry().bottom());
    QVERIFY(content->children().isEmpty());
    screenshot(window, QStringLiteral("sidebar-collapsed"));

    window.resize(391, 321);
    QCOMPARE(content->x(), 64);
    QTest::keyClick(fold, Qt::Key_Space);
    QTRY_COMPARE(content->x(), 180);
    QVERIFY(fold->geometry().right() < button(window, "minimizeButton")->x());
    QTest::keyClick(&window, Qt::Key_Escape);
    QVERIFY(!fold->isVisible());
    QTest::keyClick(&window, Qt::Key_F2);
    QCOMPARE(content->x(), 180);
    QCOMPARE(fold->toolTip(), QString::fromUtf8(u8"折叠左侧栏"));
}

void WorkbenchShellTest::chromeMotion()
{
    QTemporaryDir dir;
    QVERIFY(dir.isValid());
    const auto state = dir.filePath(".miaowu");
    QVERIFY(WelcomeSetup(state).save(state, {}, {}).isEmpty());
    ShellWindow window(state, false);
    window.show();
    window.activateWindow();
    QTRY_VERIFY(window.isActiveWindow());
    QTest::keyClick(&window, Qt::Key_F2);
    auto *fold = button(window, "foldButton");
    QVERIFY(fold && fold->isVisible());
    // Keep chrome open when the real pointer is outside the window.
    fold->setFocus();
    QTRY_VERIFY(window.isActiveWindow());
    const bool animate = mw::workbench::shellMotionEnabled(window);
    qInfo() << "client area animations enabled" << animate;

    for (const char *name : {"didiButton", "settingsButton"}) {
        auto *control = button(window, name);
        QVERIFY(control);
        // Sample the real animation synchronously, even on a slow VM.
        auto *gesture = control->findChild<QVariantAnimation *>();
        QVERIFY(gesture);
        gesture->setCurrentTime(gesture->duration());
        const auto before = control->grab().toImage();
        control->click();
        if (animate) {
            QCOMPARE(gesture->state(), QAbstractAnimation::Running);
            gesture->setCurrentTime(gesture->duration() / 2);
            QVERIFY2(control->grab().toImage() != before, name);
            gesture->setCurrentTime(gesture->duration());
        }
        QCOMPARE(gesture->state(), QAbstractAnimation::Stopped);
        if (auto *dialog = window.findChild<QDialog *>("providerSettings")) {
            dialog->reject();
            QCoreApplication::sendPostedEvents(nullptr, QEvent::DeferredDelete);
            window.activateWindow();
        }
        QCOMPARE(control->grab().toImage(), before);
    }

    auto *content = panel(window, "functionPanel");
    const int expanded = content->x();
    QVERIFY(expanded > 64);
    fold->click();
    auto *slide = window.findChild<QVariantAnimation *>(QString(), Qt::FindDirectChildrenOnly);
    QVERIFY(slide);
    if (animate) {
        QCOMPARE(slide->state(), QAbstractAnimation::Running);
        slide->setCurrentTime(slide->duration() / 2);
        QVERIFY(content->x() < expanded);
        QVERIFY(content->x() > 64);
        slide->setCurrentTime(slide->duration());
    }
    QCOMPARE(slide->state(), QAbstractAnimation::Stopped);
    QCOMPARE(content->x(), 64);
    QCOMPARE(content->geometry().right(), window.width() - 13);
    QCOMPARE(content->geometry().bottom(), window.height() - 13);
}

void WorkbenchShellTest::moveAndResize()
{
    if (QApplication::platformName() != "offscreen")
        QSKIP("Synthetic drags exercise the fallback on the offscreen platform");
    QTemporaryDir dir;
    QVERIFY(dir.isValid());
    const auto state = dir.filePath(".miaowu");
    QVERIFY(WelcomeSetup(state).save(state, {}, {}).isEmpty());
    ShellWindow window(state);
    window.show();
    QTest::keyClick(&window, Qt::Key_F2);
    auto drag = [&](QPoint origin, QPoint delta) {
        const auto global = window.mapToGlobal(origin);
        QMouseEvent press(QEvent::MouseButtonPress, origin, global,
                          Qt::LeftButton, Qt::LeftButton, Qt::NoModifier);
        QApplication::sendEvent(&window, &press);
        QMouseEvent move(QEvent::MouseMove, origin + delta, global + delta,
                         Qt::NoButton, Qt::LeftButton, Qt::NoModifier);
        QApplication::sendEvent(&window, &move);
        QMouseEvent release(QEvent::MouseButtonRelease, origin + delta, global + delta,
                            Qt::LeftButton, Qt::NoButton, Qt::NoModifier);
        QApplication::sendEvent(&window, &release);
    };
    const auto start = window.geometry();
    drag({250, 25}, {40, 30});
    QCOMPARE(window.geometry(), start.translated(40, 30));
    for (auto edge : {Qt::LeftEdge, Qt::TopEdge, Qt::RightEdge, Qt::BottomEdge}) {
        const auto before = window.geometry();
        auto expected = before;
        QPoint origin = window.rect().center();
        QPoint delta;
        switch (edge) {
        case Qt::LeftEdge:
            origin.setX(1); delta.setX(-15); expected.adjust(-15, 0, 0, 0); break;
        case Qt::RightEdge:
            origin.setX(window.width() - 2); delta.setX(15); expected.adjust(0, 0, 15, 0); break;
        case Qt::TopEdge:
            origin.setY(1); delta.setY(-15); expected.adjust(0, -15, 0, 0); break;
        case Qt::BottomEdge:
            origin.setY(window.height() - 2); delta.setY(15); expected.adjust(0, 0, 0, 15); break;
        }
        drag(origin, delta);
        QCOMPARE(window.geometry(), expected);
    }
}

QTEST_MAIN(WorkbenchShellTest)
#include "test_workbench_shell.moc"
