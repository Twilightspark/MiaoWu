#include "kernel/supervisor.h"

#include "platform/process_tree.h"
#include "protocol/frame_decoder.h"
#include "protocol/frame_encoder.h"

namespace mw::kernel {
using namespace core;
using namespace protocol;
namespace {
using namespace std::chrono_literals;
constexpr auto probeInterval = 5s;
constexpr auto stopGrace = 2s;
constexpr auto channelLimit = 4 * 1024 * 1024;

const JsonValue *field(const JsonValue &value, const QString &key)
{
    const auto *object = value.object();
    if (!object)
        return nullptr;
    const auto it = object->find(key);
    return it == object->end() ? nullptr : &it->second;
}

JsonValue control(const QString &type, JsonValue::Object fields)
{
    fields.emplace(QStringLiteral("v"), JsonValue::fromInteger(2));
    fields.emplace(QStringLiteral("t"), JsonValue(type));
    return JsonValue(std::move(fields));
}
} // namespace

struct Supervisor::Child {
    Child(Role role, const QString &guard, Clock::TimePoint now)
        : tree(guard), decoder(role == Role::Bus ? Direction::BusToKernel : Direction::PluginToKernel),
          outgoing(role == Role::Bus ? Direction::KernelToBus : Direction::KernelToPlugin),
          nextProbe(now + probeInterval)
    {
    }

