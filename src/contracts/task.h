#pragma once

#include "contracts/action.h"
#include <QUuid>

namespace mw::task {
using action::JsonValue;
inline const QString storeService = QStringLiteral("task.store@1");
inline const QString readService = QStringLiteral("task.read@1");
inline const QString controlService = QStringLiteral("work.control@1");
inline constexpr int stepMs = 8000;
inline constexpr int stepCount = 2;
inline constexpr int maximumAttempts = 4;
inline constexpr int maximumSummaryBytes = 1024;

inline QString fresh(const QString &prefix) { return prefix+QUuid::createUuid().toString(QUuid::Id128); }

inline bool text(const QString &value,int limit)
{
    return !value.isEmpty() && !value.contains(QChar::Null) && value.toUtf8().size() <= limit;
}

inline std::optional<int> number(const JsonValue &value,const QString &key,int min,int max)
{
    const auto *member = action::field(value,key);
    return member ? member->boundedInteger(min,max) : std::nullopt;
}

inline std::optional<int> cursor(const JsonValue &value,const QString &key)
{
    const auto raw = action::string(value,key);
    bool valid = false;
    const auto parsed = raw.toInt(&valid);
    if (!valid || parsed < 0 || QString::number(parsed) != raw)
        return {};
    return parsed;
}

inline bool terminal(const QString &state)
{
    return state == "succeeded" || state == "failed" || state == "cancelled";
}

inline bool startInput(const JsonValue &input)
{
    return action::exact(input,4) && action::id(action::string(input,"sessionId")) &&
        action::id(action::string(input,"turnId")) && action::string(input,"turnId").size() <= 58 &&
        action::id(action::string(input,"requestId")) && action::id(action::string(input,"goalRef"));
}
} // namespace mw::task
