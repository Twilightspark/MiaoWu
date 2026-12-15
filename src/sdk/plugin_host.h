#pragma once

#include "sdk/context.h"

#include <QObject>
#include <optional>
#include <utility>

namespace mw::sdk {
enum class StopReason { Requested, ControlEof, ProtocolFailure, ActivationFailure };

class Plugin {
public:
    virtual ~Plugin() = default;
    virtual core::Result<void> activate(Context &root) = 0;
    virtual void deactivate(StopReason reason) = 0;
};

class PluginHost : public QObject {
public:
    enum class State { Waiting, Handshaking, Online, Reconnecting, Draining, Stopped };
    using ControlSender = std::function<bool(const core::JsonValue &)>;
    using Exit = std::function<void(int)>;

    PluginHost(Plugin &plugin, Limits limits, ControlSender send, Exit exit, QObject *parent = nullptr);
    ~PluginHost() override;

    core::Result<void> acceptControl(const core::JsonValue &message);
    void controlEof(bool clean = true);
    State state() const noexcept { return state_; }

private:
    struct Session;
    core::Result<void> attach(const core::JsonValue &message);
    void sendHello(Session &session);
    void read(const std::shared_ptr<Session> &session);
    void receive(Session &session, const core::JsonValue &message);
    bool write(Session &session, const core::JsonValue &message);
    void disconnect();
    void shutdown(StopReason reason, int code);

    Plugin &plugin_;
    Limits limits_;
    ControlSender send_;
    Exit exit_;
    std::shared_ptr<detail::ContextRuntime> runtime_;
    ContextHandle root_;
    std::shared_ptr<Session> session_;
    State state_ = State::Waiting;
    QString run_;
    QString instance_;
    QString slot_;
    quint64 epoch_ = 0;
    QSet<QByteArray> credentials_;
    std::optional<std::pair<StopReason, int>> pendingStop_;
    bool activating_ = false;
    bool attempted_ = false;
    bool activated_ = false;
};

// 由插件进程的 main 在构造 QCoreApplication 后调用。插件只通过 Context 接收能力。
int runPlugin(Plugin &plugin, Limits limits);
} // namespace mw::sdk
