#pragma once

#include "contracts/action.h"
#include "plugins/model/plan_contract.h"

namespace mw::share {
using action::JsonValue;
inline const QString actionName = QStringLiteral("model.share");
inline const QString resumeService = QStringLiteral("model.plan.resume@1");
inline const QString controlService = QStringLiteral("work.turn@1");

inline std::optional<QString> linePayload(int line,const QString &text)
{
    if (line < 1 || line > 4096 || text.isEmpty() || text.toUtf8().size() > 2048 ||
        text.contains(QChar::Null) || text.contains('\r') || text.contains('\n'))
        return {};
    const auto encoded = action::object({{"line",JsonValue::fromInteger(line)},{"text",action::str(text)}}).toJson();
    if (const auto *bytes = std::get_if<QByteArray>(&encoded))
        return QString::fromUtf8(*bytes);
    return {};
}

inline bool validPayload(const QString &payload)
{
    if (payload.size() > 12288)
        return false;
    const auto parsed = JsonValue::parse(payload.toUtf8());
    const auto *value = std::get_if<JsonValue>(&parsed);
    const auto *line = value ? action::field(*value,"line") : nullptr;
    const auto number = line ? line->boundedInteger(1,4096) : std::nullopt;
    return value && action::exact(*value,2) && number &&
        linePayload(*number,action::string(*value,"text")) == std::optional<QString>(payload);
}

struct Approval {
    QString operation, read, session, turn, call, resource, resultSha, connection, revision, payload;

    QString payloadSha() const { return action::hash(payload.toUtf8()); }
    QString digest(const QString &scope,const QString &coordinator) const
    {
        return action::fingerprint({"model.share@1",scope,coordinator,operation,read,session,turn,call,
                                    resource,resultSha,connection,revision,payloadSha(),"resume-once"});
    }
    JsonValue request(const QString &scope,const QString &coordinator) const
    {
        using action::str;
        return action::object({{"operationId",str(operation)},{"readId",str(read)},{"sessionId",str(session)},
            {"turnId",str(turn)},{"callId",str(call)},{"resourceId",str(resource)},{"resultSha256",str(resultSha)},
            {"connection",str(connection)},{"revision",str(revision)},{"payload",str(payload)},
            {"payloadSha256",str(payloadSha())},{"approvalDigest",str(digest(scope,coordinator))}});
    }
};

inline std::optional<Approval> approved(const JsonValue &value,const QString &scope,const QString &coordinator)
{
    using action::string;
    Approval grant{string(value,"operationId"),string(value,"readId"),string(value,"sessionId"),
        string(value,"turnId"),string(value,"callId"),string(value,"resourceId"),string(value,"resultSha256"),
        string(value,"connection"),string(value,"revision"),string(value,"payload")};
    if (!action::exact(value,12) || !action::id(grant.operation) || !action::id(grant.read) ||
        grant.operation == grant.read || !model::id(grant.session) || !model::id(grant.turn) ||
        !model::vendorCallId(grant.call) || !model::resourceId(grant.resource) || !action::digest(grant.resultSha) ||
        !model::id(grant.connection) || !model::id(grant.revision) || !validPayload(grant.payload) ||
        string(value,"payloadSha256") != grant.payloadSha() || string(value,"approvalDigest") != grant.digest(scope,coordinator))
        return {};
    return grant;
}
} // namespace mw::share
