#include "plugins/model/stream_contract.h"
#include "sdk/plugin_host.h"
#include <QCoreApplication>
#include <QStringList>
#include <map>
#include <vector>

namespace {
using namespace mw::core;
using namespace mw::sdk;
using mw::model::id;

const QString service="agent.team.worker@1";
const QStringList methods{"answer","delegate","link","send","conversation","saveDraft","reviewDraft","propose"};

class Actor final : public Plugin {
public:
    Actor(QString scope,QString owner):scope_(scope),owner_(owner) {}
    Result<void> activate(Context &ctx) override
    {
        std::vector<Handle> handles;
        for (const auto &method : methods) {
            auto result=ctx.provide(service,method,[this,context=&ctx,method](InvokeContext &invoke,const JsonValue &args,Responder &reply) {
                forward(*context,method,invoke,args,reply);
            });
            if (auto error=std::get_if<Error>(&result))
                return *error;
            handles.push_back(std::get<Handle>(std::move(result)));
        }
        handles_=std::move(handles);
        return std::monostate{};
    }
    void deactivate(StopReason) override {running_.clear();handles_.clear();}
private:
    QString scope_,owner_;
    std::vector<Handle> handles_;
    std::map<QString,Request> running_;

    void forward(Context &context,const QString &method,InvokeContext &invoke,const JsonValue &args,Responder &reply)
    {
        if (invoke.scope!=scope_ || invoke.caller!=owner_) {
            reply.error(ErrorCode::Denied,"Assistant caller is outside its workspace");
            return;
        }
        const auto *identity=mw::model::field(args,"identity");
        const auto *skills=mw::model::field(args,"skills");
        if (!identity || !identity->object() ||
            (method=="answer" && (!mw::model::exact(args,2) || !skills || !skills->array()))) {
            reply.error(ErrorCode::Invalid,"Invalid assistant request");
            return;
        }
        if (invoke.cancelled())
            return;
        auto started=context.call("team",method=="answer" ? QStringLiteral("respond") : method,args,
            [this,reply,request=invoke.id](Result<JsonValue> outcome) {
                running_.erase(request);
                if (const auto *error=std::get_if<Error>(&outcome))
                    reply.error(error->code,error->message);
                else
                    reply.result(std::get<JsonValue>(outcome));
            },invoke.timeoutMs,invoke.id);
        if (auto error=std::get_if<Error>(&started))
            reply.error(error->code,error->message);
        else
            running_.emplace(invoke.id,std::get<Request>(std::move(started)));
    }
};
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args=app.arguments();
    QString scope,owner;
    for (const auto &arg : args.mid(1)) {
        if (arg.startsWith("--workspace=") && scope.isEmpty())
            scope=arg.mid(12);
        else if (arg.startsWith("--owner=") && owner.isEmpty())
            owner=arg.mid(8);
        else
            return 2;
    }
    if (!id(scope) || !id(owner))
        return 2;
    Actor actor(scope,owner);
    return runPlugin(actor,{{service},{"team"},{},{}});
}
