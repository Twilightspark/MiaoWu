#pragma once

#include "kernel/bus_controller.h"

#include <deque>

namespace mw::kernel {
class GenerationController : public QObject {
    Q_OBJECT
public:
    struct PeerSpec {
        QString slot;
        QString instance;
        QString executable;
        QStringList arguments;
        QSet<QString> features;
        bool critical = true;
    };

    GenerationController(Supervisor &, const core::Clock &, unsigned recoveryBudget = 3,
                         std::chrono::seconds recoveryWindow = std::chrono::seconds(60),
                         QObject *parent = nullptr);
    core::Result<void> start(QString program, QString run, QSet<QString> features,
                             BusController::Plan plan, quint64 revision, QList<PeerSpec> peers = {});
    void setDemandProgram(const QString &slot,const QString &program,QStringList arguments = {},
                          QSet<QString> features = {});
    core::Result<void> closeWorkspace(const QString &scope);
    core::Result<void> reconnect(const QString &slot);
    core::Result<void> stop();
    quint64 epoch() const { return epoch_; }

signals:
    void activated(quint64 epoch);
    void failed(const QString &reason);
    void stopped();
    void peerReconnected(const QString &slot);
    void peerUnavailable(const QString &slot);

private:
    enum class State { Idle, Starting, Registering, Running, Fencing, Stopping, Failed };
    void launch();
    void registerPeers();
    void syncPlan();
    void commit();
    void poll();
    void fail(const QString &reason);
    bool launchPeer(const PeerSpec &);
    core::Result<void> admitPeer(const PeerSpec &);

    Supervisor &supervisor_;
    const core::Clock &clock_;
    BusController bus_;
    QTimer poller_;
    const unsigned budget_;
    const std::chrono::seconds recoveryWindow_;
    std::deque<core::Clock::TimePoint> recoveries_;
    State state_ = State::Idle;
    QString program_, run_, oldEndpoint_;
    QSet<QString> features_;
    BusController::Plan plan_;
    quint64 epoch_ = 0, revision_ = 0, installedRevision_ = 0, restartSerial_ = 0;
    QMap<QString,PeerSpec> peers_;
    QMap<QString,QString> pending_;
    QMap<QString,core::Clock::TimePoint> reconnecting_;
    QSet<QString> restart_;
    QSet<QString> attemptedRestart_;
    core::Clock::TimePoint deadline_;
};
} // namespace mw::kernel
