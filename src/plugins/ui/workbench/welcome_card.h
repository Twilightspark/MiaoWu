#pragma once

#include "window_material.h"
#include "plugins/system/modelgateway/catalog_cache.h"

#include <QTimer>
#include <QWidget>

#include <functional>

class QComboBox;
class QCheckBox;
class QLabel;
class QLineEdit;
class QScrollArea;
class QToolButton;

namespace mw::workbench {

class WelcomeSetup;

class WelcomeCard final : public QWidget {
public:
    WelcomeCard(QWidget *parent, const WelcomeSetup &setup, std::function<void()> finished, bool editing = false);
    void arrange(const QSize &windowSize);
    void setMaterial(MaterialState mode);
    void submit(bool skipModel = false);
    void cancelRefresh();

protected:
    void paintEvent(QPaintEvent *event) override;

private:
    void chooseWorkspace();
    void updateProvider();
    void setKeyVisible(bool visible);
    void setError(const QString &message);
    void updateWorkspaceText();
    void refreshModels();
    void queueRefresh();
    void showModels(const QList<mw::model::ListedModel> &listed);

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
    QWidget *modelArea_;
    QComboBox *models_;
    QCheckBox *network_;
    QToolButton *refresh_;
    QTimer refreshDelay_;
    quint64 refreshRequest_ = 0;
    quint64 refreshGeneration_ = 0;
    const bool editing_;
    QString selectedWorkspace_;
    MaterialState mode_ = MaterialState::ActiveSolid;
};

}
