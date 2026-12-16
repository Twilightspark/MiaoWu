#include "kernel/bus_controller.h"
#include "plugins/model/stream_contract.h"
#include "sdk/plugin_host.h"
#include <QCoreApplication>
#include <QCryptographicHash>
#include <QProcess>
#include <QDir>
#include <QFile>
#include <QFileInfo>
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
    void rejectsBadProfiles();
    void realBus();
};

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

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    ModelTest test;
    return QTest::qExec(&test,argc,argv);
}
#include "test_model.moc"
