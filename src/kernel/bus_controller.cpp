#include "kernel/bus_controller.h"

#include "platform/local_endpoint.h"
#include "platform/random_token.h"
#include "protocol/envelope.h"

#include <algorithm>
#include <utility>

namespace mw::kernel {
using namespace core;
namespace {
using namespace std::chrono_literals;
constexpr auto phaseLimit = 5s;

JsonValue note(const QString &type, JsonValue::Object fields)
{
    fields.emplace(QStringLiteral("v"), JsonValue::fromInteger(2));
    fields.emplace(QStringLiteral("t"), JsonValue(type));
    return JsonValue(std::move(fields));
}

JsonValue list(const QSet<QString> &values)
{
    auto names = values.values();
    std::sort(names.begin(), names.end());
    JsonValue::Array array;
    for (const auto &name : names)
        array.emplace_back(name);
    return JsonValue(std::move(array));
}

QString text(const JsonValue &value, const QString &key) { return *value.object()->at(key).string(); }

Error unavailable() { return {ErrorCode::Unavailable, QStringLiteral("Bus control is unavailable")}; }

JsonValue snapshot(const BusController::Plan &plan, quint64 revision,
                   const std::optional<BusController::Swap> &swap = {})
{
    JsonValue::Array routes;
    for (auto it = plan.cbegin(); it != plan.cend(); ++it) {
        if (it->error)
            continue;
        JsonValue::Object bindings;
        for (auto binding = it->bindings.cbegin(); binding != it->bindings.cend(); ++binding)
            if (!binding->error && !binding->target.isEmpty())
                bindings.emplace(binding.key(), JsonValue(JsonValue::Object{
                    {"target",JsonValue(binding->target)}, {"service",JsonValue(binding->service)}}));
        routes.emplace_back(JsonValue::Object{
            {"slot",JsonValue(it.key())},{"scope",JsonValue(it->scope)},{"provide",list(it->provide)},
            {"bind",JsonValue(std::move(bindings))},{"publish",list(it->publish)},{"subscribe",list(it->subscribe)}});
    }
    JsonValue::Object fields{{"revision",JsonValue(QString::number(revision))},
                             {"routes",JsonValue(std::move(routes))}};
    if (swap)
        fields.emplace("swap",JsonValue(JsonValue::Object{{"from",JsonValue(swap->from)},
            {"to",JsonValue(swap->to)},{"timeoutMs",JsonValue::fromInteger(swap->timeoutMs)}}));
    return note("catalog",std::move(fields));
}
} // namespace

BusController::BusController(Supervisor &supervisor, const Clock &clock, QObject *parent, QString slot)
    : QObject(parent), supervisor_(supervisor), clock_(clock), slot_(std::move(slot))
{
    connect(&supervisor_, &Supervisor::messageReceived, this, [this](const QString &slot, const JsonValue &message) {
        if (slot == slot_)
            receive(message);
    });
    connect(&supervisor_, &Supervisor::failed, this, [this](const QString &slot, const QString &, const QString &reason) {
        if (slot == slot_)
            fail(reason);
    });
    connect(&supervisor_, &Supervisor::stopped, this, [this](const QString &slot) {
        if (slot != slot_) {
            const auto run = demandRuns_.take(slot);
            for (const auto &id : run.waiters)
                answerWake(id,{});
            if (!run.instance.isEmpty() && peers_.contains(run.instance) && (active() || registrationOpen()))
                revoke(run.instance);
            return;
        }
        if (!deferred_ || (phase_ == Phase::Stopping && !retainDemand_)) {
            stopDemand();
        } else {
            for (auto &run : demandRuns_)
                run.waiters.clear();
        }
        peers_.clear();
        timer_.stop();
        phase_ = Phase::Idle;
        emit stopped();
    });
    connect(this, &BusController::connectionPrepared, this, [this](const QString &instance, const JsonValue &msg) {
        for (auto it = demandRuns_.cbegin(); it != demandRuns_.cend(); ++it)
            if (it->instance == instance) {
                if (std::holds_alternative<Error>(supervisor_.send(it.key(),msg)))
                    supervisor_.stop(it.key());
                return;
            }
    });
    connect(this, &BusController::online, this, [this](const QString &instance) {
        for (auto it = demandRuns_.begin(); it != demandRuns_.end(); ++it)
            if (it->instance == instance) {
                const auto ids = std::exchange(it->waiters,{});
                for (const auto &id : ids)
                    answerWake(id,instance);
                return;
            }
    });
    connect(&timer_, &QTimer::timeout, this, &BusController::checkDeadline);
    timer_.setInterval(100);
}

Result<void> BusController::start(const QString &program, const QString &runId, quint64 epoch,
                                  const QSet<QString> &features, const Plan &plan, quint64 revision, bool deferred)
{
    using protocol::Direction;
    const QSet<QString> supported{"stream","events","handover","slot-swap"};
    if (phase_ != Phase::Idle)
        return unavailable();
    if (!supported.contains(features))
        return Error{ErrorCode::Unsupported, QStringLiteral("Invalid bus features")};

    const auto epochText = QString::number(epoch);
    const auto endpoint = platform::LocalEndpoint::uniqueName();
    const auto boot = note("boot",{{"runId",JsonValue(runId)},{"epoch",JsonValue(epochText)},
                                   {"endpoint",JsonValue(endpoint)},{"features",list(features)}});
    auto checked = protocol::Envelope::validate(boot, Direction::KernelToBus);
    if (std::holds_alternative<Error>(checked))
        return checked;
    checked = protocol::Envelope::validate(snapshot(plan, revision), Direction::KernelToBus);
    if (std::holds_alternative<Error>(checked))
        return checked;
    const auto launched = supervisor_.start(slot_, Supervisor::Role::Bus, program);
    if (std::holds_alternative<Error>(launched))
        return launched;

    deferred_ = deferred;
    retainDemand_ = false;
    drainPending_ = false;
    run_ = runId;
    endpoint_ = endpoint;
    epoch_ = epochText;
    features_ = features;
    features_.remove(QStringLiteral("handover"));
    features_.remove(QStringLiteral("slot-swap"));
    slotSwap_ = features.contains("slot-swap");
    nextSwap_.reset();
    swapAck_.clear();
    next_ = plan;
    nextRevision_ = revision;
    phase_ = Phase::Listening;
    deadline_ = clock_.now() + phaseLimit;
    timer_.start();
    const auto sent = supervisor_.send(slot_, boot);
    if (std::holds_alternative<Error>(sent))
        fail(QStringLiteral("Cannot send bus boot"));
    return sent;
}

Result<void> BusController::sendCatalog()
{
    deadline_ = clock_.now() + phaseLimit;
    const auto sent = supervisor_.send(slot_, snapshot(next_, nextRevision_,nextSwap_));
    if (std::holds_alternative<Error>(sent))
        fail(QStringLiteral("Cannot send bus catalog"));
    return sent;
}

Result<void> BusController::install(const Plan &plan, quint64 revision,std::optional<Swap> swap)
{
    if (phase_ != Phase::Active)
        return unavailable();
    if (revision <= revision_)
        return Error{ErrorCode::Conflict, QStringLiteral("Bus catalog revision must increase")};
    if (swap && (!slotSwap_ || swap->timeoutMs < 1 || swap->timeoutMs > 300000 || !swapAck_.isEmpty()))
        return unavailable();
    if (swap) {
        swapRevision_ = revision;
        swapAck_ = QStringLiteral("swap-")+QString::number(revision);
    }
    nextSwap_ = std::move(swap);
    next_ = plan;
    nextRevision_ = revision;
    phase_ = Phase::Replacing;
    return sendCatalog();
}

Result<void> BusController::admit(const QString &instance, const QString &slot, const QSet<QString> &features)
{
    const auto entry = current_.constFind(slot);
    if (!registrationOpen() || entry == current_.cend() || entry->error)
        return unavailable();
    if (peers_.contains(instance))
        return Error{ErrorCode::Conflict, QStringLiteral("Bus instance already known")};
    const auto generated = platform::randomToken();
    const auto *token = std::get_if<QString>(&generated);
    if (!token)
        return std::get<Error>(generated);
    const auto sent = supervisor_.send(slot_, note("admit",{{"instance",JsonValue(instance)},
        {"slot",JsonValue(slot)},{"token",JsonValue(*token)}}));
    if (std::holds_alternative<std::monostate>(sent))
        peers_.insert(instance, {slot,*token,features & features_,Admission::Pending,clock_.now()+phaseLimit});
    return sent;
}

Result<void> BusController::revoke(const QString &instance)
{
    auto peer = peers_.find(instance);
    if ((!registrationOpen() && !active()) || peer == peers_.end())
        return unavailable();
    if (peer->state == Admission::Revoking)
        return std::monostate{};
    const auto sent = supervisor_.send(slot_,note("revoke",{{"instance",JsonValue(instance)}}));
    if (std::holds_alternative<std::monostate>(sent)) {
        peer->state = Admission::Revoking;
        peer->token.clear();
        peer->deadline = clock_.now()+phaseLimit;
    } else {
        fail(QStringLiteral("Cannot revoke bus peer"));
    }
    return sent;
}

Result<void> BusController::stop(bool retainDemand)
{
    if (!supervisor_.contains(slot_))
        return unavailable();
    retainDemand_ = retainDemand;
    phase_ = Phase::Stopping;
    return supervisor_.stop(slot_);
}

void BusController::stopDemand()
{
    const auto slotsToStop = demandRuns_.keys();
    demandRuns_.clear();
    for (const auto &name : slotsToStop)
        if (supervisor_.contains(name))
            supervisor_.stop(name);
}

void BusController::transferDemandTo(BusController &target)
{
    target.demandPrograms_ = std::exchange(demandPrograms_,{});
    target.demandRuns_ = std::exchange(demandRuns_,{});
    target.demandSerial_ = demandSerial_;
}

Result<void> BusController::drain(int timeoutMs)
{
    if (phase_ != Phase::Active || drainPending_ || timeoutMs < 1 || timeoutMs > 300000)
        return unavailable();
    drainPending_ = true;
    return supervisor_.send(slot_,note("drain",{{"id",JsonValue(QStringLiteral("drain-")+epoch_)},
        {"timeoutMs",JsonValue::fromInteger(timeoutMs)}}));
}

Result<void> BusController::activate()
{
    if (phase_ != Phase::Registering)
        return unavailable();
    phase_ = Phase::Activating;
    deadline_ = clock_.now()+phaseLimit;
    const auto result = supervisor_.send(slot_,note("activate",{{"epoch",JsonValue(epoch_)}}));
    if (std::holds_alternative<Error>(result))
        fail(QStringLiteral("Cannot activate bus"));
    return result;
}

bool BusController::registrationOpen() const
{
    return phase_ == Phase::Registering || phase_ == Phase::Active;
}

QMap<QString,QString> BusController::rebindDemand()
{
    QMap<QString,QString> rebound;
    for (const auto &slot : demandRuns_.keys()) {
        const auto instance = demandRuns_.value(slot).instance;
        if (supervisor_.contains(slot) &&
            std::holds_alternative<std::monostate>(admit(instance,slot,demandPrograms_.value(slot).features)))
            rebound.insert(instance,slot);
        else if (supervisor_.contains(slot))
            supervisor_.stop(slot);
    }
    return rebound;
}

bool BusController::active() const { return phase_ == Phase::Active || phase_ == Phase::Replacing; }

void BusController::receive(const JsonValue &message)
{
    const auto type = text(message, "t");
    if (phase_ == Phase::Stopping || phase_ == Phase::Failed)
        return;
    if (type == QStringLiteral("listening") && phase_ == Phase::Listening && text(message,"epoch") == epoch_) {
        phase_ = Phase::InitialSync;
        sendCatalog();
        return;
    }
    if (type == QStringLiteral("synced") && (phase_ == Phase::InitialSync || phase_ == Phase::Replacing)
        && text(message,"revision").toULongLong() == nextRevision_) {
        const bool initial = phase_ == Phase::InitialSync;
        if (!nextSwap_)
            swapAck_.clear();
        nextSwap_.reset();
        revision_ = nextRevision_;
        for (auto it = peers_.begin(); it != peers_.end();) {
            const auto before = current_.constFind(it->slot);
            const auto after = next_.constFind(it->slot);
            if (after == next_.cend() || after->error || before->scope != after->scope ||
                before->provide != after->provide) {
                if (it->state != Admission::Revoking) {
                    it = peers_.erase(it);
                    continue;
                }
            }
            ++it;
        }
        current_.swap(next_);
        next_.clear();
        phase_ = initial ? Phase::Registering : Phase::Active;
        if (initial && !deferred_ && std::holds_alternative<Error>(activate()))
            return;
        emit catalogSynced(revision_);
        return;
    }
    if (type == QStringLiteral("active") && phase_ == Phase::Activating && text(message,"epoch") == epoch_) {
        phase_ = Phase::Active;
        emit activated();
        return;
    }

    if (phase_ == Phase::Active && drainPending_ && type == "drained" && text(message,"id") == QStringLiteral("drain-")+epoch_) {
        drainPending_ = false;
        emit drained();
        return;
    }
    if (active() && type == "drained" && !swapAck_.isEmpty() && text(message,"id") == swapAck_) {
        swapAck_.clear();
        emit swapDrained(swapRevision_);
        return;
    }
    if (active() && type == "wake") {
        wake(text(message,"slot"),text(message,"id"));
        return;
    }
    if ((active() || registrationOpen() || phase_ == Phase::Activating) && (type == QStringLiteral("admitted") || type == QStringLiteral("online") ||
                     type == QStringLiteral("revoked"))) {
        const auto instance = text(message,"instance");
        auto peer = peers_.find(instance);
        if (peer != peers_.end()) {
            if (type == QStringLiteral("revoked") && peer->state == Admission::Revoking) {
                peers_.erase(peer);
                emit revoked(instance);
                return;
            }
            if (peer->state == Admission::Revoking && type != QStringLiteral("revoked"))
                return;
            if (type == QStringLiteral("admitted") && peer->state == Admission::Pending) {
                const auto prepared = note("connect",{{"runId",JsonValue(run_)},{"epoch",JsonValue(epoch_)},
                    {"endpoint",JsonValue(endpoint_)},{"instance",JsonValue(instance)},{"slot",JsonValue(peer->slot)},
                    {"token",JsonValue(peer->token)},{"features",list(peer->features)}});
                peer->state = Admission::Admitted;
                peer->deadline = clock_.now() + phaseLimit;
                peer->token.clear();
                emit connectionPrepared(instance, prepared);
                return;
            }
            if (type == QStringLiteral("online") && peer->state == Admission::Admitted) {
                peer->state = Admission::Online;
                emit online(instance);
                return;
            }
        }
    }
    fail(QStringLiteral("Unexpected bus control reply"));
}

void BusController::setDemandProgram(const QString &slot, const QString &executable, QStringList arguments,
                                     QSet<QString> features,QSet<QString> secretEnv)
{
    if (slot != slot_)
        demandPrograms_.insert(slot,{executable,std::move(arguments),std::move(features),std::move(secretEnv)});
}

void BusController::answerWake(const QString &id, const QString &instance)
{
    if (!active())
        return;
    const auto msg = instance.isEmpty()
        ? note("wakeError",{{"id",JsonValue(id)},{"code",JsonValue(QStringLiteral("UNAVAILABLE"))}})
        : note("awake",{{"id",JsonValue(id)},{"instance",JsonValue(instance)}});
    if (std::holds_alternative<Error>(supervisor_.send(slot_,msg)))
        fail(QStringLiteral("Cannot answer wake"));
}

void BusController::wake(const QString &slot, const QString &id)
{
    const auto program = demandPrograms_.constFind(slot);
    if (program == demandPrograms_.cend() || !current_.contains(slot) || current_.value(slot).error) {
        answerWake(id,{});
        return;
    }
    auto existing = demandRuns_.find(slot);
    if (existing != demandRuns_.end()) {
        const auto peer = peers_.constFind(existing->instance);
        if (peer != peers_.cend() && peer->state == Admission::Online)
            answerWake(id,existing->instance);
        else if (existing->waiters.size() < 32)
            existing->waiters.append(id);
        else
            answerWake(id,{});
        return;
    }
    if (std::holds_alternative<Error>(supervisor_.start(slot,Supervisor::Role::Plugin,program->executable,
                                                       program->arguments,program->secretEnv))) {
        answerWake(id,{});
        return;
    }
    const auto instance = QStringLiteral("demand-") + QString::number(++demandSerial_);
    demandRuns_.insert(slot,{instance,{id}});
    if (std::holds_alternative<Error>(admit(instance,slot,program->features)))
        supervisor_.stop(slot);
}

void BusController::checkDeadline()
{
    const auto now = clock_.now();
    if ((phase_ == Phase::Listening || phase_ == Phase::InitialSync || phase_ == Phase::Activating ||
         phase_ == Phase::Replacing) && now >= deadline_) {
        fail(QStringLiteral("Bus control phase timed out"));
        return;
    }
    if (!active() && !registrationOpen())
        return;
    for (const auto &slot : demandRuns_.keys()) {
        const auto peer = peers_.constFind(demandRuns_.value(slot).instance);
        if (peer != peers_.cend() && peer->state == Admission::Admitted && now >= peer->deadline)
            supervisor_.stop(slot);
    }
    for (auto it = peers_.cbegin(); it != peers_.cend(); ++it) {
        if (now >= it->deadline && (it->state == Admission::Pending || it->state == Admission::Revoking)) {
            fail(QStringLiteral("Bus peer acknowledgement timed out"));
            return;
        }
    }
}

void BusController::fail(const QString &reason)
{
    if (phase_ == Phase::Failed)
        return;
    phase_ = Phase::Failed;
    timer_.stop();
    if (supervisor_.contains(slot_))
        supervisor_.stop(slot_);
    emit failed(reason);
}
} // namespace mw::kernel
