#include "sdk/plugin_host.h"

#include "protocol/frame_decoder.h"
#include "protocol/frame_encoder.h"
#include "sdk/context_runtime.h"

#include <QCryptographicHash>
#include <QLocalSocket>
#include <QTimer>
#include <QElapsedTimer>
#include <algorithm>

namespace mw::sdk {
using namespace core;
using namespace protocol;
namespace {
constexpr int handshakeMs = 5000;
constexpr int socketBudget = 4 * 1024 * 1024;

const JsonValue &field(const JsonValue &message, const QString &key) { return message.object()->at(key); }
QString text(const JsonValue &message, const QString &key) { return *field(message,key).string(); }

JsonValue note(const QString &type, JsonValue::Object fields)
{
    fields.emplace(QStringLiteral("v"),JsonValue::fromInteger(2));
    fields.emplace(QStringLiteral("t"),JsonValue(type));
    return JsonValue(std::move(fields));
}

QSet<QString> set(const JsonValue &value)
{
    QSet<QString> result;
    for (const auto &item : *value.array())
        result.insert(*item.string());
    return result;
}

JsonValue list(const QSet<QString> &set)
{
    auto names = set.values();
    std::sort(names.begin(), names.end());
    JsonValue::Array array;
    for (const auto &name : names)
        array.emplace_back(name);
    return JsonValue(std::move(array));
}

Error protocolError(const char *reason) { return {ErrorCode::Protocol, QString::fromLatin1(reason)}; }
} // namespace

struct PluginHost::Session {
    enum class Step { Connecting, Welcome, InitialBindings, ReadyAck, Online };
    FrameDecoder decoder{Direction::BusToPlugin};
    QLocalSocket *socket = nullptr;
    QTimer *timer = nullptr;
    Step step = Step::Connecting;
    QSet<QString> features;
    QSet<QString> available;
    QString token;
    quint64 revision = 0;
};

PluginHost::PluginHost(Plugin &plugin, Limits limits, ControlSender send, Exit exit, QObject *parent)
    : QObject(parent), plugin_(plugin), limits_(std::move(limits)), send_(std::move(send)), exit_(std::move(exit)),
      runtime_(std::make_shared<detail::ContextRuntime>()), root_(runtime_->root(limits_))
{
}

PluginHost::~PluginHost()
{
    if (state_ != State::Stopped) {
        exit_ = {};
        shutdown(StopReason::ControlEof, 0);
    }
}

Result<void> PluginHost::acceptControl(const JsonValue &message)
{
    const auto validation = Envelope::validate(message, Direction::KernelToPlugin);
    if (std::holds_alternative<Error>(validation))
        return validation;
    if (state_ == State::Stopped)
        return protocolError("Plugin host is stopped");
    const auto type = text(message, "t");
    if (type == QStringLiteral("connect"))
        return attach(message);
    if (type == QStringLiteral("ping")) {
        if (send_(note("pong", {{"id",field(message,"id")}})))
            return std::monostate{};
        return Error{ErrorCode::Unavailable, QStringLiteral("Cannot write plugin control reply")};
    }
    if (type == QStringLiteral("drain")) {
        if (state_ == State::Draining)
            return protocolError("Repeated plugin drain");
        state_ = State::Draining;
        runtime_->draining = true;
        if (runtime_->busyRpc()) {
            const auto id = field(message,"id");
            const auto deadline = *field(message,"timeoutMs").boundedInteger(1,300000);
            auto *timer = new QTimer(this);
            QElapsedTimer elapsed;
            elapsed.start();
            connect(timer,&QTimer::timeout,this,[this,timer,elapsed,deadline,id] {
                if (state_ == State::Draining && runtime_->busyRpc() && elapsed.elapsed() < deadline)
                    return;
                timer->stop();
                timer->deleteLater();
                if (state_ != State::Draining)
                    return;
                if (runtime_->busyRpc())
                    disconnect();
                if (!send_(note("drained",{{"id",id}})))
                    shutdown(StopReason::ProtocolFailure,2);
            });
            timer->start(10);
            return std::monostate{};
        }
        if (send_(note("drained", {{"id",field(message,"id")}})))
            return std::monostate{};
        return Error{ErrorCode::Unavailable, QStringLiteral("Cannot acknowledge plugin drain")};
    }
    if (type == QStringLiteral("stop")) {
        shutdown(StopReason::Requested, 0);
        return std::monostate{};
    }
    return protocolError("Unexpected plugin control message");
}

Result<void> PluginHost::attach(const JsonValue &message)
{
    if (state_ == State::Draining)
        return protocolError("Cannot reconnect during plugin drain");

    const auto nextRun = text(message,"runId");
    const auto nextInstance = text(message,"instance");
    const auto nextSlot = text(message,"slot");
    const auto nextEpoch = text(message,"epoch").toULongLong();
    const auto token = text(message,"token");
    const auto features = set(field(message,"features"));
    const QSet<QString> supported{"events","stream"};
    const auto fingerprint = QCryptographicHash::hash(token.toLatin1(), QCryptographicHash::Sha256);
    if (!supported.contains(features) || nextEpoch < epoch_ ||
        (!instance_.isEmpty() && (run_ != nextRun || instance_ != nextInstance || slot_ != nextSlot)) ||
        credentials_.contains(fingerprint))
        return protocolError("Stale or invalid plugin connection assignment");

    disconnect();
    credentials_.insert(fingerprint);
    run_ = nextRun;
    instance_ = nextInstance;
    slot_ = nextSlot;
    epoch_ = nextEpoch;

    const auto session = std::make_shared<Session>();
    session->socket = new QLocalSocket(this);
    session->socket->setReadBufferSize(socketBudget);
    session->timer = new QTimer(session->socket);
    session->timer->setSingleShot(true);
    session->timer->setTimerType(Qt::PreciseTimer);
    session->features = features;
    session->token = token;
    session_ = session;
    state_ = State::Handshaking;

    const std::weak_ptr<Session> identity = session;
    connect(session->socket, &QLocalSocket::connected, this, [this, identity] {
        if (const auto current = identity.lock(); current && current == session_)
            sendHello(*current);
    });
    connect(session->socket, &QLocalSocket::readyRead, this, [this, identity] {
        if (const auto current = identity.lock(); current && current == session_)
            read(current);
    });
    const auto lost = [this, identity] {
        if (const auto current = identity.lock(); current && current == session_)
            disconnect();
    };
    connect(session->socket, &QLocalSocket::disconnected, this, lost);
    connect(session->socket, &QLocalSocket::errorOccurred, this, lost);
    connect(session->timer, &QTimer::timeout, this, lost);
    session->timer->start(handshakeMs);
    session->socket->connectToServer(text(message,"endpoint"));
    return std::monostate{};
}

bool PluginHost::write(Session &session, const JsonValue &message)
{
    const auto encoded = FrameEncoder::encode(message, Direction::PluginToBus);
    const auto *bytes = std::get_if<QByteArray>(&encoded);
    if (bytes && session.socket->state() == QLocalSocket::ConnectedState &&
        session.socket->bytesToWrite() + bytes->size() <= socketBudget &&
        session.socket->write(*bytes) == bytes->size())
        return true;
    disconnect();
    return false;
}

void PluginHost::sendHello(Session &session)
{
    session.step = Session::Step::Welcome;
    session.timer->start(handshakeMs);
    const auto token = std::move(session.token);
    write(session, note("hello",{{"runId",JsonValue(run_)},{"epoch",JsonValue(QString::number(epoch_))},
        {"instance",JsonValue(instance_)},{"token",JsonValue(token)},{"features",list(session.features)}}));
}

void PluginHost::read(const std::shared_ptr<Session> &session)
{
    while (session == session_ && session->socket->bytesAvailable()) {
        const auto bytes = session->socket->read(16384);
        if (bytes.isEmpty())
            break;
        const auto decoded = session->decoder.feed(bytes,[this,&session](const JsonValue &message) {
            if (session == session_)
                receive(*session,message);
        });
        if (std::holds_alternative<Error>(decoded) && session == session_)
            disconnect();
    }
}

void PluginHost::receive(Session &session, const JsonValue &message)
{
    const auto type = text(message,"t");
    if (session.step == Session::Step::Welcome && type == QStringLiteral("welcome") &&
        set(field(message,"features")) == session.features) {
        if (!attempted_) {
            attempted_ = true;
            activating_ = true;
            try {
                activated_ = std::holds_alternative<std::monostate>(plugin_.activate(*root_));
            } catch (...) {
                activated_ = false;
            }
            activating_ = false;
            if (pendingStop_) {
                const auto pending = *pendingStop_;
                pendingStop_.reset();
                shutdown(pending.first, pending.second);
                return;
            }
            if (!activated_ || runtime_->registeredServices() != limits_.provide) {
                shutdown(StopReason::ActivationFailure, 2);
                return;
            }
        } else if (!activated_) {
            disconnect();
            return;
        }
        if (session_.get() != &session)
            return;
        session.step = Session::Step::InitialBindings;
        session.timer->start(handshakeMs);
        write(session, note("ready",{{"services",list(limits_.provide)}}));
        return;
    }
    if (type == QStringLiteral("bindings") && (session.step == Session::Step::InitialBindings ||
                                                session.step == Session::Step::Online)) {
        const auto revision = text(message,"revision").toULongLong();
        if (session.step == Session::Step::Online && revision <= session.revision)
            return;
        session.revision = revision;
        session.available = set(field(message,"available")) & limits_.call;
        if (session.step == Session::Step::InitialBindings) {
            session.step = Session::Step::ReadyAck;
            session.timer->start(handshakeMs);
        } else {
            runtime_->setBindings(session.available);
            runtime_->syncSubscriptions(true);
        }
        return;
    }
    if (session.step == Session::Step::ReadyAck && type == QStringLiteral("readyAck") &&
        text(message,"instance") == instance_) {
        session.step = Session::Step::Online;
        session.timer->stop();
        if (state_ != State::Draining)
            state_ = State::Online;
        runtime_->sendRpc = [this, weak = std::weak_ptr<Session>(session_)](const JsonValue &value) {
            const auto peer = weak.lock();
            return peer && peer == session_ && write(*peer,value);
        };
        runtime_->features = session.features;
        runtime_->setBindings(session.available);
        runtime_->syncSubscriptions();
        return;
    }
    if (session.step == Session::Step::Online && runtime_->receiveRpc(message))
        return;
    disconnect();
}

void PluginHost::disconnect()
{
    auto previous = std::move(session_);
    if (!previous)
        return;
    previous->timer->stop();
    previous->timer->disconnect(this);
    previous->socket->disconnect(this);
    previous->socket->abort();
    previous->socket->deleteLater();
    if (state_ != State::Draining && state_ != State::Stopped)
        state_ = State::Reconnecting;
    runtime_->disconnect();
}

void PluginHost::controlEof(bool clean)
{
    shutdown(clean ? StopReason::ControlEof : StopReason::ProtocolFailure, clean ? 0 : 2);
}

void PluginHost::shutdown(StopReason reason, int code)
{
    if (state_ == State::Stopped)
        return;
    if (activating_) {
        if (!pendingStop_)
            pendingStop_.emplace(reason, code);
        state_ = State::Draining;
        disconnect();
        return;
    }
    state_ = State::Stopped;
    disconnect();
    root_->dispose();
    if (activated_) {
        activated_ = false;
        try {
            plugin_.deactivate(reason);
        } catch (...) {
            code = 2;
        }
    }
    if (exit_)
        exit_(code);
}
} // namespace mw::sdk
