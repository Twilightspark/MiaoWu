#include "plugins/system/modelgateway/sse_decoder.h"
#include "plugins/system/modelgateway/model_catalog.h"
#include "plugins/system/modelgateway/chat_vendor.h"
#include "plugins/system/modelgateway/messages_vendor.h"
#include "kernel/bus_controller.h"
#include "plugins/model/stream_contract.h"
#include "sdk/plugin_host.h"
#include <QCoreApplication>
#include <QDateTime>
#include <QCryptographicHash>
#include <QProcess>
#include <QSslCertificate>
#include <QSslKey>
#include <QSslSocket>
#include <QDir>
#include <QFile>
#include <QFileInfo>
#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QTcpServer>
#include <QTcpSocket>
#include <QTemporaryDir>
#include <QtTest>

namespace {
using namespace mw::core;
using namespace mw::kernel;
using namespace mw::model;
using namespace mw::sdk;

JsonValue object(JsonValue::Object fields) { return JsonValue(std::move(fields)); }
bool ok(const Result<void> &value) { return std::holds_alternative<std::monostate>(value); }

class Caller final : public Plugin {
public:
    Context *context = nullptr;
    Result<void> activate(Context &value) override { context = &value; return std::monostate{}; }
    void deactivate(StopReason) override { context = nullptr; }
};

class Endpoint final : public QTcpServer {
public:
    enum class Mode { Normal, Hold, HoldAfterChunk, Redirect, Rejected, Missing, Partial, DoubleFinish,
                      Trailing, InvalidUtf8, TooMuch, LineTooLong, Drop };
    Mode mode = Mode::Normal;
    int requests = 0;
    int redirected = 0;
    int closed = 0;
    int alive = 0;
    bool matched = true;
    QByteArray authorization = "Bearer example-fixture-key-6c14";

    Endpoint()
    {
        connect(this,&QTcpServer::newConnection,this,[this] {
            while (auto *socket = nextPendingConnection())
                receive(socket);
        });
    }
private:
    void receive(QTcpSocket *socket)
    {
        ++alive;
        auto input = std::make_shared<QByteArray>();
        connect(socket,&QTcpSocket::disconnected,socket,[this,socket] {
            ++closed;
            --alive;
            socket->deleteLater();
        });
        connect(socket,&QTcpSocket::readyRead,socket,[this,input,socket] {
            *input += socket->readAll();
            const int end = input->indexOf("\r\n\r\n");
            if (end < 0)
                return;
            const auto head = input->left(end);
            int size = -1;
            for (auto line : head.split('\n'))
                if (line.toLower().startsWith("content-length:"))
                    size = line.mid(15).trimmed().toInt();
            if (size < 0 || input->size() < end+4+size)
                return;
            socket->disconnect(SIGNAL(readyRead()),socket,nullptr);
            if (head.startsWith("GET /forbidden ") || head.startsWith("POST /forbidden ")) {
                ++redirected;
                socket->disconnectFromHost();
                return;
            }
            ++requests;
            const auto parsed = JsonValue::parse(input->mid(end+4,size));
            const auto *value = std::get_if<JsonValue>(&parsed);
            matched = matched && head.contains("Authorization: "+authorization) &&
                head.startsWith("POST /mock ") && value && exact(*value,2) && string(*value,"turnId");
            respond(socket);
        });
    }
    void respond(QTcpSocket *socket)
    {
        const QByteArray good = "{\"text\":\"" + QString::fromUtf8(u8"你").toUtf8() +
                                "\"}\n{\"text\":\"! \"}\n{\"finish\":\"stop\"}\n";
        QByteArray header = "HTTP/1.1 200 OK\r\nConnection: close\r\n\r\n";
        QByteArray body = good;
        switch (mode) {
        case Mode::Drop: socket->abort(); return;
        case Mode::Hold: return;
        case Mode::HoldAfterChunk:
            socket->write(header+"{\"text\":\"preview\"}\n");
            return;
        case Mode::Redirect:
            header = "HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:"+
                QByteArray::number(serverPort())+"/forbidden\r\nConnection: close\r\n\r\n";
            break;
        case Mode::Rejected:
        case Mode::Missing:
            header = mode == Mode::Rejected ? "HTTP/1.1 503 Unavailable\r\n" :
                                              "HTTP/1.1 404 Not Found\r\n";
            header += "Connection: close\r\n\r\n";
            body = authorization;
            break;
        case Mode::Partial: body = "{\"text\":\"partial\"}"; break;
        case Mode::DoubleFinish: body += "{\"finish\":\"stop\"}\n"; break;
        case Mode::Trailing: body += "{\"text\":\"late\"}\n"; break;
        case Mode::InvalidUtf8: body = "{\"text\":\"\xff\"}\n"; break;
        case Mode::TooMuch: {
            const auto fragment = "{\"text\":\"" + QByteArray(textLimit/2+1,'x') + "\"}\n";
            body = fragment + fragment;
            break;
        }
        case Mode::LineTooLong: body = QByteArray(lineLimit+1,'x'); break;
        case Mode::Normal: {
            const int cut = body.indexOf(char(0xe4))+1;
            socket->write(header+body.left(cut));
            QTimer::singleShot(60,socket,[socket,tail = body.mid(cut)] {
                socket->write(tail);
                socket->disconnectFromHost();
            });
            return;
        }
        }
        socket->write(header+body);
        socket->disconnectFromHost();
    }
};

struct Outcome {
    std::optional<Result<JsonValue>> value;
    QStringList chunks;
    QList<quint64> sequences;
    int terminals = 0;
};
Result<Request> generate(Context &context,Outcome &out,int timeout = 15000,const QString &alias = QStringLiteral("chat"))
{
    return context.call(alias,"generate",object({
        {"turnId",JsonValue(QStringLiteral("turn1"))},
        {"messages",JsonValue(JsonValue::Array{object({
            {"role",JsonValue(QStringLiteral("user"))},{"text",JsonValue(QStringLiteral("fixture-input-209"))}})})}}),
        [&out](Result<JsonValue> value) { ++out.terminals;out.value = std::move(value); },timeout,{},
        [&out](quint64 seq,const JsonValue &value) {
            out.sequences.append(seq);
            if (const auto *fragment = string(value,"text"))
                out.chunks.append(*fragment);
        });
}
QString executable(const QString &name)
{
#ifdef Q_OS_WIN
    return QCoreApplication::applicationDirPath()+"/"+name+".exe";
#else
    return QCoreApplication::applicationDirPath()+"/"+name;
#endif
}
}

class ModelTest : public QObject {
    Q_OBJECT
private slots:
    void sseFraming();
    void sseTransport();
    void chatVendorCompatibility();
    void openCodeGoRoutes();
    void messagesVendorCompatibility();
    void kimiHistoryPolicy();
    void responsesTransport();
    void messagesTransport();
    void planTransport();
    void planOnline();
private:
    void replayProtocol(bool messages);
    void verifyPlan(bool online);
private slots:
    void rejectsBadProfiles();
    void realBus();
};

