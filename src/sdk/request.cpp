#include "sdk/context_runtime.h"
#include "protocol/envelope.h"

#include <QTimer>
#include <limits>

namespace mw::sdk {
using namespace core;
namespace {
JsonValue note(const QString &type, JsonValue::Object fields)
{
    fields.emplace("v",JsonValue::fromInteger(2));
    fields.emplace("t",JsonValue(type));
    return JsonValue(std::move(fields));
}
const JsonValue &field(const JsonValue &value, const QString &name) { return value.object()->at(name); }
QString text(const JsonValue &value, const QString &name) { return *field(value,name).string(); }
ErrorCode parseCode(const QString &code)
{
    for (int i = int(ErrorCode::Invalid); i <= int(ErrorCode::Internal); ++i)
        if (code == QLatin1String(errorCodeName(ErrorCode(i))))
            return ErrorCode(i);
    return ErrorCode::Internal;
}
}

Result<Request> Context::call(const QString &alias, const QString &method, JsonValue params,
                              ReplyHandler callback, int timeoutMs, const QString &parent, ChunkHandler chunk)
{
    const auto runtime = scope_->runtime.lock();
    if (!runtime || scope_->state != detail::Scope::State::Active || !runtime->sendRpc || runtime->draining)
        return Error{ErrorCode::Unavailable,QStringLiteral("RPC connection unavailable")};
    if (!scope_->limits.call.contains(alias))
        return Error{ErrorCode::Denied,QStringLiteral("Alias not permitted")};
    if (!runtime->available_.contains(alias))
        return Error{ErrorCode::Unavailable,QStringLiteral("Alias unavailable")};
    if (chunk && !runtime->features.contains("stream"))
        return Error{ErrorCode::Unsupported,QStringLiteral("RPC stream not negotiated")};
    JsonValue::Object fields{{"alias",JsonValue(alias)},{"method",JsonValue(method)},
        {"params",std::move(params)},{"timeoutMs",JsonValue::fromInteger(timeoutMs)}};
    if (!parent.isEmpty())
        fields.emplace("parent",JsonValue(parent));
    return submit("call",std::move(fields),std::move(callback),timeoutMs,std::move(chunk));
}

Result<Request> Context::publish(const QString &topic, JsonValue data, ReplyHandler callback, int timeoutMs)
{
    if (!scope_->limits.publish.contains(topic) || topic.startsWith("system."))
        return Error{ErrorCode::Denied,QStringLiteral("Topic not permitted")};
    const auto runtime = scope_->runtime.lock();
    if (!runtime || !runtime->sendRpc)
        return Error{ErrorCode::Unavailable,QStringLiteral("Event connection unavailable")};
    if (!runtime->features.contains("events"))
        return Error{ErrorCode::Unsupported,QStringLiteral("Events not negotiated")};
    return submit("publish",{{"topic",JsonValue(topic)},{"data",std::move(data)}},
                  std::move(callback),timeoutMs,{});
}

Result<Request> Context::submit(const QString &type, JsonValue::Object fields,
                                ReplyHandler callback, int timeoutMs, ChunkHandler chunk)
{
    const auto runtime = scope_->runtime.lock();
    if (!runtime || scope_->state != detail::Scope::State::Active || !runtime->sendRpc || runtime->draining)
        return Error{ErrorCode::Unavailable,QStringLiteral("Connection unavailable")};
    if (runtime->outgoing_.size() >= 64)
        return Error{ErrorCode::Busy,QStringLiteral("Request capacity reached")};
    const auto id = QStringLiteral("req-")+QString::number(++runtime->nextRpc_);
    fields.emplace("id",JsonValue(id));
    const auto frame = note(type,std::move(fields));
    if (timeoutMs < 1 || timeoutMs > 300000 || !callback || std::holds_alternative<Error>(protocol::Envelope::validate(frame,protocol::Direction::PluginToBus)))
        return Error{ErrorCode::Invalid,QStringLiteral("Invalid RPC request")};
    auto send = runtime->sendRpc;
    if (!send(frame))
        return Error{ErrorCode::Unavailable,QStringLiteral("Cannot submit RPC")};
    const std::weak_ptr<detail::Scope> owner = scope_;
    ReplyHandler completion = [owner, callback = std::move(callback)](Result<JsonValue> result) {
        if (const auto scope = owner.lock(); scope && scope->state == detail::Scope::State::Active)
            callback(std::move(result));
    };
    const std::weak_ptr<detail::ContextRuntime> weak = runtime;
    auto handle = own([weak,id] {
        if (const auto self = weak.lock())
            self->finishRpc(id,Error{ErrorCode::Cancelled,QStringLiteral("RPC cancelled")},true);
    });
    auto *timer = new QTimer(runtime.get());
    timer->setSingleShot(true);
    timer->setTimerType(Qt::PreciseTimer);
        ChunkHandler delivery;
    if (chunk)
        delivery = [owner, chunk = std::move(chunk)](quint64 seq,const JsonValue &data) {
            if (const auto scope = owner.lock(); scope && scope->state == detail::Scope::State::Active)
                chunk(seq,data);
        };
    runtime->outgoing_.insert(id,{std::move(completion),timer,handle.resource_,std::move(delivery)});
    QObject::connect(timer,&QTimer::timeout,runtime.get(),[weak,id] {
        if (const auto self = weak.lock())
            self->finishRpc(id,Error{ErrorCode::Timeout,QStringLiteral("RPC deadline exceeded")},true);
    });
    timer->start(timeoutMs);
    return Request(std::move(handle));
}

void detail::ContextRuntime::finishRpc(const QString &id, Result<JsonValue> value, bool cancel)
{
    if (!outgoing_.contains(id))
        return;
    auto pending = outgoing_.take(id);
    pending.timer->stop();
    pending.timer->deleteLater();
    if (const auto resource = pending.resource.lock())
        resource->release();
    auto send = sendRpc;
    if (cancel && send)
        send(note("cancel",{{"id",JsonValue(id)}}));
    QTimer::singleShot(0,this,[callback = std::move(pending.callback),value = std::move(value)]() mutable {
        try { callback(std::move(value)); } catch (...) {}
    });
}

void detail::ContextRuntime::endRpc()
{
    sendRpc = {};
    features.clear();
    remoteTopics_.clear();
    for (const auto &value : incoming_) {
        *value.cancelled = true;
        value.timer->stop();
        value.timer->deleteLater();
    }
    incoming_.clear();
    for (const auto &id : outgoing_.keys())
        finishRpc(id,Error{ErrorCode::UnknownOutcome,QStringLiteral("RPC connection lost")},false);
}

bool detail::ContextRuntime::queueDelivery(const JsonValue &value, std::function<void()> deliver)
{
    const auto encoded = value.toJson();
    const auto *data = std::get_if<QByteArray>(&encoded);
    if (!data || queuedDeliveries_ >= 4096 || queuedDeliveryBytes_ + data->size() + 4 > 4*1024*1024)
        return false;
    const auto bytes = data->size() + 4;
    ++queuedDeliveries_;
    queuedDeliveryBytes_ += bytes;
    const auto generation = generation_;
    QTimer::singleShot(0,this,[weak = weak_from_this(),bytes,generation,deliver = std::move(deliver)] {
        if (const auto self = weak.lock()) {
            --self->queuedDeliveries_;
            self->queuedDeliveryBytes_ -= bytes;
            if (self->generation_ == generation)
                try { deliver(); } catch (...) {}
        }
    });
    return true;
}

void detail::ContextRuntime::syncSubscriptions(bool refresh)
{
    auto send = sendRpc;
    if (!send || draining || !features.contains("events"))
        return;
    const auto current = subscriptionTopics();
    const auto removed = remoteTopics_ - current;
    const auto added = refresh ? current : current - remoteTopics_;
    for (const auto &topic : removed) {
        const auto id = QStringLiteral("req-")+QString::number(++nextRpc_);
        if (!send(note("unsub",{{"id",JsonValue(id)},{"topic",JsonValue(topic)}})))
            return;
        remoteTopics_.remove(topic);
    }
    for (const auto &topic : added) {
        const auto id = QStringLiteral("req-")+QString::number(++nextRpc_);
        if (!send(note("sub",{{"id",JsonValue(id)},{"topic",JsonValue(topic)}})))
            return;
        remoteTopics_.insert(topic);
    }
}

bool detail::ContextRuntime::receiveRpc(const JsonValue &value)
{
    const auto type = text(value,"t");
    if (type == "event") {
        if (!features.contains("events"))
            return false;
        const auto topic = text(value,"topic");
        const auto ids = subscriptions_.value(topic).keys();
        if (ids.isEmpty())
            return true;
        return queueDelivery(value,[weak = weak_from_this(),topic,ids,value] {
            if (const auto self = weak.lock())
                for (auto id : ids) {
                    const auto group = self->subscriptions_.constFind(topic);
                    if (group != self->subscriptions_.cend())
                        if (auto fn = group->value(id))
                            try { fn(value); } catch (...) {}
                }
        });
    }
    if (type == "chunk") {
        if (!features.contains("stream"))
            return false;
        auto pending = outgoing_.find(text(value,"id"));
        if (pending == outgoing_.end())
            return true;
        if (!pending->chunk || pending->exhausted || text(value,"seq") != QString::number(pending->sequence))
            return false;
        const auto seq = pending->sequence;
        pending->exhausted = seq == std::numeric_limits<quint64>::max();
        if (!pending->exhausted)
            ++pending->sequence;
        return queueDelivery(value,[chunk = pending->chunk,seq,data = field(value,"data")] { chunk(seq,data); });
    }
    if (type != "invoke" && type != "cancel" && type != "result" && type != "error")
        return false;
    const auto id = text(value,"id");
    if (type == "result")
        finishRpc(id,field(value,"data"),false);
    else if (type == "error")
        finishRpc(id,Error{parseCode(text(value,"code")),text(value,"message")},false);
    else if (type == "cancel") {
        if (incoming_.contains(id)) {
            const auto request = incoming_.take(id);
            *request.cancelled = true;
            request.timer->stop();
            request.timer->deleteLater();
        }
    } else {
        if (incoming_.contains(id) || incoming_.size() >= 64)
            return false;
        auto token = std::make_shared<bool>(false);
        auto *timer = new QTimer(this);
        timer->setSingleShot(true);
        timer->setTimerType(Qt::PreciseTimer);
        incoming_.insert(id,{token,timer});
        const auto weak = weak_from_this();
        const int timeout = *field(value,"timeoutMs").boundedInteger(1,300000);
        InvokeContext ctx(id,text(value,"caller"),text(value,"scope"),timeout,[token] { return *token; });
        const auto method = std::make_pair(text(value,"service"),text(value,"method"));
        const bool stream = streamMethods_.count(method) && features.contains("stream");
        Responder reply([weak,id,token,stream](const QString &type, JsonValue::Object fields) {
            const auto self = weak.lock();
            if (!self || *token || self->incoming_.value(id).cancelled != token || !self->sendRpc)
                return false;
            auto &incoming = self->incoming_[id];
            if (type == "chunk") {
                if (!stream || incoming.exhausted)
                    return false;
                fields.emplace("seq",JsonValue(QString::number(incoming.sequence)));
            }
            fields.emplace("id",JsonValue(id));
            const auto frame = note(type,std::move(fields));
            if (std::holds_alternative<Error>(protocol::Envelope::validate(frame,protocol::Direction::PluginToBus)))
                return false;
            if (type == "chunk") {
                incoming.exhausted = incoming.sequence == std::numeric_limits<quint64>::max();
                if (!incoming.exhausted)
                    ++incoming.sequence;
                auto send = self->sendRpc;
                return send(frame);
            }
            const auto request = self->incoming_.take(id);
            request.timer->stop();
            request.timer->deleteLater();
            auto send = self->sendRpc;
            return send(frame);
        });
        QObject::connect(timer,&QTimer::timeout,this,[reply,token] {
            reply.error(ErrorCode::Timeout,QStringLiteral("Invoke deadline exceeded"));
            // A local deadline can win the race with the caller's cancel frame.
            *token = true;
        });
        timer->start(timeout);
        const auto iter = methods_.find(method);
        if (iter == methods_.end())
            reply.error(ErrorCode::NotFound,QStringLiteral("Method not registered"));
        else {
            auto handler = iter->second;
            try { handler(ctx,field(value,"params"),reply); }
            catch (...) { reply.error(ErrorCode::Internal,QStringLiteral("Plugin handler failed")); }
        }
    }
    return true;
}

bool Responder::chunk(JsonValue data) const
{
    return send_("chunk",{{"data",std::move(data)}});
}

bool Responder::result(JsonValue data) const
{
    return send_("result",{{"data",std::move(data)}});
}
bool Responder::error(ErrorCode code, QString message) const
{
    return send_("error",{{"code",JsonValue(QString::fromLatin1(errorCodeName(code)))},
                         {"message",JsonValue(std::move(message))}});
}
} // namespace mw::sdk
