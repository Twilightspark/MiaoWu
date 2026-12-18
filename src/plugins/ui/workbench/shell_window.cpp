#include "shell_window.h"

#include <QApplication>
#include <QCursor>
#include <QIcon>
#include <QKeyEvent>
#include <QLabel>
#include <QMouseEvent>
#include <QPainter>
#include <QPainterPath>
#include <QSettings>
#include <QToolButton>
#include <QWindow>

#include <algorithm>

static void initializeBrandResources()
{
    Q_INIT_RESOURCE(brand);
}

namespace mw::workbench {
namespace {

const auto welcomeShownKey = QStringLiteral("welcomeShown");
constexpr int titleHeight = 64;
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

QToolButton *makeButton(QWidget *parent, const char *name, const QString &label)
{
    auto *button = new QToolButton(parent);
    button->setObjectName(QString::fromLatin1(name));
    button->setAccessibleName(label);
    button->setFocusPolicy(Qt::StrongFocus);
    return button;
}

}

ShellWindow::ShellWindow(QSettings &previewSettings, bool allowBackdrop)
    : QWidget(nullptr, Qt::Window | Qt::FramelessWindowHint | Qt::WindowSystemMenuHint
              | Qt::WindowMinMaxButtonsHint | Qt::WindowCloseButtonHint),
      previewSettings_(previewSettings),
      brandIcon_(new QLabel(this)),
      brandName_(new QLabel(QString::fromUtf8(u8"喵悟"), this)),
      fold_(new ChromeButton(this, "foldButton", QString::fromUtf8(u8"折叠左侧栏"), Glyph::Fold)),
      minimize_(new ChromeButton(this, "minimizeButton", QString::fromUtf8(u8"最小化"), Glyph::Minimize)),
      maximize_(new ChromeButton(this, "maximizeButton", QString::fromUtf8(u8"最大化"), Glyph::Maximize)),
      close_(new ChromeButton(this, "closeButton", QString::fromUtf8(u8"关闭"), Glyph::Close)),
      didi_(new ChromeButton(this, "didiButton", QString::fromUtf8(u8"迪迪"), Glyph::Didi)),
      settings_(new ChromeButton(this, "settingsButton", QString::fromUtf8(u8"设置"), Glyph::Settings)),
      panel_(new ShellSurface(this, 14, false)),
      welcome_(new ShellSurface(this, 24, true)),
      skip_(makeButton(welcome_, "skipWelcomeButton", QString::fromUtf8(u8"跳过"))),
      allowBackdrop_(allowBackdrop),
      recordWelcome_(!previewSettings.value(welcomeShownKey, false).toBool())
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
    setStyleSheet(QStringLiteral(
        "QToolButton#skipWelcomeButton {color:#263f50;background:white;border:1px solid #b5c4c6;border-radius:10px}"
        "QToolButton#skipWelcomeButton:hover, QToolButton#skipWelcomeButton:focus {background:#edf4f3}"));

    const QIcon brand(QStringLiteral(":/MiaoWu.png"));
    setWindowIcon(brand);
    brandIcon_->setPixmap(brand.pixmap(32, 32));
    brandIcon_->setAttribute(Qt::WA_TransparentForMouseEvents);
    brandName_->setToolTip(QString::fromUtf8(u8"喵悟 · 界面使用 MiSans 字体"));
    auto font = brandName_->font();
    font.setBold(true);
    font.setPixelSize(17);
    brandName_->setFont(font);

    for (auto *control : {didi_, settings_})
        control->setText(control->accessibleName());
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
    connect(skip_, &QToolButton::clicked, this, &ShellWindow::skipWelcome);

    panel_->setObjectName(QStringLiteral("functionPanel"));
    panel_->setAttribute(Qt::WA_TransparentForMouseEvents);
    welcome_->setObjectName(QStringLiteral("welcomeCard"));
    welcome_->setAccessibleName(QString::fromUtf8(u8"首次欢迎卡片"));
    skip_->setText(skip_->accessibleName());
    welcome_->setVisible(recordWelcome_);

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
    if (recordWelcome_) {
        QTimer::singleShot(0, this, [this] {
            if (recordWelcome_ && isVisible() && welcome_->isVisible()) {
                previewSettings_.setValue(welcomeShownKey, true);
                previewSettings_.sync();
                recordWelcome_ = false;
            }
        });
    }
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
    const auto surface = mode == MaterialState::InactiveSolid ? QColor("#f1f2f3") : QColor(Qt::white);
    static_cast<ShellSurface *>(panel_)->setColor(surface);
    static_cast<ShellSurface *>(welcome_)->setColor(surface);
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

void ShellWindow::skipWelcome()
{
    if (recordWelcome_) {
        previewSettings_.setValue(welcomeShownKey, true);
        previewSettings_.sync();
        recordWelcome_ = false;
    }
    welcome_->hide();
    setFocus(Qt::OtherFocusReason);
}

void ShellWindow::setChromeVisible(bool visible)
{
    chromeVisible_ = visible;
    for (auto *part : {static_cast<QWidget *>(brandIcon_), static_cast<QWidget *>(brandName_),
                       static_cast<QWidget *>(fold_), static_cast<QWidget *>(minimize_), static_cast<QWidget *>(maximize_),
                       static_cast<QWidget *>(close_), static_cast<QWidget *>(didi_),
                       static_cast<QWidget *>(settings_), panel_})
        part->setVisible(visible);
    if (visible)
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
    brandIcon_->setGeometry(16, 16, 32, 32);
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
    const QSize card(std::min(width() - 48, 480), std::min(height() - 112, 300));
    welcome_->setGeometry((width() - card.width()) / 2, (height() - card.height()) / 2,
                          card.width(), card.height());
    skip_->setGeometry(card.width() - 86, card.height() - 50, 72, 36);
    welcome_->raise();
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
    case MaterialState::InactiveSolid: background = QColor("#e2e5e8"); break;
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
        const auto pill = QRectF(minimize_->geometry().united(close_->geometry())).adjusted(0, 3, 0, -3);
        QLinearGradient fill(pill.topLeft(), pill.bottomLeft());
        fill.setColorAt(0, QColor(255, 255, 255, glass ? 119 : 150));
        fill.setColorAt(1, QColor(255, 255, 255, glass ? 51 : 75));
        QPainterPath capsule;
        capsule.addRoundedRect(pill, 19, 19);
        painter.fillPath(capsule, fill);
        painter.setPen(QColor(255, 255, 255, 145));
        painter.drawPath(capsule);
        painter.setPen(QColor(38, 63, 80, 52));
        painter.drawLine(fold_->x() - 5, 24, fold_->x() - 5, 40);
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
    if (event->key() == Qt::Key_F2) {
        setChromeVisible(true);
        didi_->setFocus(Qt::ShortcutFocusReason);
    } else if (event->key() == Qt::Key_Escape) {
        if (welcome_->isVisible()) {
            skipWelcome();
        } else {
            setFocus(Qt::ShortcutFocusReason);
            setChromeVisible(!chromeVisible_);
        }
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
