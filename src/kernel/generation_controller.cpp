#include "kernel/generation_controller.h"

#include <QLocalSocket>
#include <limits>
#include <utility>

namespace mw::kernel {
using namespace core;
namespace {
using namespace std::chrono_literals;
const QString busSlot = QStringLiteral("system.bus");
Error unavailable() { return {ErrorCode::Unavailable,QStringLiteral("Generation controller unavailable")}; }
bool ok(const Result<void> &result) { return std::holds_alternative<std::monostate>(result); }
}

GenerationController::GenerationController(Supervisor &supervisor,const Clock &clock,
                                           unsigned recoveryBudget,std::chrono::seconds recoveryWindow,QObject *parent)
    : QObject(parent),supervisor_(supervisor),clock_(clock),bus_(supervisor,clock),budget_(recoveryBudget),recoveryWindow_(recoveryWindow)
{
    poller_.setInterval(20);
    connect(&poller_,&QTimer::timeout,this,&GenerationController::poll);
    connect(&bus_,&BusController::catalogSynced,this,[this](quint64 revision) {
        installedRevision_ = revision;
        registerPeers();
        syncPlan();
    });
    connect(&bus_,&BusController::connectionPrepared,this,[this](const QString &instance,const JsonValue &msg) {
        for (const auto &peer : peers_)
            if (peer.instance == instance) {
                if (!ok(supervisor_.send(peer.slot,msg)))
                    supervisor_.terminate(peer.slot);
                return;
            }
    });
    connect(&bus_,&BusController::online,this,[this](const QString &instance) {
        if (reconnecting_.remove(instance))
            for (const auto &peer : peers_)
                if (peer.instance == instance) {
                    emit peerReconnected(peer.slot);
                    break;
                }
        pending_.remove(instance);
        commit();
    });
    connect(&bus_,&BusController::revoked,this,[this](const QString &instance) {
        if (state_ != State::Running || !reconnecting_.contains(instance))
            return;
        for (const auto &peer : peers_)
            if (peer.instance == instance) {
                if (!ok(admitPeer(peer)))
                    supervisor_.terminate(peer.slot);
                return;
            }
    });
    connect(&bus_,&BusController::activated,this,[this] {
        if (state_ == State::Registering) {
            state_ = State::Running;
            syncPlan();
            emit activated(epoch_);
        }
    });
    connect(&bus_,&BusController::stopped,this,[this] {
        if (state_ == State::Stopping) {
            state_ = State::Idle;
            poller_.stop();
            emit stopped();
        } else if (state_ != State::Idle && state_ != State::Failed) {
            oldEndpoint_ = bus_.endpoint();
            pending_.clear();
            reconnecting_.clear();
            state_ = State::Fencing;
            deadline_ = clock_.now()+5s;
        }
    });
    connect(&supervisor_,&Supervisor::stopped,this,[this](const QString &slot) {
        auto it = peers_.find(slot);
        if (it == peers_.end())
            return;
        pending_.remove(it->instance);
        reconnecting_.remove(it->instance);
        if (bus_.registrationOpen())
            bus_.revoke(it->instance);
        if (restart_.remove(slot) && (state_ == State::Registering || state_ == State::Running)) {
            QString identity;
            bool collision;
            do {
                identity = QStringLiteral("peer-restart-")+QString::number(++restartSerial_);
                collision = false;
                for (const auto &peer : peers_)
                    collision |= peer.instance == identity;
            } while (collision);
            it->instance = identity;
            if (launchPeer(*it) && ok(admitPeer(*it))) {
                if (state_ == State::Registering)
                    pending_.insert(it->instance,slot);
                else
                    reconnecting_.insert(it->instance,clock_.now()+5s);
                return;
            }
            supervisor_.terminate(slot);
        }
        if (state_ == State::Registering && it->critical)
            fail(QStringLiteral("Critical peer exited before registration: ")+slot);
        else if (state_ == State::Running || state_ == State::Registering)
            emit peerUnavailable(slot);
        commit();
    });
}

Result<void> GenerationController::start(QString program,QString run,QSet<QString> features,
                                        BusController::Plan plan,quint64 revision,QList<PeerSpec> peers)
{
    if (state_ != State::Idle || epoch_ != 0)
        return unavailable();
    QSet<QString> instances;
    QMap<QString,PeerSpec> selected;
    for (const auto &peer : peers) {
        if (peer.slot == busSlot || !plan.contains(peer.slot) || plan.value(peer.slot).error ||
            peer.instance.isEmpty() || selected.contains(peer.slot) || instances.contains(peer.instance))
            return Error{ErrorCode::Invalid,QStringLiteral("Invalid generation peer")};
        selected.insert(peer.slot,peer);
        instances.insert(peer.instance);
    }
    program_ = std::move(program);
    run_ = std::move(run);
    features_ = std::move(features);
    plan_ = std::move(plan);
    revision_ = revision;
    peers_ = std::move(selected);
    poller_.start();
    launch();
    return state_ == State::Failed ? Result<void>(unavailable()) : Result<void>(std::monostate{});
}

void GenerationController::setDemandProgram(const QString &slot,const QString &program,QStringList arguments,
                                             QSet<QString> features)
{
    bus_.setDemandProgram(slot,program,std::move(arguments),std::move(features));
}

void GenerationController::launch()
{
    if (epoch_ == std::numeric_limits<quint64>::max()) {
        fail(QStringLiteral("Bus generation exhausted"));
        return;
    }
    state_ = State::Starting;
    attemptedRestart_.clear();
    restart_.clear();
    ++epoch_;
    if (!ok(bus_.start(program_,run_,epoch_,features_,plan_,revision_,true)) && !supervisor_.contains(busSlot))
        fail(QStringLiteral("Cannot start bus generation"));
}

bool GenerationController::launchPeer(const PeerSpec &peer)
{
    return supervisor_.contains(peer.slot) ||
        ok(supervisor_.start(peer.slot,Supervisor::Role::Plugin,peer.executable,peer.arguments));
}

Result<void> GenerationController::admitPeer(const PeerSpec &peer)
{
    return bus_.admit(peer.instance,peer.slot,peer.features);
}

void GenerationController::registerPeers()
{
    if (state_ != State::Starting)
        return;
    state_ = State::Registering;
    deadline_ = clock_.now()+10s;
    pending_ = bus_.rebindDemand();
    for (const auto &peer : peers_) {
        if (launchPeer(peer) && ok(admitPeer(peer))) {
            pending_.insert(peer.instance,peer.slot);
        } else {
            supervisor_.terminate(peer.slot);
            if (peer.critical) {
                fail(QStringLiteral("Cannot register critical peer: ")+peer.slot);
                return;
            }
            emit peerUnavailable(peer.slot);
        }
    }
    commit();
}

void GenerationController::commit()
{
    if (state_ == State::Registering && pending_.isEmpty() && restart_.isEmpty() && bus_.registrationOpen())
        bus_.activate();
}

void GenerationController::syncPlan()
{
    if (state_ == State::Running && bus_.registrationOpen() && installedRevision_ < revision_) {
        if (!ok(bus_.install(plan_,revision_)))
            fail(QStringLiteral("Cannot update workspace routes"));
    }
}

Result<void> GenerationController::closeWorkspace(const QString &scope)
{
    if (state_ != State::Running || revision_ == std::numeric_limits<quint64>::max())
        return unavailable();
    QSet<QString> removed;
    for (auto it = plan_.cbegin(); it != plan_.cend(); ++it)
        if (it->scope == scope)
            removed.insert(it.key());
    if (removed.isEmpty())
        return unavailable();

    for (const auto &slot : removed) {
        const auto peer = peers_.take(slot);
        if (!peer.instance.isEmpty()) {
            reconnecting_.remove(peer.instance);
            pending_.remove(peer.instance);
            bus_.revoke(peer.instance);
        }
        restart_.remove(slot);
        attemptedRestart_.remove(slot);
        plan_.remove(slot);
        if (supervisor_.contains(slot))
            supervisor_.stop(slot);
    }

    for (auto &entry : plan_)
        for (auto it = entry.bindings.begin(); it != entry.bindings.end();) {
            if (removed.contains(it->target))
                it = entry.bindings.erase(it);
            else
                ++it;
        }
    ++revision_;
    syncPlan();
    return std::monostate{};
}

Result<void> GenerationController::reconnect(const QString &slot)
{
    const auto peer = peers_.value(slot);
    if (state_ != State::Running || peer.instance.isEmpty() || !supervisor_.contains(slot) ||
        reconnecting_.contains(peer.instance))
        return unavailable();
    attemptedRestart_.remove(slot);
    reconnecting_.insert(peer.instance,clock_.now()+10s);
    auto status = bus_.revoke(peer.instance);
    if (!ok(status))
        reconnecting_.remove(peer.instance);
    return status;
}

void GenerationController::poll()
{
    const auto now = clock_.now();
    if (state_ == State::Fencing) {
        QLocalSocket probe;
        probe.connectToServer(oldEndpoint_);
        if (probe.waitForConnected(25) ||
            (probe.error() != QLocalSocket::ServerNotFoundError &&
             probe.error() != QLocalSocket::ConnectionRefusedError)) {
            if (now >= deadline_)
                fail(QStringLiteral("Cannot confirm old bus endpoint closed"));
            return;
        }
        while (!recoveries_.empty() && now-recoveries_.front() >= recoveryWindow_)
            recoveries_.pop_front();
        if (recoveries_.size() >= budget_) {
            fail(QStringLiteral("Bus restart budget exhausted"));
            return;
        }
        recoveries_.push_back(now);
        launch();
    }
    if (state_ == State::Registering && !pending_.isEmpty() && now >= deadline_) {
        const auto expired = std::exchange(pending_,{});
        for (auto it = expired.cbegin(); it != expired.cend(); ++it) {
            const auto slot = it.value();
            bus_.revoke(it.key());
            if (peers_.contains(slot) && !attemptedRestart_.contains(slot) && supervisor_.contains(slot)) {
                attemptedRestart_.insert(slot);
                restart_.insert(slot);
                supervisor_.terminate(slot);
            } else if (peers_.value(slot).slot == slot && peers_.value(slot).critical) {
                fail(QStringLiteral("Critical peer registration timed out: ")+slot);
                return;
            } else {
                supervisor_.terminate(slot);
                emit peerUnavailable(slot);
            }
        }
        deadline_ = now+5s;
        commit();
    } else if (state_ == State::Registering && !restart_.isEmpty() && now >= deadline_) {
        fail(QStringLiteral("Cannot confirm terminated peer exited"));
    }
    if (state_ == State::Running)
        for (const auto &peer : peers_)
            if (reconnecting_.contains(peer.instance) && now >= reconnecting_.value(peer.instance)) {
                reconnecting_.remove(peer.instance);
                bus_.revoke(peer.instance);
                if (!attemptedRestart_.contains(peer.slot)) {
                    attemptedRestart_.insert(peer.slot);
                    restart_.insert(peer.slot);
                }
                supervisor_.terminate(peer.slot);
            }
}

Result<void> GenerationController::stop()
{
    if (state_ == State::Idle || state_ == State::Stopping || state_ == State::Failed)
        return unavailable();
    state_ = State::Stopping;
    for (const auto &peer : peers_)
        if (supervisor_.contains(peer.slot))
            supervisor_.stop(peer.slot);
    if (supervisor_.contains(busSlot))
        return bus_.stop();
    poller_.stop();
    state_ = State::Idle;
    emit stopped();
    return std::monostate{};
}

void GenerationController::fail(const QString &reason)
{
    state_ = State::Failed;
    poller_.stop();
    if (supervisor_.contains(busSlot))
        bus_.stop();
    emit failed(reason);
}
} // namespace mw::kernel