void ModelTest::chatVendorCompatibility()
{
    const auto history = JsonValue(JsonValue::Array{
        object({{"role", JsonValue(QString("user"))}, {"content", JsonValue(QString::fromUtf8(u8"记住小橘"))}}),
        object({{"role", JsonValue(QString("assistant"))}, {"content", JsonValue(QString::fromUtf8(u8"小橘"))}}),
        object({{"role", JsonValue(QString("user"))}, {"content", JsonValue(QString::fromUtf8(u8"它叫什么？"))}}),
    });
    const auto verify = [&](const QString &url, const QString &model, bool vendor, bool deepseek) {
        JsonValue::Object payload{{"messages", history}, {"model", JsonValue(model)}, {"stream", JsonValue(true)},
                                  {"store", JsonValue(false)}, {"max_completion_tokens", JsonValue::fromInteger(512)}};
        applyChatVendorCompatibility(QUrl(url), model, payload);
        const auto body = object(payload);
        const auto *cap = field(body, deepseek ? "max_tokens" : "max_completion_tokens");
        QVERIFY(cap && cap->boundedInteger(512,512));
        QVERIFY(!field(body, deepseek ? "max_completion_tokens" : "max_tokens"));
        QCOMPARE(*string(body,"model"),model);
        QVERIFY(field(body,"store") && field(body,"store")->boolean() && !*field(body,"store")->boolean());
        QCOMPARE(std::get<QByteArray>(field(body,"messages")->toJson()), std::get<QByteArray>(history.toJson()));
        const auto *thinking = field(body,"thinking");
        QCOMPARE(bool(thinking),vendor);
        if (vendor)
            QCOMPARE(*string(*thinking,"type"),QString("disabled"));
        QVERIFY(!field(body,"tools"));
    };
    verify("https://api.deepseek.com/chat/completions","deepseek-v4-flash",true,true);
    verify("https://api.deepseek.com/chat/completions","deepseek-flash",true,true);
    verify("https://api.xiaomimimo.com/v1/chat/completions","mimo-v2.6-flash",true,false);
    verify("https://api.deepseek.com:444/chat/completions","deepseek-flash",false,false);
    verify("https://api.deepseek.com/v1/chat/completions","deepseek-flash",false,false);
    verify("https://opencode.ai/inference/go/openai/v1/chat/completions","deepseek-flash",false,false);
    verify("https://token-plan-cn.xiaomimimo.com/v1/chat/completions","mimo-v2.6-flash",false,false);
    verify("https://api.xiaomimimo.com/v1/chat/completions","mimo-v2.6-pro",false,false);
    auto glm = JsonValue::Object{{"max_completion_tokens",JsonValue::fromInteger(4096)},
                                 {"messages",history},{"store",JsonValue(false)}};
    auto coding = glm;
    applyChatVendorCompatibility(QUrl("https://open.bigmodel.cn/api/paas/v4/chat/completions"),"glm-5.4",glm);
    QVERIFY(glm.find("max_completion_tokens") == glm.end());
    QVERIFY(glm.at("max_tokens").boundedInteger(4096,4096));
    QVERIFY(glm.find("store") == glm.end());
    QVERIFY(glm.find("thinking") == glm.end());
    QCOMPARE(std::get<QByteArray>(glm.at("messages").toJson()),std::get<QByteArray>(history.toJson()));
    applyChatVendorCompatibility(QUrl("https://open.bigmodel.cn/api/coding/paas/v4/chat/completions"),"glm-5.4",coding);
    QVERIFY(coding.find("max_tokens") == coding.end());
}

void ModelTest::openCodeGoRoutes()
{
    const QUrl verified("https://opencode.ai/inference/go/openai/v1/chat/completions");
    QVERIFY(validOpenCodeGoRoute(verified,"chat-completions",true));
    QVERIFY(!validOpenCodeGoRoute(verified,"chat-completions",false));
    QVERIFY(!validOpenCodeGoRoute(verified,"responses",true));
    QVERIFY(!validOpenCodeGoRoute(verified,"messages",true));
    QVERIFY(!validOpenCodeGoRoute(QUrl("https://opencode.ai/inference/go/openai/v1/responses"),"responses",false));
    QVERIFY(!validOpenCodeGoRoute(QUrl("https://opencode.ai:444/inference/go/openai/v1/chat/completions"),
                                  "chat-completions",true));
    const QUrl regular("https://opencode.ai/inference/openai/v1/chat/completions");
    QVERIFY(validOpenCodeGoRoute(regular,"chat-completions",false));
    QVERIFY(!validOpenCodeGoRoute(regular,"chat-completions",true));
    QVERIFY(validOpenCodeGoRoute(QUrl("https://api.deepseek.com/chat/completions"),"chat-completions",false));
}

void ModelTest::messagesVendorCompatibility()
{
    const QUrl domestic("https://api.minimax.cn/anthropic/v1/messages");
    QNetworkRequest request(domestic);
    request.setRawHeader("x-api-key","other");
    request.setRawHeader("anthropic-version","other");
    configureMessagesAuth(request,"fixture-key");
    QCOMPARE(request.rawHeader("Authorization"),QByteArray("Bearer fixture-key"));
    QVERIFY(!request.hasRawHeader("x-api-key") && !request.hasRawHeader("anthropic-version"));
    JsonValue::Object payload{{"max_tokens",JsonValue::fromInteger(512)}};
    applyMessagesVendorCompatibility(domestic,"MiniMax-M3",payload);
    QVERIFY(payload.at("max_tokens").boundedInteger(512,512));
    QCOMPARE(*string(payload.at("thinking"),"type"),QString("disabled"));

    request.setUrl(QUrl("https://api.anthropic.com/v1/messages"));
    configureMessagesAuth(request,"fixture-key");
    QVERIFY(!request.hasRawHeader("Authorization"));
    QCOMPARE(request.rawHeader("x-api-key"),QByteArray("fixture-key"));
    QCOMPARE(request.rawHeader("anthropic-version"),QByteArray("2023-06-01"));
    QVERIFY(!miniMaxDomesticMessages(QUrl("https://api.minimax.io/anthropic/v1/messages")));
    QVERIFY(!miniMaxDomesticMessages(QUrl("https://api.minimax.cn/anthropic/anthropic/v1/messages")));
    QVERIFY(!miniMaxDomesticMessages(QUrl("https://api.minimax.cn:444/anthropic/v1/messages")));
}

