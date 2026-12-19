#include "plugins/system/modelgateway/sse_decoder.h"
#include "plugins/system/modelgateway/chat_vendor.h"
#include "plugins/system/modelgateway/messages_vendor.h"
#include "plugins/system/modelgateway/upload.h"
#include "plugins/model/plan_contract.h"
#include "contracts/model_share.h"
#include "sdk/plugin_host.h"

#include <QCoreApplication>
#include <QCryptographicHash>
#include <QDeadlineTimer>
#include <QFile>
#include <QFileInfo>
#include <QNetworkAccessManager>
#include <QNetworkProxy>
#include <QNetworkReply>
#include <QSslConfiguration>
#include <QSslSocket>
#include <QTimer>

namespace {
using namespace mw::core;
using namespace mw::model;
using namespace mw::sdk;

struct Route {
    QUrl endpoint;
    QString caller, scope, revision, protocol, model;
    QByteArray credential;
    int outputLimit, timeoutMs, idleMs;
    bool go, plan, share;
};
using Routes = QMap<QString,Route>;

bool enabled(const JsonValue &value,const QString &key)
{
    const auto *entry = field(value,key);
    return entry && entry->boolean() && *entry->boolean();
}

std::optional<int> integer(const JsonValue &value,const QString &key,int minimum,int maximum)
{
    const auto *entry = field(value,key);
    return entry ? entry->boundedInteger(minimum,maximum) : std::nullopt;
}

bool validTarget(const QUrl &url,bool fixture)
{
    if (!url.isValid() || url.host().isEmpty() || !url.userInfo().isEmpty() || !url.path().startsWith('/') ||
        url.hasQuery() || url.hasFragment())
        return false;
    if (fixture)
        return url.scheme() == "http" && url.host() == "127.0.0.1" && url.port() > 0 &&
            url.authority() == "127.0.0.1:"+QString::number(url.port());
    return url.scheme() == "https" && !url.authority().contains('@');
}

bool load(const QString &path,const QByteArray &digest,bool planning,Routes &routes)
{
    QFile file(path);
    const QFileInfo info(path);
    if (!info.isAbsolute() || info.isSymLink() || !info.isFile() || !file.open(QIODevice::ReadOnly))
        return false;
    const auto bytes = file.read(64*1024+1);
    if (bytes.size() > 64*1024 || !file.atEnd() ||
        QCryptographicHash::hash(bytes,QCryptographicHash::Sha256).toHex() != digest)
        return false;
    const auto parsed = JsonValue::parse(bytes);
    const auto *config = std::get_if<JsonValue>(&parsed);
    if (!config || !config->object() || config->object()->empty() || config->object()->size() > 32)
        return false;
    QSet<QByteArray> consumed;
    for (const auto &[name,row] : *config->object()) {
        const auto *endpoint = string(row,"endpoint");
        const auto *caller = string(row,"caller");
        const auto *scope = string(row,"scope");
        const auto *revision = string(row,"revision");
        const auto *protocol = string(row,"protocol");
        const auto *model = string(row,"model");
        const auto *environment = string(row,"credentialEnv");
        const auto *fixture = field(row,"fixture");
        const auto *go = field(row,"openCodeGo");
        const auto *plan = field(row,"plan");
        const auto *share = field(row,"share");
        const auto cap = integer(row,"maxOutput",1,8192);
        const auto timeout = integer(row,"timeoutMs",50,180000);
        const auto idle = integer(row,"idleMs",25,60000);
        if (!exact(row,12+bool(plan)+bool(share)) || !id(name) || !endpoint || !caller || !id(*caller) || !scope || !id(*scope) ||
            !revision || !id(*revision) || !protocol || !model || model->isEmpty() || model->size()>128 ||
            !environment || !fixture || !fixture->boolean() || !go || !go->boolean() ||
            !cap || !timeout || !idle || *idle > *timeout ||
            (*protocol != "chat-completions" && *protocol != "responses" && *protocol != "messages"))
            return false;
        if (plan && (!planning || !plan->boolean() || !*plan->boolean() ||
                     *protocol != "chat-completions" || *go->boolean()))
            return false;
        if (share && (!plan || !share->boolean() || !*share->boolean()))
            return false;
        const QUrl url(*endpoint,QUrl::StrictMode);
        const bool loopback = *fixture->boolean();
        if (!validTarget(url,loopback) || !validOpenCodeGoRoute(url,*protocol,*go->boolean()) ||
            (*protocol == "chat-completions" && requiresMoonshotReasoningHistory(url,*model)))
            return false;
        QByteArray credential;
        if (loopback) {
            if (!environment->isEmpty())
                return false;
            credential = "c04a-fixture";
        } else {
            if (!QRegularExpression("\\AMW_MODEL_SECRET_[A-Z0-9_]{1,64}\\z").match(*environment).hasMatch())
                return false;
            auto variable = environment->toLatin1();
            consumed.insert(variable);
            credential = qgetenv(variable.constData());
            if (credential.size() > 2048 || std::any_of(credential.begin(),credential.end(),[](unsigned char c) {
                return c < 0x21 || c > 0x7e;
            }))
                return false;
        }
        routes.insert(name,{url,*caller,*scope,*revision,*protocol,*model,std::move(credential),
                            *cap,*timeout,*idle,*go->boolean(),bool(plan),bool(share)});
    }
    for (const auto &key : consumed)
        qunsetenv(key.constData());
    return true;
}

std::optional<QByteArray> prepare(const Route &route,const JsonValue &body)
{
    if (!body.object() || !enabled(body,"stream"))
        return {};
    const auto *model = string(body,"model");
    if (!model || *model != route.model)
        return {};
    const bool responses = route.protocol == "responses";
    const bool anthropic = route.protocol == "messages";
    const QString messageKey = responses ? "input" : "messages";
    const QString capKey = responses ? "max_output_tokens" : (anthropic || route.go ? "max_tokens" : "max_completion_tokens");
    const auto *messages = field(body,messageKey);
    if (!messages || !messages->array() || messages->array()->empty() || messages->array()->size() > 128)
        return {};
    for (const auto &entry : *messages->array()) {
        const auto *role = string(entry,"role");
        const auto *content = string(entry,"content");
        if (!exact(entry,2) || !role || (*role != "user" && *role != "assistant") || !content)
            return {};
    }

    for (const auto &[key,value] : *body.object()) {
        if (key == "model" || key == "stream" || key == messageKey)
            continue;
        if (key == capKey && value.boundedInteger(1,route.outputLimit))
            continue;
        if ((responses || !anthropic) && key == "store" && value.boolean() && !*value.boolean())
            continue;
        return {};
    }
    auto result = *body.object();
    if (!field(body,capKey))
        result.emplace(capKey,JsonValue::fromInteger(route.outputLimit));
    if (responses)
        result.emplace("store",JsonValue(false));
    if (route.protocol == "chat-completions")
        applyChatVendorCompatibility(route.endpoint,route.model,result);
    if (anthropic)
        applyMessagesVendorCompatibility(route.endpoint,route.model,result);
    const auto encoded = JsonValue(std::move(result)).toJson();
    const auto *bytes = std::get_if<QByteArray>(&encoded);
    if (!bytes || bytes->size() > bodyLimit)
        return {};
    return *bytes;
}

std::optional<QByteArray> preparePlan(const Route &route,const JsonValue &body,bool resume)
{
    const auto *model = string(body,"model");
    const auto *messages = field(body,"messages");
    const auto *tools = field(body,"tools");
    const auto *previous = field(body,"previous");
    if (!exact(body,previous ? 4 : 3) || !model || *model != route.model || !messages || !tools)
        return {};
    if ((resume && (!route.share || !previous)) || (!resume && route.share && previous))
        return {};
    auto input = parsePlanInput(*messages,*tools);
    if (!input)
        return {};

    JsonValue::Object payload{{"model",JsonValue(route.model)},{"stream",JsonValue(true)}};
    const bool deepSeek = route.endpoint.host() == "api.deepseek.com" &&
                          route.endpoint.path() == "/chat/completions" && route.endpoint.port(443) == 443;
    payload.emplace(deepSeek ? "max_tokens" : "max_completion_tokens",JsonValue::fromInteger(route.outputLimit));
    if (deepSeek)
        payload.emplace("thinking",JsonValue(JsonValue::Object{{"type",JsonValue(QStringLiteral("disabled"))}}));
    else
        payload.emplace("store",JsonValue(false));
    if (previous) {
        const auto *resource = string(*previous,"resourceId");
        const auto *callId = string(*previous,"callId");
        if (!exact(*previous,resume ? 4 : 2) || !resource || !input->resources.contains(*resource) ||
            !callId || !vendorCallId(*callId))
            return {};
        QString content = QStringLiteral("F03 synthetic snapshot. Reference code: F03-ORANGE-42.");
        if (resume) {
            const auto *approved = string(*previous,"payload");
            const auto *digest = string(*previous,"payloadSha256");
            if (!approved || !digest || !mw::share::validPayload(*approved) ||
                mw::action::hash(approved->toUtf8()) != *digest)
                return {};
            content = *approved;
        }
        const auto arguments = JsonValue(JsonValue::Object{{"resourceId",JsonValue(*resource)}}).toJson();
        const auto *bytes = std::get_if<QByteArray>(&arguments);
        if (!bytes)
            return {};
        const JsonValue function(JsonValue::Object{{"name",JsonValue(snapshotTool)},
                                                  {"arguments",JsonValue(QString::fromUtf8(*bytes))}});
        const JsonValue call(JsonValue::Object{{"id",JsonValue(*callId)},
                                              {"type",JsonValue(QStringLiteral("function"))},{"function",function}});
        input->history.emplace_back(JsonValue::Object{{"role",JsonValue(QStringLiteral("assistant"))},
                                  {"tool_calls",JsonValue(JsonValue::Array{call})}});
        input->history.emplace_back(JsonValue::Object{{"role",JsonValue(QStringLiteral("tool"))},
                                  {"tool_call_id",JsonValue(*callId)},{"content",JsonValue(content)}});
    } else if (!input->resources.isEmpty()) {
        auto resources = input->resources.values();
        resources.sort();
        JsonValue::Array choices;
        for (const auto &resource : resources)
            choices.emplace_back(resource);
        const JsonValue property(JsonValue::Object{{"type",JsonValue(QStringLiteral("string"))},
                                                   {"enum",JsonValue(std::move(choices))}});
        const JsonValue parameters(JsonValue::Object{
            {"type",JsonValue(QStringLiteral("object"))},{"additionalProperties",JsonValue(false)},
            {"required",JsonValue(JsonValue::Array{JsonValue(QStringLiteral("resourceId"))})},
            {"properties",JsonValue(JsonValue::Object{{"resourceId",property}})}});
        const JsonValue function(JsonValue::Object{{"name",JsonValue(snapshotTool)},{"parameters",parameters},
            {"description",JsonValue(QStringLiteral("Propose reading one of the listed snapshots by resource ID."))}});
        const JsonValue tool(JsonValue::Object{{"type",JsonValue(QStringLiteral("function"))},{"function",function}});
        payload.emplace("tools",JsonValue(JsonValue::Array{tool}));
    }
    payload.emplace("messages",JsonValue(std::move(input->history)));
    const auto encoded = JsonValue(std::move(payload)).toJson();
    const auto *bytes = std::get_if<QByteArray>(&encoded);
    if (!bytes || bytes->size() > bodyLimit)
        return {};
    return *bytes;
}

class Gateway final : public Plugin {
    struct Pending {
        InvokeContext invoke;
        Responder reply;
        QDeadlineTimer deadline, idle;
        int idleMs;
        QNetworkReply *network;
        SseDecoder decode;
        int received = 0, events = 0;
    };

public:
    Gateway(Routes routes,bool planning) : routes_(std::move(routes)), planning_(planning)
    {
        network_.setProxy(QNetworkProxy::NoProxy);
        timer_.setInterval(20);
        QObject::connect(&timer_,&QTimer::timeout,&timer_,[this] {
            for (const auto &id : pending_.keys()) {
                const auto state = pending_.value(id);
                if (state->invoke.cancelled())
                    take(id);
                else if (state->deadline.hasExpired() || state->idle.hasExpired())
                    fail(id,ErrorCode::Timeout,"Model transport deadline exceeded");
            }
        });
    }

