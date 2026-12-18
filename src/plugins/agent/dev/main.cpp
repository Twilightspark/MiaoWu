#include "draft_tree.h"
#include "plugins/dev/source/bundle.h"
#include "plugins/model/stream_contract.h"
#include "sdk/entry_arguments.h"
#include "sdk/plugin_host.h"

#include <QCoreApplication>
#include <QCryptographicHash>
#include <QFileInfo>
#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QRegularExpression>
#include <QUuid>
#include <map>
#include <memory>

namespace {
using namespace mw::core;
using namespace mw::sdk;
const QString service="dev.agent@1";
const QString templatePath="resources/templates/mwtable/v1/";
const Error invalid{ErrorCode::Invalid,"Invalid MWTable authoring request"};
const Error denied{ErrorCode::Denied,"Development request is outside the approved project"};
const Error changed{ErrorCode::Conflict,"Approved scaffold source or model proposal changed"};
const Error busy{ErrorCode::Busy,"Another development proposal is running"};
const QRegularExpression digest(R"(\A[0-9a-f]{64}\z)");
const QRegularExpression id(R"(\A[A-Za-z][A-Za-z0-9_.-]{0,79}\z)");
const QRegularExpression nonce(R"(\A[0-9a-f]{32}\z)");
const QRegularExpression declaration(
    R"(\A(?:constexpr[ \t]+int[ \t]+previewRows[ \t]*=[ \t]*)?([0-9]{1,2})(?:[ \t]*;|[ \t]*(?:rows?|行))?[.。]?\z)",
    QRegularExpression::CaseInsensitiveOption);

QByteArray encode(const QJsonObject &value) {return QJsonDocument(value).toJson(QJsonDocument::Compact);}
QString sha(const QByteArray &content)
{
    return QString::fromLatin1(QCryptographicHash::hash(content,QCryptographicHash::Sha256).toHex());
}
Result<JsonValue> wire(const QJsonObject &value) {return JsonValue::parse(encode(value));}

std::optional<QJsonObject> object(const JsonValue &value)
{
    const auto raw=value.toJson();
    const auto *bytes=std::get_if<QByteArray>(&raw);
    return value.object() && bytes && bytes->size()<=16384 ?
        std::optional<QJsonObject>(QJsonDocument::fromJson(*bytes).object()) : std::nullopt;
}

QString text(const JsonValue &value,const QString &key)
{
    const auto *field=mw::model::string(value,key);
    return field ? *field : QString{};
}

struct Inputs {
    QJsonObject identity;
    QByteArray main,contract;
};

Result<Inputs> select(const QString &bundle,const QString &pin,const QJsonObject &request)
{
    const auto goal=request["need"].toString();
    const auto rows=request["previewRows"].toInt(-1);
    if (request.size()!=7 || !nonce.match(request["requestId"].toString()).hasMatch() ||
        !digest.match(request["scaffoldPlanSha256"].toString()).hasMatch() ||
        !goal.contains(".mwtable",Qt::CaseInsensitive) || goal.contains(QChar::Null) || goal.toUtf8().size()>600 ||
        request["previewRows"]!=rows || rows<1 || rows>20)
        return invalid;
    const QJsonObject query{{"release",request["release"]},{"platform",request["platform"]},{"coreSha256",request["coreSha256"]}};
    const auto checked=mw::development::sourceRelease(bundle,pin,"resolve",query);
    const auto *identity=std::get_if<QJsonObject>(&checked);
    if (!identity)
        return std::get<Error>(checked);
    Inputs inputs{*identity,{},{}};
    for (const auto &name : {QStringLiteral("main.cpp"),QStringLiteral("contract.json")}) {
        auto fragment=query;
        fragment.insert("file",templatePath+name);
        fragment.insert("offset",0);
        fragment.insert("limit",32768);
        const auto result=mw::development::sourceRelease(bundle,pin,"read",fragment);
        const auto *value=std::get_if<QJsonObject>(&result);
        if (!value || value->value("eof")!=true)
            return changed;
        auto decoded=QByteArray::fromBase64(value->value("base64").toString().toLatin1());
        if (sha(decoded)!=value->value("sha256").toString())
            return changed;
        (name=="main.cpp" ? inputs.main : inputs.contract)=std::move(decoded);
    }
    return inputs;
}

QJsonObject change(const QString &path,const QByteArray &before,const QByteArray &after)
{
    return {{"file",path},{"inputSha256",before.isEmpty() ? QString{} : sha(before)},
        {"outputSha256",sha(after)},{"outputBase64",QString::fromLatin1(after.toBase64())}};
}

Result<QJsonObject> draft(const Inputs &source,const QJsonObject &request,const QString &answer)
{
    const auto raw=answer.trimmed();
    auto model=raw;
    const QString fence(3,QChar(96));
    if (model.startsWith(fence) && model.endsWith(fence)) {
        const auto ending=model.indexOf('\n');
        if (ending>=0)
            model=model.mid(ending+1,model.size()-ending-4).trimmed();
    }
    const auto extracted=declaration.match(model);
    const auto rows=extracted.captured(1).toInt();
    if (!extracted.hasMatch() || rows!=request["previewRows"].toInt())
        return Error{ErrorCode::Invalid,"Model response did not match the reviewed read-only row count"};
    const QByteArray boundary("maxRows=20");
    const QByteArray sdkHeader("#include \"sdk/plugin_host.h\"\n");
    auto revised=source.main;
    if (revised.count(boundary)!=1 || !revised.startsWith(sdkHeader))
        return changed;
    revised.replace(boundary,"maxRows=mwtable::previewRows");
    revised.insert(0,"#include \"viewer_limits.h\"\n");
    const auto header=QByteArray("#pragma once\n\nnamespace mwtable {\ninline constexpr int previewRows = ")+
        QByteArray::number(rows)+";\n}\n";
    QJsonObject proposal{{"format",1},{"requestId",request["requestId"]},{"need",request["need"]},
        {"scaffoldPlanSha256",request["scaffoldPlanSha256"]},{"sourceManifestSha256",source.identity["sourceManifestSha256"]},
        {"sourceTreeSha256",source.identity["treeSha256"]},{"coreSha256",source.identity["coreSha256"]},
        {"platform",source.identity["platform"]},{"modelRoute","local"},{"modelAnswer",raw},{"previewRows",rows},
        {"usedSources",QJsonArray{QJsonObject{{"file",templatePath+"main.cpp"},{"sha256",sha(source.main)}},
            QJsonObject{{"file",templatePath+"contract.json"},{"sha256",sha(source.contract)}}}},
        {"roles",QJsonArray{"read-public-contract","local-model-proposal","validate-and-review-diff"}},
        {"changes",QJsonArray{change("main.cpp",source.main,revised),change("viewer_limits.h",{},header)}},
        {"buildStarted",false},{"requiresBuildApproval",true}};
    proposal.insert("proposalSha256",sha(encode(proposal)));
    return proposal;
}

class Author final : public Plugin {
public:
    Author(QString bundle,QString pin,QString scope,QString owner)
        :bundle_(std::move(bundle)),pin_(std::move(pin)),scope_(std::move(scope)),owner_(std::move(owner)) {}
    Result<void> activate(Context &context) override
    {
        auto handler=context.provide(service,"propose",[this,host=&context](InvokeContext &invoke,const JsonValue &args,Responder &reply) {
            if (invoke.scope!=scope_ || invoke.caller!=owner_) {
                reply.error(denied.code,denied.message);
                return;
            }
            if (invoke.cancelled())
                return;
            if (!running_.empty()) {
                reply.error(busy.code,busy.message);
                return;
            }
            const auto request=object(args);
            const auto inputs=request ? select(bundle_,pin_,*request) : Result<Inputs>(invalid);
            if (const auto *error=std::get_if<Error>(&inputs)) {
                reply.error(error->code,error->message);
                return;
            }
            auto job=std::make_shared<Job>();
            job->inputs=std::get<Inputs>(inputs);
            job->request=*request;
            const auto prompt=QStringLiteral(
                "Write one declaration for the table viewer based on the user's request. "
                "Reply with a single C++ line: constexpr int previewRows = N; "
                "Replace N with the requested count, excluding the header. No other changes or explanations.\n"
                "Request: %1\nRead-only contract: %2")
                .arg(request->value("need").toString(),QString::fromUtf8(job->inputs.contract));
            const auto turn="dev-"+QUuid::createUuid().toString(QUuid::Id128);
            const auto config=wire({{"turnId",turn},{"messages",QJsonArray{QJsonObject{{"role","user"},{"text",prompt}}}}});
            const auto *message=std::get_if<JsonValue>(&config);
            if (!message) {
                reply.error(invalid.code,invalid.message);
                return;
            }
            auto started=host->call("localModel","generate",*message,
                [this,job,invoke,reply](Result<JsonValue> output) {
                    running_.erase(invoke.id);
                    if (invoke.cancelled())
                        return;
                    if (const auto *error=std::get_if<Error>(&output)) {
                        reply.error(error->code,error->message);
                        return;
                    }
                    if (job->exceeded || text(std::get<JsonValue>(output),"finish").isEmpty()) {
                        reply.error(ErrorCode::Protocol,"Model declaration is incomplete or exceeds the output limit");
                        return;
                    }
                    const auto result=draft(job->inputs,job->request,job->answer);
                    if (const auto *error=std::get_if<Error>(&result)) {
                        reply.error(error->code,error->message);
                        return;
                    }
                    const auto payload=wire(std::get<QJsonObject>(result));
                    if (const auto *value=std::get_if<JsonValue>(&payload))
                        reply.result(*value);
                    else
                        reply.error(changed.code,changed.message);
                },qMin(115000,invoke.timeoutMs),invoke.id,[job](quint64,const JsonValue &chunk) {
                    if (job->exceeded)
                        return;
                    job->answer+=text(chunk,"text");
                    if (job->answer.toUtf8().size()>2048) {
                        job->answer.clear();
                        job->exceeded=true;
                    }
                });
            if (auto error=std::get_if<Error>(&started))
                reply.error(error->code,error->message);
            else
                running_.emplace(invoke.id,std::get<Request>(std::move(started)));
        });
        if (auto error=std::get_if<Error>(&handler))
            return *error;
        handler_=std::get<Handle>(std::move(handler));
        return std::monostate{};
    }
    void deactivate(StopReason) override {running_.clear();handler_.reset();}

private:
    struct Job {
        Inputs inputs;
        QJsonObject request;
        QString answer;
        bool exceeded=false;
    };
    QString bundle_,pin_,scope_,owner_;
    std::optional<Handle> handler_;
    std::map<QString,Request> running_;
};
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args=serviceArguments(app.arguments(),{"bundle","pin","workspace","caller"});
    if (args.size()==6 && args[1]=="materialize") {
        const auto created=mw::development::publishDraft(args[2],args[3],args[4],args[5]);
        if (const auto *error=std::get_if<Error>(&created)) {
            std::fprintf(stderr,"%s\n",errorCodeName(error->code));
            return 3;
        }
        const auto receipt=encode(std::get<QJsonObject>(created));
        return std::fwrite(receipt.constData(),1,static_cast<size_t>(receipt.size()),stdout)==static_cast<size_t>(receipt.size()) ? 0 : 1;
    }
    if (args.size()!=6 || args[1]!="serve" || !digest.match(args[3]).hasMatch() ||
        !id.match(args[4]).hasMatch() || !id.match(args[5]).hasMatch())
        return 2;
    const QFileInfo path(args[2]);
    if (!path.isAbsolute() || !path.isDir() || path.isSymLink())
        return 2;
    Author author(path.canonicalFilePath(),args[3],args[4],args[5]);
    return runPlugin(author,{{service},{"localModel"},{},{}});
}
