#pragma once

#include "window_material.h"

#include <QWidget>

#include <functional>

class QComboBox;
class QLabel;
class QLineEdit;
class QScrollArea;
class QToolButton;

namespace mw::workbench {

class WelcomeSetup;

class WelcomeCard final : public QWidget {
public:
    WelcomeCard(QWidget *parent, const WelcomeSetup &setup, std::function<void()> finished);
    void arrange(const QSize &windowSize);
    void setMaterial(MaterialState mode);
    void submit(bool skipModel = false);

protected:
    void paintEvent(QPaintEvent *event) override;

private:
    void chooseWorkspace();
    void updateProvider();
    void setKeyVisible(bool visible);
    void setError(const QString &message);
    void updateWorkspaceText();

    const WelcomeSetup &setup_;
    std::function<void()> finished_;
    QScrollArea *scroll_;
    QWidget *body_;
    QWidget *form_;
    QLabel *mascot_;
    QLabel *optional_;
    QLabel *error_;
    QLabel *keyHint_;
    QLineEdit *workspace_;
    QComboBox *provider_;
    QLineEdit *key_;
    QToolButton *folder_;
    QToolButton *eye_;
    QToolButton *enter_;
    QWidget *keyArea_;
    QString selectedWorkspace_;
    MaterialState mode_ = MaterialState::ActiveSolid;
};

}
