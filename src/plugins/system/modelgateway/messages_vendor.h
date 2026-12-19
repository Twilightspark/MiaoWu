#pragma once

#include "core/json_value.h"
#include <QNetworkRequest>

namespace mw::model {

inline bool miniMaxDomesticMessages(const QUrl &endpoint)
{
    return endpoint.scheme() == "https" && endpoint.host() == "api.minimax.cn" && endpoint.port(443) == 443
        && endpoint.path(QUrl::FullyEncoded) == "/anthropic/v1/messages";
}

inline void configureMessagesAuth(QNetworkRequest &request, const QByteArray &credential)
{
    request.setRawHeader("Authorization", {});
    request.setRawHeader("x-api-key", {});
    request.setRawHeader("anthropic-version", {});
    if (miniMaxDomesticMessages(request.url())) {
        request.setRawHeader("Authorization", "Bearer " + credential);
        return;
    }
    request.setRawHeader("x-api-key", credential);
    request.setRawHeader("anthropic-version", "2023-06-01");
}

inline void applyMessagesVendorCompatibility(const QUrl &endpoint, const QString &model,
                                             core::JsonValue::Object &payload)
{
    if (miniMaxDomesticMessages(endpoint) && model == "MiniMax-M3")
        payload.emplace("thinking", core::JsonValue(core::JsonValue::Object{
            {"type", core::JsonValue(QStringLiteral("disabled"))}
        }));
}

} // namespace mw::model
