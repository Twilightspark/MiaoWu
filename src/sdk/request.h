#pragma once

#include "core/json_value.h"
#include "sdk/handle.h"

#include <functional>
#include <memory>

namespace mw::sdk {
namespace detail { class ContextRuntime; }

using ChunkHandler = std::function<void(quint64,const core::JsonValue &)>;
using ReplyHandler = std::function<void(core::Result<core::JsonValue>)>;

class Request {
public:
    explicit Request(Handle handle) : handle_(std::move(handle)) {}
    void cancel() noexcept { handle_.reset(); }
private:
    Handle handle_;
};

struct InvokeContext {
    QString id;
    QString caller;
    QString scope;
    int timeoutMs;
    bool cancelled() const { return cancelled_(); }
private:
    friend class detail::ContextRuntime;
    InvokeContext(QString id, QString caller, QString scope, int timeoutMs, std::function<bool()> cancelled)
        : id(std::move(id)), caller(std::move(caller)), scope(std::move(scope)),
          timeoutMs(timeoutMs), cancelled_(std::move(cancelled)) {}
    std::function<bool()> cancelled_;
};

class Responder {
public:
    bool chunk(core::JsonValue data) const;
    bool result(core::JsonValue data) const;
    bool error(core::ErrorCode code, QString message) const;
private:
    friend class detail::ContextRuntime;
    using Send = std::function<bool(const QString &, core::JsonValue::Object)>;
    explicit Responder(Send send) : send_(std::move(send)) {}
    Send send_;
};
} // namespace mw::sdk
