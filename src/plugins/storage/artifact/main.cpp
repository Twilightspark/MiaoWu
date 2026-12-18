#include "publication.h"
#include "platform/atomic_file.h"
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
#include <QUuid>
#include <cstdio>

namespace {
using namespace mw::core;
using namespace mw::sdk;
using namespace mw::artifact;
const QString indexService="artifact.index@1";
const QString writeService="artifact.write@1";
const QRegularExpression token(R"(\A[A-Za-z0-9_-]{1,96}\z)");
const QRegularExpression projectPattern(R"(\Ap-[0-9a-f]{32}\z)");
const QRegularExpression hashPattern(R"(\A[0-9a-f]{64}\z)");
const Error invalid{ErrorCode::Invalid,"Invalid artifact parameters"};
const Error denied{ErrorCode::Denied,"Artifact is outside the current grant"};
const Error conflict{ErrorCode::Conflict,"Artifact or destination version changed"};
const Error unavailable{ErrorCode::Unavailable,"Artifact state unavailable"};
const Error unknown{ErrorCode::UnknownOutcome,"Publication outcome requires inspection"};
const Error notFound{ErrorCode::NotFound,"Artifact version does not exist"};
constexpr int maxCatalog=1024*1024;

QByteArray encode(const QJsonObject &object) { return QJsonDocument(object).toJson(QJsonDocument::Compact); }
QString hash(const QByteArray &bytes) { return QString::fromLatin1(QCryptographicHash::hash(bytes,QCryptographicHash::Sha256).toHex()); }
QString fresh() { return QUuid::createUuid().toString(QUuid::Id128); }

struct Store {
    QString state, project, inbox;

    QString catalog() const { return state+"/"+project+".artifacts.json"; }
    bool persist(const QJsonObject &db) const
    {
        const auto bytes=encode(db);
        return bytes.size()<=maxCatalog && std::holds_alternative<std::monostate>(
            mw::platform::replaceFile(catalog(),bytes));
    }

    QJsonObject summary(const QJsonObject &row) const
    {
        auto result=row;
        result.remove("export");
        result.remove("requestHash");
        const auto exported=row["export"].toObject();
        const auto writeState=exported["state"].toString();
        const auto id=exported["identity"].toString();
        const auto directory=exported["directory"].toString();
        const auto dest=exported["target"].toString();
        QString status=writeState.isEmpty() ? "staged" : writeState;
        if (writeState=="published" || writeState=="pending" || writeState=="unknown") {
            auto current=inspect(directory,dest);
            if (const auto *file=std::get_if<ObservedFile>(&current)) {
                const bool matches=file->identity==id && hash(file->bytes)==row["sha256"].toString();
                if (matches)
                    status=writeState=="published" ? "published" : "presentUnconfirmed";
                else
                    status=writeState=="published" ? "stale" : "unknown";
            } else if (writeState=="published") {
                const auto &error=std::get<Error>(current);
                status=directoryIdentity(directory)!=exported["parent"].toString()
                    ? "needsRebind" : error.code==ErrorCode::NotFound ? "missing" : "stale";
            } else {
                status="unknown";
            }
            result.insert("locationRef",row["artifactId"]);
        }
        result.insert("status",status);
        return result;
    }

