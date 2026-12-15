#include "sdk/plugin_host.h"

#include <QCoreApplication>

namespace {
using namespace mw::core;
using namespace mw::sdk;
class Echo final : public Plugin {
public:
    Result<void> activate(Context &context) override
    {
        auto result = context.provide("demo.echo@1","echo",[](InvokeContext &,const JsonValue &args,Responder &reply) {
            const auto *object = args.object();
            if (object && object->size() == 1) {
                const auto it = object->find("text");
                if (it != object->end() && it->second.string() && it->second.string()->toUtf8().size() <= 4096) {
                    reply.result(args);
                    return;
                }
            }
            reply.error(ErrorCode::Invalid,QStringLiteral("Expected a text field of at most 4096 UTF-8 bytes"));
        });
        if (auto *error = std::get_if<Error>(&result))
            return *error;
        echo_ = std::get<Handle>(std::move(result));
        return std::monostate{};
    }
    void deactivate(StopReason) override { echo_.reset(); }
private:
    Handle echo_;
};
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    Echo plugin;
    return mw::sdk::runPlugin(plugin,{{"demo.echo@1"},{},{}});
}
