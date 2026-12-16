#include "plugins/system/bus/bus_host.h"

#include "platform/random_token.h"
#include "protocol/frame_decoder.h"
#include "protocol/frame_encoder.h"

#include <QCoreApplication>
#include <QTimer>
#include <algorithm>
#include <cstdio>
#include <limits>

namespace mw::bus {
using namespace core;
using namespace protocol;
namespace {
constexpr int controlBudget = 4 * 1024 * 1024;
constexpr int handshakeMs = 5000;

const JsonValue &field(const JsonValue &value, const QString &name) { return value.object()->at(name); }
QString text(const JsonValue &value, const QString &name) { return *field(value, name).string(); }

JsonValue message(const QString &type, JsonValue::Object fields)
{
    fields.emplace(QStringLiteral("v"), JsonValue::fromInteger(2));
    fields.emplace(QStringLiteral("t"), JsonValue(type));
    return JsonValue(std::move(fields));
}
} // namespace

struct BusHost::Session {
    FrameDecoder decoder{Direction::PluginToBus};
    QString instance;
    QTimer *timer = nullptr;
    QSet<QString> callIds;
    bool ready = false;
    bool closed = false;
};

BusHost::BusHost(const Clock &clock) : clock_(clock), router_(clock)
{
    auto *tick = new QTimer(this);
    connect(tick, &QTimer::timeout, this, [this] { purge(); });
    tick->start(20);
    auto &server = endpoint_.server();
    connect(&server, &QLocalServer::newConnection, this, [this] { accept(); });
}

bool BusHost::report(const JsonValue &note)
{
    const auto result = FrameEncoder::encode(note, Direction::BusToKernel);
    const auto *bytes = std::get_if<QByteArray>(&result);
    return bytes && std::fwrite(bytes->constData(), 1, bytes->size(), stdout) == std::size_t(bytes->size())
        && std::fflush(stdout) == 0;
}

bool BusHost::control(const JsonValue &request)
{
    const auto type = text(request, "t");
    if (type == QStringLiteral("ping"))
        return report(message("pong", {{"id",field(request,"id")}}));
    if (type == QStringLiteral("stop")) {
        QCoreApplication::exit(0);
        return true;
    }
    if (type == QStringLiteral("boot")) {
        const auto boot = router_.boot(request);
        if (std::holds_alternative<Error>(boot))
            return false;
        const auto listen = endpoint_.listen(text(request,"endpoint"));
        return std::holds_alternative<QString>(listen) &&
               report(message("listening", {{"epoch",field(request,"epoch")}}));
    }
    if (type == QStringLiteral("catalog")) {
        const auto swap = request.object()->find("swap");
        if (swap != request.object()->end() && retirement_)
            return false;
        const auto result = router_.install(request);
        const auto *change = std::get_if<CatalogChange>(&result);
        if (!change)
            return false;
        for (const auto &instance : change->closed)
            close(instance);
        for (const auto &instance : change->bindingsChanged) {
            subscribers_.retain(instance,router_.route(instance).subscribe);
            if (auto *socket = connections_.value(instance))
                bindings(*socket, instance);
        }
        retirement_.reset();
        if (swap != request.object()->end()) {
            const auto &spec = swap->second;
            retirement_ = Retirement{text(spec,"from"),text(spec,"to"),
                QStringLiteral("swap-")+text(request,"revision"),
                clock_.now()+std::chrono::milliseconds(*field(spec,"timeoutMs").boundedInteger(1,300000))};
            if (!report(message("synced",{{"revision",field(request,"revision")}})))
                return false;
            purge();
            return true;
        }
        purge();
        return report(message("synced", {{"revision",field(request,"revision")}}));
    }
    if (type == QStringLiteral("activate"))
        return router_.activate(text(request,"epoch")) && report(message("active", {{"epoch",field(request,"epoch")}}));
    if (type == QStringLiteral("admit"))
        return std::holds_alternative<std::monostate>(router_.admit(request)) &&
               report(message("admitted", {{"instance",field(request,"instance")}}));
    if (type == QStringLiteral("revoke")) {
        const auto instance = text(request,"instance");
        router_.revoke(instance);
        close(instance);
        return report(message("revoked", {{"instance",field(request,"instance")}}));
    }
    if (type == "awake" || type == "wakeError") {
        const auto id = text(request,"id");
        const auto slot = wakes_.key(id);
        if (slot.isEmpty())
            return false;
        if (type == "awake" && router_.provider(slot) != text(request,"instance")) {
            // 就绪应答与连接断开可能交错。
            for (const auto &key : QStringList(order_))
                if (calls_.contains(key) && calls_[key].target == slot && calls_[key].provider.isEmpty())
                    finish(key,"UNAVAILABLE");
        } else {
            for (const auto &key : QStringList(order_))
                if (calls_.contains(key) && calls_[key].target == slot && calls_[key].provider.isEmpty()) {
                    if (type == "awake")
                        dispatch(key);
                    else
                        finish(key,text(request,"code"));
                }
        }
        wakes_.remove(slot);
        return true;
    }
    if (type == "drain") {
        if (!drain_.isEmpty())
            return false;
        drain_ = text(request,"id");
        drainDeadline_ = clock_.now() + std::chrono::milliseconds(
            *field(request,"timeoutMs").boundedInteger(1,300000));
        purge();
        return true;
    }
    return false;
}

void BusHost::accept()
{
    while (auto *socket = endpoint_.server().nextPendingConnection()) {
        const auto session = std::make_shared<Session>();
        socket->setReadBufferSize(controlBudget);
        session->timer = new QTimer(socket);
        session->timer->setSingleShot(true);
        connect(session->timer, &QTimer::timeout, socket, [socket] { socket->abort(); });
        connect(socket, &QLocalSocket::disconnected, socket, [this, socket, session] {
            session->closed = true;
            if (!session->instance.isEmpty() && connections_.value(session->instance) == socket) {
                connections_.remove(session->instance);
                router_.revoke(session->instance);
                lost(session->instance);
            }
            socket->deleteLater();
        });
        connect(socket, &QLocalSocket::readyRead, socket, [this, socket, session] { read(*socket, session); });
        session->timer->start(handshakeMs);
        if (socket->bytesAvailable())
            read(*socket, session);
    }
}

bool BusHost::frame(QLocalSocket &socket, const JsonValue &value)
{
    const auto result = FrameEncoder::encode(value, Direction::BusToPlugin);
    const auto *bytes = std::get_if<QByteArray>(&result);
    if (!bytes || socket.bytesToWrite() + bytes->size() > controlBudget ||
        socket.write(*bytes) != bytes->size()) {
        socket.abort();
        return false;
    }
    return true;
}

bool BusHost::bindings(QLocalSocket &socket, const QString &instance)
{
    JsonValue::Array available;
    for (const auto &name : router_.available(instance))
        available.emplace_back(name);
    return frame(socket, message("bindings", {{"revision",JsonValue(QString::number(router_.revision()))},
                                              {"available",JsonValue(std::move(available))}}));
}

void BusHost::read(QLocalSocket &socket, const std::shared_ptr<Session> &session)
{
    while (!session->closed && socket.bytesAvailable()) {
        const auto bytes = socket.read(16384);
        if (bytes.isEmpty())
            break;
        const auto result = session->decoder.feed(bytes, [this, &socket, &session](const JsonValue &value) {
            if (!session->closed)
                receive(socket, *session, value);
        });
        if (std::holds_alternative<Error>(result))
            socket.abort();
    }
}

void BusHost::receive(QLocalSocket &socket, Session &session, const JsonValue &request)
{
    if (session.instance.isEmpty()) {
        const auto result = router_.authenticate(request);
        const auto *instance = std::get_if<QString>(&result);
        if (!instance) {
            socket.abort();
            return;
        }
        session.instance = *instance;
        connections_.insert(*instance, &socket);
        QSet<QString> features;
        for (const auto &feature : *field(request,"features").array())
            features.insert(*feature.string());
        connectionFeatures_.insert(*instance,features);
        const auto connection = platform::randomToken();
        const auto *token = std::get_if<QString>(&connection);
        if (!token) {
            socket.abort();
            return;
        }
        session.timer->start(handshakeMs);
        frame(socket, message("welcome", {{"connection",JsonValue(QStringLiteral("conn-") + *token)},
                                         {"features",field(request,"features")}}));
        return;
    }
    if (session.ready) {
        rpc(socket,session,request);
        return;
    }
    if (!std::holds_alternative<std::monostate>(router_.ready(session.instance, request))) {
        socket.abort();
        return;
    }
    session.ready = true;
    readySlots_.insert(session.instance,router_.slot(session.instance));
    session.timer->stop();
    const JsonValue instance(session.instance);
    if (bindings(socket, session.instance) && frame(socket, message("readyAck", {{"instance",instance}})) &&
        !report(message("online", {{"instance",instance}})))
        QCoreApplication::exit(2);
}

void BusHost::close(const QString &instance)
{
    if (auto *socket = connections_.take(instance)) {
        lost(instance);
        socket->abort();
    }
}
void BusHost::send(const QString &instance, const JsonValue &value)
{
    if (auto *socket = connections_.value(instance))
        frame(*socket,value);
}

void BusHost::finish(QString key, QString code, const JsonValue *reply)
{
    if (!calls_.contains(key))
        return;
    const auto call = calls_.take(key);
    order_.removeOne(key);
    for (const auto &child : calls_.keys())
        if (calls_.contains(child) && calls_[child].parent == key)
            finish(child,"CANCELLED");
    if (!call.provider.isEmpty() && (code == "TIMEOUT" || code == "CANCELLED" || code == "DENIED" || code == "UNSUPPORTED"))
        send(call.provider,message("cancel",{{"id",JsonValue(key)}}));
    if (reply) {
        auto fields = *reply->object();
        fields.at("id") = JsonValue(call.id);
        send(call.caller,JsonValue(std::move(fields)));
    } else {
        send(call.caller,message("error",{{"id",JsonValue(call.id)},{"code",JsonValue(code)},
            {"message",JsonValue(code)}}));
    }
}

void BusHost::lost(const QString &instance)
{
    subscribers_.retain(instance);
    connectionFeatures_.remove(instance);
    const auto slot = readySlots_.take(instance);
    if (!slot.isEmpty()) {
        const auto event = message("event",{{"topic",JsonValue(QStringLiteral("system.offline"))},
            {"source",JsonValue(QStringLiteral("kernel"))},
            {"data",JsonValue(JsonValue::Object{{"instance",JsonValue(instance)}})}});
        for (const auto &recipient : subscribers_.recipients("system.offline")) {
            const auto route = router_.route(recipient);
            if (!route.subscribe.contains("system.offline"))
                continue;
            for (const auto &binding : route.bind)
                if (binding.target == slot) {
                    send(recipient,event);
                    break;
                }
        }
    }
    for (const auto &key : calls_.keys()) {
        const auto call = calls_.value(key);
        if (call.caller == instance)
            finish(key,"CANCELLED");
        else if (call.provider == instance)
            finish(key,"UNKNOWN_OUTCOME");
    }
}

void BusHost::purge()
{
    for (const auto &key : QStringList(order_)) {
        const auto it = calls_.constFind(key);
        if (it == calls_.cend())
            continue;
        const auto route = router_.route(it->caller);
        const auto bind = route.bind.value(it->alias);
        const bool retiring = retirement_ && !it->provider.isEmpty() &&
            it->target == retirement_->from && bind.target == retirement_->to;
        if (bind.service != it->service || (bind.target != it->target && !retiring))
            finish(key,"DENIED");
        else if (retiring && clock_.now() >= retirement_->deadline)
            finish(key,"TIMEOUT");
        else if (clock_.now() >= it->deadline || (!drain_.isEmpty() && clock_.now() >= drainDeadline_))
            finish(key,"TIMEOUT");
    }
    if (retirement_ && !retirement_->notified &&
        std::none_of(calls_.cbegin(),calls_.cend(),[this](const Call &call) { return call.target == retirement_->from; })) {
        retirement_->notified = true;
        if (!report(message("drained",{{"id",JsonValue(retirement_->id)}})))
            QCoreApplication::exit(2);
    }
    if (!drain_.isEmpty() && !drained_ && calls_.isEmpty()) {
        drained_ = true;
        if (!report(message("drained",{{"id",JsonValue(drain_)}})))
            QCoreApplication::exit(2);
    }
}

void BusHost::dispatch(const QString &key)
{
    purge();
    auto it = calls_.find(key);
    if (it == calls_.end())
        return;
    const auto provider = router_.provider(it->target);
    if (provider.isEmpty() || !connections_.contains(provider)) {
        finish(key,"UNAVAILABLE");
        return;
    }
    int incoming = 0;
    for (const auto &call : calls_)
        incoming += call.provider == provider;
    if (incoming >= 64) {
        finish(key,"BUSY");
        return;
    }
    const auto left = std::chrono::ceil<std::chrono::milliseconds>(it->deadline-clock_.now()).count();
    const auto scope = router_.route(it->caller).scope;
    const auto invoke = message("invoke",{{"id",JsonValue(key)},{"caller",JsonValue(it->caller)},
        {"scope",JsonValue(scope)},{"service",JsonValue(it->service)},{"method",field(it->request,"method")},
        {"params",field(it->request,"params")},{"timeoutMs",JsonValue::fromInteger(qMax<qint64>(1,left))}});
    const auto bytes = FrameEncoder::encode(invoke,Direction::BusToPlugin);
    if (std::holds_alternative<Error>(bytes)) {
        finish(key,"INVALID");
        return;
    }
    it->provider = provider;
    it->request = JsonValue{};
    it->queuedBytes = 0;
    send(provider,invoke);
}

void BusHost::rpc(QLocalSocket &socket, Session &session, const JsonValue &request)
{
    const auto type = text(request,"t");
    const bool event = type == "sub" || type == "unsub" || type == "publish";
    if (!event && type != "call" && type != "cancel" && type != "result" && type != "error" && type != "chunk") {
        socket.abort();
        return;
    }
    const auto id = text(request,"id");
    purge();
    if (session.closed)
        return;
    if (type == "result" || type == "error" || type == "chunk") {
        if (!calls_.contains(id))
            return;
        if (calls_[id].provider != session.instance) {
            socket.abort();
            return;
        }
        if (type == "chunk") {
            auto &call = calls_[id];
            if (!connectionFeatures_.value(session.instance).contains("stream") ||
                !connectionFeatures_.value(call.caller).contains("stream")) {
                finish(id,"UNSUPPORTED");
                return;
            }
            const auto sequence = text(request,"seq");
            if (call.streamExhausted || sequence != QString::number(call.nextChunk)) {
                socket.abort();
                return;
            }
            call.streamExhausted = call.nextChunk == std::numeric_limits<quint64>::max();
            if (!call.streamExhausted)
                ++call.nextChunk;
            send(call.caller,message("chunk",{{"id",JsonValue(call.id)},{"seq",JsonValue(sequence)},
                {"data",field(request,"data")}}));
            return;
        }
        finish(id,{},&request);
        return;
    }
    int outgoing = 0;
    int pendingBytes = 0;
    for (auto it = calls_.cbegin(); it != calls_.cend(); ++it)
        if (it->caller == session.instance) {
            ++outgoing;
            pendingBytes += it->queuedBytes;
            if (type == "cancel" && it->id == id) {
                finish(it.key(),"CANCELLED");
                return;
            }
        }
    if (type == "cancel")
        return;
    if (session.callIds.contains(id)) {
        socket.abort();
        return;
    }
    session.callIds.insert(id);
    const auto reject = [&](const QString &code) {
        send(session.instance,message("error",{{"id",JsonValue(id)},{"code",JsonValue(code)},
            {"message",JsonValue(code)}}));
    };
    if (((type != "sub" && type != "unsub") && !router_.active()) || !drain_.isEmpty()) {
        reject("UNAVAILABLE");
        return;
    }
    if (event) {
        eventOperation(session,type,request);
        return;
    }
    const auto alias = text(request,"alias");
    const auto bind = router_.route(session.instance).bind.value(alias);
    if (bind.target.isEmpty()) {
        reject("DENIED");
        return;
    }
    if (outgoing >= 64) {
        reject("BUSY");
        return;
    }
    auto deadline = clock_.now() + std::chrono::milliseconds(*field(request,"timeoutMs").boundedInteger(1,300000));
    QString parent;
    int depth = 1;
    if (request.object()->count("parent")) {
        parent = text(request,"parent");
        const auto upstream = calls_.constFind(parent);
        if (upstream == calls_.cend() || upstream->provider != session.instance || upstream->depth >= 8) {
            reject("DENIED");
            return;
        }
        deadline = qMin(deadline,upstream->deadline);
        depth = upstream->depth + 1;
    }
    const bool cold = wakes_.contains(bind.target) || router_.provider(bind.target).isEmpty();
    int bytes = 0;
    if (cold) {
        const auto encoded = request.toJson();
        if (const auto *body = std::get_if<QByteArray>(&encoded))
            bytes = body->size() + 4;
        else {
            reject("INVALID");
            return;
        }
        int queued = 0;
        for (const auto &call : calls_)
            queued += call.target == bind.target && call.provider.isEmpty();
        if (queued >= 32 || pendingBytes + bytes + socket.bytesAvailable() > controlBudget) {
            reject("BUSY");
            return;
        }
    }
    const auto key = QStringLiteral("rpc-") + QString::number(++serial_);
    calls_.insert(key,{session.instance,id,alias,bind.target,bind.service,{},parent,request,deadline,depth,bytes});
    order_.append(key);
    if (!cold)
        dispatch(key);
    else if (!wakes_.contains(bind.target)) {
        wakes_.insert(bind.target,key);
        if (!report(message("wake",{{"id",JsonValue(key)},{"slot",JsonValue(bind.target)}})))
            QCoreApplication::exit(2);
    }
}
void BusHost::eventOperation(Session &session, const QString &type, const JsonValue &request)
{
    const auto id = field(request,"id");
    const auto topic = text(request,"topic");
    const auto route = router_.route(session.instance);
    const bool permitted = type == "publish"
        ? !topic.startsWith("system.") && route.publish.contains(topic)
        : route.subscribe.contains(topic);
    QString failure;
    if (!connectionFeatures_.value(session.instance).contains("events"))
        failure = "UNSUPPORTED";
    else if (!permitted)
        failure = "DENIED";
    if (!failure.isEmpty()) {
        send(session.instance,message("error",{{"id",id},{"code",JsonValue(failure)},{"message",JsonValue(failure)}}));
        return;
    }
    if (type == "publish") {
        const auto event = message("event",{{"topic",JsonValue(topic)},{"source",JsonValue(session.instance)},
            {"data",field(request,"data")}});
        if (std::holds_alternative<Error>(FrameEncoder::encode(event,Direction::BusToPlugin))) {
            send(session.instance,message("error",{{"id",id},{"code",JsonValue(QStringLiteral("INVALID"))},
                {"message",JsonValue(QStringLiteral("Event exceeds frame budget"))}}));
            return;
        }
        for (const auto &recipient : subscribers_.recipients(topic)) {
            const auto target = router_.route(recipient);
            if (target.scope == route.scope && target.subscribe.contains(topic))
                send(recipient,event);
        }
    } else {
        subscribers_.set(session.instance,topic,type == "sub");
    }
    send(session.instance,message("result",{{"id",id},{"data",JsonValue(JsonValue::Object{})}}));
}
} // namespace mw::bus