    Result<QJsonObject> run(const QString &method,const QJsonObject &args) const
    {
        QLockFile lock(catalog()+".lock");
        if (!lock.tryLock(0))
            return Error{ErrorCode::Busy,"Artifact state busy"};
        QJsonObject db{{"format",1},{"rows",QJsonObject{}}};
        QFile persisted(catalog());
        if (persisted.exists()) {
            const auto data=inspect(state,project+".artifacts.json");
            const auto *file=std::get_if<ObservedFile>(&data);
            if (!file || file->bytes.size()>maxCatalog)
                return unavailable;
            db=QJsonDocument::fromJson(file->bytes).object();
            if (db["format"].toInt()!=1 || !db["rows"].isObject())
                return unavailable;
        }
        auto rows=db["rows"].toObject();
        if (args["projectId"]!=project)
            return denied;
        if (method=="register") {
            const auto from=args["source"].toString(), name=args["name"].toString();
            const auto op=args["operationId"].toString(), task=args["taskId"].toString();
            const auto type=args["type"].toString(), artifact=args["artifactId"].toString();
            const auto refs=args["inputs"].toArray();
            if (args.size()!=8 || !validName(from) || !validName(name) ||
                !token.match(op).hasMatch() || !token.match(task).hasMatch() || !token.match(type).hasMatch() ||
                !args["artifactId"].isString() || (!artifact.isEmpty() && !token.match(artifact).hasMatch()) ||
                !args["inputs"].isArray() || refs.size()>16)
                return invalid;
            for (auto ref : refs) {
                const auto input=ref.toObject();
                if (input.size()!=3 || !token.match(input["resourceId"].toString()).hasMatch() ||
                    !token.match(input["revision"].toString()).hasMatch() ||
                    !hashPattern.match(input["sha256"].toString()).hasMatch())
                    return invalid;
            }
            const auto draft=inspect(inbox,from);
            const auto *file=std::get_if<ObservedFile>(&draft);
            if (!file)
                return Error{ErrorCode::Unavailable,"Cannot read artifact inbox source: "+std::get<Error>(draft).message};
            const auto digest=hash(file->bytes);
            const auto fingerprint=hash(encode(args)+digest.toLatin1());
            QString parentVersion;
            int generation=0;
            for (auto it=rows.constBegin();it!=rows.constEnd();++it) {
                const auto row=it.value().toObject();
                if (row["operationId"]==op)
                    return row["requestHash"]==fingerprint ? Result<QJsonObject>(summary(row)) : conflict;
                if (row["artifactId"]==artifact && row["generation"].toInt()>generation) {
                    generation=row["generation"].toInt();
                    parentVersion=row["version"].toString();
                }
            }
            if (rows.size()>=256 || (!artifact.isEmpty() && generation==0))
                return invalid;
            const auto blob=digest+".draft";
            const auto old=inspect(state,blob);
            if (const auto *existing=std::get_if<ObservedFile>(&old)) {
                if (existing->bytes!=file->bytes)
                    return conflict;
            } else {
                if (std::get<Error>(old).code!=ErrorCode::NotFound)
                    return Error{ErrorCode::Unavailable,"Cannot inspect staged artifact: "+std::get<Error>(old).message};
                const auto saved=mw::platform::replaceFile(state+"/"+blob,file->bytes);
                if (auto error=std::get_if<Error>(&saved))
                    return *error;
            }
            const auto version=fresh();
            QJsonObject row{{"projectId",project},{"artifactId",artifact.isEmpty() ? "a-"+fresh() : artifact},
                {"version",version},{"generation",generation+1},{"previous",parentVersion},{"operationId",op},
                {"taskId",task},{"inputs",refs},{"type",type},{"name",name},{"sha256",digest},
                {"bytes",file->bytes.size()},{"requestHash",fingerprint}};
            rows.insert(version,row);
            db["rows"]=rows;
            if (!persist(db))
                return Error{ErrorCode::Unavailable,"Cannot save artifact catalog"};
            return summary(row);
        }
        if (method=="list") {
            const auto offset=args["offset"].toInt(-1),limit=args["limit"].toInt(-1);
            if (args.size()!=3 || offset<0 || offset>rows.size() || limit<1 || limit>16)
                return invalid;
            QJsonArray items;
            auto it=rows.constBegin()+offset;
            while (it!=rows.constEnd() && items.size()<limit) {
                items.append(summary(it.value().toObject()));
                ++it;
            }
            return QJsonObject{{"items",items},{"more",it!=rows.constEnd()}};
        }
        const auto version=args["version"].toString(), artifact=args["artifactId"].toString();
        auto row=rows.value(version).toObject();
        if (row.isEmpty() || row["artifactId"]!=artifact)
            return notFound;
        if (method=="resolve")
            return args.size()==3 ? Result<QJsonObject>(summary(row)) : invalid;
        auto draft=[&](const QJsonObject &entry)->Result<ObservedFile> {
            const auto digest=entry["sha256"].toString();
            if (!hashPattern.match(digest).hasMatch())
                return unavailable;
            auto loaded=inspect(state,digest+".draft");
            const auto *data=std::get_if<ObservedFile>(&loaded);
            return data && hash(data->bytes)==digest ? loaded : Result<ObservedFile>(unavailable);
        };
        const auto loaded=draft(row);
        const auto *data=std::get_if<ObservedFile>(&loaded);
        if (!data)
            return unavailable;
        if (method=="preview") {
            auto previous=draft(rows.value(row["previous"].toString()).toObject());
            auto snippet=[](const QByteArray &bytes){
                const auto prefix=bytes.left(4096);
                const auto text=QString::fromUtf8(prefix);
                return text.contains(QChar(0)) || text.toUtf8()!=prefix
                    ? QString::fromUtf8(u8"无可显示的 UTF-8 预览") : text;
            };
            const auto *old=std::get_if<ObservedFile>(&previous);
            return QJsonObject{{"summary",summary(row)},{"before",old ? snippet(old->bytes) : QString{}},
                               {"after",snippet(data->bytes)},{"truncated",data->bytes.size()>4096 ||
                                (old && old->bytes.size()>4096)}};
        }

        const auto directory=args["directory"].toString(), target=args["target"].toString();
        const auto parent=directoryIdentity(directory);
        if (!validName(target) || parent.isEmpty() || directory==state || directory==inbox)
            return invalid;
        auto existing=row["export"].toObject();
        if (method=="locate") {
            const auto found=inspect(directory,target);
            const auto *file=std::get_if<ObservedFile>(&found);
            if (existing["state"]!="published" || !file || file->identity!=existing["identity"].toString() ||
                hash(file->bytes)!=row["sha256"].toString())
                return conflict;
            existing["directory"]=directory;
            existing["target"]=target;
            existing["parent"]=parent;
            row["export"]=existing;
            rows[version]=row;
            db["rows"]=rows;
            return persist(db) ? Result<QJsonObject>(summary(row)) : unavailable;
        }
        const auto status=existing["state"].toString();
        if (status=="pending" || status=="unknown")
            return unknown;
        if (status=="published")
            return conflict;
        const auto occupied=inspect(directory,target);
        const auto *error=std::get_if<Error>(&occupied);
        if (!error || error->code!=ErrorCode::NotFound)
            return conflict;
        const QJsonObject proposal{{"projectId",project},{"artifactId",artifact},{"version",version},
            {"sha256",row["sha256"]},{"directory",directory},{"target",target},{"parent",parent},
            {"lastAttempt",existing["attempt"]}};
        const auto proof=hash(encode(proposal));
        if (method=="plan")
            return QJsonObject{{"proof",proof},{"sha256",row["sha256"]},{"bytes",row["bytes"]}};
        if (method!="approve" || args["proof"]!=proof)
            return conflict;
        auto publication=proposal;
        publication["attempt"]=fresh();
        auto record=[&](const QString &newState) {
            publication["state"]=newState;
            row["export"]=publication;
            rows[version]=row;
            db["rows"]=rows;
            return persist(db);
        };
        bool attempted=false;
        const auto result=publish(directory,parent,target,data->bytes,[&](const QString &identity){
            publication["identity"]=identity;
            attempted=record("pending");
            return attempted;
        });
        if (const auto *failure=std::get_if<Error>(&result)) {
            if (attempted && !record(failure->code==ErrorCode::Conflict ? "conflict" : "unknown"))
                return unknown;
            return *failure;
        }
        return record("published") ? Result<QJsonObject>(summary(row)) : unknown;
    }
};

class Artifact final : public Plugin {
public:
    Store store;
    QString workspace, writer;
    QStringList readers;
    std::vector<Handle> handles;

