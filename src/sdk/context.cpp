#include "sdk/context_runtime.h"

#include <QRegularExpression>
#include <QTimer>
#include <algorithm>
#include <utility>

namespace mw::sdk {
using namespace core;
namespace {
Error unavailable() { return {ErrorCode::Unavailable, QStringLiteral("Context is closed")}; }
Error denied() { return {ErrorCode::Denied, QStringLiteral("Context permission denied")}; }
Error invalid() { return {ErrorCode::Invalid, QStringLiteral("Invalid context resource")}; }

std::shared_ptr<detail::ContextRuntime> active(const std::shared_ptr<detail::Scope> &scope)
{
    return scope->state == detail::Scope::State::Active ? scope->runtime.lock() : nullptr;
}
} // namespace

void detail::Scope::dispose() noexcept
{
    if (state != State::Active)
        return;
    state = State::Closing;
    auto descendants = std::move(children);
    for (auto it = descendants.rbegin(); it != descendants.rend(); ++it)
        if (const auto child = it->lock())
            child->dispose();
    while (!resources.empty()) {
        auto item = resources.extract(std::prev(resources.end()));
        item.mapped()->release();
    }
    state = State::Disposed;
}

ContextHandle detail::ContextRuntime::root(const Limits &limits)
{
    auto scope = std::make_shared<Scope>();
    scope->limits = limits;
    scope->runtime = weak_from_this();
    return ContextHandle(new Context(std::move(scope)));
}

QSet<QString> detail::ContextRuntime::registeredServices() const
{
    QSet<QString> services;
    for (const auto &entry : methods_)
        services.insert(entry.first.first);
    return services;
}

QSet<QString> detail::ContextRuntime::subscriptionTopics() const
{
    QSet<QString> topics;
    for (auto it = subscriptions_.cbegin(); it != subscriptions_.cend(); ++it)
        topics.insert(it.key());
    return topics;
}

void detail::ContextRuntime::scheduleSubscriptions()
{
    if (subscriptionsQueued_)
        return;
    subscriptionsQueued_ = true;
    QTimer::singleShot(0, this, [weak = weak_from_this()] {
        if (const auto self = weak.lock()) {
            self->subscriptionsQueued_ = false;
            self->syncSubscriptions();
            const auto topics = self->subscriptionTopics();
            if (topics == self->lastSubscriptionTopics_)
                return;
            self->lastSubscriptionTopics_ = topics;
            auto callback = self->subscriptionsChanged;
            if (callback)
                callback(topics);
        }
    });
}

void detail::ContextRuntime::notify(quint64 id, bool available)
{
    const auto generation = generation_;
    QTimer::singleShot(0, this, [weak = weak_from_this(), generation, id, available] {
        const auto self = weak.lock();
        if (!self || self->generation_ != generation)
            return;
        auto watch = self->watchers_.find(id);
        if (watch == self->watchers_.end() || watch->lastDelivered == available)
            return;
        const auto resource = watch->resource.lock();
        if (!resource || !resource->active)
            return;
        watch->lastDelivered = available;
        auto callback = watch->callback;
        try {
            callback(available);
        } catch (...) {
            // 一个插件观察函数不能终止事件循环或影响其他观察者。
        }
    });
}

void detail::ContextRuntime::setBindings(QSet<QString> available)
{
    available_.swap(available);
    for (auto it = watchers_.cbegin(); it != watchers_.cend(); ++it) {
        const bool now = available_.contains(it->alias);
        if (available.contains(it->alias) != now)
            notify(it.key(), now);
    }
}

void detail::ContextRuntime::disconnect()
{
    const bool wasOnline = bool(sendRpc);
    endRpc();
    ++generation_;
    available_.clear();
    if (wasOnline)
        for (auto id : disconnectObservers_.keys())
            if (auto callback = disconnectObservers_.value(id))
                try { callback(); } catch (...) {}
    for (auto it = watchers_.cbegin(); it != watchers_.cend(); ++it)
        notify(it.key(), false);
}

Context::Context(std::shared_ptr<detail::Scope> scope) : scope_(std::move(scope)) {}
Context::~Context() { dispose(); }

void Context::dispose() noexcept
{
    const auto current = scope_;
    current->dispose();
}

Handle Context::own(std::function<void()> cleanup)
{
    const auto runtime = active(scope_);
    if (!runtime)
        return {};
    const auto resource = std::make_shared<detail::Resource>();
    const auto id = ++runtime->next_;
    resource->id = id;
    resource->cleanup = [weak = std::weak_ptr<detail::Scope>(scope_), id, action = std::move(cleanup)] {
        if (const auto owner = weak.lock())
            owner->resources.erase(id);
        if (action)
            action();
    };
    scope_->resources.emplace(id, resource);
    return Handle(resource);
}

Result<ContextHandle> Context::fork(const Limits &limits)
{
    const auto runtime = active(scope_);
    if (!runtime)
        return unavailable();
    auto &children = scope_->children;
    children.erase(std::remove_if(children.begin(), children.end(), [](const auto &child) { return child.expired(); }),
                   children.end());
    const auto &origin = scope_->limits;
    auto child = runtime->root({origin.provide & limits.provide, origin.call & limits.call,
                               origin.subscribe & limits.subscribe, origin.publish & limits.publish});
    children.push_back(child->scope_);
    return child;
}

Result<Handle> Context::provide(const QString &service, const QString &method, Handler handler, bool stream)
{
    const auto runtime = active(scope_);
    if (!runtime)
        return unavailable();
    if (!scope_->limits.provide.contains(service))
        return denied();
    static const QRegularExpression methodName(QStringLiteral("\\A[A-Za-z][A-Za-z0-9_-]{0,95}\\z"));
    if (!handler || !methodName.match(method).hasMatch())
        return invalid();
    const auto key = std::make_pair(service, method);
    if (!runtime->methods_.emplace(key, std::move(handler)).second)
        return Error{ErrorCode::Conflict, QStringLiteral("Service method already registered")};
    if (stream)
        runtime->streamMethods_.insert(key);
    return own([weak = scope_->runtime, key] {
        if (const auto current = weak.lock()) {
            current->methods_.erase(key);
            current->streamMethods_.erase(key);
        }
    });
}

Result<Handle> Context::subscribe(const QString &topic, EventHandler handler)
{
    const auto runtime = active(scope_);
    if (!runtime)
        return unavailable();
    if (!scope_->limits.subscribe.contains(topic))
        return denied();
    if (!handler)
        return invalid();
    const auto id = runtime->next_ + 1;
    auto handle = own([weak = scope_->runtime, topic, id] {
        if (const auto current = weak.lock()) {
            auto existing = current->subscriptions_.find(topic);
            if (existing == current->subscriptions_.end())
                return;
            existing->remove(id);
            if (existing->isEmpty()) {
                current->subscriptions_.erase(existing);
                current->scheduleSubscriptions();
            }
        }
    });
    auto &local = runtime->subscriptions_[topic];
    if (local.isEmpty())
        runtime->scheduleSubscriptions();
    local.insert(id, std::move(handler));
    return handle;
}

Handle Context::watch(const QString &alias, BindingHandler handler)
{
    const auto runtime = active(scope_);
    if (!runtime || !handler || !scope_->limits.call.contains(alias))
        return {};
    const auto id = runtime->next_ + 1;
    auto handle = own([weak = scope_->runtime, id] {
        if (const auto current = weak.lock())
            current->watchers_.remove(id);
    });
    runtime->watchers_.insert(id, {alias, std::move(handler), handle.resource_, {}});
    runtime->notify(id, runtime->available_.contains(alias));
    return handle;
}

Result<Handle> Context::onDisconnect(std::function<void()> callback)
{
    const auto runtime = active(scope_);
    if (!runtime)
        return unavailable();
    if (!callback)
        return invalid();
    const auto id = runtime->next_+1;
    auto handle = own([weak = scope_->runtime,id] {
        if (const auto current = weak.lock())
            current->disconnectObservers_.remove(id);
    });
    runtime->disconnectObservers_.insert(id,std::move(callback));
    return handle;
}

Result<Handle> Context::onDispose(std::function<void()> cleanup)
{
    if (!active(scope_))
        return unavailable();
    if (!cleanup)
        return invalid();
    return own(std::move(cleanup));
}
} // namespace mw::sdk
