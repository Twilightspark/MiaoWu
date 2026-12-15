#pragma once

#include "protocol/envelope.h"

#include <functional>
#include <optional>

namespace mw::protocol {
class FrameDecoder {
public:
    using Receiver = std::function<void(const core::JsonValue &)>;

    explicit FrameDecoder(Direction direction) : direction_(direction) {}
    // 同步按顺序交付有效帧。回调不得重入同一个解码器。
    core::Result<void> feed(const QByteArray &bytes, const Receiver &receive);
    core::Result<void> finish();

private:
    core::Result<void> fail(core::Error error);

    Direction direction_;
    QByteArray buffer_;
    int bodyBytes_ = 0;
    bool finished_ = false;
    std::optional<core::Error> failure_;
};
} // namespace mw::protocol
