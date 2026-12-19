#pragma once

#include "core/json_value.h"
#include <QUrl>

namespace mw::model {

inline bool validOpenCodeGoRoute(const QUrl &endpoint, const QString &protocol, bool go)
{
    const auto path = endpoint.path();
    const bool goNamespace = endpoint.host() == "opencode.ai" &&
        (path == "/inference/go" || path.startsWith("/inference/go/"));
    if (!goNamespace)
        return !go;
    return go && endpoint.scheme() == "https" && endpoint.port(443) == 443 &&
        endpoint.path(QUrl::FullyEncoded) == "/inference/go/openai/v1/chat/completions" &&
        protocol == "chat-completions";
}

inline bool requiresMoonshotReasoningHistory(const QUrl &endpoint, const QString &model)
{
    return (endpoint.host() == "api.moonshot.cn" || endpoint.host() == "api.moonshot.ai") &&
        endpoint.path() == "/v1/chat/completions" &&
        (model.startsWith("kimi-k3") || model.startsWith("kimi-k2.7-code"));
}

inline void applyChatVendorCompatibility(const QUrl &endpoint, const QString &model,
                                          core::JsonValue::Object &payload)
{
    if (endpoint.scheme() != "https" || endpoint.port(443) != 443)
        return;
    const bool deepseek = endpoint.host() == "api.deepseek.com" && endpoint.path() == "/chat/completions"
        && (model == "deepseek-flash" || model == "deepseek-v4-flash");
    const bool mimo = endpoint.host() == "api.xiaomimimo.com" && endpoint.path() == "/v1/chat/completions"
        && model == "mimo-v2.6-flash";
    const bool glm = endpoint.host() == "open.bigmodel.cn" && endpoint.path() == "/api/paas/v4/chat/completions"
        && model == "glm-5.4";
    const bool kimiLegacy = endpoint.host() == "api.moonshot.cn" && endpoint.path() == "/v1/chat/completions"
        && model == "kimi-k2.6";
    if (!deepseek && !mimo && !glm && !kimiLegacy)
        return;
    if (deepseek || glm) {
        auto cap = payload.extract("max_completion_tokens");
        if (!cap.empty()) {
            cap.key() = "max_tokens";
            payload.insert(std::move(cap));
        }
    }
    if (glm || kimiLegacy)
        payload.erase("store");
    if (!glm)
        payload.emplace("thinking", core::JsonValue(core::JsonValue::Object{
            {"type", core::JsonValue(QStringLiteral("disabled"))}
        }));
}

} // namespace mw::model
