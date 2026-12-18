#include "plugins/dev/source/bundle.h"
#include "plugins/storage/backup/publish_directory.h"
#include "sdk/entry_arguments.h"
#include "sdk/plugin_host.h"

#include <QCoreApplication>
#include <QCryptographicHash>
#include <QDir>
#include <QFile>
#include <QFileInfo>
#include <QJsonArray>
#include <QJsonDocument>
#include <QRegularExpression>
#include <QTemporaryDir>
#include <cstdio>
#include <vector>

namespace {
using namespace mw::core;
using namespace mw::sdk;
const QString service="dev.scaffold@1",preview="format.mwtable.preview@1";
const Error invalid{ErrorCode::Invalid,"Unsupported extension point or scaffold fields"};
const Error denied{ErrorCode::Denied,"Scaffold request is outside the authoring grant"};
const Error changed{ErrorCode::Conflict,"Scaffold changed after review or destination exists"};
const Error unavailable{ErrorCode::Unavailable,"Scaffold templates or publication directory are unavailable"};
const QRegularExpression project(R"(\A[a-z][a-z0-9]*(?:\.[a-z][a-z0-9]*)+\z)");
const QRegularExpression identifier(R"(\A[A-Za-z][A-Za-z0-9_.-]{0,79}\z)");
const QRegularExpression destination(R"(\A[a-z][a-z0-9-]{0,39}\z)");
const QRegularExpression sha256(R"(\A[0-9a-f]{64}\z)");
const QStringList templates{"CMakeLists.txt","main.cpp","README.md","guide.txt","contract.json","sample.mwtable"};

QString sha(const QByteArray &bytes)
{
    return QString::fromLatin1(QCryptographicHash::hash(bytes,QCryptographicHash::Sha256).toHex());
}

QByteArray encode(const QJsonObject &object) {return QJsonDocument(object).toJson(QJsonDocument::Compact);}

std::optional<QJsonObject> decode(const QByteArray &bytes)
{
    const auto parsed=JsonValue::parse(bytes);
    const auto *value=std::get_if<JsonValue>(&parsed);
    return value && value->object() ? std::optional<QJsonObject>(QJsonDocument::fromJson(bytes).object()) : std::nullopt;
}

bool write(const QString &path,const QByteArray &bytes)
{
    QFile file(path);
    return file.open(QIODevice::WriteOnly|QIODevice::NewOnly) &&
        file.write(bytes)==bytes.size() && file.flush();
}

struct Plan {
    QJsonObject description;
    QMap<QString,QByteArray> files;
};

class Scaffold {
public:
    Scaffold(QString bundle,QString approval,QString output)
        :bundle_(std::move(bundle)),approval_(std::move(approval)),output_(std::move(output)) {}

    Result<QJsonObject> run(const QString &method,const QJsonObject &args) const
    {
        if (method=="plan") {
            const auto plan=compile(args);
            if (const auto *error=std::get_if<Error>(&plan))
                return *error;
            return std::get<Plan>(plan).description;
        }
        const auto name=args["destination"].toString(),approved=args["planSha256"].toString();
        if (method!="materialize" || args.size()!=3 || !destination.match(name).hasMatch() ||
            !sha256.match(approved).hasMatch() || !args["request"].isObject())
            return invalid;
        const auto target=output_+"/"+name;
        if (QFileInfo::exists(target) || QFileInfo(target).isSymLink())
            return changed;
        const auto plan=compile(args["request"].toObject());
        const auto *working=std::get_if<Plan>(&plan);
        if (!working)
            return std::get<Error>(plan);
        if (working->description.value("planSha256")!=approved)
            return changed;
        QTemporaryDir staging(output_+"/.mw-scaffold-XXXXXX");
        if (!staging.isValid())
            return unavailable;
        for (auto it=working->files.begin();it!=working->files.end();++it) {
            const auto path=staging.filePath(it.key());
            if (!QDir().mkpath(QFileInfo(path).absolutePath()) || !write(path,it.value()))
                return unavailable;
        }
        if (!write(staging.filePath("scaffold-receipt.json"),encode(working->description)))
            return unavailable;
        const auto published=mw::backup::publishDirectory(staging.path(),target);
        if (const auto *error=std::get_if<Error>(&published))
            return *error;
        staging.setAutoRemove(false);
        return QJsonObject{{"destination",name},{"planSha256",approved},{"sourceTreeSha256",working->description["sourceTreeSha256"]}};
    }

private:
    QString bundle_,approval_,output_;

