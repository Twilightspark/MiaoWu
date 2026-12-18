#pragma once

#include <QJsonArray>
#include <QWidget>
#include <functional>

class QLabel;
class QListWidget;
class QLineEdit;
class QPushButton;

namespace mw::workbench {
class Window final : public QWidget {
public:
    using Navigate=std::function<void(const QString &,const QString &)>;
    using Pick=std::function<void(const QString &)>;
    Window(Navigate navigate,Pick chooseDirectory,Pick chooseRow,Pick command,Pick findKnowledge);
    void pages(const QJsonArray &pages);
    void commands(const QJsonArray &actions);
    void content(const QString &title,const QJsonArray &rows);
    void knowledgeSearch(bool enabled);
    void knowledgeQuestion(bool enabled);
    void status(const QString &message);
private:
    QListWidget *navigation_,*items_,*commands_;
    QLineEdit *search_,*knowledge_;
    QPushButton *findKnowledge_,*openKnowledge_,*askKnowledge_;
    QLabel *title_,*status_;
};
}