void ModelTest::kimiHistoryPolicy()
{
    const QUrl domestic("https://api.moonshot.cn/v1/chat/completions");
    QVERIFY(requiresMoonshotReasoningHistory(domestic,"kimi-k3.1-pro"));
    QVERIFY(requiresMoonshotReasoningHistory(domestic,"kimi-k3.1-pro-highspeed"));
    QVERIFY(requiresMoonshotReasoningHistory(domestic,"kimi-k3"));
    QVERIFY(requiresMoonshotReasoningHistory(domestic,"kimi-k2.7-code"));
    QVERIFY(!requiresMoonshotReasoningHistory(domestic,"kimi-k2.6"));
    const auto history = JsonValue(JsonValue::Array{
        object({{"role",JsonValue(QString("user"))},{"content",JsonValue(QString::fromUtf8(u8"记住小橘"))}}),
        object({{"role",JsonValue(QString("assistant"))},{"content",JsonValue(QString::fromUtf8(u8"小橘"))}}),
        object({{"role",JsonValue(QString("user"))},{"content",JsonValue(QString::fromUtf8(u8"叫什么？"))}})
    });
    JsonValue::Object supported{{"max_completion_tokens",JsonValue::fromInteger(512)},{"messages",history}};
    auto coding = supported;
    applyChatVendorCompatibility(domestic,"kimi-k2.6",supported);
    QVERIFY(supported.at("max_completion_tokens").boundedInteger(512,512));
    QCOMPARE(*string(supported.at("thinking"),"type"),QString("disabled"));
    QCOMPARE(std::get<QByteArray>(supported.at("messages").toJson()),std::get<QByteArray>(history.toJson()));
    applyChatVendorCompatibility(QUrl("https://api.kimi.com/coding/v1/chat/completions"),"kimi-k2.6",coding);
    QVERIFY(coding.find("thinking") == coding.end());
}

void ModelTest::rejectsBadProfiles()
{
    QTemporaryDir dir(QDir::current().filePath("model-config-XXXXXX"));
    QVERIFY(dir.isValid());
    for (const auto &url : {"http://192.0.2.1:1234/mock", "http://user@127.0.0.1:1234/mock",
                           "http://127.0.0.1:1234/mock#fragment", "http://127.0.0.1/mock",
                           "https://127.0.0.1:1234/mock"}) {
        QFile config(dir.filePath("profiles.json"));
        QVERIFY(config.open(QIODevice::WriteOnly | QIODevice::Truncate));
        const auto doc = object({{"local",object({
            {"endpoint",JsonValue(QString::fromLatin1(url))},
            {"authorization",JsonValue(QStringLiteral("fixture-only-config-key"))}})}});
        QVERIFY(config.write(std::get<QByteArray>(doc.toJson())) > 0);
        config.close();
        QProcess process;
        process.start(executable("mw_model_gateway"),{"--profiles="+config.fileName()});
        QVERIFY(process.waitForStarted(10000));
        QVERIFY(process.waitForFinished(10000));
        QCOMPARE(process.exitStatus(),QProcess::NormalExit);
        QCOMPARE(process.exitCode(),2);
        QVERIFY(process.readAllStandardError().isEmpty());
        QVERIFY(process.readAllStandardOutput().isEmpty());
    }
}