    Result<void> activate(Context &context) override
    {
        auto method = context.provide("model.sse@1","request",
            [this](InvokeContext &call,const JsonValue &request,Responder &reply) { start(call,request,reply,false); },true);
        if (auto *error = std::get_if<Error>(&method))
            return *error;
        handles_.push_back(std::get<Handle>(std::move(method)));
        if (planning_) {
            auto plan = context.provide(planTransport,"request",[this](InvokeContext &call,const JsonValue &request,Responder &reply) {
                start(call,request,reply,true);
            },true);
            if (auto *error = std::get_if<Error>(&plan))
                return *error;
            handles_.push_back(std::get<Handle>(std::move(plan)));
            auto resume = context.provide(planTransport,"resume",[this](InvokeContext &call,const JsonValue &request,Responder &reply) {
                start(call,request,reply,true,true);
            },true);
            if (auto *error = std::get_if<Error>(&resume))
                return *error;
            handles_.push_back(std::get<Handle>(std::move(resume)));
        }
        auto disconnected = context.onDisconnect([this] { clear(); });
        if (auto *error = std::get_if<Error>(&disconnected))
            return *error;
        handles_.push_back(std::get<Handle>(std::move(disconnected)));
        return std::monostate{};
    }

    void deactivate(StopReason) override { clear(); handles_.clear(); }

private:
    void clear()
    {
        for (const auto &id : pending_.keys())
            take(id);
    }

