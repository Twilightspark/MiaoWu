#pragma once

#include "plugins/model/stream_contract.h"
#include <QSet>

namespace mw::model {
inline const QString planService = QStringLiteral("model.plan@1");
inline const QString planTransport = QStringLiteral("model.plan.transport@1");
inline const QString snapshotTool = QStringLiteral("readSnapshot");

inline bool resourceId(const QString &value)
{
    return value.size() <= 64 && id(value);
}

inline bool vendorCallId(const QString &value)
{
    static const QRegularExpression pattern(QStringLiteral(R"(\A[A-Za-z0-9_-]{1,128}\z)"));
    return pattern.match(value).hasMatch();
}

struct PlanInput {
    core::JsonValue::Array history;
    QSet<QString> resources;
};

inline std::optional<PlanInput> parsePlanInput(const core::JsonValue &messages, const core::JsonValue &tools)
{
    using core::JsonValue;
    if (!messages.array() || messages.array()->empty() || messages.array()->size() > 128 ||
        !tools.array() || tools.array()->size() > 1)
        return {};
    PlanInput input;
    int bytes = 0;
    for (const auto &entry : *messages.array()) {
        const auto *role = string(entry,"role");
        const auto *content = string(entry,"text");
        if (!exact(entry,2) || !role || (*role != "user" && *role != "assistant") ||
            !content || content->isEmpty() || content->size() > textLimit)
            return {};
        bytes += content->toUtf8().size();
        if (bytes > textLimit)
            return {};
        input.history.emplace_back(JsonValue::Object{{"role",JsonValue(*role)},{"content",JsonValue(*content)}});
    }
    if (tools.array()->empty())
        return input;
    const auto &tool = tools.array()->front();
    const auto *name = string(tool,"name");
    const auto *resources = field(tool,"resourceIds");
    if (!exact(tool,2) || !name || *name != snapshotTool || !resources || !resources->array() ||
        resources->array()->empty() || resources->array()->size() > 32)
        return {};
    for (const auto &resource : *resources->array()) {
        const auto *value = resource.string();
        if (!value || !resourceId(*value) || input.resources.contains(*value))
            return {};
        input.resources.insert(*value);
    }
    return input;
}

struct PlanProposal {
    QString callId, resource;
};

inline std::optional<PlanProposal> parseProposal(const core::JsonValue &value, const QSet<QString> &resources)
{
    const auto *call = string(value,"callId");
    const auto *resource = string(value,"resourceId");
    if (!exact(value,2) || !call || !vendorCallId(*call) || !resource || !resources.contains(*resource))
        return {};
    return PlanProposal{*call,*resource};
}
} // namespace mw::model
