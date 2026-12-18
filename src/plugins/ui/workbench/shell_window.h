#pragma once

#include "window_material.h"
#include "shell_chrome.h"

#include <QTimer>
#include <QWidget>

#include <optional>

class QLabel;
class QSettings;
class QToolButton;

namespace mw::workbench {

class ShellWindow final : public QWidget {
public:
    explicit ShellWindow(QSettings &previewSettings, bool allowBackdrop = true);

protected:
    bool event(QEvent *event) override;
    void changeEvent(QEvent *event) override;
    void showEvent(QShowEvent *event) override;
    void hideEvent(QHideEvent *event) override;
    void paintEvent(QPaintEvent *event) override;
    void resizeEvent(QResizeEvent *event) override;
    void keyPressEvent(QKeyEvent *event) override;
    void leaveEvent(QEvent *event) override;
    void mouseMoveEvent(QMouseEvent *event) override;
    void mousePressEvent(QMouseEvent *event) override;
    void mouseReleaseEvent(QMouseEvent *event) override;
    void mouseDoubleClickEvent(QMouseEvent *event) override;

private:
    void setChromeVisible(bool visible);
    void placeWidgets();
    void toggleMaximized();
    void toggleSidebar();
    void updateSidebarLabel();
    void skipWelcome();
    Qt::Edges resizeEdges(QPoint point) const;
    void resizeFromPointer(QPoint delta);
    void refreshMaterial();
    void updateCornerMask();

    QSettings &previewSettings_;
    QLabel *brandIcon_;
    QLabel *brandName_;
    ChromeButton *fold_;
    ChromeButton *minimize_;
    ChromeButton *maximize_;
    ChromeButton *close_;
    ChromeButton *didi_;
    ChromeButton *settings_;
    QWidget *panel_;
    QWidget *welcome_;
    QToolButton *skip_;
    QTimer hideChromeTimer_;
    QTimer backdropTimer_;
    QVariantAnimation sidebarAnimation_{this};
    std::optional<bool> sidebarChoice_;
    qreal sidebarProgress_ = 0;
    WindowMaterial material_;
    const bool allowBackdrop_;
    bool active_ = false;
    bool chromeVisible_ = false;
    bool recordWelcome_;
    bool dragging_ = false;
    Qt::Edges draggingEdges_;
    QPoint dragOrigin_;
    QRect dragGeometry_;
    QPointF rimLight_{.28, 0};
};

}