    std::shared_ptr<Pending> take(const QString &id)
    {
        auto state = pending_.take(id);
        if (state) {
            state->network->disconnect(&timer_);
            if (state->network->isRunning())
                state->network->abort();
            state->network->deleteLater();
        }
        if (pending_.isEmpty())
            timer_.stop();
        return state;
    }

    void fail(const QString &id,ErrorCode code,const QString &message)
    {
        if (auto state = take(id); state && !state->invoke.cancelled())
            state->reply.error(code,message);
    }

    void start(const InvokeContext &invoke,const JsonValue &request,Responder &reply,bool planning,bool resume = false)
    {
        const auto *connection = string(request,"connection");
        const auto *revision = string(request,"revision");
        const auto *body = field(request,"body");
        const auto *session = string(request,"session");
        if (!exact(request,session ? 4 : 3) || !connection || !revision || !body ||
            (session && !id(*session))) {
            reply.error(ErrorCode::Invalid,"Invalid SSE request");
            return;
        }
        const auto route = routes_.constFind(*connection);
        if (route == routes_.cend() || route->caller != invoke.caller || route->scope != invoke.scope ||
            route->revision != *revision || route->go != bool(session) || route->plan != planning) {
            reply.error(ErrorCode::Denied,"Model connection or revision not authorized");
            return;
        }
        const auto payload = planning ? preparePlan(*route,*body,resume) : prepare(*route,*body);
        if (!payload) {
            reply.error(ErrorCode::Denied,"Model body outside approved profile");
            return;
        }
        if (route->credential.isEmpty()) {
            reply.error(ErrorCode::Unavailable,"Model credential unavailable");
            return;
        }
        if (pending_.size() >= 8) {
            reply.error(ErrorCode::Busy,"Model transport capacity reached");
            return;
        }
        const bool tls = route->endpoint.scheme() == "https";
        if (tls && !QSslSocket::supportsSsl()) {
            reply.error(ErrorCode::Unsupported,"Model TLS backend unavailable");
            return;
        }

        QNetworkRequest http(route->endpoint);
        http.setAttribute(QNetworkRequest::RedirectPolicyAttribute,QNetworkRequest::ManualRedirectPolicy);
        http.setAttribute(QNetworkRequest::CookieLoadControlAttribute,QNetworkRequest::Manual);
        http.setAttribute(QNetworkRequest::CookieSaveControlAttribute,QNetworkRequest::Manual);
        http.setAttribute(QNetworkRequest::AuthenticationReuseAttribute,QNetworkRequest::Manual);
        http.setAttribute(QNetworkRequest::DoNotBufferUploadDataAttribute,true);
        http.setAttribute(QNetworkRequest::Http2AllowedAttribute,false);
        http.setHeader(QNetworkRequest::ContentTypeHeader,QStringLiteral("application/json"));
        http.setHeader(QNetworkRequest::ContentLengthHeader,payload->size());
        http.setRawHeader("Accept","text/event-stream");
        http.setRawHeader("Connection","close");
        http.setRawHeader("User-Agent","MiaoWu/0.14");
        if (tls) {
            auto ssl = QSslConfiguration::defaultConfiguration();
            ssl.setProtocol(QSsl::TlsV1_2OrLater);
            ssl.setPeerVerifyMode(QSslSocket::VerifyPeer);
            http.setSslConfiguration(ssl);
        }
        if (route->protocol == "messages") {
            configureMessagesAuth(http,route->credential);
        } else {
            http.setRawHeader("Authorization","Bearer "+route->credential);
        }
        if (session) {
            const auto namespaceKey = (*connection+"\n"+invoke.scope+"\n"+*session).toUtf8();
            http.setRawHeader("x-opencode-session",QCryptographicHash::hash(namespaceKey,QCryptographicHash::Sha256).toHex());
        }
        const auto id = invoke.id;
        auto *upload = new Upload(*payload);
        auto *network = network_.post(http,upload);
        upload->setParent(network);
        network->setReadBufferSize(16*1024);
        pending_.insert(id,std::make_shared<Pending>(Pending{invoke,reply,
            QDeadlineTimer(qMin(invoke.timeoutMs,route->timeoutMs)),QDeadlineTimer(route->idleMs),
            route->idleMs,network,{}}));
        QObject::connect(network,&QNetworkReply::metaDataChanged,&timer_,[this,id] {
            if (const auto state = pending_.value(id); state && status(*state) >= 200 && status(*state) != 200)
                finish(id);
        });
        QObject::connect(network,&QNetworkReply::readyRead,&timer_,[this,id] { read(id); });
        QObject::connect(network,&QNetworkReply::finished,&timer_,[this,id] { finish(id); });
        QObject::connect(network,&QNetworkReply::sslErrors,&timer_,[this,id](const QList<QSslError> &) {
            fail(id,ErrorCode::Denied,"Model TLS certificate verification failed");
        });
        if (!timer_.isActive())
            timer_.start();
    }

