#include "kernel/bus_controller.h"
#include "sdk/plugin_host.h"
#include "protocol/frame_encoder.h"
#include "protocol/frame_decoder.h"
#include <QCoreApplication>
#include <QLocalSocket>
#include <QElapsedTimer>
#include <QEventLoop>
#include <QThread>
#include <algorithm>
#include <cstdio>
#include <stdexcept>

using namespace mw::core;
using namespace mw::kernel;
using namespace mw::sdk;
using namespace mw::protocol;
namespace {
void check(bool pass,const char *why) { if (!pass) throw std::runtime_error(why); }
template<class T> T take(Result<T> r) {
    if (auto *e=std::get_if<Error>(&r)) throw std::runtime_error(e->message.toStdString());
    return std::get<T>(std::move(r));
}
class Echo final : public Plugin {
    Handle h;
public:
    Result<void> activate(Context &ctx) override {
        h=take<Handle>(ctx.provide("demo.echo@1","echo",[](InvokeContext &,const JsonValue &v,Responder &r){r.result(v);}));
        return std::monostate{};
    }
    void deactivate(StopReason) override { h.reset(); }
};
class Caller final : public Plugin {
public:
    Context *ctx=nullptr;
    Result<void> activate(Context &c) override {ctx=&c;return std::monostate{};}
    void deactivate(StopReason) override {ctx=nullptr;}
};
template<class F> void until(F done) {
    QElapsedTimer t;t.start();
    while(!done()) {
        check(t.elapsed()<15000,"event deadline");
        QCoreApplication::processEvents(QEventLoop::AllEvents,2);
        if(!done()) QThread::msleep(1);
    }
}
template<class F> void sample(const char *kind,int idle,int bytes,F operation) {
    QList<qint64> times;
    for(int i=-100;i<1000;++i) {
        QElapsedTimer t;t.start();
        operation(t);
        auto ns=t.nsecsElapsed();
        if(i>=0) times.append(ns);
    }
    std::printf("%s %d %d",kind,idle,bytes);
    for(auto ns:times) std::printf(" %lld",static_cast<long long>(ns));
    std::puts("");std::fflush(stdout);
}
void run(const QString &program) {
    for(int n:{1024,65536}) {
        auto obj=take<JsonValue>(JsonValue::parse(R"({"v":2,"t":"call","alias":"echo","method":"echo","id":"r","timeoutMs":30000,"params":{}})"));
        auto body=*obj.object();
        body["params"]=JsonValue(JsonValue::Object{{"text",JsonValue(QString(n,'x'))}});
        obj=JsonValue(body);
        sample("local",0,n,[&](QElapsedTimer &){
            for(int k=0;k<2;++k) {
                FrameDecoder decoder(Direction::PluginToBus);
                auto bytes=take<QByteArray>(FrameEncoder::encode(obj,Direction::PluginToBus));
                take<std::monostate>(decoder.feed(bytes,[&](const JsonValue &v){
                    check(*v.object()->at("params").object()->at("text").string()==*obj.object()->at("params").object()->at("text").string(),"decode");
                }));
            }
        });
    }
    SteadyClock clock;
    Supervisor supervisor(clock,qEnvironmentVariable("MW_TEST_GUARD"));
    BusController bus(supervisor,clock);
    BusController::Plan plan;
    auto &client=plan["client"];
    client.scope="wsA";client.publish={"demo.event"};client.subscribe={"system.offline"};
    Limits limits{{},{},{"system.offline"},{"demo.event"}};
    for(int i=0;i<=31;++i) {
        auto slot=i==31 ? QString("slow") : "echo"+QString::number(i);
        plan[slot].scope="wsA";plan[slot].provide={"demo.echo@1"};
        client.bindings.insert(slot,Binding{"demo.echo@1",slot,{},std::nullopt,true});
        limits.call.insert(slot);
        if(i!=31) bus.setDemandProgram(slot,QCoreApplication::applicationFilePath(),{"--echo"},{});
    }
    plan["slow"].subscribe={"demo.event"};
    Caller caller;
    PluginHost host(caller,limits,[](const JsonValue &){return true;},[](int){});
    JsonValue slow;
    QObject::connect(&bus,&BusController::connectionPrepared,&host,[&](QString id,const JsonValue &msg){
        if(id=="caller") host.acceptControl(msg);
        else if(id=="blocked") slow=msg;
    });
    take<std::monostate>(bus.start(program,"budget",1,{"events"},plan,1));
    until([&]{return bus.active();});
    take<std::monostate>(bus.admit("caller","client",{"events"}));
    until([&]{return host.state()==PluginHost::State::Online;});
    auto &ctx=*caller.ctx;
    auto send=[&](QString alias,const JsonValue &payload) {
        QEventLoop loop;
        bool good=false;
        auto done=[&](Result<JsonValue> r){
            auto *v=std::get_if<JsonValue>(&r);
            good=v && (alias.isEmpty() || (v->object() && *v->object()->at("text").string()==*payload.string()));
            loop.quit();
        };
        JsonValue data(JsonValue::Object{{"text",payload}});
        auto req=take<Request>(alias.isEmpty()?ctx.publish("demo.event",data,done):ctx.call(alias,"echo",data,done));
        loop.exec();
        check(good,"RPC failed");
    };
    int count=0;
    for(int idle:{1,10,30}) {
        while(count<=idle) send("echo"+QString::number(count++),JsonValue(QString("start")));
        for(int n:{1024,65536}) {
            JsonValue payload(QString(n,'x'));
            sample("ipc",idle,n,[&](QElapsedTimer &){send("echo0",payload);});
        }
    }
    int lost=0;
    auto sub=take<Handle>(ctx.subscribe("system.offline",[&](const JsonValue &v){
        if(*v.object()->at("data").object()->at("instance").string()=="blocked") ++lost;
    }));
    take<std::monostate>(bus.admit("blocked","slow",{"events"}));
    until([&]{return slow.object()!=nullptr;});
    QLocalSocket socket;
    socket.connectToServer(bus.endpoint());
    check(socket.waitForConnected(3000),"slow connect");
    auto fields=*slow.object();
    fields.erase("slot");fields.erase("endpoint");fields["t"]=JsonValue(QString("hello"));
    auto write=[&](JsonValue v){auto b=take<QByteArray>(FrameEncoder::encode(v,Direction::PluginToBus));check(socket.write(b)==b.size(),"slow send");};
    write(JsonValue(fields));
    write(take<JsonValue>(JsonValue::parse(R"({"v":2,"t":"ready","services":["demo.echo@1"]})")));
    write(take<JsonValue>(JsonValue::parse(R"({"v":2,"t":"sub","topic":"demo.event","id":"s1"})")));
    QByteArray response;
    until([&]{response+=socket.readAll();return response.contains("\"result\"");});
    socket.setReadBufferSize(1);
    JsonValue health(QString(1024,'x')),flood(QString(65536,'z'));
    int sent=0,round=-100;
    sample("pressure",30,1024,[&](QElapsedTimer &timer){
        if(round++>=0 && !lost && sent<512) {send({},flood);++sent;}
        timer.restart();
        send("echo0",health);
    });
    check(lost==1 && sent>=63,"slow consumer not isolated");
    send("echo0",health);
    std::printf("isolated %d %d\n",lost,sent);
}
}
int main(int argc,char **argv) {
    QCoreApplication app(argc,argv);
    if(app.arguments().value(1)=="--echo") { Echo echo;return runPlugin(echo,{{"demo.echo@1"},{},{}}); }
    try {run(app.arguments().at(1));return 0;}
    catch(const std::exception &e){std::fprintf(stderr,"%s\n",e.what());return 1;}
}
