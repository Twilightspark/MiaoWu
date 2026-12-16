#pragma once
#include "core/json_value.h"
#include <QRegularExpression>

namespace mw::model {
inline constexpr int bodyLimit = 256 * 1024;
inline constexpr int lineLimit = 128 * 1024;
inline constexpr int textLimit = 64 * 1024;
inline constexpr int responseLimit = 512 * 1024;

inline const core::JsonValue *field(const core::JsonValue &value, const QString &key)
{
    if (const auto *object = value.object()) {
        const auto it = object->find(key);
        if (it != object->end())
            return &it->second;
    }
    return nullptr;
}
inline const QString *string(const core::JsonValue &value, const QString &key)
{
    const auto *member = field(value,key);
    return member ? member->string() : nullptr;
}
inline bool exact(const core::JsonValue &value, size_t count)
{
    return value.object() && value.object()->size() == count;
}
inline bool id(const QString &value)
{
    static const QRegularExpression pattern(QStringLiteral(R"(\A[A-Za-z][A-Za-z0-9_-]{0,95}\z)"));
    return pattern.match(value).hasMatch();
}
}
