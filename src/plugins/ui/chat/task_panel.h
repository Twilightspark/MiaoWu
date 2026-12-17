#pragma once

#include "contracts/task.h"
#include "sdk/request.h"
#include <QTimer>

namespace mw::chat {
class TaskPanel {
public:
    using Json = core::JsonValue;
    using Call = std::function<void(const QString &,const QString &,Json,sdk::ReplyHandler)>;
    using Changed = std::function<void()>;

    TaskPanel(bool enabled,QString session,QString model,Call call,Changed changed);
    bool visible() const { return visible_; }
    QString mountKey() const;
    Json tree(const QString &draft) const;
    Json::Array changes() const;
    void changeSession(const QString &session);
    void goal(const QString &operation,const QString &text);
    bool handles(const QString &action) const;
    void action(const QString &action,const QString &input,const QString &mounted,const sdk::Responder &reply);

private:
    void open();
    void list();
    void select(QString id);
    void inspect();
    void events(bool next);
    void start();
    void control(const QString &method);
    void setState(const Json &state);
    QString ticket(const QString &method) const;
    QString description() const;
    QString listing() const;
    QString status() const;

    bool enabled_,visible_ = false,listBusy_ = false,getBusy_ = false,controlBusy_ = false,more_ = false,eventMore_ = false;
    QString session_,model_,goal_,goalRef_,focus_,status_;
    QString page_ = "0",next_ = "0",eventNext_ = "0",evidence_;
    Json current_;
    Json::Array rows_;
    bool listLoaded_ = false;
    quint64 epoch_ = 0,selectEpoch_ = 0;
    Call call_;
    Changed changed_;
    QTimer poll_;
};
}
