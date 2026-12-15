#pragma once

#include "core/json_value.h"
#include "sdk/request.h"

#include <QSet>
#include <functional>

namespace mw::sdk {
class Context;
class InvokeContext;
class Responder;

using ContextHandle = std::unique_ptr<Context>;
using Handler = std::function<void(InvokeContext &, const core::JsonValue &, Responder &)>;
using EventHandler = std::function<void(const core::JsonValue &)>;
using BindingHandler = std::function<void(bool)>;

struct Limits {
    QSet<QString> provide;
    QSet<QString> call;
    QSet<QString> subscribe;
    QSet<QString> publish{};
};

namespace detail { class ContextRuntime; struct Scope; }

class Context {
public:
    Context(const Context &) = delete;
    Context &operator=(const Context &) = delete;
    ~Context();

    core::Result<Request> call(const QString &alias, const QString &method, core::JsonValue params,
                               ReplyHandler callback, int timeoutMs = 30000, const QString &parent = {},
                               ChunkHandler chunk = {});
    core::Result<Request> publish(const QString &topic, core::JsonValue data,
                                  ReplyHandler callback, int timeoutMs = 30000);
    core::Result<ContextHandle> fork(const Limits &limits);
    core::Result<Handle> provide(const QString &service, const QString &method, Handler handler, bool stream = false);
    core::Result<Handle> subscribe(const QString &topic, EventHandler handler);
    Handle watch(const QString &alias, BindingHandler handler);
    core::Result<Handle> onDisconnect(std::function<void()> callback);
    core::Result<Handle> onDispose(std::function<void()> cleanup);
    void dispose() noexcept;

private:
    friend class detail::ContextRuntime;
    explicit Context(std::shared_ptr<detail::Scope> scope);
    core::Result<Request> submit(const QString &type, core::JsonValue::Object fields,
                                 ReplyHandler callback, int timeoutMs, ChunkHandler chunk);
    Handle own(std::function<void()> cleanup);
    std::shared_ptr<detail::Scope> scope_;
};
} // namespace mw::sdk
