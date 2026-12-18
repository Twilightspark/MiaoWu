#include "policy.h"
#include "sdk/plugin_host.h"

#include <QCoreApplication>
#include <QFile>
#include <QJsonDocument>
#include <QRegularExpression>
#include <cstdio>
#include <map>
#include <vector>

namespace {
using namespace mw::core;
using namespace mw::policy;
using namespace mw::sdk;
const QString service="policy.candidate@1";
const QString evidenceService="policy.evidence@1";
const QRegularExpression slot(R"(\A[A-Za-z][A-Za-z0-9_.-]{0,79}\z)");
const Error invalid{ErrorCode::Invalid,"Invalid candidate request"};
const Error denied{ErrorCode::Denied,"Candidate caller is outside the project grant"};
const Error unavailable{ErrorCode::Unavailable,"Cannot obtain current project experience"};

QByteArray wire(const QJsonObject &value) {return QJsonDocument(value).toJson(QJsonDocument::Compact);}

std::optional<QJsonObject> decode(const JsonValue &value)
{
    const auto raw=value.toJson();
    const auto bytes=std::get_if<QByteArray>(&raw);
    if (!value.object() || !bytes || bytes->size()>256*1024)
        return {};
    return QJsonDocument::fromJson(*bytes).object();
}

class Builder final : public Plugin {
public:
    Builder(QString scope,QString reader,bool proof)
        :scope_(std::move(scope)),reader_(std::move(reader)),proof_(proof) {}
    Result<void> activate(Context &context) override
    {
        QStringList methods{"build","diff"};
        if (proof_)
            methods.append("verify");
        for (const auto &method : methods) {
            const bool verification=method=="verify";
            auto handler=context.provide(verification ? evidenceService : service,method,
                [this,method,verification,host=&context](InvokeContext &invoke,const JsonValue &params,Responder &reply){
                if (invoke.scope!=scope_ || (!verification && invoke.caller!=reader_)) {
                    reply.error(denied.code,denied.message);
                    return;
                }
                if (invoke.cancelled())
                    return;
                const auto request=decode(params);
                if (!request || !policy(request->value("baseline").toObject(),scope_)) {
                    reply.error(invalid.code,invalid.message);
                    return;
                }
                const auto id=invoke.id;
                auto pending=host->call("experience","list",JsonValue(JsonValue::Object{}),
                    [this,id,method,verification,request=*request,reply](Result<JsonValue> outcome){
                        requests_.erase(id);
                        if (const auto *error=std::get_if<Error>(&outcome)) {
                            reply.error(error->code,error->message);
                            return;
                        }
                        const auto current=decode(std::get<JsonValue>(outcome));
                        if (!current || current->value("enabled")!=true || !current->value("entries").isArray()) {
                            reply.error(unavailable.code,unavailable.message);
                            return;
                        }
                        const auto result=candidate(scope_,request,current->value("entries").toArray(),
                            verification ? QStringLiteral("diff") : method);
                        if (const auto *error=std::get_if<Error>(&result)) {
                            reply.error(error->code,error->message);
                            return;
                        }
                        auto resultObject=std::get<QJsonObject>(result);
                        if (verification)
                            resultObject=QJsonObject{{"candidateSha256",resultObject.value("candidateSha256")}};
                        const auto json=JsonValue::parse(wire(resultObject));
                        if (const auto *value=std::get_if<JsonValue>(&json))
                            reply.result(*value);
                        else
                            reply.error(unavailable.code,unavailable.message);
                    },qMin(invoke.timeoutMs,8000),id);
                if (auto error=std::get_if<Error>(&pending))
                    reply.error(error->code,error->message);
                else
                    requests_.emplace(id,std::get<Request>(std::move(pending)));
            });
            if (auto error=std::get_if<Error>(&handler))
                return *error;
            handlers_.push_back(std::get<Handle>(std::move(handler)));
        }
        return std::monostate{};
    }
    void deactivate(StopReason) override {requests_.clear();handlers_.clear();}
private:
    QString scope_,reader_;
    bool proof_;
    std::map<QString,Request> requests_;
    std::vector<Handle> handlers_;
};
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args=app.arguments();
    if ((args.size()==3 || (args.size()==4 && args[3]=="--verify=on")) &&
        args[1].startsWith("--reader=") && args[2].startsWith("--scope=")) {
        const auto reader=args[1].mid(9),scope=args[2].mid(8);
        if (!slot.match(reader).hasMatch() || !project(scope))
            return 2;
        const bool proof=args.size()==4;
        Builder builder(scope,reader,proof);
        return runPlugin(builder,{proof ? QSet<QString>{service,evidenceService} : QSet<QString>{service},
                                  {"experience"},{},{}});
    }
    if (args.size()!=3 || (args[1]!="build" && args[1]!="diff") || !project(args[2]))
        return 2;
    QFile stream;
    if (!stream.open(stdin,QIODevice::ReadOnly))
        return 2;
    const auto bytes=stream.read(256*1024+1);
    if (bytes.size()>256*1024)
        return 2;
    const auto parsed=JsonValue::parse(bytes);
    const auto *value=std::get_if<JsonValue>(&parsed);
    const auto input=value ? decode(*value) : std::nullopt;
    if (!input || input->size()!=2 || !input->value("request").isObject() || !input->value("fixtureExperience").isArray())
        return 2;
    const auto result=candidate(args[2],input->value("request").toObject(),input->value("fixtureExperience").toArray(),args[1]);
    if (const auto *error=std::get_if<Error>(&result)) {
        std::fprintf(stderr,"%s\n",errorCodeName(error->code));
        return 3;
    }
    const auto payload=wire(std::get<QJsonObject>(result));
    return std::fwrite(payload.constData(),1,static_cast<size_t>(payload.size()),stdout)==static_cast<size_t>(payload.size()) ? 0 : 1;
}
