#pragma once

#include <QElapsedTimer>
#include <QHash>
#include <QJsonObject>
#include <QList>
#include <QString>
#include <optional>

namespace mw::desktop {

struct WindowIdentity {
    quintptr window=0;
    quint32 pid=0,thread=0,session=0;
    quint64 processStarted=0;
    quint16 windowClass=0;
    bool operator==(const WindowIdentity &other) const;
};

struct WindowChoice {
    WindowIdentity id;
    QString title;
};

QJsonObject capabilities();
bool onInputDesktop();
std::optional<WindowIdentity> identifyWindow(quintptr window);
QList<WindowChoice> windowChoices();
QJsonObject nativeTarget(const WindowIdentity &identity);
std::optional<WindowIdentity> nativeTarget(const QJsonObject &value);

class Targets {
public:
    Targets();
    ~Targets();
    Targets(const Targets &)=delete;
    Targets &operator=(const Targets &)=delete;

    bool available() const;
    QString choose(const WindowIdentity &selected);
    std::optional<WindowIdentity> inspect(const QString &reference);
    bool release(const QString &reference);
    void stop();
    void forgetWindow(quintptr window);

private:
    struct Lease { WindowIdentity identity; qint64 expires; };
    QElapsedTimer elapsed_;
    QHash<QString,Lease> leases_;
    quintptr hook_=0, desktopHook_=0;
};

}
