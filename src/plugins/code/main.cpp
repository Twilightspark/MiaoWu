#include "workspace.h"
#include "sdk/plugin_host.h"
#include "sdk/entry_arguments.h"
#include <QCoreApplication>
#include <QJsonDocument>
#include <QRegularExpression>
#include <QFile>
#include <cstdio>

namespace {
using namespace mw::core;
using namespace mw::code;
using namespace mw::sdk;
const QRegularExpression projectId(R"(\Ap-[0-9a-f]{32}\z)");
const QRegularExpression slot(R"(\A[A-Za-z][A-Za-z0-9_-]{0,95}\z)");
const QString sourceService="code.source@1",patchService="code.patch@1";
const QStringList sourceMethods{"search","status","describe"}, patchMethods{"preview","copy"};
constexpr int maxInput=128*1024;

QByteArray encode(const QJsonObject &fields) {return QJsonDocument(fields).toJson(QJsonDocument::Compact);}

class PluginEntry final : public Plugin {
public:
    PluginEntry(Workspace workspace,QString scope,QString reader,QString writer)
        :workspace_(workspace),scope_(scope),reader_(reader),writer_(writer) {}

    Result<void> activate(Context &context) override
    {
        for (const auto &method : sourceMethods+patchMethods) {
            const bool read=sourceMethods.contains(method);
            auto result=context.provide(read ? sourceService : patchService,method,
                [this,method,read](InvokeContext &invoke,const JsonValue &args,Responder &response){
                    if (invoke.scope!=scope_ || invoke.caller!=(read ? reader_ : writer_)) {
                        response.error(ErrorCode::Denied,"Code caller or workspace is outside its grant");
                        return;
                    }
                    if (invoke.cancelled())
                        return;
                    const auto encoded=args.toJson();
                    const auto *bytes=std::get_if<QByteArray>(&encoded);
                    if (!args.object() || !bytes || bytes->size()>maxInput) {
                        response.error(ErrorCode::Invalid,"Invalid code request");
                        return;
                    }
                    const auto result=workspace_.run(method,QJsonDocument::fromJson(*bytes).object());
                    if (auto failure=std::get_if<Error>(&result)) {
                        response.error(failure->code,failure->message);
                        return;
                    }
                    auto converted=JsonValue::parse(encode(std::get<QJsonObject>(result)));
                    if (const auto *value=std::get_if<JsonValue>(&converted))
                        response.result(*value);
                    else
                        response.error(ErrorCode::Unavailable,"Cannot encode code response");
                });
            if (const auto failure=std::get_if<Error>(&result))
                return *failure;
            handlers_.push_back(std::get<Handle>(std::move(result)));
        }
        return std::monostate{};
    }

    void deactivate(StopReason) override {handlers_.clear();}

private:
    Workspace workspace_;
    QString scope_,reader_,writer_;
    std::vector<Handle> handlers_;
};
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args=mw::sdk::serviceArguments(app.arguments(),{"state","project","copies","workspace","reader","writer"},{"git"});
    if (args.size()<5 || !validDirectory(args[2]) || !projectId.match(args[3]).hasMatch() || !validDirectory(args[4]))
        return 2;
    Workspace workspace{args[2],args[3],args[4],{}};
    const auto command=args[1];
    if (command=="serve" && (args.size()==8 || args.size()==9) && slot.match(args[5]).hasMatch() &&
        slot.match(args[6]).hasMatch() && slot.match(args[7]).hasMatch()) {
        if (args.size()==9)
            workspace.git=args[8];
        PluginEntry code(workspace,args[5],args[6],args[7]);
        return runPlugin(code,{{sourceService,patchService},{},{},{}});
    }
    if ((args.size()!=5 && !(args.size()==6 && command=="status")) ||
        (!sourceMethods.contains(command) && !patchMethods.contains(command)))
        return 2;
    if (args.size()==6)
        workspace.git=args[5];
    QFile input;
    if (!input.open(stdin,QIODevice::ReadOnly))
        return 2;
    const auto raw=input.read(maxInput+1);
    const auto params=QJsonDocument::fromJson(raw);
    if (raw.size()>maxInput || !params.isObject())
        return 2;
    const auto result=workspace.run(command,params.object());
    if (auto failure=std::get_if<Error>(&result)) {
        std::fprintf(stderr,"%s\n",errorCodeName(failure->code));
        return 3;
    }
    const auto payload=encode(std::get<QJsonObject>(result));
    return std::fwrite(payload.constData(),1,size_t(payload.size()),stdout)==size_t(payload.size()) ? 0 : 1;
}
