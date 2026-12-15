#include "core/error.h"

namespace mw::core {
const char *errorCodeName(ErrorCode code) noexcept
{
    switch (code) {
    case ErrorCode::Invalid: return "INVALID";
    case ErrorCode::Protocol: return "PROTOCOL";
    case ErrorCode::Unsupported: return "UNSUPPORTED";
    case ErrorCode::Denied: return "DENIED";
    case ErrorCode::Disabled: return "DISABLED";
    case ErrorCode::NotFound: return "NOT_FOUND";
    case ErrorCode::Cycle: return "CYCLE";
    case ErrorCode::Ambiguous: return "AMBIGUOUS";
    case ErrorCode::Busy: return "BUSY";
    case ErrorCode::Unavailable: return "UNAVAILABLE";
    case ErrorCode::Cancelled: return "CANCELLED";
    case ErrorCode::Timeout: return "TIMEOUT";
    case ErrorCode::UnknownOutcome: return "UNKNOWN_OUTCOME";
    case ErrorCode::Conflict: return "CONFLICT";
    case ErrorCode::Internal: return "INTERNAL";
    }
    return "INTERNAL";
}
} // namespace mw::core