    Result<void> activate(Context &context) override
    {
        for (const QString method : {"register","list","resolve"}) {
            const auto service=method=="register" ? writeService : indexService;
            auto handle=context.provide(service,method,[this,method](InvokeContext &invoke,const JsonValue &params,Responder &out){
                const bool allowed=method=="register" ? invoke.caller==writer : readers.contains(invoke.caller);
                if (!allowed || invoke.scope!=workspace)
                    return out.error(denied.code,denied.message);
                if (invoke.cancelled())
                    return false;
                const auto raw=params.toJson();
                const auto *bytes=std::get_if<QByteArray>(&raw);
                if (!params.object() || !bytes || bytes->size()>8192)
                    return out.error(invalid.code,invalid.message);
                auto answer=store.run(method,QJsonDocument::fromJson(*bytes).object());
                if (auto err=std::get_if<Error>(&answer))
                    return out.error(err->code,err->message);
                auto payload=JsonValue::parse(encode(std::get<QJsonObject>(answer)));
                const auto *value=std::get_if<JsonValue>(&payload);
                return value ? out.result(*value) : out.error(unavailable.code,unavailable.message);
            });
            if (auto e=std::get_if<Error>(&handle))
                return *e;
            handles.push_back(std::get<Handle>(std::move(handle)));
        }
        return std::monostate{};
    }

    void deactivate(StopReason) override { handles.clear(); }
};
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args=mw::sdk::serviceArguments(app.arguments(),{"state","project","drafts","workspace","writer","readers"});
    if (args.size()<4 || !projectPattern.match(args[3]).hasMatch() || directoryIdentity(args[2]).isEmpty())
        return 2;
    if (args[1]=="serve") {
        if (args.size()!=8 || directoryIdentity(args[4]).isEmpty() ||
            !token.match(args[5]).hasMatch() || !token.match(args[6]).hasMatch())
            return 2;
        Artifact plugin;
        plugin.store={args[2],args[3],args[4]};
        plugin.workspace=args[5];
        plugin.writer=args[6];
        plugin.readers=args[7].split(',');
        for (const auto &reader : plugin.readers)
            if (!token.match(reader).hasMatch())
                return 2;
        return runPlugin(plugin,{{indexService,writeService},{},{},{}});
    }
    Store store{args[2],args[3],{}};
    const auto command=args[1];
    QJsonObject params{{"projectId",args[3]}};
    if (command=="list" && args.size()==5)
        params={{"projectId",args[3]},{"offset",args[4].toInt()},{"limit",16}};
    else if ((command=="resolve" || command=="preview") && args.size()==6) {
        params["artifactId"]=args[4];
        params["version"]=args[5];
    } else if (((command=="plan" || command=="locate") && args.size()==8) ||
               (command=="approve" && args.size()==9)) {
        params["artifactId"]=args[4];
        params["version"]=args[5];
        params["directory"]=args[6];
        params["target"]=args[7];
        if (command=="approve")
            params["proof"]=args[8];
    } else {
        return 2;
    }
    const auto result=store.run(command,params);
    if (auto error=std::get_if<Error>(&result)) {
        std::fprintf(stderr,"%s\n",errorCodeName(error->code));
        return 3;
    }
    const auto bytes=encode(std::get<QJsonObject>(result));
    return std::fwrite(bytes.constData(),1,size_t(bytes.size()),stdout)==size_t(bytes.size()) ? 0 : 1;
}
