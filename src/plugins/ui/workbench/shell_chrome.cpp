#include "shell_chrome.h"

#include <QApplication>
#include <QEvent>
#include <QPainter>
#include <QStyle>

#include <algorithm>
#include <cmath>

#ifdef Q_OS_WIN
#include <windows.h>
#endif

namespace mw::workbench {

QPainterPath continuousOutline(const QRectF &rect, qreal radius)
{
    QPainterPath path;
    if (radius <= 0) {
        path.addRect(rect);
        return path;
    }
    const qreal r = std::min({radius * 1.268, rect.width() / 2, rect.height() / 2});
    const QPointF centers[] = {
        rect.topRight() + QPointF(-r, r), rect.bottomRight() + QPointF(-r, -r),
        rect.bottomLeft() + QPointF(r, -r), rect.topLeft() + QPointF(r, r)
    };
    const auto component = [](qreal x) { return std::copysign(std::pow(std::abs(x), .758), x); };
    for (int corner = 0; corner < 4; ++corner) {
        for (int point = 0; point <= 24; ++point) {
            const qreal angle = (corner - 1 + point / 24.0) * 1.5707963267948966;
            const QPointF position = centers[corner] + QPointF(r * component(std::cos(angle)),
                                                               r * component(std::sin(angle)));
            if (corner == 0 && point == 0)
                path.moveTo(position);
            else
                path.lineTo(position);
        }
    }
    path.closeSubpath();
    return path;
}

bool shellMotionEnabled(const QWidget &widget)
{
    if (qEnvironmentVariableIntValue("MW_REDUCE_MOTION") != 0)
        return false;
#ifdef Q_OS_WIN
    // The Win7-compatible MinGW headers omit this Vista-era SPI constant.
    constexpr UINT getClientAreaAnimation = 0x1042;
    BOOL animations = TRUE;
    if (SystemParametersInfoW(getClientAreaAnimation, 0, &animations, 0) && !animations)
        return false;
#endif
    return widget.style()->styleHint(QStyle::SH_Widget_Animate, nullptr, &widget);
}

ChromeButton::ChromeButton(QWidget *parent, const char *name, const QString &label, Glyph glyph)
    : QToolButton(parent), glyph_(glyph)
{
    setObjectName(QString::fromLatin1(name));
    setAccessibleName(label);
    setToolTip(label);
    setFocusPolicy(Qt::StrongFocus);
    setMouseTracking(true);
    connect(this, &QToolButton::clicked, this, &ChromeButton::react);
    gesture_.setStartValue(0.0);
    gesture_.setEndValue(1.0);
    connect(&gesture_, &QVariantAnimation::valueChanged, this, [this] { update(); });
}

void ChromeButton::setGlyph(Glyph glyph)
{
    glyph_ = glyph;
    update();
}

void ChromeButton::setSidebarProgress(qreal progress)
{
    progress_ = progress;
    update();
}

void ChromeButton::react()
{
    if (!isActiveWindow() || !shellMotionEnabled(*this) || gesture_.state() == QAbstractAnimation::Running)
        return;
    switch (glyph_) {
    case Glyph::Didi: gesture_.setDuration(560); break;
    case Glyph::Settings: gesture_.setDuration(460); break;
    default: return;
    }
    gesture_.start();
}

void ChromeButton::animateFold(bool collapsed)
{
    gesture_.stop();
    if (!shellMotionEnabled(*this))
        return;
    foldShift_ = collapsed ? -1.8 : 1.8;
    gesture_.setDuration(260);
    gesture_.start();
}

bool ChromeButton::event(QEvent *event)
{
    const bool handled = QToolButton::event(event);
    if (glyph_ == Glyph::Didi || glyph_ == Glyph::Settings) {
        if (event->type() == QEvent::Enter
            || (event->type() == QEvent::FocusIn && !underMouse()))
            react();
    }
    return handled;
}

namespace {

void drawCat(QPainter &painter, qreal tilt, qreal blink)
{
    painter.translate(12, 16);
    painter.rotate(tilt);
    painter.translate(-12, -16);
    QPainterPath head(QPointF(4.45, 10.3));
    head.lineTo(4.7, 3.9);
    head.quadTo(4.8, 2.1, 6.2, 3.25);
    head.lineTo(10, 6.6);
    head.quadTo(12, 6.1, 14, 6.6);
    head.lineTo(17.8, 3.25);
    head.quadTo(19.2, 2.1, 19.3, 3.9);
    head.lineTo(19.55, 10.3);
    head.cubicTo(21.4, 15.75, 16.6, 20.6, 12, 20.6);
    head.quadTo(10, 20.6, 8.2, 19.6);
    head.lineTo(4.8, 20.85);
    head.lineTo(5.65, 17.3);
    head.quadTo(3.05, 14.25, 4.45, 10.3);
    head.closeSubpath();
    painter.drawPath(head);
    painter.setBrush(painter.pen().color());
    painter.setPen(Qt::NoPen);
    for (const auto x : {8.9, 15.1})
        painter.drawEllipse(QPointF(x, 12.8), 1.0 + .25 * blink, 1.6 - 1.25 * blink);
    painter.drawRoundedRect(QRectF(11.02, 14.8, 1.96, 1.25), .55, .55);
}

void drawGear(QPainter &painter, qreal angle)
{
    painter.translate(12, 12);
    painter.rotate(angle);
    QPainterPath gear(QPointF(-1.45, -9.55));
    for (int tooth = 0; tooth < 6; ++tooth) {
        QTransform rotate;
        rotate.rotate(tooth * 60);
        const auto pt = [&](qreal x, qreal y) { return rotate.map(QPointF(x, y)); };
        gear.quadTo(pt(0, -10.25), pt(1.45, -9.55));
        gear.lineTo(pt(2.3, -7.45));
        gear.quadTo(pt(4.05, -6.9), pt(5.25, -5.75));
        gear.lineTo(pt(7.55, -6));
    }
    gear.closeSubpath();
    painter.drawPath(gear);
    painter.drawEllipse(QPointF(), 3.3, 3.3);
}

}

void ChromeButton::paintEvent(QPaintEvent *)
{
    QPainter painter(this);
    painter.setRenderHint(QPainter::Antialiasing);
    const QRectF bounds(rect());
    const bool navigation = glyph_ == Glyph::Didi || glyph_ == Glyph::Settings;
    const bool highlighted = underMouse() || hasFocus() || isDown();
    const bool red = glyph_ == Glyph::Close && highlighted && isActiveWindow();
    const qreal t = gesture_.state() == QAbstractAnimation::Running ? gesture_.currentValue().toReal() : 1;
    const QPointF center = navigation ? QPointF(22, 22) : bounds.center();
    if (highlighted) {
        QRectF target;
        if (navigation)
            target = bounds.adjusted(3, 3, -3, -3);
        else
            target = QRectF(center - QPointF(16, 16), QSizeF(32, 32));
        if (isDown())
            target.adjust(2, 2, -2, -2);
        QLinearGradient tint(target.topLeft(), target.bottomLeft());
        tint.setColorAt(0, red ? QColor("#d34452") : QColor(255, 255, 255, 223));
        tint.setColorAt(1, red ? QColor("#bf2d3d") : QColor(255, 255, 255, 151));
        painter.fillPath(continuousOutline(target, navigation ? 10 : 16), tint);
    }

    const auto ink = red ? QColor(Qt::white) : QColor(isActiveWindow() ? "#263f50" : "#535b61");
    if (navigation && width() > 65) {
        painter.save();
        painter.setOpacity(std::clamp((width() - 65) / 42.0, 0.0, 1.0));
        painter.setPen(ink);
        painter.drawText(QRectF(42, 0, width() - 45, height()), Qt::AlignVCenter, text());
        painter.restore();
    }

    painter.setPen(QPen(ink, glyph_ == Glyph::Didi ? 1.65 : 1.9, Qt::SolidLine,
                        Qt::RoundCap, Qt::RoundJoin));
    painter.translate(center);
    const qreal size = glyph_ == Glyph::Didi ? 22 : (navigation || glyph_ == Glyph::Fold ? 20 : 18);
    painter.scale(size / 24, size / 24);
    painter.translate(-12, -12);
    switch (glyph_) {
    case Glyph::Minimize:
        painter.drawLine(QPointF(4, 12), QPointF(20, 12));
        break;
    case Glyph::Maximize:
        painter.drawRoundedRect(QRectF(4.5, 4.5, 15, 15), 4, 4);
        break;
    case Glyph::Restore: {
        QPainterPath rear(QPointF(8.5, 5.6));
        rear.quadTo(9.4, 3.5, 12, 3.5);
        rear.lineTo(16.9, 3.5);
        rear.quadTo(20.5, 3.5, 20.5, 7.1);
        rear.lineTo(20.5, 12);
        rear.quadTo(20.5, 14.6, 18.4, 15.5);
        painter.drawPath(rear);
        painter.drawRoundedRect(QRectF(3.5, 8, 12.5, 12.5), 3.3, 3.3);
        break;
    }
    case Glyph::Close:
        painter.drawLine(QPointF(5.25, 5.25), QPointF(18.75, 18.75));
        painter.drawLine(QPointF(18.75, 5.25), QPointF(5.25, 18.75));
        break;
    case Glyph::Fold: {
        painter.translate(gesture_.state() == QAbstractAnimation::Running
                              ? std::sin(t * 3.141592653589793) * foldShift_ : 0, 0);
        painter.drawRoundedRect(QRectF(2, 3.75, 20, 16.5), 4, 4);
        painter.setPen(Qt::NoPen);
        painter.setBrush(ink);
        painter.drawRoundedRect(QRectF(4.9, 6.65, 6.3 - 3.5 * progress_, 10.7), 1.4, 1.4);
        break;
    }
    case Glyph::Didi: {
        const qreal tilt = -9 * std::sin(t * 3.141592653589793);
        const qreal blink = std::max(0.0, 1 - std::abs(t - .46) * 7);
        drawCat(painter, tilt, blink);
        break;
    }
    case Glyph::Settings:
        drawGear(painter, 60 * (1 - std::pow(1 - t, 3)) + 5 * std::sin(t * 3.141592653589793));
        break;
    }
}

}