    static int status(const Pending &state)
    {
        return state.network->attribute(QNetworkRequest::HttpStatusCodeAttribute).toInt();
    }

    void read(const QString &id)
    {
        auto state = pending_.value(id);
        if (!state)
            return;
        if (state->invoke.cancelled()) {
            take(id);
            return;
        }
        if (state->deadline.hasExpired() || state->idle.hasExpired()) {
            fail(id,ErrorCode::Timeout,"Model transport deadline exceeded");
            return;
        }
        const auto code = status(*state);
        if (code != 200)
            return;
        const auto mime = state->network->rawHeader("Content-Type").split(';').value(0).trimmed().toLower();
        if (mime != "text/event-stream") {
            fail(id,ErrorCode::Protocol,"Expected an SSE HTTP response");
            return;
        }
        while (state->network->bytesAvailable() > 0) {
            const auto bytes = state->network->read(16384);
            if (bytes.isEmpty())
                break;
            state->received += bytes.size();
            state->idle.setRemainingTime(state->idleMs);
            if (state->received > responseLimit ||
                !state->decode.feed(bytes,[&state](const QString &event,const QString &data) {
                    return ++state->events <= 4096 && state->reply.chunk(JsonValue(JsonValue::Object{
                        {"event",JsonValue(event)},{"data",JsonValue(data)}}));
                })) {
                fail(id,ErrorCode::Protocol,"Malformed or oversized SSE stream");
                return;
            }
        }
    }

