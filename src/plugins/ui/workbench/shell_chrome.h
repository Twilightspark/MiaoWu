#pragma once

#include <QPainterPath>
#include <QToolButton>
#include <QVariantAnimation>

namespace mw::workbench {

enum class Glyph { Minimize, Maximize, Restore, Close, Fold, Didi, Settings };

QPainterPath continuousOutline(const QRectF &rect, qreal radius);
bool shellMotionEnabled(const QWidget &widget);

class ChromeButton final : public QToolButton {
public:
    ChromeButton(QWidget *parent, const char *name, const QString &label, Glyph glyph);
    void setGlyph(Glyph glyph);
    void setSidebarProgress(qreal progress);
    void animateFold(bool collapsed);

protected:
    void paintEvent(QPaintEvent *) override;
    bool event(QEvent *event) override;

private:
    void react();
    Glyph glyph_;
    QVariantAnimation gesture_{this};
    qreal progress_ = 0;
    qreal foldShift_ = 0;
};

}
