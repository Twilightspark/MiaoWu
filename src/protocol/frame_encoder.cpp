#include "protocol/frame_encoder.h"

#include <QtEndian>

namespace mw::protocol {
using namespace core;

Result<QByteArray> FrameEncoder::encode(const JsonValue &message, Direction direction)
{
    const auto validation = Envelope::validate(message, direction);
    if (const auto *error = std::get_if<Error>(&validation))
        return *error;
    auto json = message.toJson();
    if (const auto *error = std::get_if<Error>(&json))
        return Error{ErrorCode::Protocol, error->message};
    const auto &body = std::get<QByteArray>(json);
    if (body.isEmpty() || body.size() > maxBodyBytes)
        return Error{ErrorCode::Protocol, QStringLiteral("Invalid MW/2 frame length")};

    QByteArray frame(frameHeaderBytes, '\0');
    qToBigEndian(quint32(body.size()), frame.data());
    frame.append(body);
    return frame;
}
} // namespace mw::protocol