void ModelTest::realBus()
{
    for (const auto &name : {"mw_model_gateway","mw_model_provider","test_model"}) {
        QFile binary(executable(QString::fromLatin1(name)));
        QCryptographicHash hash(QCryptographicHash::Sha256);
        QVERIFY(binary.open(QIODevice::ReadOnly) && hash.addData(&binary));
        qInfo().noquote() << "B02_SHA256" << hash.result().toHex() << QFileInfo(binary).fileName();
    }
    Endpoint endpoint;
    QVERIFY(endpoint.listen(QHostAddress::LocalHost));
    QTemporaryDir temp(QDir::current().filePath("model-fixture-XXXXXX"));
    QVERIFY(temp.isValid());
    QFile config(temp.filePath("profiles.json"));
    QVERIFY(config.open(QIODevice::WriteOnly));
    auto profile = object({{"local",object({
        {"endpoint",JsonValue(QStringLiteral("http://127.0.0.1:%1/mock").arg(endpoint.serverPort()))},
        {"authorization",JsonValue(QString::fromLatin1(endpoint.authorization))}})}});
    QVERIFY(config.write(std::get<QByteArray>(profile.toJson())) > 0);
    config.close();

    SteadyClock clock;
    Supervisor supervisor(clock,qEnvironmentVariable("MW_TEST_GUARD"));
    BusController bus(supervisor,clock);
    BusController::Plan plan;
    plan["client"].scope="wsA";
    plan["client"].bindings.insert("chat",Binding{"model.chat@1","provider",{},std::nullopt,true});
    plan["provider"].scope="wsA";
    plan["provider"].provide={"model.chat@1"};
    plan["provider"].bindings.insert("transport",Binding{"model.transport@1","gateway",{},std::nullopt,true});
    plan["gateway"].scope="system";
    plan["gateway"].provide={"model.transport@1"};
    plan["noStream"]=plan["client"];
    plan["client"].bindings.insert("unknown",Binding{"model.chat@1","unknownProvider",{},std::nullopt,true});
    plan["unknownProvider"]=plan["provider"];
    bus.setDemandProgram("provider",executable("mw_model_provider"),{"--profile=local"},{"stream"});
    bus.setDemandProgram("unknownProvider",executable("mw_model_provider"),{"--profile=absent"},{"stream"});
    bus.setDemandProgram("gateway",executable("mw_model_gateway"),{"--profiles="+config.fileName()},{"stream"});
    Caller caller, noStream;
    PluginHost host(caller,{{},{"chat","transport","unknown"},{},{}},[](const JsonValue &){return true;},[](int){});
    PluginHost plain(noStream,{{},{"chat"},{},{}},[](const JsonValue &){return true;},[](int){});
    connect(&bus,&BusController::connectionPrepared,this,[&](QString instance,const JsonValue &control) {
        if (instance=="client") QVERIFY(ok(host.acceptControl(control)));
        if (instance=="plain") QVERIFY(ok(plain.acceptControl(control)));
    });
    QVERIFY(ok(bus.start(qEnvironmentVariable("MW_TEST_BUS"),"modelTest",1,{"stream"},plan,1)));
    QTRY_VERIFY_WITH_TIMEOUT(bus.active(),15000);
    QVERIFY(ok(bus.admit("client","client",{"stream"})));
    QVERIFY(ok(bus.admit("plain","noStream",{})));
    QTRY_VERIFY_WITH_TIMEOUT(host.state()==PluginHost::State::Online && plain.state()==PluginHost::State::Online,15000);
    Outcome denied;
    auto direct=caller.context->call("transport","request",object({}),[](Result<JsonValue>){});
    QCOMPARE(std::get<Error>(direct).code,ErrorCode::Unavailable);
    auto unsupported=generate(*noStream.context,denied);
    QCOMPARE(std::get<Error>(unsupported).code,ErrorCode::Unsupported);
    QCOMPARE(endpoint.requests,0);
    Outcome unknown;
    auto absent=generate(*caller.context,unknown,15000,"unknown");
    QVERIFY(std::holds_alternative<Request>(absent));
    QTRY_VERIFY_WITH_TIMEOUT(unknown.value.has_value(),15000);
    QVERIFY(std::holds_alternative<Error>(*unknown.value));
    QCOMPARE(std::get<Error>(*unknown.value).code,ErrorCode::Denied);
    QCOMPARE(endpoint.requests,0);

    Outcome badInput;
    auto invalid=caller.context->call("chat","generate",object({}),
        [&](Result<JsonValue> value) { badInput.value = std::move(value); });
    QVERIFY(std::holds_alternative<Request>(invalid));
    QTRY_VERIFY(badInput.value.has_value());
    QVERIFY(std::holds_alternative<Error>(*badInput.value));
    QCOMPARE(std::get<Error>(*badInput.value).code,ErrorCode::Invalid);
    QCOMPARE(endpoint.requests,0);

    Outcome first, second;
    auto one=generate(*caller.context,first);
    auto two=generate(*caller.context,second);
    QVERIFY(std::holds_alternative<Request>(one) && std::holds_alternative<Request>(two));
    QTRY_VERIFY_WITH_TIMEOUT(first.value && second.value,15000);
    for (auto *out : {&first,&second}) {
        QVERIFY(std::holds_alternative<JsonValue>(*out->value));
        QCOMPARE(*string(std::get<JsonValue>(*out->value),"finish"),QString("stop"));
        QCOMPARE(out->chunks,(QStringList{QString::fromUtf8(u8"你"),QString("! ")}));
        QCOMPARE(out->sequences,(QList<quint64>{0,1}));
        QCOMPARE(out->terminals,1);
    }
    QCOMPARE(endpoint.requests,2);
    QVERIFY(endpoint.matched);
    QTRY_COMPARE(endpoint.alive,0);

    using Mode = Endpoint::Mode;
    const QList<QPair<Mode,ErrorCode>> errors{
        {Mode::Redirect,ErrorCode::Denied},{Mode::Rejected,ErrorCode::Unavailable},
        {Mode::Missing,ErrorCode::Unavailable},{Mode::Partial,ErrorCode::Protocol},{Mode::DoubleFinish,ErrorCode::Protocol},
        {Mode::Trailing,ErrorCode::Protocol},{Mode::InvalidUtf8,ErrorCode::Protocol},
        {Mode::TooMuch,ErrorCode::Protocol},{Mode::LineTooLong,ErrorCode::Protocol},
        {Mode::Drop,ErrorCode::Unavailable}};
    for (auto test : errors) {
        endpoint.mode=test.first;
        const int expectedRequests = endpoint.requests + 1;
        Outcome out;
        auto operation=generate(*caller.context,out);
        QVERIFY(std::holds_alternative<Request>(operation));
        QTRY_VERIFY_WITH_TIMEOUT(out.value.has_value(),15000);
        QVERIFY(std::holds_alternative<Error>(*out.value));
        QCOMPARE(std::get<Error>(*out.value).code,test.second);
        QCOMPARE(out.terminals,1);
        if (test.first==Mode::Rejected || test.first==Mode::Missing || test.first==Mode::Redirect)
            QVERIFY(out.chunks.isEmpty());
        QVERIFY(!std::get<Error>(*out.value).message.contains(QString::fromLatin1(endpoint.authorization)));
        QTRY_COMPARE(endpoint.alive,0);
        QCOMPARE(endpoint.requests,expectedRequests);
    }
    QCOMPARE(endpoint.redirected,0);
    qInfo() << "model normal/concurrent and negative cases complete";

    for (auto mode : {Mode::Hold,Mode::HoldAfterChunk}) {
        endpoint.mode=mode;
        const int target=endpoint.requests+1;
        Outcome out;
        auto call=generate(*caller.context,out);
        QVERIFY(std::holds_alternative<Request>(call));
        QTRY_COMPARE(endpoint.requests,target);
        if (mode==Mode::HoldAfterChunk)
            QTRY_COMPARE(out.chunks,QStringList{"preview"});
        std::get<Request>(call).cancel();
        QTRY_VERIFY(out.value.has_value());
        QCOMPARE(std::get<Error>(*out.value).code,ErrorCode::Cancelled);
        QTRY_COMPARE(endpoint.alive,0);
        QCOMPARE(out.terminals,1);
        QCOMPARE(out.chunks.size(),mode==Mode::HoldAfterChunk ? 1 : 0);
    }
    endpoint.mode=Mode::Hold;
    const int deadlineTarget=endpoint.requests+1;
    Outcome timed;
    auto timeCall=generate(*caller.context,timed,2000);
    QVERIFY(std::holds_alternative<Request>(timeCall));
    QTRY_COMPARE(endpoint.requests,deadlineTarget);
    QTRY_VERIFY(timed.value.has_value());
    QCOMPARE(std::get<Error>(*timed.value).code,ErrorCode::Timeout);
    QTRY_COMPARE(endpoint.alive,0);

    Outcome lost;
    const int disconnectTarget=endpoint.requests+1;
    auto lostCall=generate(*caller.context,lost);
    QVERIFY(std::holds_alternative<Request>(lostCall));
    QTRY_COMPARE(endpoint.requests,disconnectTarget);
    QVERIFY(ok(bus.revoke("client")));
    QTRY_COMPARE(endpoint.alive,0);
    QTRY_VERIFY(lost.value.has_value());
    QCOMPARE(std::get<Error>(*lost.value).code,ErrorCode::UnknownOutcome);
    QVERIFY(ok(bus.admit("client","client",{"stream"})));
    QTRY_VERIFY_WITH_TIMEOUT(host.state()==PluginHost::State::Online,15000);

    endpoint.mode=Mode::Normal;
    Outcome recovered;
    auto recovery=generate(*caller.context,recovered);
    QVERIFY(std::holds_alternative<Request>(recovery));
    QTRY_VERIFY_WITH_TIMEOUT(recovered.value.has_value(),15000);
    QVERIFY(std::holds_alternative<JsonValue>(*recovered.value));
    QVERIFY(endpoint.matched);
    qInfo() << "model cancellation, deadline, disconnect and reconnect complete";
    QVERIFY(ok(bus.stop()));
    QTRY_VERIFY_WITH_TIMEOUT(!supervisor.contains("provider") && !supervisor.contains("gateway") &&
                             !supervisor.contains("unknownProvider"),15000);
}

void ModelTest::sseFraming()
{
    SseDecoder decoder;
    const QByteArray stream = "\xef\xbb\xbf: startup\r\nevent: update\r\ndata: " +
        QString::fromUtf8(u8"你好").toUtf8() + "\r\ndata: second\r\n\r\ndata: [DONE]\r\r";
    QStringList received;
    const auto collect = [&](const QString &event,const QString &data) {
        received << event+":"+data;
        return true;
    };
    for (const auto byte : stream)
        QVERIFY(decoder.feed(QByteArray(1,byte),collect));
    QCOMPARE(received,(QStringList{QString::fromUtf8(u8"update:你好\nsecond"),"message:[DONE]"}));
    QVERIFY(decoder.complete());
    SseDecoder incomplete;
    QVERIFY(incomplete.feed("data: last\n",collect));
    QVERIFY(!incomplete.complete());
    SseDecoder badEncoding;
    QVERIFY(!badEncoding.feed("data: \xff\n\n",collect));
    SseDecoder badSize;
    QVERIFY(!badSize.feed("data: "+QByteArray(textLimit+1,'a')+"\n\n",collect));
    SseDecoder badLine;
    QVERIFY(!badLine.feed(QByteArray(lineLimit+1,'a'),collect));
}

