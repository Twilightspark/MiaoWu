#include "kernel/generation_controller.h"

#include "platform/atomic_file.h"

#include <QFile>
#include <QFileInfo>
#include <QJsonDocument>
#include <QJsonObject>
#include <QLocalSocket>
#include <algorithm>
#include <limits>
#include <utility>

namespace mw::kernel {
using namespace core;
namespace {
using namespace std::chrono_literals;
const QString busSlot = QStringLiteral("system.bus");
const QString spareSlot = QStringLiteral("system.bus.next");
Error unavailable() { return {ErrorCode::Unavailable,QStringLiteral("Generation controller unavailable")}; }
bool ok(const Result<void> &result) { return std::holds_alternative<std::monostate>(result); }
}

GenerationController::GenerationController(Supervisor &supervisor,const Clock &clock,
                                           unsigned recoveryBudget,std::chrono::seconds recoveryWindow,QObject *parent)
    : QObject(parent),supervisor_(supervisor),clock_(clock),primary_(supervisor,clock),
      spare_(supervisor,clock,nullptr,spareSlot),bus_(&primary_),budget_(recoveryBudget),recoveryWindow_(recoveryWindow)
{
    poller_.setInterval(20);
    connect(&poller_,&QTimer::timeout,this,&GenerationController::poll);
    wire(primary_);
    wire(spare_);
    connect(&supervisor_,&Supervisor::stopped,this,[this](const QString &slot) {
        if (slotStopped(slot))
            return;
        if (handover_ && handover_->requiredSlots.contains(slot)) {
            abortHandover(QStringLiteral("Required peer exited during handover: ")+slot);
            return;
        }
        auto it = peers_.find(slot);
        if (it == peers_.end()) {
            const auto demand = pending_.key(slot);
            if (!demand.isEmpty()) {
                pending_.remove(demand);
                emit peerUnavailable(slot);
                commit();
            }
            return;
        }
        pending_.remove(it->instance);
        reconnecting_.remove(it->instance);
        if (bus_->registrationOpen())
            bus_->revoke(it->instance);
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
        if (state_ == State::Registering && it->critical) {
            const auto reason = QStringLiteral("Critical peer exited before registration: ")+slot;
            if (handover_)
                abortHandover(reason);
            else
                fail(reason);
        } else if (state_ == State::Running || state_ == State::Registering)
            emit peerUnavailable(slot);
        commit();
    });
}

void GenerationController::wire(BusController &controller)
{
    connect(&controller,&BusController::catalogSynced,this,[this,&controller](quint64 revision) {
        if (&controller != bus_) {
            if (handover_ && handover_->candidate == &controller && handover_->phase == HandoverPhase::Prepare)
                quiesce();
            return;
        }
        installedRevision_ = revision;
        if (slotChange_)
            advanceSlot();
        registerPeers();
        syncPlan();
    });
    connect(&controller,&BusController::connectionPrepared,this,[this,&controller](const QString &instance,const JsonValue &msg) {
        if (&controller != bus_)
            return;
        for (const auto &peer : peers_)
            if (peer.instance == instance) {
                if (!ok(supervisor_.send(peer.slot,msg)))
                    supervisor_.terminate(peer.slot);
                return;
            }
    });
    connect(&controller,&BusController::online,this,[this,&controller](const QString &instance) {
        if (&controller != bus_)
            return;
        if (reconnecting_.remove(instance))
            for (const auto &peer : peers_)
                if (peer.instance == instance) {
                    emit peerReconnected(peer.slot);
                    break;
                }
        pending_.remove(instance);
        slotOnline(instance);
        commit();
    });
    connect(&controller,&BusController::revoked,this,[this,&controller](const QString &instance) {
        if (&controller != bus_ || state_ != State::Running || !reconnecting_.contains(instance))
            return;
        for (const auto &peer : peers_)
            if (peer.instance == instance) {
                if (!ok(admitPeer(peer)))
                    supervisor_.terminate(peer.slot);
                return;
            }
    });
    connect(&controller,&BusController::activated,this,[this,&controller] {
        if (&controller != bus_ || state_ != State::Registering)
            return;
        state_ = State::Running;
        if (handover_) {
            program_ = handover_->program;
            handover_.reset();
            emit handoverPhaseChanged(HandoverPhase::Resync);
        }
        syncPlan();
        emit activated(epoch_);
        if (!rollbackReason_.isEmpty())
            emit handoverFailed(std::exchange(rollbackReason_,{}));
    });
    connect(&controller,&BusController::drained,this,[this,&controller] {
        if (&controller == bus_ && handover_ && handover_->phase == HandoverPhase::Quiesce)
            fence();
    });
    connect(&controller,&BusController::swapDrained,this,[this,&controller](quint64 revision) {
        if (&controller == bus_)
            slotDrained(revision);
    });
    connect(&controller,&BusController::stopped,this,[this,&controller] { busStopped(controller); });
}

Result<void> GenerationController::configureHandover(QString selectionFile,QSet<QString> approvedPrograms)
{
    const QFileInfo selection(selectionFile);
    if (state_ != State::Idle || epoch_ || !selection.isAbsolute() || selection.isSymLink() ||
        !QFileInfo(selection.absolutePath()).isDir() || approvedPrograms.isEmpty())
        return unavailable();
    for (const auto &program : approvedPrograms)
        if (!QFileInfo(program).isAbsolute() || !QFileInfo(program).isFile())
            return unavailable();
    selectionFile_ = std::move(selectionFile);
    approvedPrograms_ = std::move(approvedPrograms);
    return std::monostate{};
}

Result<void> GenerationController::restoreSelection()
{
    if (!approvedPrograms_.contains(program_))
        return unavailable();
    const QFileInfo info(selectionFile_);
    if (info.isSymLink())
        return unavailable();
    if (!info.exists())
        return std::monostate{};
    QFile file(selectionFile_);
    if (!info.isFile() || info.size() > 16384 || !file.open(QIODevice::ReadOnly))
        return unavailable();
    const auto selection = QJsonDocument::fromJson(file.read(16385)).object();
    const auto program = selection.value("program").toString();
    const auto epochText = selection.value("epoch").toString();
    const quint64 epoch = epochText.toULongLong();
    if (selection.size() != 2 || !approvedPrograms_.contains(program) || epoch == 0 ||
        epochText != QString::number(epoch))
        return unavailable();
    program_ = program;
    allocatedEpoch_ = epoch;
    return std::monostate{};
}

Result<void> GenerationController::storeSelection(const QString &program)
{
    const QJsonObject selection{{"program",program},{"epoch",QString::number(epoch_)}};
    return platform::replaceFile(selectionFile_,QJsonDocument(selection).toJson(QJsonDocument::Compact));
}

BusController &GenerationController::alternate()
{
    return bus_ == &primary_ ? spare_ : primary_;
}

Result<void> GenerationController::replaceBus(const QString &program,int drainTimeoutMs)
{
    auto &candidate = alternate();
    if (state_ != State::Running || handover_ || slotChange_ || !features_.contains(QStringLiteral("handover")) ||
        !approvedPrograms_.contains(program) || installedRevision_ != revision_ || !bus_->active() ||
        !reconnecting_.isEmpty() || !restart_.isEmpty() || !fenced(candidate) ||
        drainTimeoutMs < 1 || drainTimeoutMs > 300000 ||
        allocatedEpoch_ >= std::numeric_limits<quint64>::max()-1)
        return unavailable();

    QSet<QString> required;
    for (const auto &peer : peers_)
        if (peer.critical && supervisor_.contains(peer.slot))
            required.insert(peer.slot);
    handover_ = Handover{&candidate,program,++allocatedEpoch_,drainTimeoutMs,std::move(required)};
    deadline_ = clock_.now()+10s;
    const auto launched = candidate.start(program,run_,handover_->epoch,features_,plan_,revision_,true);
    if (!ok(launched)) {
        abortHandover(QStringLiteral("Cannot start candidate bus"));
        return launched;
    }
    emit handoverPhaseChanged(HandoverPhase::Prepare);
    return std::monostate{};
}

void GenerationController::quiesce()
{
    handover_->phase = HandoverPhase::Quiesce;
    deadline_ = clock_.now()+std::chrono::milliseconds(handover_->drainTimeoutMs)+5s;
    const auto drained = bus_->drain(handover_->drainTimeoutMs);
    if (!ok(drained)) {
        abortHandover(QStringLiteral("Cannot request bus drain"));
        return;
    }
    emit handoverPhaseChanged(HandoverPhase::Quiesce);
}

void GenerationController::fence()
{
    handover_->phase = HandoverPhase::Fence;
    for (const auto &slot : bus_->demandSlots())
        if (writerSlots_.contains(slot) && supervisor_.contains(slot))
            handover_->requiredSlots.insert(slot);
    deadline_ = clock_.now()+5s;
    bus_->stop(true);
    emit handoverPhaseChanged(HandoverPhase::Fence);
}

bool GenerationController::fenced(const BusController &controller) const
{
    if (supervisor_.contains(controller.slot()))
        return false;
    if (controller.endpoint().isEmpty())
        return true;
    QLocalSocket probe;
    probe.connectToServer(controller.endpoint());
    return !probe.waitForConnected(25) &&
        (probe.error() == QLocalSocket::ServerNotFoundError ||
         probe.error() == QLocalSocket::ConnectionRefusedError);
}

void GenerationController::abortHandover(const QString &reason,bool forceFence)
{
    const auto change = *handover_;
    handover_.reset();
    if (!forceFence && change.phase == HandoverPhase::Prepare &&
        bus_->active() && supervisor_.contains(bus_->slot())) {
        if (supervisor_.contains(change.candidate->slot()))
            change.candidate->stop(true);
        emit handoverFailed(reason);
        return;
    }
    state_ = State::RollingBack;
    rollbackReason_ = reason;
    pending_.clear();
    reconnecting_.clear();
    deadline_ = clock_.now()+5s;
    for (auto *controller : {&primary_,&spare_})
        if (supervisor_.contains(controller->slot()))
            controller->stop(true);
}

void GenerationController::pollHandover(Clock::TimePoint now)
{
    if (state_ == State::RollingBack) {
        if (fenced(primary_) && fenced(spare_))
            launch();
        else if (now >= deadline_)
            fail(QStringLiteral("Cannot fence buses for rollback"));
        return;
    }
    if (handover_->phase == HandoverPhase::Fence && fenced(*bus_)) {
        auto *candidate = handover_->candidate;
        if (!supervisor_.contains(candidate->slot()) || !candidate->registrationOpen()) {
            abortHandover(QStringLiteral("Candidate exited before rebinding"));
            return;
        }
        bus_->transferDemandTo(*candidate);
        bus_ = candidate;
        epoch_ = handover_->epoch;
        handover_->phase = HandoverPhase::Rebind;
        state_ = State::Starting;
        emit handoverPhaseChanged(HandoverPhase::Rebind);
        registerPeers();
        return;
    }
    if (now >= deadline_) {
        if (handover_->phase == HandoverPhase::Rebind) {
            for (const auto &slot : pending_)
                if (handover_->requiredSlots.contains(slot)) {
                    abortHandover(QStringLiteral("Required peer failed to rebind: ")+slot);
                    return;
                }
            const auto expired = std::exchange(pending_,{});
            for (auto it = expired.cbegin(); it != expired.cend(); ++it) {
                bus_->revoke(it.key());
                supervisor_.terminate(it.value());
                emit peerUnavailable(it.value());
            }
            commit();
        } else if (handover_->phase == HandoverPhase::Fence)
            fail(QStringLiteral("Cannot confirm old bus fenced"));
        else
            abortHandover(QStringLiteral("Bus handover phase timed out"));
    }
}

void GenerationController::busStopped(BusController &controller)
{
    if (state_ == State::Stopping) {
        finishStop();
        return;
    }
    if (handover_) {
        if (&controller == handover_->candidate)
            abortHandover(QStringLiteral("Candidate bus exited"));
        else if (&controller == bus_ && handover_->phase != HandoverPhase::Fence)
            abortHandover(QStringLiteral("Active bus exited during handover"),true);
        return;
    }
    if (&controller == bus_ && slotChange_ && !resetSlot(QStringLiteral("Bus exited during stateless update")))
        return;
    if (&controller == bus_ && (state_ == State::Running || state_ == State::Starting ||
                                state_ == State::Registering)) {
        pending_.clear();
        reconnecting_.clear();
        state_ = State::Fencing;
        deadline_ = clock_.now()+5s;
    }
}

Result<void> GenerationController::start(QString program,QString run,QSet<QString> features,
                                        BusController::Plan plan,quint64 revision,QList<PeerSpec> peers)
{
    if (state_ != State::Idle || epoch_ != 0)
        return unavailable();
    QSet<QString> instances;
    QMap<QString,PeerSpec> selected;
    for (const auto &peer : peers) {
        if (peer.slot == busSlot || peer.slot == spareSlot || !plan.contains(peer.slot) || plan.value(peer.slot).error ||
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
    if (features_.contains(QStringLiteral("handover")) && !ok(restoreSelection()))
        return unavailable();
    poller_.start();
    launch();
    return state_ == State::Failed ? Result<void>(unavailable()) : Result<void>(std::monostate{});
}

void GenerationController::setDemandProgram(const QString &slot,const QString &program,QStringList arguments,
                                             QSet<QString> features,bool holdsWriteLock,QSet<QString> secretEnv)
{
    if (handover_ || slotChange_ || state_ == State::RollingBack || slot == busSlot || slot == spareSlot)
        return;
    if (holdsWriteLock)
        writerSlots_.insert(slot);
    else
        writerSlots_.remove(slot);
    bus_->setDemandProgram(slot,program,std::move(arguments),std::move(features),std::move(secretEnv));
}

void GenerationController::launch()
{
    if (allocatedEpoch_ == std::numeric_limits<quint64>::max()) {
        fail(QStringLiteral("Bus generation exhausted"));
        return;
    }
    state_ = State::Starting;
    attemptedRestart_.clear();
    restart_.clear();
    epoch_ = ++allocatedEpoch_;
    const auto started = bus_->start(program_,run_,epoch_,features_,plan_,revision_,true);
    if (const auto *error = std::get_if<Error>(&started); error && !supervisor_.contains(bus_->slot()))
        fail(QStringLiteral("Cannot start bus generation: ")+error->message);
}

bool GenerationController::launchPeer(const PeerSpec &peer)
{
    return supervisor_.contains(peer.slot) ||
        ok(supervisor_.start(peer.slot,Supervisor::Role::Plugin,peer.executable,peer.arguments,peer.secretEnv));
}

Result<void> GenerationController::admitPeer(const PeerSpec &peer)
{
    return bus_->admit(peer.instance,peer.slot,peer.features);
}

void GenerationController::registerPeers()
{
    if (state_ != State::Starting)
        return;
    state_ = State::Registering;
    deadline_ = clock_.now()+10s;
    pending_ = bus_->rebindDemand();
    if (handover_) {
        const auto rebound = pending_.values();
        const auto required = handover_->requiredSlots;
        for (const auto &slot : required)
            if (!peers_.contains(slot) && !rebound.contains(slot)) {
                abortHandover(QStringLiteral("Cannot rebind writer: ")+slot);
                return;
            }
    }
    for (const auto &peer : peers_) {
        if (handover_ && !supervisor_.contains(peer.slot)) {
            if (handover_->requiredSlots.contains(peer.slot)) {
                abortHandover(QStringLiteral("Critical peer exited during handover: ")+peer.slot);
                return;
            }
            continue;
        }
        if (launchPeer(peer) && ok(admitPeer(peer))) {
            pending_.insert(peer.instance,peer.slot);
        } else {
            supervisor_.terminate(peer.slot);
            if (peer.critical) {
                const auto reason = QStringLiteral("Cannot register critical peer: ")+peer.slot;
                if (handover_)
                    abortHandover(reason);
                else
                    fail(reason);
                return;
            }
            emit peerUnavailable(peer.slot);
        }
    }
    commit();
}

void GenerationController::commit()
{
    if (state_ != State::Registering || !pending_.isEmpty() || !restart_.isEmpty() ||
        !bus_->registrationOpen() || bus_->active())
        return;
    if (handover_) {
        if (handover_->phase != HandoverPhase::Rebind)
            return;
        handover_->phase = HandoverPhase::Commit;
        deadline_ = clock_.now()+5s;
        emit handoverPhaseChanged(HandoverPhase::Commit);
        if (!handover_ || state_ != State::Registering)
            return;
    }
    if (features_.contains(QStringLiteral("handover")) &&
        !ok(storeSelection(handover_ ? handover_->program : program_))) {
        if (handover_)
            abortHandover(QStringLiteral("Cannot commit bus selection"));
        else
            fail(QStringLiteral("Cannot persist bus selection"));
        return;
    }
    const auto result = bus_->activate();
    if (!ok(result) && handover_)
        abortHandover(QStringLiteral("Cannot activate candidate bus"));
}

void GenerationController::syncPlan()
{
    if (state_ == State::Running && bus_->registrationOpen() && installedRevision_ < revision_) {
        if (!ok(bus_->install(plan_,revision_)))
            fail(QStringLiteral("Cannot update workspace routes"));
    }
}

Result<void> GenerationController::closeWorkspace(const QString &scope)
{
    return closeWorkspace(scope,false);
}

Result<void> GenerationController::revokeWorkspace(const QString &scope)
{
    return closeWorkspace(scope,true);
}

Result<void> GenerationController::closeWorkspace(const QString &scope,bool emergency)
{
    if ((!emergency && (handover_ || slotChange_ || state_ != State::Running)) ||
        (emergency && !handover_ && state_ != State::Running) ||
        revision_ == std::numeric_limits<quint64>::max())
        return unavailable();
    const bool interruptedSlot = bool(slotChange_);
    if (interruptedSlot) {
        const auto &original = slotChange_->original;
        const auto match = std::find_if(original.cbegin(),original.cend(),
            [&scope](const ResolvedSlot &route) { return route.scope == scope; });
        if (match == original.cend() || !resetSlot(QStringLiteral("Emergency workspace revocation")))
            return unavailable();
    }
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
            bus_->revoke(peer.instance);
        }
        restart_.remove(slot);
        attemptedRestart_.remove(slot);
        plan_.remove(slot);
        if (supervisor_.contains(slot)) {
            if (emergency)
                supervisor_.terminate(slot);
            else
                supervisor_.stop(slot);
        }
    }

    for (auto &entry : plan_)
        for (auto it = entry.bindings.begin(); it != entry.bindings.end();) {
            if (removed.contains(it->target))
                it = entry.bindings.erase(it);
            else
                ++it;
        }
    for (auto it = liveSlots_.begin(); it != liveSlots_.end(); ) {
        if (removed.contains(it.value()))
            it = liveSlots_.erase(it);
        else
            ++it;
    }
    ++revision_;
    if (interruptedSlot)
        supervisor_.terminate(bus_->slot());
    else if (handover_)
        abortHandover(QStringLiteral("Emergency workspace revocation"),true);
    else
        syncPlan();
    return std::monostate{};
}

Result<void> GenerationController::reconnect(const QString &slot)
{
    const auto physical = liveSlots_.value(slot,slot);
    const auto peer = peers_.value(physical);
    if (handover_ || slotChange_ || state_ != State::Running || peer.instance.isEmpty() || !supervisor_.contains(physical) ||
        reconnecting_.contains(peer.instance))
        return unavailable();
    attemptedRestart_.remove(physical);
    reconnecting_.insert(peer.instance,clock_.now()+10s);
    auto status = bus_->revoke(peer.instance);
    if (!ok(status))
        reconnecting_.remove(peer.instance);
    return status;
}

void GenerationController::poll()
{
    const auto now = clock_.now();
    if (state_ == State::Stopping) {
        finishStop();
        return;
    }
    if (handover_ || state_ == State::RollingBack) {
        pollHandover(now);
        return;
    }
    if (slotChange_ && now >= slotChange_->deadline) {
        if (!slotChange_->failure.isEmpty() || slotChange_->phase == SlotPhase::Finishing) {
            supervisor_.terminate(bus_->slot());
            return;
        }
        abortSlot(QStringLiteral("Stateless update phase timed out"));
    }
    if (state_ == State::Fencing) {
        if (!fenced(*bus_)) {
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
            bus_->revoke(it.key());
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
                bus_->revoke(peer.instance);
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
    if (slotChange_ && !resetSlot(QStringLiteral("Kernel stopping")))
        return unavailable();
    for (const auto &peer : peers_)
        if (supervisor_.contains(peer.slot))
            supervisor_.stop(peer.slot);
    handover_.reset();
    for (auto *controller : {&primary_,&spare_}) {
        controller->stopDemand();
        if (supervisor_.contains(controller->slot()))
            controller->stop();
    }
    finishStop();
    return std::monostate{};
}

void GenerationController::finishStop()
{
    if (state_ != State::Stopping || supervisor_.contains(primary_.slot()) || supervisor_.contains(spare_.slot()))
        return;
    poller_.stop();
    state_ = State::Idle;
    emit stopped();
}

void GenerationController::fail(const QString &reason)
{
    state_ = State::Failed;
    if (slotChange_) {
        for (const auto &slot : {slotChange_->oldSlot,slotChange_->newSlot})
            if (supervisor_.contains(slot))
                supervisor_.terminate(slot);
        slotChange_.reset();
    }
    handover_.reset();
    poller_.stop();
    for (auto *controller : {&primary_,&spare_}) {
        controller->stopDemand();
        if (supervisor_.contains(controller->slot()))
            controller->stop();
    }
    emit failed(reason);
}
} // namespace mw::kernel
