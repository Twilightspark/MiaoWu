#pragma once

#include "kernel/bus_controller.h"
#include "kernel/update_transaction.h"

#include <memory>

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
        bool statelessUpdate = false;
        QSet<QString> secretEnv{};
    };

    GenerationController(Supervisor &, const core::Clock &, unsigned recoveryBudget = 3,
                         std::chrono::seconds recoveryWindow = std::chrono::seconds(60),
                         QObject *parent = nullptr);
    core::Result<void> start(QString program, QString run, QSet<QString> features,
                             BusController::Plan plan, quint64 revision, QList<PeerSpec> peers = {});
    enum class HandoverPhase { Prepare, Quiesce, Fence, Rebind, Commit, Resync };
    Q_ENUM(HandoverPhase)
    // Paths come from the deployment layer after package verification.
    core::Result<void> configureHandover(QString selectionFile,QSet<QString> approvedPrograms);
    core::Result<void> replaceBus(const QString &program,int drainTimeoutMs);
    core::Result<void> replaceStateless(const QString &slot,const QString &release,
                                        std::shared_ptr<UpdateTransaction> transaction,int timeoutMs);
    core::Result<void> revokeWorkspace(const QString &scope);
    void setDemandProgram(const QString &slot,const QString &program,QStringList arguments = {},
                          QSet<QString> features = {},bool holdsWriteLock = false,QSet<QString> secretEnv = {});
    core::Result<void> closeWorkspace(const QString &scope);
    core::Result<void> reconnect(const QString &slot);
    core::Result<void> stop();
    quint64 epoch() const { return epoch_; }

signals:
    void activated(quint64 epoch);
    void failed(const QString &reason);
    void stopped();
    void handoverPhaseChanged(HandoverPhase phase);
    void handoverFailed(const QString &reason);
    void statelessUpdated(const QString &slot);
    void statelessUpdateFailed(const QString &slot,const QString &reason);
    void peerReconnected(const QString &slot);
    void peerUnavailable(const QString &slot);

private:
    enum class State { Idle, Starting, Registering, Running, Fencing, RollingBack, Stopping, Failed };
    struct Handover {
        BusController *candidate;
        QString program;
        quint64 epoch;
        int drainTimeoutMs;
        QSet<QString> requiredSlots;
        HandoverPhase phase = HandoverPhase::Prepare;
    };
    enum class SlotPhase { Staging, Starting, Switching, Retiring, Cleaning, Finishing, Restoring };
    struct SlotChange {
        std::shared_ptr<UpdateTransaction> transaction;
        UpdateTransaction::OnlineSelection selection;
        BusController::Plan original;
        QString logical, oldSlot, newSlot;
        int timeoutMs;
        core::Clock::TimePoint deadline;
        SlotPhase phase = SlotPhase::Staging;
        QString failure;
    };
    void advanceSlot();
    void slotOnline(const QString &instance);
    void slotDrained(quint64 revision);
    bool slotStopped(const QString &slot);
    void abortSlot(const QString &reason);
    bool resetSlot(const QString &reason);
    void finishSlot();
    void wire(BusController &);
    BusController &alternate();
    void quiesce();
    void fence();
    void abortHandover(const QString &reason,bool forceFence = false);
    void pollHandover(core::Clock::TimePoint now);
    void busStopped(BusController &);
    void finishStop();
    bool fenced(const BusController &) const;
    core::Result<void> closeWorkspace(const QString &scope,bool emergency);
    core::Result<void> storeSelection(const QString &program);
    core::Result<void> restoreSelection();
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
    BusController primary_;
    BusController spare_;
    BusController *bus_;
    std::optional<Handover> handover_;
    std::optional<SlotChange> slotChange_;
    QMap<QString,QString> liveSlots_;
    QString selectionFile_;
    QSet<QString> approvedPrograms_;
    QSet<QString> writerSlots_;
    quint64 allocatedEpoch_ = 0;
    QString rollbackReason_;
    QTimer poller_;
    const unsigned budget_;
    const std::chrono::seconds recoveryWindow_;
    std::deque<core::Clock::TimePoint> recoveries_;
    State state_ = State::Idle;
    QString program_, run_;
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
