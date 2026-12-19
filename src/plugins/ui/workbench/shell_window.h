#pragma once

#include "window_material.h"
#include "shell_chrome.h"
#include "welcome_setup.h"
#include "provider_chat.h"

#include <QPixmap>
#include <QTimer>
#include <QWidget>

#include <optional>

class QLabel;

namespace mw::workbench {

class WelcomeCard;

class ShellWindow final : public QWidget {
public:
    explicit ShellWindow(QString setupDirectory, bool allowBackdrop = true,
                         std::unique_ptr<QNetworkAccessManager> catalogNetwork = {});

protected:
    bool event(QEvent *event) override;
    void changeEvent(QEvent *event) override;
    void showEvent(QShowEvent *event) override;
    void hideEvent(QHideEvent *event) override;
    void closeEvent(QCloseEvent *event) override;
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
    void finishWelcome();
    void openProviderChat();
    Qt::Edges resizeEdges(QPoint point) const;
    void resizeFromPointer(QPoint delta);
    void refreshMaterial();
    void updateCornerMask();

    WelcomeSetup setup_;
    ProviderChat chat_;
    QPixmap brandIcon_;
    QLabel *brandName_;
    ChromeButton *fold_;
    ChromeButton *minimize_;
    ChromeButton *maximize_;
    ChromeButton *close_;
    ChromeButton *didi_;
    ChromeButton *settings_;
    QWidget *panel_;
    WelcomeCard *welcome_;
    QTimer hideChromeTimer_;
    QTimer backdropTimer_;
    QVariantAnimation sidebarAnimation_{this};
    std::optional<bool> sidebarChoice_;
    qreal sidebarProgress_ = 0;
    WindowMaterial material_;
    const bool allowBackdrop_;
    bool active_ = false;
    bool chromeVisible_ = false;
    bool onboarding_;
    bool dragging_ = false;
    Qt::Edges draggingEdges_;
    QPoint dragOrigin_;
    QRect dragGeometry_;
    QPointF rimLight_{.28, 0};
};

}
