#include "kernel/generation_controller.h"

#include <limits>
#include <utility>

namespace mw::kernel {
using namespace core;
namespace {
using namespace std::chrono_literals;
bool ok(const Result<void> &result) { return std::holds_alternative<std::monostate>(result); }
Error unavailable() { return {ErrorCode::Unavailable,QStringLiteral("Stateless update unavailable")}; }
}

Result<void> GenerationController::replaceStateless(const QString &slot,const QString &release,
    std::shared_ptr<UpdateTransaction> transaction,int timeoutMs)
{
    const auto oldSlot = liveSlots_.value(slot,slot);
    const auto old = plan_.constFind(oldSlot);
    const auto peer = peers_.constFind(oldSlot);
    if (!transaction || state_ != State::Running || handover_ || slotChange_ ||
        !features_.contains("slot-swap") || installedRevision_ != revision_ ||
        !reconnecting_.isEmpty() || !restart_.isEmpty() || old == plan_.cend() || peer == peers_.cend() ||
        old->error || old->provide.isEmpty() || !old->bindings.isEmpty() ||
        !old->publish.isEmpty() || !old->subscribe.isEmpty() || writerSlots_.contains(oldSlot) ||
        !peer->statelessUpdate || !supervisor_.contains(oldSlot) || timeoutMs < 1 || timeoutMs > 300000 ||
        revision_ >= std::numeric_limits<quint64>::max()-4)
        return unavailable();

    bool bound = false;
    for (const auto &route : plan_)
        for (const auto &binding : route.bindings)
            bound |= binding.target == oldSlot && !binding.error;
    if (!bound)
        return unavailable();
    const auto suffix = QString::number(revision_+1);
    const auto newSlot = QStringLiteral("upgrade-")+suffix;
    const auto instance = QStringLiteral("upgrade-peer-")+suffix;
    if (plan_.contains(newSlot) || supervisor_.contains(newSlot))
        return unavailable();
    for (const auto &item : peers_)
        if (item.instance == instance)
            return unavailable();
    // Reject addressing a runtime slot as a second logical deployment slot.
    if (liveSlots_.values().contains(slot) && !liveSlots_.contains(slot))
        return unavailable();
    const auto prepared = transaction->prepareOnline(release,slot,newSlot,peer->executable);
    const auto *selection = std::get_if<UpdateTransaction::OnlineSelection>(&prepared);
    if (!selection)
        return std::get<Error>(prepared);

    auto candidate = *peer;
    candidate.slot = newSlot;
    candidate.instance = instance;
    candidate.executable = selection->entry;
    slotChange_ = SlotChange{std::move(transaction),*selection,plan_,slot,oldSlot,newSlot,
                             timeoutMs,clock_.now()+5s,SlotPhase::Staging,{}};
    const auto candidateRoute = *old;
    plan_.insert(newSlot,candidateRoute);
    peers_.insert(newSlot,std::move(candidate));
    ++revision_;
    syncPlan();
    return std::monostate{};
}

void GenerationController::advanceSlot()
{
    if (installedRevision_ != revision_)
        return;
    auto &change = *slotChange_;
    if (!change.failure.isEmpty() && change.phase != SlotPhase::Restoring) {
        abortSlot(change.failure);
        return;
    }
    switch (change.phase) {
    case SlotPhase::Staging: {
        change.phase = SlotPhase::Starting;
        change.deadline = clock_.now()+10s;
        const auto peer = peers_.value(change.newSlot);
        if (!launchPeer(peer) || !ok(admitPeer(peer)))
            abortSlot(QStringLiteral("Candidate could not start or register"));
        break;
    }
    case SlotPhase::Switching:
        change.phase = SlotPhase::Retiring;
        change.deadline = clock_.now()+std::chrono::milliseconds(change.timeoutMs)+5s;
        break;
    case SlotPhase::Cleaning:
        change.phase = SlotPhase::Finishing;
        change.deadline = clock_.now()+5s;
        if (supervisor_.contains(change.oldSlot))
            supervisor_.stop(change.oldSlot);
        else
            finishSlot();
        break;
    case SlotPhase::Restoring:
        finishSlot();
        break;
    default:
        break;
    }
}

void GenerationController::slotOnline(const QString &instance)
{
    if (!slotChange_ || slotChange_->phase != SlotPhase::Starting ||
        peers_.value(slotChange_->newSlot).instance != instance)
        return;
    auto &change = *slotChange_;
    if (!ok(change.transaction->commitOnline(change.selection))) {
        abortSlot(QStringLiteral("Candidate release failed commit validation"));
        return;
    }
    for (auto &route : plan_)
        for (auto &binding : route.bindings)
            if (binding.target == change.oldSlot)
                binding.target = change.newSlot;
    change.phase = SlotPhase::Switching;
    change.deadline = clock_.now()+5s;
    if (!ok(bus_->install(plan_,++revision_,BusController::Swap{change.oldSlot,change.newSlot,change.timeoutMs})))
        supervisor_.terminate(bus_->slot());
}

void GenerationController::slotDrained(quint64 revision)
{
    if (!slotChange_ || slotChange_->phase != SlotPhase::Retiring || revision != revision_)
        return;
    plan_.remove(slotChange_->oldSlot);
    slotChange_->phase = SlotPhase::Cleaning;
    slotChange_->deadline = clock_.now()+5s;
    ++revision_;
    syncPlan();
}

bool GenerationController::slotStopped(const QString &slot)
{
    if (!slotChange_)
        return false;
    if (slot == slotChange_->newSlot) {
        if (slotChange_->phase != SlotPhase::Restoring)
            abortSlot(QStringLiteral("Candidate stopped before handoff completed"));
        return true;
    }
    if (slot != slotChange_->oldSlot)
        return false;
    if (slotChange_->phase == SlotPhase::Finishing)
        finishSlot();
    else if (slotChange_->phase == SlotPhase::Staging || slotChange_->phase == SlotPhase::Starting ||
             slotChange_->phase == SlotPhase::Restoring)
        supervisor_.terminate(bus_->slot());
    return true;
}

void GenerationController::abortSlot(const QString &reason)
{
    auto &change = *slotChange_;
    change.failure = reason;
    change.deadline = clock_.now()+5s;
    if (installedRevision_ != revision_)
        return;
    if (!supervisor_.contains(change.oldSlot) || change.phase == SlotPhase::Cleaning ||
        change.phase == SlotPhase::Finishing) {
        supervisor_.terminate(bus_->slot());
        return;
    }
    if (!ok(change.transaction->abortOnline(change.selection))) {
        fail(QStringLiteral("Cannot restore stateless release selection"));
        return;
    }
    change.phase = SlotPhase::Restoring;
    plan_ = change.original;
    ++revision_;
    syncPlan();
}

bool GenerationController::resetSlot(const QString &reason)
{
    if (!ok(slotChange_->transaction->abortOnline(slotChange_->selection))) {
        fail(QStringLiteral("Cannot restore stateless release selection"));
        return false;
    }
    auto change = std::exchange(slotChange_,{});
    change->transaction->finishOnline();
    plan_ = std::move(change->original);
    ++revision_;
    peers_.remove(change->newSlot);
    if (supervisor_.contains(change->newSlot))
        supervisor_.terminate(change->newSlot);
    emit statelessUpdateFailed(change->logical,reason);
    return true;
}

void GenerationController::finishSlot()
{
    auto change = std::exchange(slotChange_,{});
    change->transaction->finishOnline();
    if (change->phase == SlotPhase::Restoring) {
        peers_.remove(change->newSlot);
        if (supervisor_.contains(change->newSlot))
            supervisor_.terminate(change->newSlot);
        emit statelessUpdateFailed(change->logical,change->failure);
        return;
    }
    peers_.remove(change->oldSlot);
    liveSlots_.insert(change->logical,change->newSlot);
    emit statelessUpdated(change->logical);
}

} // namespace mw::kernel
