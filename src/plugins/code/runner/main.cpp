#include "runner.h"
#include "sdk/plugin_host.h"
#include "sdk/entry_arguments.h"
#include <QCoreApplication>
#include <QFile>
#include <QJsonDocument>
#include <QRegularExpression>
#include <QTimer>
#include <cstdio>

namespace {
using namespace mw::core;
using namespace mw::code::runner;
using namespace mw::sdk;
const QString service="code.runner@1";
const QRegularExpression name(R"(\A[A-Za-z][A-Za-z0-9_-]{0,95}\z)");
const QRegularExpression digest(R"(\A[0-9a-f]{64}\z)");
const Error invalid{ErrorCode::Invalid,"Invalid build runner request"};
constexpr int inputLimit=32768;

QByteArray encode(const QJsonObject &value) {return QJsonDocument(value).toJson(QJsonDocument::Compact);}

class Runner final : public Plugin {
public:
    Runner(Settings settings,QString scope,QString writer):settings_(settings),scope_(scope),writer_(writer) {}
    Result<void> activate(Context &ctx) override
    {
        for (const QString method : {"probe","run"}) {
            auto result=ctx.provide(service,method,[this,method](InvokeContext &invoke,const JsonValue &args,Responder &reply){
                if (invoke.caller!=writer_ || invoke.scope!=scope_) {
                    reply.error(ErrorCode::Denied,"Build runner caller or workspace is outside the grant");
                    return;
                }
                if (running_) {
                    reply.error(ErrorCode::Busy,"Build runner already has an active job");
                    return;
                }
                const auto value=args.toJson();
                const auto bytes=std::get_if<QByteArray>(&value);
                if (!args.object() || !bytes || bytes->size()>inputLimit) {
                    reply.error(invalid.code,invalid.message);
                    return;
                }
                running_=true;
                const auto epoch=epoch_;
                const auto params=QJsonDocument::fromJson(*bytes).object();
                // 先退出传输层的读取回调，执行时才能继续接收取消帧。
                QTimer::singleShot(0,&lifetime_,[this,method,params,invoke,reply,epoch] {
                    struct Done { bool &running; ~Done(){running=false;} } done{running_};
                    const auto stopped=[&]{return invoke.cancelled() || epoch_!=epoch;};
                    if (stopped())
                        return;
                    auto resolved=method=="probe" ? inspect(settings_) :
                        run(settings_,params,invoke.timeoutMs,stopped);
                    if (stopped())
                        return;
                    if (const auto *failure=std::get_if<Error>(&resolved)) {
                        reply.error(failure->code,failure->message);
                        return;
                    }
                    const auto converted=JsonValue::parse(encode(std::get<QJsonObject>(resolved)));
                    if (const auto *value=std::get_if<JsonValue>(&converted))
                        reply.result(*value);
                    else
                        reply.error(ErrorCode::Unavailable,"Build report could not be returned");
                });
            });
            if (const auto *failure=std::get_if<Error>(&result))
                return *failure;
            handlers_.push_back(std::get<Handle>(std::move(result)));
        }
        return std::monostate{};
    }
    void deactivate(StopReason) override { ++epoch_;handlers_.clear(); }
private:
    Settings settings_;
    QString scope_,writer_;
    quint64 epoch_=0;
    bool running_=false;
    QObject lifetime_;
    std::vector<Handle> handlers_;
};

int output(const Result<QJsonObject> &result)
{
    if (const auto *failure=std::get_if<Error>(&result)) {
        std::fprintf(stderr,"%s\n",errorCodeName(failure->code));
        return 3;
    }
    const auto data=encode(std::get<QJsonObject>(result));
    return std::fwrite(data.constData(),1,size_t(data.size()),stdout)==size_t(data.size()) ? 0 : 1;
}
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args=mw::sdk::serviceArguments(app.arguments(),{"copies","output","config","digest","workspace","coordinator"});
#ifndef Q_OS_LINUX
    if (args.size()==2 && args[1]=="probe")
        return output(inspect({}));
#endif
    if (args.size()<6 || !digest.match(args[5]).hasMatch())
        return 2;
    const Settings settings{args[4],args[5],args[2],args[3]};
    if (args.size()==6 && args[1]=="probe")
        return output(inspect(settings));
    if (args.size()==8 && args[1]=="serve" && name.match(args[6]).hasMatch() && name.match(args[7]).hasMatch()) {
        Runner plugin(settings,args[6],args[7]);
        return runPlugin(plugin,{{service},{},{},{}});
    }
    if (args[1]!="run" || args.size()!=6)
        return 2;
    QFile stdinFile;
    if (!stdinFile.open(stdin,QIODevice::ReadOnly))
        return 2;
    const auto raw=stdinFile.read(inputLimit+1);
    const auto json=QJsonDocument::fromJson(raw);
    const auto fields=json.object();
    const auto time=fields["timeoutMs"].toInt(-1);
    if (raw.size()>inputLimit || fields.size()!=2 || time<100 || time>120000 || !fields["request"].isObject())
        return 2;
    return output(run(settings,fields["request"].toObject(),time,[]{return false;}));
}
