#pragma once
#include "core/error.h"
#include "platform/atomic_file.h"

#include <QMap>
#include <QLockFile>
#include <QSet>

namespace mw::kernel {
struct Release {
    QString id;
    QString platform;
    QString dataFormat;
    bool approved = false;
    QString entry;
    QMap<QString,QByteArray> files;
};

struct Selection {
    quint64 generation = 0;
    QString release;
    QByteArray digest;
    bool operator==(const Selection &other) const
    { return generation == other.generation && release == other.release && digest == other.digest; }
};

enum class UpdatePoint { Prepared, CandidateVerified, PointerWritten, PointerFlushed, PointerReplaced, Completed };

struct Maintenance {
    std::function<core::Result<void>(const QStringList &)> quiesce;
    std::function<core::Result<void>(const Release &)> verifyIsolated;
    std::function<core::Result<void>()> resumeOld;
    std::function<void(UpdatePoint)> observe;
};

class UpdateTransaction {
public:
    // 发行清单由受信调用方提供。实例持有期间启动器或维护进程独占此根。
    UpdateTransaction(QString root,QString platform,QString dataFormat,QMap<QString,Release> approved);
    core::Result<void> acquire();
    core::Result<Selection> recover();
    core::Result<Selection> update(const QString &release,const QStringList &affected,const Maintenance &maintenance);
    core::Result<Selection> rollback(const Maintenance &maintenance);
    struct OnlineSelection { Selection old, candidate; QString entry; };
    core::Result<OnlineSelection> prepareOnline(const QString &release,const QString &slot,
                                               const QString &temporarySlot,const QString &runningEntry);
    core::Result<void> commitOnline(const OnlineSelection &);
    core::Result<void> abortOnline(const OnlineSelection &);
    void finishOnline() { onlineInFlight_ = false; }
    core::Result<QString> executable(const Selection &selection) const;

private:
    struct Journal {
        Selection old;
        Selection candidate;
        QStringList affectedSlots;
        bool completed = false;
    };
    core::Result<Release> verify(const Selection &selection) const;
    core::Result<Journal> journal() const;
    core::Result<void> writeJournal(const Journal &) const;
    core::Result<void> writeActive(const Selection &,const Maintenance *hooks = nullptr) const;

    QString root_;
    QString platform_;
    QString dataFormat_;
    QMap<QString,Release> approved_;
    QLockFile lease_;
    bool onlineInFlight_ = false;
};

core::Result<QMap<QString,Release>> readPinnedReleaseIndex(const QString &path,const QByteArray &trustedHash);
QString hostReleasePlatform();
}