    void finish(const QString &id)
    {
        read(id);
        const auto state = take(id);
        if (!state || state->invoke.cancelled())
            return;
        const auto code = status(*state);
        if (code >= 300 && code < 400)
            state->reply.error(ErrorCode::Denied,"Model redirects disabled");
        else if (code == 401 || code == 403)
            state->reply.error(ErrorCode::Denied,code == 401 ? "Model HTTP 401" : "Model HTTP 403");
        else if (code == 429)
            state->reply.error(ErrorCode::Busy,"Model HTTP 429");
        else if (code >= 500 && code <= 599)
            state->reply.error(ErrorCode::Unavailable,"Model HTTP 5xx");
        else if (code >= 400 && code <= 499)
            state->reply.error(ErrorCode::Protocol,QStringLiteral("Model HTTP %1").arg(code));
        else if (code == 0 || (code == 200 && state->network->error() != QNetworkReply::NoError))
            state->reply.error(ErrorCode::Unavailable,"Model HTTP connection ended");
        else if (code != 200 || !state->decode.complete() || state->events == 0)
            state->reply.error(ErrorCode::Protocol,"Incomplete SSE HTTP response");
        else
            state->reply.result(JsonValue(JsonValue::Object{{"status",JsonValue::fromInteger(200)}}));
    }

    Routes routes_;
    bool planning_;
    QNetworkAccessManager network_;
    QTimer timer_;
    QMap<QString,std::shared_ptr<Pending>> pending_;
    std::vector<Handle> handles_;
};
} // namespace

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args = app.arguments().mid(1);
    QString config,digest;
    bool planning = false;
    for (const auto &arg : args) {
        if (arg.startsWith("--profiles=") && config.isEmpty())
            config = arg.mid(11);
        else if (arg.startsWith("--profiles-sha256=") && digest.isEmpty())
            digest = arg.mid(18);
        else if ((arg == "--plan" || arg == "--plan=on") && !planning)
            planning = true;
        else
            return 2;
    }
    Routes routes;
    if (args.size()!=(planning ? 3 : 2) || !load(config,digest.toLatin1(),planning,routes))
        return 2;
    Gateway gateway(std::move(routes),planning);
    QSet<QString> services{QStringLiteral("model.sse@1")};
    if (planning)
        services.insert(planTransport);
    return runPlugin(gateway,{services,{},{},{}});
}
