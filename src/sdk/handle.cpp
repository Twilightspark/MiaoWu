#include "sdk/handle.h"
#include "sdk/context_runtime.h"

#include <utility>

namespace mw::sdk {
void detail::Resource::release() noexcept
{
    if (!active)
        return;
    active = false;
    auto action = std::move(cleanup);
    try {
        if (action)
            action();
    } catch (...) {
        // 一个清理动作失败不能阻断兄弟资源或父上下文的清理。
    }
}

Handle::Handle(std::shared_ptr<detail::Resource> resource) : resource_(std::move(resource)) {}
Handle::Handle(Handle &&other) noexcept = default;
Handle::~Handle() { reset(); }

Handle &Handle::operator=(Handle &&other) noexcept
{
    if (this != &other) {
        reset();
        resource_ = std::move(other.resource_);
    }
    return *this;
}

Handle::operator bool() const noexcept { return resource_ && resource_->active; }

void Handle::reset() noexcept
{
    // 先转移所有权，允许清理函数间接访问同一个句柄。
    auto resource = std::move(resource_);
    if (resource)
        resource->release();
}
} // namespace mw::sdk
