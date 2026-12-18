#pragma once

#include <QJsonObject>
#include <QLockFile>
#include <QString>
#include <memory>

namespace mw::desktop {

qint64 desktopClock();
QJsonObject guardState(const QString &directory);
bool guardAllows(const QString &directory,const QString &scope,const QString &generation);

class GuardLease {
public:
    GuardLease(QString directory,QString scope);
    ~GuardLease();
    GuardLease(const GuardLease &)=delete;
    GuardLease &operator=(const GuardLease &)=delete;

    bool ready() const {return lock_ && lock_->isLocked();}
    bool arm();
    bool refresh();
    bool halt(const QString &state);
    QString generation() const {return generation_;}
    bool armed() const {return state_==QStringLiteral("armed");}

private:
    bool publish();
    QString directory_,scope_,generation_,state_=QStringLiteral("stopped");
    std::unique_ptr<QLockFile> lock_;
};

}
