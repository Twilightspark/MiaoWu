#include "platform/random_token.h"

#include <QByteArray>
#include <windows.h>
#include <bcrypt.h>

namespace mw::platform {
core::Result<QString> randomToken()
{
    QByteArray bytes(32, '\0');
    if (BCryptGenRandom(nullptr, reinterpret_cast<PUCHAR>(bytes.data()),
                       ULONG(bytes.size()), BCRYPT_USE_SYSTEM_PREFERRED_RNG) != 0)
        return core::Error{core::ErrorCode::Unavailable, QStringLiteral("System random source unavailable")};
    return QString::fromLatin1(bytes.toHex());
}
}
