#include "file.h"
#include "sdk/plugin_host.h"
#include "sdk/entry_arguments.h"
#include <QCoreApplication>
#include <QCryptographicHash>
#include <QDir>
#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QLockFile>
#include <QRegularExpression>
#include <QSaveFile>
#include <QUuid>
#include <cstdio>

namespace {
using namespace mw::core;
using namespace mw::sdk;
const QString service = "resource.read@1";
const QRegularExpression id(R"(\Ap-[0-9a-f]{32}\z)");
const QRegularExpression token(R"(\A[0-9a-f]{32}\z)");
const QRegularExpression slot(R"(\A[A-Za-z][A-Za-z0-9_-]{0,95}\z)");
const Error denied{ErrorCode::Denied,"Resource grant is unavailable"};
const Error invalid{ErrorCode::Invalid,"Invalid resource request"};
const Error stale{ErrorCode::Conflict,"Resource or binding changed"};
const Error unavailable{ErrorCode::Unavailable,"Resource registry unavailable"};
QString fresh() { return QUuid::createUuid().toString(QUuid::Id128); }
QByteArray encode(const QJsonObject &o) { return QJsonDocument(o).toJson(QJsonDocument::Compact); }

QByteArray readState(const QString &path)
{
    QFile f(path);
    const QFileInfo info(path);
    if (!info.isFile() || info.isSymLink() || !f.open(QIODevice::ReadOnly))
        return {};
    auto bytes = f.read(1048577);
    return bytes.size() <= 1048576 && f.atEnd() ? bytes : QByteArray{};
}

bool save(const QString &path, const QByteArray &bytes)
{
    QSaveFile f(path);
    return bytes.size() <= 1048576 && f.open(QIODevice::WriteOnly) && f.write(bytes)==bytes.size() && f.commit();
}

QJsonObject describe(const QJsonObject &row)
{
    auto result = row;
    result.remove("identity");
    result.remove("relative");
    return result;
}

struct Registry {
    QString state, project;

