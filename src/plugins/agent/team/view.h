#pragma once

#include <QJsonObject>
#include <QWidget>

class QPlainTextEdit;
class QTabWidget;

namespace mw::team {
class TeamView final : public QWidget {
public:
    TeamView();
    void render(const QJsonObject &conversation);
private:
    QTabWidget *tabs_;
    QPlainTextEdit *answer_,*drafts_,*reviews_,*messages_;
};
}
