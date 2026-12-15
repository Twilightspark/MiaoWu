#pragma once

#include <QString>
#include <type_traits>
#include <variant>

namespace mw::core {
enum class ErrorCode {
    Invalid, Protocol, Unsupported, Denied, Disabled, NotFound, Cycle, Ambiguous,
    Busy, Unavailable, Cancelled, Timeout, UnknownOutcome, Conflict, Internal
};

const char *errorCodeName(ErrorCode code) noexcept;

struct Error {
    ErrorCode code;
    QString message;
    int byteOffset = -1;
};

template<typename T>
using Result = std::variant<std::conditional_t<std::is_void_v<T>, std::monostate, T>, Error>;
} // namespace mw::core