    Result<Plan> compile(const QJsonObject &args) const
    {
        const auto package=args["packageId"].toString(), title=args["title"].toString();
        const auto entries=args["entries"].toArray();
        if (args.size()!=7 || args["extensionPoint"]!="format.mwtable" || package.size()>72 ||
            !project.match(package).hasMatch() || title.trimmed().isEmpty() || title.toUtf8().size()>160 ||
            title.contains(QChar::Null) || !args["entries"].isArray() || entries.isEmpty() || entries.size()>2)
            return invalid;
        QSet<QString> ids;
        for (const auto &node : entries) {
            const auto id=node.toString();
            if ((id!="preview" && id!="guide") || ids.contains(id))
                return invalid;
            ids.insert(id);
        }
        if (!ids.contains("preview"))
            return invalid;

        const QJsonObject query{{"release",args["release"]},{"platform",args["platform"]},{"coreSha256",args["coreSha256"]}};
        const auto matched=mw::development::sourceRelease(bundle_,approval_,"resolve",query);
        const auto *source=std::get_if<QJsonObject>(&matched);
        if (!source)
            return std::get<Error>(matched);
        Plan output;
        for (const auto &path : templates) {
            auto read=query;
            read.insert("file","resources/templates/mwtable/v1/"+path);
            read.insert("offset",0);
            read.insert("limit",32768);
            const auto checked=mw::development::sourceRelease(bundle_,approval_,"read",read);
            const auto *file=std::get_if<QJsonObject>(&checked);
            if (!file || file->value("eof")!=true)
                return unavailable;
            const auto bytes=QByteArray::fromBase64(file->value("base64").toString().toLatin1());
            if (sha(bytes)!=file->value("sha256").toString())
                return changed;
            output.files.insert(path=="sample.mwtable" ? "samples/"+path : path,bytes);
        }
        const QString version="1.0.0";
        const auto entry=args["platform"]=="windows" ? "mwtable_preview.exe" : "mwtable_preview";
        output.files.insert("plugin.json",encode({{"manifest",2},{"plugin",package},{"version",version},{"entry",entry},
            {"role","service"},{"activation","demand"},{"wire",QJsonArray{2}},{"idleMs",0},{"features",QJsonArray{}},
            {"provides",QJsonArray{preview}},{"needs",QJsonObject{}},{"publish",QJsonArray{}},{"subscribe",QJsonArray{}}}));
        QJsonArray contributions{QJsonObject{{"id","preview"},{"kind","action"},{"target","mwtable.preview"},
            {"title",title},{"summary",QString::fromUtf8(u8"预览用户选定的 .mwtable 文件。")},
            {"requires",QJsonArray{preview}},{"permission","work.read"}}};
        if (ids.contains("guide")) {
            contributions.append(QJsonObject{{"id","guide"},{"kind","skill"},{"target","guide.txt"},
                {"title",QString::fromUtf8(u8"查看器使用说明")},{"summary",QString::fromUtf8(u8"核对文件与预览边界。")},
                {"requires",QJsonArray{preview}},{"permission","work.read"},{"sha256",sha(output.files.value("guide.txt"))}});
        }
        output.files.insert("contributions.json",encode({{"format",1},{"packageId",package},{"version",version},
                                                         {"entries",contributions}}));
        output.files.insert("rollback.json",encode({{"format",1},{"packageId",package},{"action","remove-viewer"},
                                                    {"sourceFiles","keep"},{"host","unchanged"}}));
        QJsonObject files;
        for (auto file=output.files.begin();file!=output.files.end();++file)
            files.insert(file.key(),QJsonObject{{"bytes",file.value().size()},{"sha256",sha(file.value())}});
        output.description={{"format",1},{"templateVersion","mwtable-v1"},{"request",args},
            {"sourceManifestSha256",approval_},{"sourceTreeSha256",source->value("treeSha256")},{"files",files},
            {"services",QJsonArray{preview}},{"writes","new-working-copy"}};
        output.description.insert("planSha256",sha(encode(output.description)));
        return output;
    }
};

class Provider final : public Plugin {
public:
    Provider(Scaffold scaffold,QString scope,QString caller)
        :scaffold_(std::move(scaffold)),scope_(std::move(scope)),caller_(std::move(caller)) {}
    Result<void> activate(Context &context) override
    {
        for (const auto &method : {QStringLiteral("plan"),QStringLiteral("materialize")}) {
            auto handler=context.provide(service,method,[this,method](InvokeContext &invoke,const JsonValue &args,Responder &reply) {
                if (invoke.scope!=scope_ || invoke.caller!=caller_) {
                    reply.error(denied.code,denied.message);
                    return;
                }
                if (invoke.cancelled())
                    return;
                const auto raw=args.toJson();
                const auto *data=std::get_if<QByteArray>(&raw);
                const auto request=data && data->size()<=8192 ? decode(*data) : std::nullopt;
                const auto result=request ? scaffold_.run(method,*request) : Result<QJsonObject>(invalid);
                if (const auto *error=std::get_if<Error>(&result)) {
                    reply.error(error->code,error->message);
                } else {
                    const auto payload=JsonValue::parse(encode(std::get<QJsonObject>(result)));
                    if (const auto *value=std::get_if<JsonValue>(&payload))
                        reply.result(*value);
                    else
                        reply.error(unavailable.code,unavailable.message);
                }
            });
            if (auto error=std::get_if<Error>(&handler))
                return *error;
            handlers_.push_back(std::get<Handle>(std::move(handler)));
        }
        return std::monostate{};
    }
    void deactivate(StopReason) override {handlers_.clear();}
private:
    Scaffold scaffold_;
    QString scope_,caller_;
    std::vector<Handle> handlers_;
};
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args=serviceArguments(app.arguments(),{"bundle","pin","output","workspace","caller"});
    if (args.size()<5 || !sha256.match(args[3]).hasMatch())
        return 2;
    const QFileInfo bundle(args[2]),output(args[4]);
    if (!bundle.isAbsolute() || !bundle.isDir() || bundle.isSymLink() ||
        !output.isAbsolute() || !output.isDir() || output.isSymLink())
        return 2;
    const auto sourceRoot=bundle.canonicalFilePath(),destinationRoot=output.canonicalFilePath();
    if (sourceRoot.isEmpty() || destinationRoot.isEmpty() || sourceRoot==destinationRoot ||
        destinationRoot.startsWith(sourceRoot+"/") || sourceRoot.startsWith(destinationRoot+"/"))
        return 2;
    Scaffold scaffold(sourceRoot,args[3],destinationRoot);
    if (args[1]=="serve" && args.size()==7 && identifier.match(args[5]).hasMatch() && identifier.match(args[6]).hasMatch()) {
        Provider provider(std::move(scaffold),args[5],args[6]);
        return runPlugin(provider,{{service},{},{},{}});
    }
    if (args.size()!=5 || (args[1]!="plan" && args[1]!="materialize"))
        return 2;
    QFile input;
    if (!input.open(stdin,QIODevice::ReadOnly))
        return 2;
    const auto raw=input.read(8193);
    const auto request=raw.size()<=8192 ? decode(raw) : std::nullopt;
    if (!request)
        return 2;
    const auto result=scaffold.run(args[1],*request);
    if (const auto *error=std::get_if<Error>(&result)) {
        std::fprintf(stderr,"%s\n",errorCodeName(error->code));
        return 3;
    }
    const auto reply=encode(std::get<QJsonObject>(result));
    return std::fwrite(reply.constData(),1,static_cast<size_t>(reply.size()),stdout)==static_cast<size_t>(reply.size()) ? 0 : 1;
}