    Result<QJsonObject> transact(const QString &method, const QJsonObject &args, bool local = false) const
    {
        const auto registry = state + "/projects.json";
        QLockFile lock(registry+".lock");
        lock.setStaleLockTime(0);
        if (!lock.tryLock(0))
            return Error{ErrorCode::Busy,"Project registry busy"};
        const auto projects = QJsonDocument::fromJson(readState(registry)).object();
        const auto root = projects["projects"].toObject()[project].toString();
        if (projects["format"].toInt()!=1 || root.isEmpty() || !QDir::isAbsolutePath(root))
            return denied;
        const auto prefix = state+"/"+project;
        const auto bindingFile = prefix+".binding";
        auto binding = QString::fromLatin1(readState(bindingFile));
        if (local && !QFileInfo::exists(bindingFile)) {
            binding = fresh();
            if (!save(bindingFile,binding.toLatin1()))
                return unavailable;
        }
        if (!token.match(binding).hasMatch())
            return denied;
        const auto path = prefix+".resources.json";
        QJsonObject catalog;
        if (QFileInfo::exists(path)) {
            catalog = QJsonDocument::fromJson(readState(path)).object();
            if (catalog["format"].toInt()!=1 || !catalog["rows"].isObject() ||
                !token.match(catalog["version"].toString()).hasMatch())
                return unavailable;
        }
        if (catalog["root"]!=root || catalog["binding"]!=binding)
            catalog = {{"format",1},{"root",root},{"binding",binding},{"version",binding},{"rows",QJsonObject{}}};
        auto rows = catalog["rows"].toObject();
        const auto version = catalog["version"].toString();
        if (local && method=="tree") {
            QJsonArray items;
            for (auto it=rows.begin(); it!=rows.end(); ++it) {
                const auto row = it.value().toObject();
                auto item = describe(row);
                item.insert("relative",row["relative"]);
                items.append(item);
            }
            return QJsonObject{{"root",root},{"binding",binding},{"items",items}};
        }
        if (local && (method=="prepare" || method=="choose" || method=="revoke")) {
            if (args["binding"]!=binding)
                return stale;
            QJsonObject result{{"revoked",true}};
            if (method=="revoke") {
                if (!rows.take(args["resourceId"].toString()).isObject())
                    return denied;
            } else {
                const auto relative = args["relative"].toString();
                const auto file = mw::resource::checkedFile(root,relative);
                if (!file)
                    return denied;
                QString key = "r-"+fresh();
                for (auto it=rows.begin(); it!=rows.end(); ++it)
                    if (it.value().toObject()["relative"]==relative)
                        key = it.key();
                result = {{"resourceId",key},{"revision",fresh()},{"binding",binding},{"projectId",project},
                          {"type","file"},{"bytes",file->bytes.size()},
                          {"sha256",QString::fromLatin1(QCryptographicHash::hash(file->bytes,QCryptographicHash::Sha256).toHex())}};
                const auto proof=QString::fromLatin1(QCryptographicHash::hash(encode({
                    {"identity",file->identity},{"sha256",result["sha256"]},{"relative",relative},
                    {"binding",binding},{"version",version},{"projectId",project}}),QCryptographicHash::Sha256).toHex());
                if (method=="prepare")
                    return QJsonObject{{"proof",proof},{"sha256",result["sha256"]},{"bytes",file->bytes.size()}};
                if (args["proof"]!=proof)
                    return stale;
                auto row = result;
                row.insert("relative",relative);
                row.insert("identity",file->identity);
                rows.insert(key,row);
            }
            catalog.insert("version",fresh());
            catalog.insert("rows",rows);
            if (rows.size()>256 || !save(path,encode(catalog)))
                return unavailable;
            return result;
        }
        if (args["projectId"]!=project)
            return denied;
        if (method=="list") {
            const int offset=args["offset"].toInt(-1), limit=args["limit"].toInt(-1);
            if (args.size()!=4 || !args["version"].isString() || offset<0 || limit<1 || limit>32 ||
                (offset && offset>=rows.size()))
                return invalid;
            if ((offset || !args["version"].toString().isEmpty()) && args["version"]!=version)
                return stale;
            QJsonArray items;
            auto it=rows.constBegin()+offset;
            while (it!=rows.constEnd() && items.size()<limit) {
                items.append(describe(it.value().toObject()));
                ++it;
            }
            return QJsonObject{{"items",items},{"version",version},{"more",it!=rows.constEnd()}};
        }
        const bool slice = method=="slice";
        if (args.size()!=(slice ? 7 : 4) || !args["resourceId"].isString() ||
            !args["revision"].isString() || !args["binding"].isString())
            return invalid;
        const auto row=rows.value(args["resourceId"].toString()).toObject();
        if (row.isEmpty())
            return denied;
        if (args["binding"]!=binding || args["revision"]!=row["revision"] ||
            row["projectId"]!=project || row["binding"]!=binding || row["resourceId"]!=args["resourceId"])
            return stale;
        const auto offset=args["offset"].toInt(-1), length=args["length"].toInt(-1);
        if (slice && (offset<0 || length<1 || length>32768 || offset>row["bytes"].toInt()-length ||
                      !args["sha256"].isString()))
            return invalid;
        if (slice && args["sha256"]!=row["sha256"])
            return stale;
        const auto file=mw::resource::checkedFile(root,row["relative"].toString());
        if (!file || file->identity!=row["identity"].toString() || file->bytes.size()!=row["bytes"].toInt() ||
            QCryptographicHash::hash(file->bytes,QCryptographicHash::Sha256).toHex()!=row["sha256"].toString().toLatin1())
            return stale;
        auto result=describe(row);
        if (slice) {
            result.insert("offset",offset);
            result.insert("base64",QString::fromLatin1(file->bytes.mid(offset,length).toBase64()));
        }
        return result;
    }
};

class Reader final : public Plugin {
public:
    Registry registry;
    QString workspace, caller;
    std::vector<Handle> handles;
    Result<void> activate(Context &context) override
    {
        for (const QString method : {"list","describe","slice"}) {
            auto h=context.provide(service,method,[this,method](InvokeContext &invoke,const JsonValue &params,Responder &reply) {
                if (invoke.caller!=caller || invoke.scope!=workspace)
                    return reply.error(denied.code,denied.message);
                const auto raw=params.toJson();
                const auto *bytes=std::get_if<QByteArray>(&raw);
                if (!bytes || bytes->size()>2048 || !params.object())
                    return reply.error(invalid.code,invalid.message);
                if (invoke.cancelled())
                    return false;
                const auto response=registry.transact(method,QJsonDocument::fromJson(*bytes).object());
                if (invoke.cancelled())
                    return false;
                if (auto e=std::get_if<Error>(&response))
                    return reply.error(e->code,e->message);
                auto parsed=JsonValue::parse(encode(std::get<QJsonObject>(response)));
                if (auto value=std::get_if<JsonValue>(&parsed))
                    return reply.result(*value);
                return reply.error(unavailable.code,unavailable.message);
            });
            if (auto e=std::get_if<Error>(&h))
                return *e;
            handles.push_back(std::get<Handle>(std::move(h)));
        }
        return std::monostate{};
    }
    void deactivate(StopReason) override { handles.clear(); }
};
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args=mw::sdk::serviceArguments(app.arguments(),{"state","project","workspace","caller"});
    if (args.size()<4 || !id.match(args[3]).hasMatch() || !QDir::isAbsolutePath(args[2]) ||
        !QFileInfo(args[2]).isDir() || QFileInfo(args[2]).isSymLink())
        return 2;
    Reader reader;
    reader.registry={args[2],args[3]};
    if (args[1]=="serve" && args.size()==6 && slot.match(args[4]).hasMatch() && slot.match(args[5]).hasMatch()) {
        reader.workspace=args[4];
        reader.caller=args[5];
        return runPlugin(reader,{{service},{},{},{}});
    }
    QJsonObject params;
    if (args.size()==7 && args[1]=="choose")
        params={{"binding",args[4]},{"relative",args[5]},{"proof",args[6]}};
    else if (args.size()==6 && (args[1]=="prepare" || args[1]=="revoke"))
        params={{"binding",args[4]},{args[1]=="prepare" ? "relative" : "resourceId",args[5]}};
    else if (args.size()!=4 || args[1]!="tree")
        return 2;
    const auto result=reader.registry.transact(args[1],params,true);
    if (auto obj=std::get_if<QJsonObject>(&result)) {
        auto bytes=encode(*obj);
        return std::fwrite(bytes.constData(),1,size_t(bytes.size()),stdout)==size_t(bytes.size()) ? 0 : 1;
    }
    return 3;
}
