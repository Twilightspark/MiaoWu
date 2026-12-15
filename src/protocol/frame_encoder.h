#pragma once

#include "protocol/envelope.h"

namespace mw::protocol {
inline constexpr int maxBodyBytes = 1048576;
inline constexpr int frameHeaderBytes = 4;

class FrameEncoder {
public:
    static core::Result<QByteArray> encode(const core::JsonValue &message, Direction direction);
};
} // namespace mw::protocol
