#include "plugins/model/stream_contract.h"
#include "sdk/plugin_host.h"
#include <QCoreApplication>
#include <QDeadlineTimer>
#include <QFile>
#include <QMap>
#include <QNetworkAccessManager>
#include <QNetworkProxy>
#include <QNetworkReply>
#include <QTimer>
#include <algorithm>
#include <cstring>
#include <vector>

namespace {
using namespace mw::core;
using namespace mw::sdk;
using namespace mw::model;

struct Profile {
    QUrl url;
    QByteArray authorization;
};

bool loadProfiles(const QString &path,QMap<QString,Profile> &profiles)
{
    QFile input(path);
    if (!input.open(QIODevice::ReadOnly))
        return false;
    const auto bytes = input.read(16385);
    if (bytes.size() > 16384 || !input.atEnd())
        return false;
    auto parsed = JsonValue::parse(bytes);
    const auto *config = std::get_if<JsonValue>(&parsed);
    if (!config || !config->object() || config->object()->empty())
        return false;
    for (const auto &[name,item] : *config->object()) {
        const auto *endpoint = string(item,"endpoint");
        const auto *credential = string(item,"authorization");
        if (!id(name) || !exact(item,2) || !endpoint || !credential ||
            credential->isEmpty() || credential->size() > 1024)
            return false;
        const QUrl url(*endpoint,QUrl::StrictMode);
        // Require the authority exactly as written, excluding user info and ambiguous host forms.
        if (!url.isValid() || url.scheme() != "http" || url.host() != "127.0.0.1" ||
            url.port() <= 0 || url.authority() != "127.0.0.1:"+QString::number(url.port()) ||
            !url.path().startsWith('/') || url.hasQuery() || url.hasFragment())
            return false;
        for (const auto c : *credential)
            if (c.unicode() < 0x20 || c.unicode() > 0x7e)
                return false;
        profiles.insert(name,{url,credential->toLatin1()});
    }
    return true;
}

// A buffered upload lets Qt retry a POST after the peer closes without headers.
class Upload final : public QIODevice {
public:
    explicit Upload(QByteArray bytes) : bytes_(std::move(bytes)) { open(QIODevice::ReadOnly); }
    bool isSequential() const override { return true; }
    bool reset() override { return false; }
    qint64 bytesAvailable() const override { return bytes_.size() - offset_ + QIODevice::bytesAvailable(); }

protected:
    qint64 readData(char *target,qint64 limit) override
    {
        const auto count = std::min(limit, qint64(bytes_.size()) - offset_);
        if (count > 0) {
            std::memcpy(target,bytes_.constData()+offset_,size_t(count));
            offset_ += count;
        }
        return count;
    }
    qint64 writeData(const char *,qint64) override { return -1; }

private:
    QByteArray bytes_;
    qint64 offset_ = 0;
};

class Gateway final : public Plugin {
    struct Pending {
        InvokeContext invoke;
        Responder reply;
        QDeadlineTimer deadline;
        QNetworkReply *network;
        QByteArray line;
        int received = 0;
    };
public:
    explicit Gateway(QMap<QString,Profile> profiles) : profiles_(std::move(profiles))
    {
        network_.setProxy(QNetworkProxy::NoProxy);
        monitor_.setInterval(25);
        QObject::connect(&monitor_,&QTimer::timeout,&monitor_,[this] {
            for (const auto &id : pending_.keys()) {
                const auto state = pending_.value(id);
                if (state->invoke.cancelled())
                    take(id);
                else if (state->deadline.hasExpired())
                    fail(id,ErrorCode::Timeout,"HTTP deadline exceeded");
            }
        });
    }
    Result<void> activate(Context &context) override
    {
        auto method = context.provide("model.transport@1","request",
            [this](InvokeContext &invoke,const JsonValue &params,Responder &reply) {
                start(invoke,params,reply);
            },true);
        if (const auto *error = std::get_if<Error>(&method))
            return *error;
        handles_.push_back(std::get<Handle>(std::move(method)));
        auto disconnected = context.onDisconnect([this] { clear(); });
        if (const auto *error = std::get_if<Error>(&disconnected))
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
            state->network->disconnect(&monitor_);
            if (state->network->isRunning())
                state->network->abort();
            state->network->deleteLater();
        }
        if (pending_.isEmpty())
            monitor_.stop();
        return state;
    }
    void fail(const QString &id,ErrorCode code,const QString &reason)
    {
        if (auto state = take(id))
            state->reply.error(code,reason);
    }
    void start(InvokeContext &invoke,const JsonValue &params,Responder &reply)
    {
        const QDeadlineTimer deadline(invoke.timeoutMs);
        const auto *name = string(params,"profile");
        const auto *body = field(params,"body");
        if (!exact(params,2) || !name || !id(*name) || !body || !body->object()) {
            reply.error(ErrorCode::Invalid,"Invalid model transport request");
            return;
        }
        const auto profile = profiles_.constFind(*name);
        if (profile == profiles_.cend()) {
            reply.error(ErrorCode::Denied,"Unknown model profile");
            return;
        }
        const auto encoded = body->toJson();
        const auto *bytes = std::get_if<QByteArray>(&encoded);
        if (!bytes || bytes->size() > bodyLimit) {
            reply.error(ErrorCode::Invalid,"Model request exceeds body limit");
            return;
        }
        if (deadline.hasExpired()) {
            reply.error(ErrorCode::Timeout,"HTTP deadline exceeded");
            return;
        }
        QNetworkRequest request(profile->url);
        request.setAttribute(QNetworkRequest::RedirectPolicyAttribute,QNetworkRequest::ManualRedirectPolicy);
        request.setAttribute(QNetworkRequest::CookieLoadControlAttribute,QNetworkRequest::Manual);
        request.setAttribute(QNetworkRequest::CookieSaveControlAttribute,QNetworkRequest::Manual);
        request.setHeader(QNetworkRequest::ContentTypeHeader,QStringLiteral("application/json"));
        request.setHeader(QNetworkRequest::ContentLengthHeader,bytes->size());
        request.setAttribute(QNetworkRequest::DoNotBufferUploadDataAttribute,true);
        request.setRawHeader("Connection","close");
        request.setRawHeader("Authorization",profile->authorization);
        const auto id = invoke.id;
        auto *upload = new Upload(*bytes);
        auto *http = network_.post(request,upload);
        upload->setParent(http);
        http->setReadBufferSize(16*1024);
        pending_.insert(id,std::make_shared<Pending>(Pending{invoke,reply,deadline,http,{}}));
        QObject::connect(http,&QNetworkReply::readyRead,&monitor_,[this,id] { read(id); });
        QObject::connect(http,&QNetworkReply::finished,&monitor_,[this,id] { completed(id); });
        if (!monitor_.isActive())
            monitor_.start();
    }
    void read(const QString &id)
    {
        const auto state = pending_.value(id);
        if (!state)
            return;
        if (state->invoke.cancelled()) {
            take(id);
            return;
        }
        const auto code = status(*state);
        while (state->network->bytesAvailable() > 0) {
            const auto bytes = state->network->read(16384);
            if (bytes.isEmpty())
                break;
            state->received += bytes.size();
            if (state->received > responseLimit) {
                fail(id,ErrorCode::Protocol,"HTTP response exceeds size limit");
                return;
            }
            if (code < 200 || code >= 300)
                continue;
            state->line += bytes;
            int newline;
            while ((newline = state->line.indexOf('\n')) >= 0) {
                const auto line = state->line.left(newline);
                state->line.remove(0,newline+1);
                if (line.size() > lineLimit || line.isEmpty() || line.endsWith('\r') ||
                    !std::holds_alternative<JsonValue>(JsonValue::parse(line))) {
                    fail(id,ErrorCode::Protocol,"Invalid HTTP stream line");
                    return;
                }
                if (!state->reply.chunk(JsonValue(JsonValue::Object{
                       {"text",JsonValue(QString::fromUtf8(line))}}))) {
                    fail(id,ErrorCode::Unsupported,"Transport stream unavailable");
                    return;
                }
            }
            if (state->line.size() > lineLimit) {
                fail(id,ErrorCode::Protocol,"HTTP line exceeds size limit");
                return;
            }
        }
    }
    static int status(const Pending &state)
    {
        return state.network->attribute(QNetworkRequest::HttpStatusCodeAttribute).toInt();
    }
    void completed(const QString &id)
    {
        read(id);
        const auto state = take(id);
        if (!state || state->invoke.cancelled())
            return;
        const int code = status(*state);
        if (code >= 300 && code < 400) {
            state->reply.error(ErrorCode::Denied,"HTTP redirects are disabled");
        } else if (code < 200 || code > 599 ||
                   (code < 300 && state->network->error() != QNetworkReply::NoError)) {
            state->reply.error(ErrorCode::Unavailable,"HTTP connection failed");
        } else if (code < 300 && !state->line.isEmpty()) {
            state->reply.error(ErrorCode::Protocol,"HTTP stream ended mid-line");
        } else {
            state->reply.result(JsonValue(JsonValue::Object{{"status",JsonValue::fromInteger(code)}}));
        }
    }

    QMap<QString,Profile> profiles_;
    QNetworkAccessManager network_;
    QTimer monitor_;
    QMap<QString,std::shared_ptr<Pending>> pending_;
    std::vector<Handle> handles_;
};
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args = app.arguments();
    QMap<QString,Profile> profiles;
    if (args.size() != 2 || !args.at(1).startsWith("--profiles=") ||
        !loadProfiles(args.at(1).mid(11),profiles))
        return 2;
    Gateway gateway(std::move(profiles));
    return runPlugin(gateway,{{"model.transport@1"},{},{},{}});
}
