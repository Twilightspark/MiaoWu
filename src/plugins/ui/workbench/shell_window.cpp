#include "shell_window.h"
#include "welcome_card.h"

#include <QApplication>
#include <QCursor>
#include <QCloseEvent>
#include <QDialog>
#include <QIcon>
#include <QKeyEvent>
#include <QLabel>
#include <QMouseEvent>
#include <QMessageBox>
#include <QPainter>
#include <QPainterPath>
#include <QToolButton>
#include <QWindow>

#include <algorithm>
#include <utility>

static void initializeBrandResources()
{
    Q_INIT_RESOURCE(brand);
}

namespace mw::workbench {
namespace {

constexpr int titleHeight = 64;
constexpr int brandSize = 32;
constexpr int edgeWidth = 6;
constexpr int revealHeight = 10;
constexpr int cornerRadius = 26;
constexpr int panelInset = 12;
constexpr int navHeight = 44;
constexpr int compactWidth = 64;

class ShellSurface final : public QWidget {
public:
    ShellSurface(QWidget *parent, int radius, bool hasBorder)
        : QWidget(parent), radius_(radius), hasBorder_(hasBorder) {}

    void setColor(QColor color)
    {
        color_ = color;
        update();
    }

protected:
    void paintEvent(QPaintEvent *) override
    {
        QPainter painter(this);
        painter.setRenderHint(QPainter::Antialiasing);
        const auto outline = continuousOutline(QRectF(rect()).adjusted(.5, .5, -.5, -.5), radius_);
        painter.fillPath(outline, color_);
        if (hasBorder_) {
            painter.setPen(QColor("#d6dfe1"));
            painter.drawPath(outline);
        }
    }

private:
    int radius_;
    bool hasBorder_;
    QColor color_{"#f1f2f3"};
};

class ProviderSettingsDialog final : public QDialog {
public:
    ProviderSettingsDialog(QWidget *parent, const WelcomeSetup &setup)
        : QDialog(parent), card_(new WelcomeCard(this, setup, [this] { accept(); }, true))
    {
        setObjectName("providerSettings");
        setWindowTitle(QString::fromUtf8(u8"模型设置"));
        setAttribute(Qt::WA_DeleteOnClose);
        setWindowModality(Qt::WindowModal);
        setMinimumSize(360, 420);
        resize(690, 590);
        card_->arrange(size());
        connect(this, &QDialog::finished, card_, &WelcomeCard::cancelRefresh);
    }

protected:
    void resizeEvent(QResizeEvent *event) override
    {
        QDialog::resizeEvent(event);
        card_->arrange(size());
    }

private:
    WelcomeCard *card_;
};

}

ShellWindow::ShellWindow(QString setupDirectory, bool allowBackdrop, std::unique_ptr<QNetworkAccessManager> catalogNetwork)
    : QWidget(nullptr, Qt::Window | Qt::FramelessWindowHint | Qt::WindowSystemMenuHint
              | Qt::WindowMinMaxButtonsHint | Qt::WindowCloseButtonHint),
      setup_(std::move(setupDirectory), std::move(catalogNetwork)),
      brandName_(new QLabel(QString::fromUtf8(u8"喵悟"), this)),
      fold_(new ChromeButton(this, "foldButton", QString::fromUtf8(u8"折叠左侧栏"), Glyph::Fold)),
      minimize_(new ChromeButton(this, "minimizeButton", QString::fromUtf8(u8"最小化"), Glyph::Minimize)),
      maximize_(new ChromeButton(this, "maximizeButton", QString::fromUtf8(u8"最大化"), Glyph::Maximize)),
      close_(new ChromeButton(this, "closeButton", QString::fromUtf8(u8"关闭"), Glyph::Close)),
      didi_(new ChromeButton(this, "didiButton", QString::fromUtf8(u8"迪迪"), Glyph::Didi)),
      settings_(new ChromeButton(this, "settingsButton", QString::fromUtf8(u8"设置"), Glyph::Settings)),
      panel_(new ShellSurface(this, 14, false)),
      welcome_(nullptr),
      allowBackdrop_(allowBackdrop),
      onboarding_(!setup_.completed())
{
    static const bool brandLoaded = [] {
        initializeBrandResources();
        return true;
    }();
    Q_UNUSED(brandLoaded)
    setWindowTitle(QString::fromUtf8(u8"喵悟工作台预览"));
    // DWM system backdrops require a non-layered HWND. X11 compositors use the alpha surface.
    if (QGuiApplication::platformName() != QStringLiteral("windows"))
        setAttribute(Qt::WA_TranslucentBackground);
    setAttribute(Qt::WA_NoSystemBackground);
    setMouseTracking(true);
    setFocusPolicy(Qt::StrongFocus);
    setMinimumSize(320, 240);
    welcome_ = new WelcomeCard(this, setup_, [this] { finishWelcome(); });
    welcome_->setVisible(onboarding_);

    const QIcon brand(QStringLiteral(":/MiaoWu.png"));
    setWindowIcon(brand);
    brandName_->setToolTip(QString::fromUtf8(u8"喵悟 · 界面使用 MiSans 字体"));
    auto font = brandName_->font();
    font.setBold(true);
    font.setPixelSize(18);
    brandName_->setFont(font);

    for (auto *control : {didi_, settings_})
        control->setText(control->accessibleName());
    if (chat_.available()) {
        const auto title = QString::fromUtf8(u8"在线对话");
        didi_->setText(title);
        didi_->setAccessibleName(title);
        didi_->setToolTip(title);
        connect(didi_, &QToolButton::clicked, this, &ShellWindow::openProviderChat);
    }
    connect(&chat_.process(), &QProcess::errorOccurred, this, [this](QProcess::ProcessError error) {
        if (error == QProcess::FailedToStart)
            QMessageBox::warning(this, windowTitle(), QString::fromUtf8(u8"无法启动受管对话，请检查安装文件。"));
    });
    connect(&chat_.process(), QOverload<int, QProcess::ExitStatus>::of(&QProcess::finished),
            this, [this](int code, QProcess::ExitStatus status) {
        if (code != 0 || status != QProcess::NormalExit)
            QMessageBox::warning(this, windowTitle(), QString::fromUtf8(u8"受管对话异常退出，请核对安装文件和连接设置。"));
    });
    connect(settings_, &QToolButton::clicked, this, [this] {
        if (onboarding_)
            return;
        if (chat_.running()) {
            QMessageBox::information(this, windowTitle(), QString::fromUtf8(u8"关闭在线对话窗口后可修改模型设置。"));
            return;
        }
        if (auto *existing = findChild<QDialog *>("providerSettings")) {
            existing->raise();
            existing->activateWindow();
            return;
        }
        (new ProviderSettingsDialog(this, setup_))->show();
    });
    connect(fold_, &QToolButton::clicked, this, &ShellWindow::toggleSidebar);
    sidebarAnimation_.setDuration(190);
    sidebarAnimation_.setEasingCurve(QEasingCurve::OutCubic);
    connect(&sidebarAnimation_, &QVariantAnimation::valueChanged, this, [this](const QVariant &value) {
        sidebarProgress_ = value.toReal();
        placeWidgets();
    });
    connect(minimize_, &QToolButton::clicked, this, &QWidget::showMinimized);
    connect(maximize_, &QToolButton::clicked, this, &ShellWindow::toggleMaximized);
    connect(close_, &QToolButton::clicked, this, &QWidget::close);
    panel_->setObjectName(QStringLiteral("functionPanel"));
    panel_->setAttribute(Qt::WA_TransparentForMouseEvents);

    hideChromeTimer_.setInterval(700);
    connect(&hideChromeTimer_, &QTimer::timeout, this, [this] {
        if (!active_)
            return;
        const auto point = mapFromGlobal(QCursor::pos());
        const bool overChrome = rect().contains(point)
            && (point.y() < titleHeight || point.x() < panel_->x());
        const bool hasChromeFocus = didi_->hasFocus() || settings_->hasFocus() || fold_->hasFocus()
            || minimize_->hasFocus() || maximize_->hasFocus() || close_->hasFocus();
        if (!overChrome && !hasChromeFocus && !dragging_)
            setChromeVisible(false);
    });
    resize(820, 550);
    updateCornerMask();
    setChromeVisible(false);
    backdropTimer_.setInterval(1500);
    connect(&backdropTimer_, &QTimer::timeout, this, &ShellWindow::refreshMaterial);
    QTimer::singleShot(0, this, [this] { setup_.refreshModelLists(); });
}

void ShellWindow::openProviderChat()
{
    if (chat_.running()) {
        QMessageBox::information(this, windowTitle(), QString::fromUtf8(u8"在线对话窗口已打开。"));
        return;
    }
    const auto route = setup_.activeChatRoute();
    const auto key = setup_.credential(route.value("id").toString());
    if (route.isEmpty() || key.isEmpty()) {
        settings_->click();
        return;
    }
    const auto details = QString::fromUtf8(u8"打开 %1 对话？发送消息时，输入与此连接的对话历史会发往 %2。")
        .arg(route.value("model").toString(), route.value("endpoint").toString());
    if (QMessageBox::question(this, QString::fromUtf8(u8"允许在线对话"), details,
        QMessageBox::Yes | QMessageBox::No, QMessageBox::No) == QMessageBox::Yes
        && !chat_.start(route, key, setup_.defaultWorkspace()))
        QMessageBox::warning(this, windowTitle(), QString::fromUtf8(u8"无法准备受管对话，请检查安装文件和安全连接组件。"));
}

void ShellWindow::closeEvent(QCloseEvent *event)
{
    if (!chat_.running()) {
        QWidget::closeEvent(event);
        return;
    }
    event->ignore();
    QMessageBox::information(this, windowTitle(), QString::fromUtf8(u8"请先关闭在线对话窗口。"));
}

bool ShellWindow::event(QEvent *event)
{
    const auto type = event->type();
    const bool handled = QWidget::event(event);
    if (type == QEvent::WindowActivate || type == QEvent::WindowDeactivate) {
        active_ = type == QEvent::WindowActivate;
        if (active_ && chromeVisible_)
            hideChromeTimer_.start();
        refreshMaterial();
    }
    return handled;
}

void ShellWindow::showEvent(QShowEvent *event)
{
    QWidget::showEvent(event);
    QTimer::singleShot(0, this, [this] {
        if (!isVisible())
            return;
        active_ = isActiveWindow();
        refreshMaterial();
        if (allowBackdrop_)
            backdropTimer_.start();
    });
}

void ShellWindow::hideEvent(QHideEvent *event)
{
    backdropTimer_.stop();
    active_ = false;
    refreshMaterial();
    QWidget::hideEvent(event);
}

void ShellWindow::refreshMaterial()
{
    const auto previous = material_.state();
    const auto mode = material_.refresh(active_ && isVisible() && !isMinimized(),
        allowBackdrop_, [this](bool enabled) {
            if (auto *surface = windowHandle()) {
                if (surface->handle())
                    return platform::updateWindowBackdrop(*surface, enabled, material_.backdrop());
            }
            return platform::WindowBackdrop::None;
        });
    if (mode == previous)
        return;
    static_cast<ShellSurface *>(panel_)->setColor(Qt::white);
    welcome_->setMaterial(mode);
    for (auto *control : {fold_, minimize_, maximize_, close_, didi_, settings_})
        control->update();
    updateCornerMask();
    update();
}

void ShellWindow::updateCornerMask()
{
    if (QGuiApplication::platformName() == QStringLiteral("offscreen"))
        return;
    if (isMaximized() || isFullScreen() || material_.state() == MaterialState::SystemAcrylic) {
        clearMask();
        return;
    }
    setMask(QRegion(continuousOutline(QRectF(rect()), cornerRadius).toFillPolygon().toPolygon()));
}

void ShellWindow::finishWelcome()
{
    onboarding_ = false;
    welcome_->hide();
    setFocus(Qt::OtherFocusReason);
    setChromeVisible(false);
}

void ShellWindow::setChromeVisible(bool visible)
{
    chromeVisible_ = visible || onboarding_;
    for (auto *part : {static_cast<QWidget *>(brandName_), static_cast<QWidget *>(minimize_),
                       static_cast<QWidget *>(maximize_), static_cast<QWidget *>(close_)})
        part->setVisible(chromeVisible_);
    for (auto *part : {static_cast<QWidget *>(fold_), static_cast<QWidget *>(didi_),
                       static_cast<QWidget *>(settings_), panel_})
        part->setVisible(visible && !onboarding_);
    if (visible && !onboarding_)
        hideChromeTimer_.start();
    else
        hideChromeTimer_.stop();
    placeWidgets();
}

void ShellWindow::placeWidgets()
{
    const int wideSidebar = std::clamp(qRound(width() * 0.214), 180, 310);
    const int sidebar = qRound(wideSidebar + (compactWidth - wideSidebar) * sidebarProgress_);
    const int sideInset = qRound(12 - 2 * sidebarProgress_);
    brandName_->setText(QString::fromUtf8(onboarding_ && width() > 370 ? u8"欢迎使用喵悟！" : u8"喵悟"));
    brandName_->setGeometry(58, 0, brandName_->sizeHint().width(), titleHeight);
    fold_->setGeometry(brandName_->geometry().right() + 20, 10, 44, 44);
    fold_->setSidebarProgress(sidebarProgress_);
    minimize_->setGeometry(width() - 3 * navHeight - panelInset, 10, navHeight, navHeight);
    maximize_->setGeometry(minimize_->geometry().translated(navHeight, 0));
    close_->setGeometry(maximize_->geometry().translated(navHeight, 0));
    panel_->setGeometry(sidebar, titleHeight, width() - sidebar - panelInset,
                        height() - titleHeight - panelInset);
    didi_->setGeometry(sideInset, panel_->y(), sidebar - 2 * sideInset, navHeight);
    settings_->setGeometry(sideInset, panel_->geometry().bottom() + 1 - navHeight,
                           didi_->width(), navHeight);
    if (onboarding_) {
        welcome_->arrange(size());
        welcome_->raise();
    }
    update();
}

void ShellWindow::updateSidebarLabel()
{
    const bool collapsed = sidebarChoice_.value_or(width() <= 720);
    const auto label = QString::fromUtf8(collapsed ? u8"展开左侧栏" : u8"折叠左侧栏");
    fold_->setAccessibleName(label);
    fold_->setToolTip(label);
}

void ShellWindow::toggleSidebar()
{
    const bool collapsed = !sidebarChoice_.value_or(width() <= 720);
    sidebarChoice_ = collapsed;
    updateSidebarLabel();
    sidebarAnimation_.stop();
    if (!shellMotionEnabled(*this)) {
        sidebarProgress_ = collapsed ? 1 : 0;
        placeWidgets();
        return;
    }
    sidebarAnimation_.setStartValue(sidebarProgress_);
    sidebarAnimation_.setEndValue(collapsed ? 1.0 : 0.0);
    sidebarAnimation_.start();
    fold_->animateFold(collapsed);
}

void ShellWindow::resizeEvent(QResizeEvent *event)
{
    QWidget::resizeEvent(event);
    if (!sidebarChoice_)
        sidebarProgress_ = width() <= 720 ? 1 : 0;
    updateSidebarLabel();
    updateCornerMask();
    placeWidgets();
}

void ShellWindow::paintEvent(QPaintEvent *)
{
    QPainter painter(this);
    painter.setRenderHint(QPainter::Antialiasing);
    painter.setPen(Qt::NoPen);
    const auto mode = material_.state();
    QColor background;
    switch (mode) {
    case MaterialState::InactiveSolid: background = QColor("#eaf2f5"); break;
    case MaterialState::ActiveSolid: background = QColor("#e2e9eb"); break;
    case MaterialState::CompositorBlur: background = QColor(244, 251, 255, 106); break;
    case MaterialState::SystemAcrylic: background = Qt::transparent; break;
    }
    const bool square = isMaximized() || isFullScreen();
    const auto body = continuousOutline(QRectF(rect()), square ? 0 : cornerRadius);
    painter.setCompositionMode(QPainter::CompositionMode_Source);
    if (mode == MaterialState::SystemAcrylic)
        painter.fillRect(rect(), Qt::transparent);
    else
        painter.fillPath(body, background);

    painter.setCompositionMode(QPainter::CompositionMode_SourceOver);
    const bool glass = mode == MaterialState::SystemAcrylic || mode == MaterialState::CompositorBlur;
    if (glass && !square) {
        const auto strokeBox = QRectF(rect()).adjusted(.7, .7, -.7, -.7);
        QPainterPath edge;
        if (mode == MaterialState::SystemAcrylic)
            edge.addRoundedRect(strokeBox, 8, 8);
        else
            edge = continuousOutline(strokeBox, cornerRadius);
        QRadialGradient sheen(QPointF(width() * rimLight_.x(), height() * rimLight_.y()),
                             std::max(width(), height()) * .8);
        sheen.setColorAt(0, QColor(255, 255, 255, 218));
        sheen.setColorAt(.5, QColor(255, 255, 255, 111));
        sheen.setColorAt(1, QColor(255, 255, 255, 39));
        painter.setPen(QPen(sheen, 1.2));
        painter.drawPath(edge);
    }
    if (chromeVisible_) {
        // Prefer the original ICO frame at the screen's physical resolution.
        const int pixels = qRound(brandSize * painter.device()->devicePixelRatioF());
        if (brandIcon_.width() != pixels) {
            brandIcon_.load(QStringLiteral(":/icons/brand/MiaoWu-%1.png").arg(pixels));
            if (brandIcon_.isNull()) {
                const QImage source(QStringLiteral(":/MiaoWu.png"));
                brandIcon_ = QPixmap::fromImage(source.scaledToWidth(pixels, Qt::SmoothTransformation));
            }
        }
        const int inset = (titleHeight - brandSize) / 2;
        painter.drawPixmap(QRect(inset, inset, brandSize, brandSize), brandIcon_);
        const auto pill = QRectF(minimize_->geometry().united(close_->geometry())).adjusted(0, 3, 0, -3);
        QLinearGradient fill(pill.topLeft(), pill.bottomLeft());
        fill.setColorAt(0, QColor(255, 255, 255, glass ? 119 : 150));
        fill.setColorAt(1, QColor(255, 255, 255, glass ? 51 : 75));
        QPainterPath capsule;
        capsule.addRoundedRect(pill, 19, 19);
        painter.fillPath(capsule, fill);
        painter.setPen(QColor(255, 255, 255, 145));
        painter.drawPath(capsule);
        if (!onboarding_) {
            painter.setPen(QColor(38, 63, 80, 52));
            painter.drawLine(fold_->x() - 5, 24, fold_->x() - 5, 40);
        }
    }
}

void ShellWindow::changeEvent(QEvent *event)
{
    QWidget::changeEvent(event);
    if (event->type() != QEvent::WindowStateChange)
        return;
    maximize_->setGlyph(isMaximized() ? Glyph::Restore : Glyph::Maximize);
    const auto label = isMaximized() ? QString::fromUtf8(u8"还原") : QString::fromUtf8(u8"最大化");
    maximize_->setAccessibleName(label);
    maximize_->setToolTip(label);
    updateCornerMask();
    placeWidgets();
    refreshMaterial();
    update();
}

void ShellWindow::toggleMaximized()
{
    isMaximized() ? showNormal() : showMaximized();
}

void ShellWindow::keyPressEvent(QKeyEvent *event)
{
    if (onboarding_) {
        if (event->key() == Qt::Key_Escape)
            welcome_->submit(true);
        else
            QWidget::keyPressEvent(event);
        return;
    }
    if (event->key() == Qt::Key_F2) {
        setChromeVisible(true);
        didi_->setFocus(Qt::ShortcutFocusReason);
    } else if (event->key() == Qt::Key_Escape) {
        setFocus(Qt::ShortcutFocusReason);
        setChromeVisible(!chromeVisible_);
    } else {
        QWidget::keyPressEvent(event);
    }
}

Qt::Edges ShellWindow::resizeEdges(QPoint point) const
{
    Qt::Edges edges;
    if (isMaximized() || isFullScreen())
        return edges;
    if (point.x() < edgeWidth)
        edges |= Qt::LeftEdge;
    else if (point.x() >= width() - edgeWidth)
        edges |= Qt::RightEdge;
    if (point.y() < edgeWidth)
        edges |= Qt::TopEdge;
    else if (point.y() >= height() - edgeWidth)
        edges |= Qt::BottomEdge;
    return edges;
}

void ShellWindow::leaveEvent(QEvent *event)
{
    if (!dragging_)
        unsetCursor();
    QWidget::leaveEvent(event);
}

void ShellWindow::mousePressEvent(QMouseEvent *event)
{
    if (event->button() != Qt::LeftButton) {
        QWidget::mousePressEvent(event);
        return;
    }
    const auto edges = resizeEdges(event->pos());
    if (!edges && event->y() < revealHeight && !chromeVisible_) {
        setChromeVisible(true);
        return;
    }
    if (!edges && (event->y() >= titleHeight || isMaximized()))
        return;
    if (edges && windowHandle() && windowHandle()->startSystemResize(edges))
        return;
    dragging_ = true;
    draggingEdges_ = edges;
    dragOrigin_ = event->globalPos();
    dragGeometry_ = geometry();
}

void ShellWindow::resizeFromPointer(QPoint delta)
{
    auto updated = dragGeometry_;
    if (draggingEdges_.testFlag(Qt::LeftEdge))
        updated.setLeft(std::min(updated.left() + delta.x(), updated.right() - minimumWidth() + 1));
    if (draggingEdges_.testFlag(Qt::RightEdge))
        updated.setRight(std::max(updated.right() + delta.x(), updated.left() + minimumWidth() - 1));
    if (draggingEdges_.testFlag(Qt::TopEdge))
        updated.setTop(std::min(updated.top() + delta.y(), updated.bottom() - minimumHeight() + 1));
    if (draggingEdges_.testFlag(Qt::BottomEdge))
        updated.setBottom(std::max(updated.bottom() + delta.y(), updated.top() + minimumHeight() - 1));
    setGeometry(updated);
}

void ShellWindow::mouseMoveEvent(QMouseEvent *event)
{
    if (dragging_ && event->buttons().testFlag(Qt::LeftButton)) {
        const auto delta = event->globalPos() - dragOrigin_;
        if (draggingEdges_)
            resizeFromPointer(delta);
        else if (delta.manhattanLength() >= QApplication::startDragDistance()) {
            if (windowHandle() && windowHandle()->startSystemMove()) {
                dragging_ = false;
                return;
            }
            move(dragGeometry_.topLeft() + delta);
        }
        return;
    }
    dragging_ = false;
    if (!chromeVisible_ && event->y() < revealHeight)
        setChromeVisible(true);
    if (material_.backdrop() != platform::WindowBackdrop::None && shellMotionEnabled(*this)) {
        rimLight_ = QPointF(qreal(event->x()) / width(), qreal(event->y()) / height());
        update();
    }
    const auto edges = resizeEdges(event->pos());
    const bool horizontal = edges & (Qt::LeftEdge | Qt::RightEdge);
    const bool vertical = edges & (Qt::TopEdge | Qt::BottomEdge);
    if (horizontal && vertical)
        setCursor((edges.testFlag(Qt::LeftEdge) == edges.testFlag(Qt::TopEdge))
                  ? Qt::SizeFDiagCursor : Qt::SizeBDiagCursor);
    else if (horizontal || vertical)
        setCursor(horizontal ? Qt::SizeHorCursor : Qt::SizeVerCursor);
    else
        unsetCursor();
}

void ShellWindow::mouseReleaseEvent(QMouseEvent *event)
{
    if (event->button() == Qt::LeftButton)
        dragging_ = false;
    QWidget::mouseReleaseEvent(event);
}

void ShellWindow::mouseDoubleClickEvent(QMouseEvent *event)
{
    if (chromeVisible_ && event->button() == Qt::LeftButton && event->y() < titleHeight
        && !resizeEdges(event->pos())) {
        dragging_ = false;
        toggleMaximized();
        return;
    }
    QWidget::mouseDoubleClickEvent(event);
}

}
