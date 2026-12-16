#pragma once
#include "kernel/resolver.h"
#include "kernel/supervisor.h"

namespace mw::kernel {
class BusController : public QObject {
    Q_OBJECT
public:
    using Plan = QMap<QString, ResolvedSlot>;
    BusController(Supervisor &supervisor, const core::Clock &clock, QObject *parent = nullptr,
                  QString slot = QStringLiteral("system.bus"));

    core::Result<void> start(const QString &program, const QString &runId, quint64 epoch,
                             const QSet<QString> &features, const Plan &plan, quint64 revision, bool deferred = false);
    core::Result<void> activate();
    core::Result<void> drain(int timeoutMs);
    const QString &slot() const { return slot_; }
    void transferDemandTo(BusController &);
    bool registrationOpen() const;
    QString endpoint() const { return endpoint_; }
    QMap<QString,QString> rebindDemand();
    QStringList demandSlots() const { return demandRuns_.keys(); }
    struct Swap { QString from, to; int timeoutMs; };
    core::Result<void> install(const Plan &plan, quint64 revision,std::optional<Swap> swap = {});
    core::Result<void> admit(const QString &instance, const QString &slot, const QSet<QString> &features);
    core::Result<void> revoke(const QString &instance);
    core::Result<void> stop(bool retainDemand = false);
    void stopDemand();
    bool active() const;
    // 仅由已验证包与 demand 槽的部署层提供。
    void setDemandProgram(const QString &slot, const QString &executable, QStringList arguments = {},
                          QSet<QString> features = {},QSet<QString> secretEnv = {});

signals:
    void activated();
    void drained();
    void swapDrained(quint64 revision);
    void catalogSynced(quint64 revision);
    void connectionPrepared(const QString &instance, const mw::core::JsonValue &connectMessage);
    void online(const QString &instance);
    void revoked(const QString &instance);
    void failed(const QString &reason);
    void stopped();

private:
    enum class Phase { Idle, Listening, InitialSync, Registering, Activating, Active, Replacing, Stopping, Failed };
    enum class Admission { Pending, Admitted, Online, Revoking };
    struct Peer {
        QString slot;
        QString token;
        QSet<QString> features;
        Admission state;
        core::Clock::TimePoint deadline;
    };

    core::Result<void> sendCatalog();
    void receive(const core::JsonValue &message);
    void checkDeadline();
    void fail(const QString &reason);

    struct DemandProgram { QString executable; QStringList arguments; QSet<QString> features, secretEnv; };
    struct DemandRun { QString instance; QStringList waiters; };
    void wake(const QString &slot, const QString &id);
    void answerWake(const QString &id, const QString &instance);
    QMap<QString, DemandProgram> demandPrograms_;
    QMap<QString, DemandRun> demandRuns_;
    quint64 demandSerial_ = 0;
    Supervisor &supervisor_;
    const core::Clock &clock_;
    const QString slot_;
    QTimer timer_;
    bool slotSwap_ = false;
    std::optional<Swap> nextSwap_;
    QString swapAck_;
    quint64 swapRevision_ = 0;
    bool drainPending_ = false;
    bool retainDemand_ = false;
    bool deferred_ = false;
    Phase phase_ = Phase::Idle;
    core::Clock::TimePoint deadline_{};
    Plan current_;
    Plan next_;
    QMap<QString, Peer> peers_;
    quint64 revision_ = 0;
    quint64 nextRevision_ = 0;
    QString run_;
    QString epoch_;
    QString endpoint_;
    QSet<QString> features_;
};
} // namespace mw::kernel
