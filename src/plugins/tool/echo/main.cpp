#include "plugins/model/stream_contract.h"
#include "sdk/plugin_host.h"
#include <QCoreApplication>

namespace {
using namespace mw::core;
using namespace mw::model;
using namespace mw::sdk;

class Echo final : public Plugin {
public:
    explicit Echo(QString workspace) : workspace_(std::move(workspace)) {}

    Result<void> activate(Context &context) override
    {
        auto run=context.provide("tool.echo@1","run",[this](InvokeContext &invoke,const JsonValue &args,Responder &reply) {
            if (invoke.scope!=workspace_) {
                reply.error(ErrorCode::Denied,"Echo belongs to another workspace");
                return;
            }
            const auto *idValue=string(args,"operationId"), *text=string(args,"text");
            if (!exact(args,2) || !idValue || !id(*idValue) || !text || text->toUtf8().size()>4096) {
                reply.error(ErrorCode::Invalid,"Invalid echo parameters");
                return;
            }
            reply.result(JsonValue(JsonValue::Object{{"text",JsonValue(*text)}}));
        });
        if (auto *error=std::get_if<Error>(&run))
            return *error;
        handle_=std::get<Handle>(std::move(run));
        return std::monostate{};
    }
    void deactivate(StopReason) override { handle_.reset(); }

private:
    QString workspace_;
    Handle handle_;
};
}
int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args=app.arguments();
    if (args.size()!=2 || !args.at(1).startsWith("--workspace=") || !id(args.at(1).mid(12)))
        return 2;
    Echo echo(args.at(1).mid(12));
    return runPlugin(echo,{{"tool.echo@1"},{},{},{}});
}