namespace {
class UntrustedTlsEndpoint final : public QTcpServer {
public:
    int connections = 0, plaintext = 0;

    void incomingConnection(qintptr descriptor) override
    {
        auto *socket = new QSslSocket(this);
        if (!socket->setSocketDescriptor(descriptor)) {
            socket->deleteLater();
            return;
        }
        QFile cert(":/sse-tls/cert.pem"), key(":/sse-tls/key.pem");
        if (!cert.open(QIODevice::ReadOnly) || !key.open(QIODevice::ReadOnly)) {
            socket->abort();
            socket->deleteLater();
            return;
        }
        ++connections;
        socket->setLocalCertificate(QSslCertificate(&cert));
        socket->setPrivateKey(QSslKey(&key,QSsl::Rsa));
        socket->setProtocol(QSsl::TlsV1_2OrLater);
        socket->setPeerVerifyMode(QSslSocket::VerifyNone);
        connect(socket,&QSslSocket::disconnected,socket,&QObject::deleteLater);
        connect(socket,&QSslSocket::readyRead,socket,[this,socket] {
            plaintext += socket->readAll().size();
        });
        socket->startServerEncryption();
    }
};
} // namespace

void ModelTest::sseTransport()
{
    QTcpServer endpoint;
    QVERIFY(endpoint.listen(QHostAddress::LocalHost));
    const auto url = QStringLiteral("http://127.0.0.1:%1/model").arg(endpoint.serverPort());
    UntrustedTlsEndpoint tls;
    QVERIFY(tls.listen(QHostAddress::LocalHost));
    QVERIFY(qputenv("MW_MODEL_SECRET_C04A_TLS","synthetic-tls-test-credential"));
    int hits = 0, closed = 0;
    bool matched = true;
    QTcpSocket *active = nullptr;
    enum Reply { Normal, Redirect, Unauthorized, Forbidden, RateLimit, ServerError, WrongMime,
                 Truncated, Idle, Hold, Drop, Chat, ChatMissing, ChatError, ChatLength, ChatHold,
                 ChatNoText, ChatTools, ChatServerTools };
    Reply behavior = Normal;
    QList<JsonValue> histories;
    connect(&endpoint,&QTcpServer::newConnection,this,[&] {
        auto *socket = endpoint.nextPendingConnection();
        auto input = std::make_shared<QByteArray>();
        connect(socket,&QTcpSocket::disconnected,socket,[&,socket] {
            ++closed;
            if (active == socket)
                active = nullptr;
            socket->deleteLater();
        });
        connect(socket,&QTcpSocket::readyRead,socket,[&,input,socket] {
            *input += socket->readAll();
            const auto end = input->indexOf("\r\n\r\n");
            if (end < 0)
                return;
            const auto head = input->left(end).toLower();
            int size = -1;
            for (const auto &line : head.split('\n'))
                if (line.startsWith("content-length:"))
                    size = line.mid(15).trimmed().toInt();
            if (size < 0 || input->size() < end+4+size)
                return;
            socket->disconnect(SIGNAL(readyRead()),socket,nullptr);
            ++hits;
            active = socket;
            const auto parsed = JsonValue::parse(input->mid(end+4,size));
            const auto *payload = std::get_if<JsonValue>(&parsed);
            const auto *cap = payload ? field(*payload,"max_completion_tokens") : nullptr;
            matched &= head.startsWith("post /model ") && head.contains("authorization: bearer c04a-fixture") &&
                       head.contains("accept: text/event-stream") && payload && cap &&
                       cap->boundedInteger(16,16).has_value();
            const QByteArray success = "HTTP/1.1 200 OK\r\nContent-Type: Text/Event-Stream; charset=utf-8\r\nConnection: close\r\n\r\n";
            switch (behavior) {
            case Chat: case ChatMissing: case ChatError: case ChatLength: case ChatHold:
            case ChatNoText: case ChatTools: case ChatServerTools: {
                const auto *history = payload ? field(*payload,"messages") : nullptr;
                const auto *store = payload ? field(*payload,"store") : nullptr;
                QVERIFY(history && history->array() && store && store->boolean() && !*store->boolean());
                histories << *history;
                const auto chinese = QString::fromUtf8(u8"小橘").toUtf8();
                auto reply = success + "data: {\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":null,\"tool_calls\":[],\"refusal\":\"\"}}]}\r\n\r\n";
                if (behavior == ChatNoText)
                    reply += "data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"hidden\"}}]}\n\n";
                else if (behavior == ChatTools)
                    reply += "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0}]}}]}\n\n";
                else {
                    const QByteArray serverTools = behavior == ChatServerTools
                        ? ",\"server_tool_calls\":[{\"index\":0}]" : "";
                    reply += "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\""+chinese+
                        "\",\"role\":null,\"reasoning_content\":\"hidden\""+serverTools+"},\"finish_reason\":null}]}\n\n";
                }
                if (behavior == ChatHold) { socket->write(reply); return; }
                if (behavior == ChatError)
                    reply += "data: {\"error\":{\"message\":\"private-provider-error\"}}\n\n";
                else {
                    const auto reason = behavior == ChatLength ? "length" : "stop";
                    reply += QByteArray("data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"")+reason+"\"}]}\n\n";
                    reply += "data: {\"choices\":[],\"usage\":{\"total_tokens\":8}}\n\n";
                    if (behavior != ChatMissing) reply += "data: [DONE]\n\n";
                }
                const int contentStart = reply.indexOf(chinese);
                const int split = contentStart >= 0 ? contentStart+1 : reply.size()/2;
                socket->write(reply.left(split));
                QTimer::singleShot(40,socket,[socket,reply,split] {
                    socket->write(reply.mid(split));
                    socket->disconnectFromHost();
                });
                return;
            }
            case Normal: {
                const auto chinese = QString::fromUtf8(u8"小橘").toUtf8();
                socket->write(success+"event: delta\r\ndata: "+chinese.left(1));
                QTimer::singleShot(60,socket,[socket,chinese] {
                    socket->write(chinese.mid(1)+"\r\ndata: two\r\n\r\ndata: [DONE]\n\n");
                    socket->disconnectFromHost();
                });
                return;
            }
            case Redirect:
                socket->write("HTTP/1.1 307 Temporary Redirect\r\nLocation: http://127.0.0.1:"+
                              QByteArray::number(endpoint.serverPort())+"/other\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                socket->disconnectFromHost();
                return;
            case Unauthorized: socket->write("HTTP/1.1 401 Unauthorized\r\nContent-Length: 12\r\nConnection: close\r\n\r\nc04a-fixture"); socket->disconnectFromHost(); return;
            case Forbidden: socket->write("HTTP/1.1 403 Forbidden\r\nContent-Length: 12\r\nConnection: close\r\n\r\nc04a-fixture"); socket->disconnectFromHost(); return;
            case RateLimit: socket->write("HTTP/1.1 429 Too Many Requests\r\nContent-Length: 12\r\nConnection: close\r\n\r\nc04a-fixture"); socket->disconnectFromHost(); return;
            case ServerError: socket->write("HTTP/1.1 503 Service Unavailable\r\nContent-Length: 12\r\nConnection: close\r\n\r\nc04a-fixture"); socket->disconnectFromHost(); return;
            case WrongMime:
                socket->write("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n\r\nc04a-fixture");
                socket->disconnectFromHost();
                return;
            case Truncated: socket->write(success+"data: partial\r\n"); socket->disconnectFromHost(); return;
            case Idle: return;
            case Hold: socket->write(success+"data: pending\n\n"); return;
            case Drop: socket->abort(); return;
            }
        });
    });

    QTemporaryDir temp(QDir::current().filePath("sse-XXXXXX"));
    QVERIFY(temp.isValid());
    QFile config(temp.filePath("routes.json"));
    QVERIFY(config.open(QIODevice::WriteOnly));
    const auto str = [](const QString &value) { return JsonValue(value); };
    const auto number = [](int value) { return JsonValue::fromInteger(value); };
    const auto approved = object({
        {"endpoint",str(url)},{"caller",str("client")},{"scope",str("wsA")},{"revision",str("rev1")},
        {"protocol",str("chat-completions")},{"model",str("test-model")},{"credentialEnv",str("")},
        {"fixture",JsonValue(true)},{"openCodeGo",JsonValue(false)},{"maxOutput",number(16)},
        {"timeoutMs",number(5000)},{"idleMs",number(1200)}});
    auto tlsRoute = *approved.object();
    tlsRoute["endpoint"] = str(QStringLiteral("https://127.0.0.1:%1/model").arg(tls.serverPort()));
    tlsRoute["credentialEnv"] = str("MW_MODEL_SECRET_C04A_TLS");
    tlsRoute["fixture"] = JsonValue(false);
    auto chatRoute = *approved.object();
    chatRoute["caller"] = str("model");
    const auto provider = qEnvironmentVariable("MW_TEST_PROVIDER",
        qEnvironmentVariableIsSet("MW_TEST_C04B_GO") ? QStringLiteral("OPENCODE_GO") : QString{});
    const bool go = provider=="OPENCODE_GO";
    const bool online = !provider.isEmpty();
    QString adapter = "mw_model_openai_chat";
    if (online) {
        const QMap<QString,QString> products{{"OPENCODE_GO","opencode.go"},{"DEEPSEEK","deepseek"},
            {"MIMO","xiaomi.mimo"},{"GLM","glm"},{"MINIMAX","minimax"}};
        const auto product = products.value(provider);
        QVERIFY(!product.isEmpty());
        QFile preset(":/miaowu/providers/"+product+".json");
        QVERIFY(preset.open(QIODevice::ReadOnly));
        const auto models = QJsonDocument::fromJson(preset.readAll()).object().value("models").toObject();
        QVERIFY(!models.isEmpty());
        const auto alias = qEnvironmentVariable("MW_TEST_MODEL_ALIAS",models.keys().first());
        const auto model = models.value(alias).toObject();
        QVERIFY(!model.isEmpty());
        const auto modelId = model.value("id").toString();
        qInfo() << product << modelId;
        ModelCatalogClient catalog;
        if (qEnvironmentVariableIsSet("MW_TEST_LIVE_LIST") && !catalog.endpointFor(product).isEmpty()) {
            std::optional<Result<QList<ListedModel>>> listed;
            const auto variable = ("MW_MODEL_SECRET_"+provider).toLatin1();
            const auto request = catalog.refresh(product,true,qgetenv(variable.constData()),
                [&](Result<QList<ListedModel>> result) { listed = std::move(result); });
            QVERIFY(std::holds_alternative<quint64>(request));
            QTRY_VERIFY_WITH_TIMEOUT(listed.has_value(),18000);
            if (const auto *failure = std::get_if<Error>(&*listed))
                QFAIL(qPrintable(failure->message));
            const auto &entries = std::get<QList<ListedModel>>(*listed);
            qInfo() << "account models" << entries.size();
            QVERIFY(std::any_of(entries.begin(),entries.end(),[&](const ListedModel &entry){return entry.id==modelId;}));
        }
        if (model.value("protocol") == "messages")
            adapter = "mw_model_anthropic_messages";
        for (const auto *field : {"endpoint","protocol"})
            chatRoute[field] = str(model.value(field).toString());
        for (const auto *field : {"maxOutput","timeoutMs","idleMs"})
            chatRoute[field] = number(model.value(field).toInt());
        chatRoute["credentialEnv"] = str("MW_MODEL_SECRET_"+provider);
        chatRoute["model"] = str(modelId);
        chatRoute["fixture"] = JsonValue(false);
        chatRoute["openCodeGo"] = JsonValue(go);
    }
    JsonValue::Object adapterConfig{{"connection",str("chat")},{"revision",str("rev1")},{"model",chatRoute.at("model")}};
    if (go)
        adapterConfig.emplace("goSession",str("C04b-"+QString::number(QDateTime::currentMSecsSinceEpoch())));
    QFile adapterFile(temp.filePath("adapter.json"));
    QVERIFY(adapterFile.open(QIODevice::WriteOnly));
    const auto adapterBytes = std::get<QByteArray>(object(std::move(adapterConfig)).toJson());
    QCOMPARE(adapterFile.write(adapterBytes),qint64(adapterBytes.size()));
    adapterFile.close();
    const QStringList adapterArgs{"--config="+adapterFile.fileName(),"--config-sha256="+QString::fromLatin1(
        QCryptographicHash::hash(adapterBytes,QCryptographicHash::Sha256).toHex())};
    const auto route = object({{"approved",approved},{"tls",object(std::move(tlsRoute))},{"chat",object(std::move(chatRoute))}});
    const auto bytes = std::get<QByteArray>(route.toJson());
    QCOMPARE(config.write(bytes),qint64(bytes.size()));
    config.close();
    const auto hash = QCryptographicHash::hash(bytes,QCryptographicHash::Sha256).toHex();
    qInfo().noquote() << "C04a configuration SHA256" << hash;

    SteadyClock clock;
    Supervisor supervisor(clock,qEnvironmentVariable("MW_TEST_GUARD"));
    BusController bus(supervisor,clock);
    BusController::Plan plan;
    plan["sse"].scope="system";
    plan["sse"].provide={"model.sse@1"};
    plan["isolated"]=plan["sse"];
    plan["model"].scope="wsA";
    plan["model"].provide={"model.chat@1"};
    plan["model"].bindings.insert("transport",Binding{"model.sse@1","sse",{},std::nullopt,true});
    plan["client"].bindings.insert("chat",Binding{"model.chat@1","model",{},std::nullopt,true});
    plan["client"].scope="wsA";
    plan["client"].bindings.insert("sse",Binding{"model.sse@1","sse",{},std::nullopt,true});
    plan["other"]=plan["client"];
    plan["foreign"]=plan["client"];
    plan["foreign"].scope="wsB";
    plan["client"].bindings.insert("isolated",Binding{"model.sse@1","isolated",{},std::nullopt,true});
    const QStringList args{"--profiles="+config.fileName(),"--profiles-sha256="+QString::fromLatin1(hash)};
    bus.setDemandProgram("sse",executable("mw_sse_gateway"),args,{"stream"},{"MW_MODEL_SECRET_C04A_TLS",online ? "MW_MODEL_SECRET_"+provider : QStringLiteral("MW_MODEL_SECRET_OPENCODE_GO")});
    bus.setDemandProgram("isolated",executable("mw_sse_gateway"),args,{"stream"});
    Caller first, other, foreign;
    PluginHost primary(first,{{},{"sse","isolated","chat"},{},{}},[](const JsonValue &){return true;},[](int){});
    PluginHost wrongCaller(other,{{},{"sse"},{},{}},[](const JsonValue &){return true;},[](int){});
    PluginHost wrongScope(foreign,{{},{"sse"},{},{}},[](const JsonValue &){return true;},[](int){});
    connect(&bus,&BusController::connectionPrepared,this,[&](const QString &instance,const JsonValue &control) {
        if (instance=="model") QVERIFY(ok(supervisor.send("model",control)));
        if (instance=="client") QVERIFY(ok(primary.acceptControl(control)));
        if (instance=="other") QVERIFY(ok(wrongCaller.acceptControl(control)));
        if (instance=="foreign") QVERIFY(ok(wrongScope.acceptControl(control)));
    });
    QVERIFY(ok(bus.start(qEnvironmentVariable("MW_TEST_BUS"),"sseTest",1,{"stream"},plan,1)));
    QTRY_VERIFY_WITH_TIMEOUT(bus.active(),15000);
    for (const auto &peer : {"client","other","foreign"})
        QVERIFY(ok(bus.admit(peer,peer,{"stream"})));
    QTRY_VERIFY_WITH_TIMEOUT(primary.state()==PluginHost::State::Online &&
                             wrongCaller.state()==PluginHost::State::Online &&
                             wrongScope.state()==PluginHost::State::Online,15000);

    const auto body = object({{"model",str("test-model")},{"stream",JsonValue(true)},
        {"messages",JsonValue(JsonValue::Array{object({{"role",str("user")},{"content",str("fixture")}})})}});
    auto call = [&](Context &ctx,Outcome &out,const JsonValue &payload,QString revision = "rev1",
                    int timeout = 7000,QString connection = "approved",QString alias = "sse") {
        return ctx.call(alias,"request",object({{"connection",str(connection)},{"revision",str(revision)},{"body",payload}}),
            [&out](Result<JsonValue> response) { ++out.terminals; out.value = std::move(response); },timeout,{},
            [&out](quint64,const JsonValue &value) {
                const auto *event = string(value,"event");
                const auto *data = string(value,"data");
                if (event && data)
                    out.chunks << *event+":"+*data;
            });
    };
    const auto expectError = [&](Context &ctx,const JsonValue &payload,ErrorCode code,QString revision = "rev1") {
        Outcome out;
        auto handle=call(ctx,out,payload,std::move(revision));
        QVERIFY(std::holds_alternative<Request>(handle));
        QTRY_VERIFY_WITH_TIMEOUT(out.value.has_value(),15000);
        const auto *error = std::get_if<Error>(&*out.value);
        QVERIFY(error);
        QVERIFY2(error->code == code,qPrintable(QString("%1 expected %2, got %3: %4")
            .arg(int(behavior)).arg(errorCodeName(code)).arg(errorCodeName(error->code)).arg(error->message)));
        QVERIFY(!error->message.contains("c04a-fixture"));
        QCOMPARE(out.terminals,1);
        QVERIFY(out.chunks.isEmpty());
    };
    expectError(*other.context,body,ErrorCode::Denied);
    expectError(*foreign.context,body,ErrorCode::Denied);
    expectError(*first.context,body,ErrorCode::Denied,"rev2");
    auto extra = *body.object();
    extra["authorization"] = str("must never be sent");
    expectError(*first.context,object(std::move(extra)),ErrorCode::Denied);
    QCOMPARE(hits,0);

    Outcome out;
    auto request=call(*first.context,out,body);
    QVERIFY(std::holds_alternative<Request>(request));
    QTRY_VERIFY_WITH_TIMEOUT(out.value.has_value(),15000);
    QVERIFY(std::holds_alternative<JsonValue>(*out.value));
    QCOMPARE(out.terminals,1);
    QCOMPARE(out.chunks,(QStringList{QString::fromUtf8(u8"delta:小橘\ntwo"),"message:[DONE]"}));
    QVERIFY(matched);
    QTRY_COMPARE(closed,1);
    const QList<QPair<Reply,ErrorCode>> errors{
        {Redirect,ErrorCode::Denied},{Unauthorized,ErrorCode::Denied},{Forbidden,ErrorCode::Denied},
        {RateLimit,ErrorCode::Busy},{ServerError,ErrorCode::Unavailable},{WrongMime,ErrorCode::Protocol},
        {Truncated,ErrorCode::Protocol},{Idle,ErrorCode::Timeout},{Drop,ErrorCode::Unavailable}};
    for (const auto &entry : errors) {
        behavior=entry.first;
        const auto expectedHits=hits+1;
        expectError(*first.context,body,entry.second);
        QTRY_COMPARE(closed,expectedHits);
        QCOMPARE(hits,expectedHits);
    }
    Outcome tlsResult;
    auto tlsCall = call(*first.context,tlsResult,body,"rev1",7000,"tls");
    QVERIFY(std::holds_alternative<Request>(tlsCall));
    QTRY_VERIFY_WITH_TIMEOUT(tlsResult.value.has_value(),15000);
    const auto *tlsError = std::get_if<Error>(&*tlsResult.value);
    QVERIFY(tlsError);
    if (QSslSocket::supportsSsl()) {
        QCOMPARE(tlsError->message,QStringLiteral("Model TLS certificate verification failed"));
        QCOMPARE(tlsError->code,ErrorCode::Denied);
        QCOMPARE(tls.connections,1);
    } else {
        QCOMPARE(tlsError->code,ErrorCode::Unsupported);
        QCOMPARE(tls.connections,0);
    }
    QCOMPARE(tls.plaintext,0);
    QVERIFY(tlsResult.chunks.isEmpty());
    qInfo().noquote() << "C04a TLS available" << QSslSocket::supportsSsl()
                      << QSslSocket::sslLibraryVersionString() << tlsError->message;
    Outcome noCredential;
    auto missingSecret=call(*first.context,noCredential,body,"rev1",7000,"tls","isolated");
    QVERIFY(std::holds_alternative<Request>(missingSecret));
    QTRY_VERIFY_WITH_TIMEOUT(noCredential.value.has_value(),15000);
    QVERIFY(std::holds_alternative<Error>(*noCredential.value));
    QCOMPARE(std::get<Error>(*noCredential.value).message,QStringLiteral("Model credential unavailable"));
    QCOMPARE(tls.connections,QSslSocket::supportsSsl() ? 1 : 0);
    qunsetenv("MW_MODEL_SECRET_C04A_TLS");

    behavior=Hold;
    Outcome cancelled;
    auto held=call(*first.context,cancelled,body);
    QVERIFY(std::holds_alternative<Request>(held));
    QTRY_COMPARE(cancelled.chunks.size(),1);
    std::get<Request>(held).cancel();
    QTRY_VERIFY(cancelled.value.has_value());
    QVERIFY(std::holds_alternative<Error>(*cancelled.value));
    QCOMPARE(std::get<Error>(*cancelled.value).code,ErrorCode::Cancelled);
    QTRY_VERIFY(!active);
    QCOMPARE(cancelled.terminals,1);

    bool modelOnline = false;
    connect(&bus,&BusController::online,this,[&](const QString &instance) {
        if (instance == "model") modelOnline = true;
    });
    QVERIFY(ok(supervisor.start("model",Supervisor::Role::Plugin,executable(adapter),adapterArgs)));
    QVERIFY(ok(bus.admit("model","model",{"stream"})));
    QTRY_VERIFY(modelOnline);
    const auto chatMessage = [&](const QString &role,const QString &text) {
        return object({{"role",str(role)},{"text",str(text)}});
    };
    const auto question = chatMessage("user",QString::fromUtf8(u8"我家的猫叫小橘。请只回复名字。"));
    const auto followup = chatMessage("user",QString::fromUtf8(u8"刚才那只猫叫什么？只回复名字。"));
    const auto chatCall = [&](Outcome &answer,JsonValue::Array input) {
        return first.context->call("chat","generate",object({{"turnId",str("turn")},{"messages",JsonValue(std::move(input))}}),
            [&answer](Result<JsonValue> result) { ++answer.terminals; answer.value = std::move(result); },online ? 95000 : 8000,{},
            [&answer](quint64,const JsonValue &part) { if (const auto *text = string(part,"text")) answer.chunks << *text; });
    };
    behavior = Chat;
    QString previous;
    const auto fact = QString::fromUtf8(u8"小橘");
    const int replyWaitMs = online ? 100000 : 10000;
    for (int round=0; round<2; ++round) {
        Outcome answer;
        QElapsedTimer clock;
        clock.start();
        auto handle = chatCall(answer,round ? JsonValue::Array{question,chatMessage("assistant",previous),followup} :
                                            JsonValue::Array{question});
        QVERIFY(std::holds_alternative<Request>(handle));
        QTRY_VERIFY_WITH_TIMEOUT(answer.value.has_value(),replyWaitMs);
        if (const auto *error = std::get_if<Error>(&*answer.value))
            QFAIL(qPrintable(QString::fromLatin1(errorCodeName(error->code))+": "+error->message));
        QCOMPARE(answer.terminals,1);
        const auto *finish = string(std::get<JsonValue>(*answer.value),"finish");
        QVERIFY(finish && *finish == "stop");
        previous = answer.chunks.join("");
        QVERIFY(previous.contains(fact) && !previous.contains("hidden"));
        qInfo() << "C04b" << (online ? provider : "fixture") << "round" << round+1 << "ms" << clock.elapsed();
    }
    if (online) {
        Outcome cancelledChat;
        auto pending = chatCall(cancelledChat, {chatMessage("user", QString::fromUtf8(u8"请列出十种颜色。"))});
        QVERIFY(std::holds_alternative<Request>(pending));
        QTest::qWait(150);
        std::get<Request>(pending).cancel();
        QTRY_VERIFY(cancelledChat.value.has_value());
        QVERIFY(std::holds_alternative<Error>(*cancelledChat.value));
        QCOMPARE(std::get<Error>(*cancelledChat.value).code, ErrorCode::Cancelled);
        QTest::qWait(200);
        QCOMPARE(cancelledChat.terminals, 1);
        qInfo() << provider << "client cancellation verified";
    } else {
        QCOMPARE(histories.size(),2);
        const auto &history = *histories.back().array();
        QCOMPARE(history.size(),size_t(3));
        QCOMPARE(*string(history.at(0),"content"),*string(question,"text"));
        QCOMPARE(*string(history.at(1),"content"),fact);
        QCOMPARE(*string(history.at(2),"content"),*string(followup,"text"));
        QCOMPARE(*string(history.at(0),"role"),QString("user"));
        QCOMPARE(*string(history.at(1),"role"),QString("assistant"));
        QCOMPARE(*string(history.at(2),"role"),QString("user"));
        QVERIFY(matched);
        for (const auto invalid : {ChatMissing,ChatError,ChatLength,ChatNoText,ChatTools,ChatServerTools}) {
            behavior = invalid;
            Outcome answer;
            auto handle = chatCall(answer,{question});
            QVERIFY(std::holds_alternative<Request>(handle));
            QTRY_VERIFY(answer.value.has_value());
            const auto *error = std::get_if<Error>(&*answer.value);
            QVERIFY(error && error->code == ErrorCode::Protocol && !error->message.contains("private-provider-error"));
            QCOMPARE(answer.terminals,1);
            if (invalid == ChatNoText || invalid == ChatTools || invalid == ChatServerTools)
                QVERIFY(answer.chunks.isEmpty());
        }
        behavior = ChatHold;
        Outcome answer;
        auto handle = chatCall(answer,{question});
        QVERIFY(std::holds_alternative<Request>(handle));
        QTRY_COMPARE(answer.chunks.join(""),fact);
        std::get<Request>(handle).cancel();
        QTRY_VERIFY(!active);
        QTRY_COMPARE(answer.terminals,1);
        QCOMPARE(std::get<Error>(*answer.value).code,ErrorCode::Cancelled);
    }
    supervisor.stop("model");
    QTRY_VERIFY(!supervisor.contains("model"));
    behavior = Hold;
    Outcome revoked;
    auto second=call(*first.context,revoked,body);
    QVERIFY(std::holds_alternative<Request>(second));
    QTRY_COMPARE(revoked.chunks.size(),1);
    QVERIFY(ok(bus.revoke("client")));
    QTRY_VERIFY(!active);
    QVERIFY(ok(bus.stop()));
    QTRY_VERIFY_WITH_TIMEOUT(!supervisor.contains("sse") && !supervisor.contains("system.bus"),15000);
    qInfo() << "C04a trusted routes, no redirect or replay, cancellation and revocation verified";
}

#include "sse_protocol_test.inc"
#include "plan_transport_test.inc"

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    ModelTest test;
    return QTest::qExec(&test,argc,argv);
}
#include "test_model.moc"
