#include "protocol/frame_decoder.h"

#include "protocol/frame_encoder.h"

#include <utility>
#include <QtEndian>

namespace mw::protocol {
using namespace core;

Result<void> FrameDecoder::fail(Error error)
{
    buffer_.clear();
    bodyBytes_ = 0;
    failure_ = std::move(error);
    return *failure_;
}

Result<void> FrameDecoder::feed(const QByteArray &bytes, const Receiver &receive)
{
    if (failure_)
        return *failure_;
    if (finished_)
        return fail({ErrorCode::Protocol, QStringLiteral("MW/2 stream already finished")});

    int offset = 0;
    while (offset < bytes.size()) {
        const int expected = bodyBytes_ == 0 ? frameHeaderBytes : bodyBytes_;
        const int count = qMin(expected - buffer_.size(), bytes.size() - offset);
        buffer_.append(bytes.constData() + offset, count);
        offset += count;
        if (buffer_.size() != expected)
            break;
        if (bodyBytes_ == 0) {
            const auto length = qFromBigEndian<quint32>(buffer_.constData());
            buffer_.clear();
            if (length == 0 || length > maxBodyBytes)
                return fail({ErrorCode::Protocol, QStringLiteral("Invalid MW/2 frame length")});
            bodyBytes_ = int(length);
            continue;
        }

        auto parsed = JsonValue::parse(buffer_);
        buffer_.clear();
        bodyBytes_ = 0;
        if (const auto *error = std::get_if<Error>(&parsed))
            return fail({ErrorCode::Protocol, error->message, error->byteOffset});
        const auto &message = std::get<JsonValue>(parsed);
        const auto validation = Envelope::validate(message, direction_);
        if (const auto *error = std::get_if<Error>(&validation))
            return fail(*error);
        receive(message);
    }
    return std::monostate{};
}

Result<void> FrameDecoder::finish()
{
    if (failure_)
        return *failure_;
    if (!buffer_.isEmpty() || bodyBytes_ != 0)
        return fail({ErrorCode::Protocol, QStringLiteral("Truncated MW/2 frame at EOF")});
    finished_ = true;
    return std::monostate{};
}
} // namespace mw::protocol
