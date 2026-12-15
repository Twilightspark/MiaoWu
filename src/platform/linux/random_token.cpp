#include "platform/random_token.h"

#include <QByteArray>
#include <cerrno>
#include <sys/random.h>

namespace mw::platform {
core::Result<QString> randomToken()
{
    QByteArray bytes(32, '\0');
    int offset = 0;
    while (offset < bytes.size()) {
        const auto count = getrandom(bytes.data() + offset, std::size_t(bytes.size() - offset), 0);
        if (count < 0 && errno == EINTR)
            continue;
        if (count <= 0)
            return core::Error{core::ErrorCode::Unavailable, QStringLiteral("System random source unavailable")};
        offset += int(count);
    }
    return QString::fromLatin1(bytes.toHex());
}
}
