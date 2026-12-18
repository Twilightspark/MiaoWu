#include "bundle.h"
#include "sdk/entry_arguments.h"
#include "sdk/plugin_host.h"
#include <QCoreApplication>
#include <QFile>
#include <QFileInfo>
#include <QJsonDocument>
#include <QRegularExpression>
#include <cstdio>
#include <vector>

namespace {
using namespace mw::core;
using namespace mw::sdk;
using mw::development::sourceRelease;
const QString service="dev.source@1";
const Error invalid{ErrorCode::Invalid,"Invalid development source request"};
const Error denied{ErrorCode::Denied,"Development source is outside the current release grant"};
const Error changed{ErrorCode::Conflict,"Source release inventory changed"};
const QRegularExpression digest(R"(\A[0-9a-f]{64}\z)");
const QRegularExpression slot(R"(\A[A-Za-z][A-Za-z0-9_.-]{0,79}\z)");

std::optional<QJsonObject> json(const QByteArray &bytes)
{
    const auto parsed=JsonValue::parse(bytes);
    const auto *value=std::get_if<JsonValue>(&parsed);
    return value && value->object() ? std::optional<QJsonObject>(QJsonDocument::fromJson(bytes).object()) : std::nullopt;
}

class Provider final : public Plugin {
public:
    Provider(QString directory,QString approval,QString scope,QString reader)
        :directory_(std::move(directory)),approval_(std::move(approval)),scope_(std::move(scope)),reader_(std::move(reader)) {}

    Result<void> activate(Context &context) override
    {
        for (const auto &method : {QStringLiteral("resolve"),QStringLiteral("read")}) {
            auto handler=context.provide(service,method,[this,method](InvokeContext &invoke,const JsonValue &value,Responder &reply){
                if (invoke.scope!=scope_ || invoke.caller!=reader_) {
                    reply.error(denied.code,denied.message);
                    return;
                }
                if (invoke.cancelled())
                    return;
                const auto encoded=value.toJson();
                const auto *bytes=std::get_if<QByteArray>(&encoded);
                const auto request=bytes && bytes->size()<=8192 ? json(*bytes) : std::nullopt;
                const auto result=request ? sourceRelease(directory_,approval_,method,*request) : Result<QJsonObject>(invalid);
                if (const auto *error=std::get_if<Error>(&result)) {
                    reply.error(error->code,error->message);
                } else {
                    const auto object=QJsonDocument(std::get<QJsonObject>(result)).toJson(QJsonDocument::Compact);
                    const auto parsed=JsonValue::parse(object);
                    if (const auto *payload=std::get_if<JsonValue>(&parsed))
                        reply.result(*payload);
                    else
                        reply.error(changed.code,changed.message);
                }
            });
            if (const auto *error=std::get_if<Error>(&handler))
                return *error;
            handlers_.push_back(std::get<Handle>(std::move(handler)));
        }
        return std::monostate{};
    }
    void deactivate(StopReason) override {handlers_.clear();}
private:
    QString directory_,approval_,scope_,reader_;
    std::vector<Handle> handlers_;
};
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args=serviceArguments(app.arguments(),{"bundle","pin","workspace","reader"});
    if (args.size()<4 || !digest.match(args[3]).hasMatch())
        return 2;
    const QFileInfo path(args[2]);
    if (!path.isDir() || !path.isAbsolute() || path.isSymLink())
        return 2;
    if (args[1]=="serve" && args.size()==6 && slot.match(args[4]).hasMatch() && slot.match(args[5]).hasMatch()) {
        Provider provider(path.canonicalFilePath(),args[3],args[4],args[5]);
        return runPlugin(provider,{{service},{},{},{}});
    }
    if (args.size()!=4 || (args[1]!="resolve" && args[1]!="read"))
        return 2;
    QFile input;
    if (!input.open(stdin,QIODevice::ReadOnly))
        return 2;
    const auto raw=input.read(8193);
    const auto request=raw.size()<=8192 ? json(raw) : std::nullopt;
    if (!request)
        return 2;
    const auto result=sourceRelease(path.canonicalFilePath(),args[3],args[1],*request);
    if (const auto *error=std::get_if<Error>(&result)) {
        std::fprintf(stderr,"%s\n",errorCodeName(error->code));
        return 3;
    }
    const auto output=QJsonDocument(std::get<QJsonObject>(result)).toJson(QJsonDocument::Compact);
    return std::fwrite(output.constData(),1,static_cast<size_t>(output.size()),stdout)==static_cast<size_t>(output.size()) ? 0 : 1;
}