    platform::ProcessTree tree;
    FrameDecoder decoder;
    Direction outgoing;
    Clock::TimePoint nextProbe;
    Clock::TimePoint stopDeadline{};
    QString pendingProbe;
    quint64 probes = 0;
    int missed = 0;
    bool stopping = false;
    bool fatal = false;
    bool reading = false;
    bool finishPending = false;
};

Supervisor::Supervisor(const Clock &clock, QString guardPath, QObject *parent)
    : QObject(parent), clock_(clock), guardPath_(std::move(guardPath))
{
    connect(&timer_, &QTimer::timeout, this, &Supervisor::poll);
    timer_.start(100);
}

Supervisor::~Supervisor()
{
    timer_.stop();
    for (const auto &entry : children_) {
        entry.second->tree.process().disconnect(this);
        entry.second->tree.forceStop();
    }
}

Supervisor::ChildPtr Supervisor::child(const QString &slot) const
{
    const auto it = children_.find(slot);
    return it == children_.end() ? nullptr : it->second;
}

void Supervisor::terminate(const QString &slot)
{
    if (const auto entry = child(slot))
        entry->tree.forceStop();
}

bool Supervisor::contains(const QString &slot) const { return bool(child(slot)); }

Result<void> Supervisor::start(const QString &slot, Role role, const QString &program, const QStringList &arguments,
                              const QSet<QString> &secretEnv)
{
    if (slot.isEmpty() || contains(slot))
        return Error{ErrorCode::Conflict, QStringLiteral("Invalid or occupied supervisor slot")};
    const auto entry = std::make_shared<Child>(role, guardPath_, clock_.now());
    auto &process = entry->tree.process();
    auto environment = QProcessEnvironment::systemEnvironment();
    bool changed = false;
    for (const auto &variable : environment.keys()) {
        if (variable.startsWith("MW_MODEL_SECRET_",Qt::CaseInsensitive) &&
            (role != Role::Plugin || !secretEnv.contains(variable))) {
            environment.remove(variable);
            changed = true;
        }
    }
    if (changed)
        process.setProcessEnvironment(environment);
    const auto started = entry->tree.start(program, arguments);
    if (std::holds_alternative<Error>(started))
        return std::get<Error>(started);

    children_.emplace(slot, entry);
    const std::weak_ptr<Child> identity = entry;
    const auto readCurrent = [this, slot, identity] {
        if (const auto current = identity.lock(); current && child(slot) == current)
            read(slot);
    };
    const auto finishCurrent = [this, slot, identity] {
        if (const auto current = identity.lock(); current && child(slot) == current)
            finish(slot);
    };
    connect(&process, &QProcess::readyReadStandardOutput, this, readCurrent);
    connect(&process, &QProcess::readyReadStandardError, this, [&process] { process.readAllStandardError(); });
    connect(&process, QOverload<int, QProcess::ExitStatus>::of(&QProcess::finished), this,
        finishCurrent, Qt::QueuedConnection);

    // waitForStarted 期间可能已收到数据或观察到快速退出。
    if (process.state() == QProcess::NotRunning)
        QTimer::singleShot(0, this, finishCurrent);
    else if (process.bytesAvailable())
        QTimer::singleShot(0, this, readCurrent);
    return std::monostate{};
}

Result<void> Supervisor::write(const ChildPtr &entry, const JsonValue &message)
{
    const auto encoded = FrameEncoder::encode(message, entry->outgoing);
    if (const auto *error = std::get_if<Error>(&encoded))
        return *error;
    auto &process = entry->tree.process();
    const auto &bytes = std::get<QByteArray>(encoded);
    if (process.state() != QProcess::Running)
        return Error{ErrorCode::Unavailable, QStringLiteral("Control process is unavailable")};
    if (process.bytesToWrite() + bytes.size() > channelLimit)
        return Error{ErrorCode::Busy, QStringLiteral("Control output limit reached")};
    if (process.write(bytes) != bytes.size())
        return Error{ErrorCode::Unavailable, QStringLiteral("Cannot write control frame")};
    return std::monostate{};
}

Result<void> Supervisor::send(const QString &slot, const JsonValue &message)
{
    const auto entry = child(slot);
    if (!entry || entry->stopping || entry->fatal)
        return Error{ErrorCode::Unavailable, QStringLiteral("Control slot unavailable")};
    const auto *type = field(message, QStringLiteral("t"));
    if (type && type->string() &&
        (*type->string() == QStringLiteral("ping") || *type->string() == QStringLiteral("stop")))
        return Error{ErrorCode::Denied, QStringLiteral("Control message reserved for supervisor")};
    return write(entry, message);
}

Result<void> Supervisor::stop(const QString &slot)
{
    const auto entry = child(slot);
    if (!entry)
        return Error{ErrorCode::NotFound, QStringLiteral("Control slot not found")};
    if (entry->stopping || entry->fatal)
        return std::monostate{};
    entry->stopping = true;
    entry->stopDeadline = clock_.now() + stopGrace;
    const auto result = write(entry, control(QStringLiteral("stop"),
        {{QStringLiteral("timeoutMs"), JsonValue::fromInteger(int(stopGrace / 1ms))}}));
    if (const auto *error = std::get_if<Error>(&result))
        fail(slot, entry, *error);
    return result;
}

void Supervisor::fail(const QString &slot, const ChildPtr &entry, const Error &error)
{
    if (entry->fatal)
        return;
    entry->fatal = true;
    entry->tree.forceStop();
    emit failed(slot, QString::fromLatin1(errorCodeName(error.code)), error.message);
}

void Supervisor::read(const QString &slot)
{
    const auto entry = child(slot);
    if (!entry || entry->fatal || entry->reading)
        return;
    entry->reading = true;
    auto &process = entry->tree.process();
    while (process.bytesAvailable() && !entry->fatal) {
        const auto bytes = process.read(16384);
        if (bytes.isEmpty())
            break;
        const auto result = entry->decoder.feed(bytes, [this, &slot, &entry](const JsonValue &message) {
            if (entry->fatal)
                return;
            if (*field(message, QStringLiteral("t"))->string() == QStringLiteral("pong")) {
                if (!entry->pendingProbe.isEmpty() &&
                    *field(message, QStringLiteral("id"))->string() == entry->pendingProbe) {
                    entry->pendingProbe.clear();
                    entry->missed = 0;
                }
                return;
            }
            emit messageReceived(slot, message);
        });
        if (const auto *error = std::get_if<Error>(&result))
            fail(slot, entry, *error);
    }
    entry->reading = false;
    if (entry->finishPending) {
        entry->finishPending = false;
        QTimer::singleShot(0, this, [this, slot, identity = std::weak_ptr<Child>(entry)] {
            if (const auto current = identity.lock(); current && child(slot) == current)
                finish(slot);
        });
    }
}

void Supervisor::finish(const QString &slot)
{
    const auto entry = child(slot);
    if (!entry)
        return;
    if (entry->reading) {
        entry->finishPending = true;
        return;
    }
    read(slot);
    const auto result = entry->decoder.finish();
    if (const auto *error = std::get_if<Error>(&result))
        fail(slot, entry, *error);
    else if (!entry->stopping || entry->tree.process().exitCode() != 0 ||
             entry->tree.process().exitStatus() != QProcess::NormalExit)
        fail(slot, entry, {ErrorCode::Unavailable, QStringLiteral("Control process exited")});
    entry->tree.forceStop();
    children_.erase(slot);
    emit stopped(slot);
}

void Supervisor::poll()
{
    QStringList names;
    for (const auto &entry : children_)
        names.append(entry.first);
    const auto now = clock_.now();
    for (const auto &slot : names) {
        const auto entry = child(slot);
        if (!entry || entry->fatal)
            continue;
        if (entry->stopping) {
            if (now >= entry->stopDeadline)
                fail(slot, entry, {ErrorCode::Timeout, QStringLiteral("Control stop deadline exceeded")});
            continue;
        }
        if (now < entry->nextProbe)
            continue;
        if (!entry->pendingProbe.isEmpty() && ++entry->missed >= 3) {
            fail(slot, entry, {ErrorCode::Timeout, QStringLiteral("Three control heartbeats missed")});
            continue;
        }

        entry->nextProbe = now + probeInterval;
        entry->pendingProbe = QStringLiteral("probe-") + QString::number(++entry->probes);
        const auto result = write(entry, control(QStringLiteral("ping"),
            {{QStringLiteral("id"), JsonValue(entry->pendingProbe)}}));
        if (const auto *error = std::get_if<Error>(&result))
            fail(slot, entry, *error);
    }
}
} // namespace mw::kernel
