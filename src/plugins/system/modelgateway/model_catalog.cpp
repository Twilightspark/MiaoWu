#include "plugins/system/modelgateway/model_catalog.h"
#include "plugins/model/stream_contract.h"

#include <QDeadlineTimer>
#include <QFile>
#include <QNetworkProxy>
#include <QNetworkReply>
#include <QSet>
#include <QSslConfiguration>
#include <QSslSocket>
#include <QTimer>
#include <algorithm>

static void initDiscoveryResource()
{
    static const bool initialized = [] {
        Q_INIT_RESOURCE(model_discovery);
        return true;
    }();
    Q_UNUSED(initialized);
}

namespace mw::model {
namespace {
using namespace mw::core;
constexpr int maxModels = 512;
constexpr int maxBytes = 512 * 1024;

Error error(ErrorCode code, const char *message)
{
    return {code, QString::fromLatin1(message)};
}

Result<QList<ListedModel>> parseList(const QByteArray &bytes)
{
    const auto parsed = JsonValue::parse(bytes);
    const auto *root = std::get_if<JsonValue>(&parsed);
    if (!root)
        return error(ErrorCode::Protocol, "Malformed model list JSON");
    const auto *object = string(*root, "object");
    const auto *data = field(*root, "data");
    const auto *more = field(*root, "has_more");
    const auto *next = field(*root, "next");
    const auto *cursor = field(*root, "next_cursor");
    if (!object || *object != "list" || !data || !data->array() || field(*root, "error")
        || (more && (!more->boolean() || *more->boolean()))
        || (next && next->type() != JsonValue::Type::Null)
        || (cursor && cursor->type() != JsonValue::Type::Null))
        return error(ErrorCode::Protocol, "Invalid or incomplete model list");
    if (data->array()->size() > maxModels)
        return error(ErrorCode::Protocol, "Model list has too many entries");

    static const QRegularExpression modelId(R"(\A[A-Za-z0-9][A-Za-z0-9._:/-]{0,127}\z)");
    static const QRegularExpression modelType(R"(\A[a-z][a-z0-9_-]{0,31}\z)");
    QList<ListedModel> models;
    QSet<QString> seen;
    for (const auto &entry : *data->array()) {
        const auto *type = string(entry, "object");
        const auto *id = string(entry, "id");
        if (!type || *type != "model" || !id || !modelId.match(*id).hasMatch() || seen.contains(*id))
            return error(ErrorCode::Protocol, "Invalid or duplicate listed model");
        seen.insert(*id);
        const auto *name = string(entry, "name");
        const auto *kind = string(entry, "type");
        const bool displayable = name && !name->isEmpty() && name->size() <= 128 &&
            std::all_of(name->begin(), name->end(), [](QChar character) {
                return character.isPrint() && character.category() != QChar::Other_Format;
            });
        models.push_back({*id, displayable ? *name : *id,
                          kind && modelType.match(*kind).hasMatch() ? *kind : QString{}});
    }
    return models;
}

std::optional<Error> httpError(int status, QNetworkReply::NetworkError networkError)
{
    if (status >= 300 && status < 400)
        return error(ErrorCode::Denied, "Model list redirects are disabled");
    if (status == 401 || status == 403)
        return error(ErrorCode::Denied, status == 401 ? "Model list HTTP 401" : "Model list HTTP 403");
    if (status == 429)
        return error(ErrorCode::Busy, "Model list HTTP 429");
    if (status == 0 || status >= 500 || (status == 200 && networkError != QNetworkReply::NoError))
        return error(ErrorCode::Unavailable, "Model list service unavailable");
    if (status != 200)
        return error(ErrorCode::Protocol, "Unexpected model list HTTP status");
    return {};
}
} // namespace

struct ModelCatalogClient::Pending {
    QNetworkReply *reply;
    QDeadlineTimer deadline;
    Completion callback;
    QByteArray data;
};

QHash<QString, ModelCatalogClient::Source> ModelCatalogClient::loadSources()
{
    initDiscoveryResource();
    QFile file(":/miaowu/model-discovery.json");
    if (!file.open(QIODevice::ReadOnly) || file.size() > 64 * 1024)
        return {};
    const auto parsed = JsonValue::parse(file.readAll());
    const auto *root = std::get_if<JsonValue>(&parsed);
    const auto *version = root ? field(*root, "format") : nullptr;
    const auto *entries = root ? field(*root, "providers") : nullptr;
    if (!version || !version->boundedInteger(1, 1) || !entries || !entries->object())
        return {};
    QHash<QString, Source> sources;
    for (const auto &[id, entry] : *entries->object()) {
        const auto *kind = string(entry, "kind");
        if (!kind)
            return {};
        if (*kind == "pending" || *kind == "builtin")
            continue;
        const auto *endpoint = string(entry, "endpoint");
        const auto *auth = string(entry, "auth");
        const auto *response = string(entry, "response");
        const auto *pagination = string(entry, "pagination");
        const bool account = *kind == "account";
        static const QRegularExpression endpointFormat(R"(\Ahttps://[a-z0-9.-]+(?:/[a-z0-9-]+)*/models\z)");
        if ((!account && *kind != "public") || !endpoint || !endpointFormat.match(*endpoint).hasMatch()
            || !auth || *auth != (account ? "bearer" : "none") || !response || *response != "openai-list"
            || !pagination || *pagination != "single")
            return {};
        const QUrl url(*endpoint, QUrl::StrictMode);
        if (!url.isValid() || url.host().isEmpty())
            return {};
        sources.insert(id, {url, account});
    }
    return sources;
}

ModelCatalogClient::ModelCatalogClient(std::unique_ptr<QNetworkAccessManager> network)
    : network_(network ? std::move(network) : std::make_unique<QNetworkAccessManager>()),
      sources_(loadSources())
{
    network_->setProxy(QNetworkProxy::NoProxy);
}

ModelCatalogClient::~ModelCatalogClient()
{
    for (const auto &state : pending_) {
        state->reply->disconnect(this);
        state->reply->abort();
    }
}

QUrl ModelCatalogClient::endpointFor(const QString &provider) const
{
    return sources_.value(provider).endpoint;
}

core::Result<quint64> ModelCatalogClient::refresh(const QString &provider, bool authorized,
                                                const QByteArray &credential, Completion callback, int timeoutMs)
{
    if (!authorized)
        return error(ErrorCode::Denied, "Model list networking is not authorized");
    const auto source = sources_.constFind(provider);
    if (source == sources_.cend())
        return error(ErrorCode::Unsupported, "Provider has no reviewed model list endpoint");
    if (source->account && (credential.isEmpty() || credential.size() > 2048
        || !std::all_of(credential.begin(), credential.end(), [](unsigned char c) { return c >= 0x21 && c <= 0x7e; })))
        return error(ErrorCode::Denied, "Model list credential is missing or invalid");
    if (!callback || timeoutMs < 1 || timeoutMs > 60000)
        return error(ErrorCode::Invalid, "Invalid model list request");
    if (pending_.size() >= 8)
        return error(ErrorCode::Busy, "Model list request capacity reached");

    QNetworkRequest request(source->endpoint);
    request.setAttribute(QNetworkRequest::RedirectPolicyAttribute, QNetworkRequest::ManualRedirectPolicy);
    request.setAttribute(QNetworkRequest::AuthenticationReuseAttribute, QNetworkRequest::Manual);
    request.setAttribute(QNetworkRequest::CookieLoadControlAttribute, QNetworkRequest::Manual);
    request.setAttribute(QNetworkRequest::CookieSaveControlAttribute, QNetworkRequest::Manual);
    request.setAttribute(QNetworkRequest::Http2AllowedAttribute, false);
    request.setRawHeader("Accept", "application/json");
    request.setRawHeader("Connection", "close");
    request.setRawHeader("User-Agent", "MiaoWu/0.14");
    if (source->account)
        request.setRawHeader("Authorization", "Bearer " + credential);
    auto ssl = QSslConfiguration::defaultConfiguration();
    ssl.setProtocol(QSsl::TlsV1_2OrLater);
    ssl.setPeerVerifyMode(QSslSocket::VerifyPeer);
    request.setSslConfiguration(ssl);

    const auto requestId = ++nextId_;
    auto *reply = network_->get(request);
    reply->setReadBufferSize(16 * 1024);
    auto *timer = new QTimer(reply);
    timer->setSingleShot(true);
    timer->setTimerType(Qt::PreciseTimer);
    pending_.insert(requestId, std::make_shared<Pending>(Pending{reply, QDeadlineTimer(timeoutMs, Qt::PreciseTimer),
                                                               std::move(callback), {}}));
    connect(reply, &QNetworkReply::readyRead, this, [this, requestId] { read(requestId); });
    connect(reply, &QNetworkReply::finished, this, [this, requestId] { finished(requestId); });
    connect(reply, &QNetworkReply::sslErrors, this, [this, requestId] {
        complete(requestId, error(ErrorCode::Denied, "Model list TLS certificate verification failed"));
    });
    connect(timer, &QTimer::timeout, this, [this, requestId] {
        complete(requestId, error(ErrorCode::Timeout, "Model list request timed out"));
    });
    timer->start(timeoutMs);
    return requestId;
}

void ModelCatalogClient::cancel(quint64 requestId)
{
    complete(requestId, error(ErrorCode::Cancelled, "Model list request cancelled"));
}

bool ModelCatalogClient::read(quint64 requestId)
{
    const auto state = pending_.value(requestId);
    if (!state)
        return false;
    if (state->deadline.hasExpired()) {
        complete(requestId, error(ErrorCode::Timeout, "Model list request timed out"));
        return false;
    }
    const auto bytes = state->reply->read(maxBytes - state->data.size() + 1);
    state->data += bytes;
    if (state->data.size() > maxBytes) {
        complete(requestId, error(ErrorCode::Protocol, "Model list response is too large"));
        return false;
    }
    return true;
}

void ModelCatalogClient::finished(quint64 requestId)
{
    if (!read(requestId))
        return;
    const auto state = pending_.value(requestId);
    const auto status = state->reply->attribute(QNetworkRequest::HttpStatusCodeAttribute).toInt();
    if (const auto failure = httpError(status, state->reply->error())) {
        complete(requestId, *failure);
        return;
    }
    const auto mime = state->reply->rawHeader("Content-Type").split(';').value(0).trimmed().toLower();
    if (mime != "application/json") {
        complete(requestId, error(ErrorCode::Protocol, "Expected a JSON model list response"));
        return;
    }
    complete(requestId, parseList(state->data));
}

void ModelCatalogClient::complete(quint64 requestId, core::Result<QList<ListedModel>> result)
{
    const auto state = pending_.take(requestId);
    if (!state)
        return;
    state->reply->disconnect(this);
    if (state->reply->isRunning())
        state->reply->abort();
    state->reply->deleteLater();
    state->callback(std::move(result));
}
} // namespace mw::model
