#pragma once

#include <memory>

namespace mw::sdk {
namespace detail { struct Resource; }

class Handle {
public:
    Handle() = default;
    Handle(const Handle &) = delete;
    Handle &operator=(const Handle &) = delete;
    Handle(Handle &&other) noexcept;
    Handle &operator=(Handle &&other) noexcept;
    ~Handle();

    explicit operator bool() const noexcept;
    void reset() noexcept;

private:
    friend class Context;
    explicit Handle(std::shared_ptr<detail::Resource> resource);
    std::shared_ptr<detail::Resource> resource_;
};
} // namespace mw::sdk
