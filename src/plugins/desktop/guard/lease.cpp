#include "lease.h"
#include <QCoreApplication>
#include <QDir>
#include <QFile>
#include <QFileInfo>
#include <QJsonDocument>
#include <QRegularExpression>
#include <QSaveFile>
#include <QUuid>

#ifdef Q_OS_WIN
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#else
#include <time.h>
#endif

namespace mw::desktop {
namespace {
const QRegularExpression identifier(R"(\A[A-Za-z][A-Za-z0-9_-]{0,95}\z)");
const QRegularExpression token(R"(\A[0-9a-f]{32}\z)");

bool localDirectory(const QString &path)
{
    const QFileInfo item(path);
#ifdef Q_OS_WIN
    const auto matching=item.canonicalFilePath().compare(item.absoluteFilePath(),Qt::CaseInsensitive)==0;
#else
    const auto matching=item.canonicalFilePath()==item.absoluteFilePath();
#endif
    return item.isAbsolute() && item.isDir() && !item.isSymLink() && matching &&
           !item.absoluteFilePath().startsWith("//");
}
}

qint64 desktopClock()
{
#ifdef Q_OS_WIN
    return qint64(GetTickCount64());
#else
    timespec now{};
    if (clock_gettime(CLOCK_BOOTTIME,&now)!=0)
        return -1;
    return qint64(now.tv_sec)*1000+now.tv_nsec/1000000;
#endif
}

QJsonObject guardState(const QString &directory)
{
    if (!localDirectory(directory))
        return {};
    const auto path=QDir(directory).filePath("desktop-lease.json");
    const QFileInfo item(path);
    QFile source(path);
    if (item.isSymLink() || !item.isFile() || !source.open(QIODevice::ReadOnly) || source.size()>1024)
        return {};
    const auto document=QJsonDocument::fromJson(source.read(1025));
    const auto row=document.object();
    if (row.size()!=7 || row["format"].toInt()!=1 || !identifier.match(row["scope"].toString()).hasMatch() ||
        !token.match(row["generation"].toString()).hasMatch())
        return {};
    return row;
}

bool guardAllows(const QString &directory,const QString &scope,const QString &generation)
{
    const auto row=guardState(directory);
    bool tickOk=false,expiryOk=false;
    const auto tick=row["at"].toString().toLongLong(&tickOk);
    const auto expires=row["expires"].toString().toLongLong(&expiryOk);
    const auto now=desktopClock();
    return !generation.isEmpty() && row["state"]=="armed" && row["scope"]==scope &&
           row["generation"]==generation && tickOk && expiryOk && tick>=0 && now>=tick &&
           expires>now && expires-tick==600;
}

GuardLease::GuardLease(QString directory,QString scope):directory_(std::move(directory)),scope_(std::move(scope))
{
    if (!localDirectory(directory_) || !identifier.match(scope_).hasMatch())
        return;
    const auto name=QDir(directory_).filePath("desktop-guard.lock");
    if (QFileInfo(name).isSymLink())
        return;
    lock_=std::make_unique<QLockFile>(name);
    lock_->setStaleLockTime(0);
    if (lock_->tryLock(0))
        halt("stopped");
}

GuardLease::~GuardLease()
{
    if (ready())
        halt("stopped");
}

bool GuardLease::arm()
{
    if (!ready())
        return false;
    generation_=QUuid::createUuid().toString(QUuid::Id128);
    state_="armed";
    if (publish())
        return true;
    halt("stopped");
    return false;
}

bool GuardLease::refresh()
{
    if (armed() && ready() && guardAllows(directory_,scope_,generation_) && publish())
        return true;
    if (armed())
        halt("stopped");
    return false;
}

bool GuardLease::halt(const QString &state)
{
    if (state!="paused" && state!="stopped")
        return false;
    generation_=QUuid::createUuid().toString(QUuid::Id128);
    state_=state;
    return ready() && publish();
}

bool GuardLease::publish()
{
    if (!localDirectory(directory_))
        return false;
    const auto now=desktopClock();
    if (now<0)
        return false;
    const auto path=QDir(directory_).filePath("desktop-lease.json");
    if (QFileInfo(path).isSymLink())
        return false;
    QSaveFile target(path);
    const auto record=QJsonDocument(QJsonObject{{"format",1},{"scope",scope_},{"generation",generation_},
                                               {"state",state_},{"at",QString::number(now)},
                                               {"expires",QString::number(now+(armed() ? 600 : 0))},
                                               {"pid",double(QCoreApplication::applicationPid())}}).toJson(QJsonDocument::Compact);
    return target.open(QIODevice::WriteOnly) && target.write(record)==record.size() && target.commit();
}
}
