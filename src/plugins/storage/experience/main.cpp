#include "plugins/storage/knowledge/source.h"
#include "sdk/entry_arguments.h"
#include "sdk/plugin_host.h"

#include <QCoreApplication>
#include <QDateTime>
#include <QJsonDocument>
#include <QLockFile>
#include <QSaveFile>
#include <cstdio>
#include <vector>

namespace {
using namespace mw::core;
using namespace mw::sdk;
using namespace mw::storage::knowledge;
const QString service="experience.store@1";
const QStringList methods{"status","list","configure","propose","invalidate"};
const QRegularExpression project(R"(\Ap-[0-9a-f]{32}\z)");
const QRegularExpression operation(R"(\A[0-9a-f]{32}\z)");
const QRegularExpression token(R"(\A[A-Za-z][A-Za-z0-9_.-]{0,79}\z)");
const QRegularExpression sha256(R"(\A[0-9a-f]{64}\z)");
const Error invalid{ErrorCode::Invalid,"Invalid experience request"};
const Error denied{ErrorCode::Denied,"Experience is outside the current project approval"};
const Error stale{ErrorCode::Conflict,"Experience approval or revision changed"};
const Error unavailable{ErrorCode::Unavailable,"Experience state is unavailable"};
const Error busy{ErrorCode::Busy,"Experience store is busy"};
constexpr int maxBytes=384*1024, maxEntries=128, maxReceipts=320, maxRevision=1000000000, maxDays=90;

QByteArray encode(const QJsonObject &value) {return QJsonDocument(value).toJson(QJsonDocument::Compact);}

std::optional<QJsonObject> parse(const QByteArray &bytes)
{
    const auto parsed=JsonValue::parse(bytes);
    const auto value=std::get_if<JsonValue>(&parsed);
    return value && value->object() ? std::optional<QJsonObject>(QJsonDocument::fromJson(bytes).object()) : std::nullopt;
}

std::optional<QJsonObject> load(const QString &path)
{
    const QFileInfo info(path);
    if (info.isSymLink())
        return {};
    if (!info.exists())
        return QJsonObject{{"format",1},{"enabled",false},{"revision",0},
                           {"entries",QJsonObject{}},{"receipts",QJsonObject{}}};
    QFile file(path);
    if (!info.isFile() || !file.open(QIODevice::ReadOnly))
        return {};
    const auto raw=file.read(maxBytes+1);
    return raw.size()<=maxBytes && file.atEnd() ? parse(raw) : std::nullopt;
}

bool save(const QString &path,const QJsonObject &state)
{
    const auto raw=encode(state);
    QSaveFile file(path);
    file.setDirectWriteFallback(false);
    return raw.size()<=maxBytes && file.open(QIODevice::WriteOnly) &&
        file.write(raw)==raw.size() && file.commit();
}

bool integer(const QJsonValue &value,qint64 lo,qint64 hi)
{
    const auto number=value.toDouble(-1);
    return number>=lo && number<=hi && number==static_cast<qint64>(number);
}

bool sourceRef(const QJsonObject &source,const QString &scope)
{
    const auto kind=source["kind"].toString();
    return source.size()==7 && source["scope"]==scope && (kind=="knowledge" || kind=="memory") &&
        safeId(source["id"].toString()) && operation.match(source["revision"].toString()).hasMatch() &&
        sha256.match(source["sha256"].toString()).hasMatch() &&
        integer(source["paragraph"],1,documentLimit) && integer(source["startUtf16"],0,documentLimit);
}

bool conditionValid(const QJsonObject &condition)
{
    const auto feature=condition["feature"].toString();
    return condition.size()==3 && (feature=="retrieval" || feature=="role") &&
        token.match(condition["sample"].toString()).hasMatch() &&
        token.match(condition["prefer"].toString()).hasMatch();
}

class Store {
public:
    Store(const QString &directory,const QString &sources,const QString &authority,QString scope)
        : path_(directory+"/"+scope+".experience.json"),scope_(std::move(scope)),
          knowledge_(sources,authority,scope_,"knowledge"),memory_(sources,authority,scope_,"memory") {}

    Result<QJsonObject> run(const QString &method,const QJsonObject &request)
    {
        QLockFile lock(path_+".lock");
        lock.setStaleLockTime(0);
        if (!lock.tryLock(0))
            return busy;
        auto stored=load(path_);
        if (!stored || !valid(*stored))
            return unavailable;

        auto entries=stored->value("entries").toObject(),receipts=stored->value("receipts").toObject();
        const auto revision=stored->value("revision").toInt();
        const auto enabled=stored->value("enabled").toBool();
        if (method=="status" || method=="list")
            return inspect(method,request,entries,revision,enabled);
        const auto requestId=request["operationId"].toString();
        if (!operation.match(requestId).hasMatch() || !integer(request["expectedRevision"],0,maxRevision))
            return invalid;
        const auto fingerprint=contentDigest(method.toUtf8()+QByteArray(1,'\0')+encode(request));
        const auto previous=receipts.value(requestId).toObject();
        if (!previous.isEmpty())
            return previous["fingerprint"]==fingerprint ? Result<QJsonObject>(previous["result"].toObject()) : stale;
        if (request["expectedRevision"]!=revision)
            return stale;
        if (revision>=maxRevision)
            return unavailable;

        QJsonObject reply{{"revision",revision+1}};
        if (method=="configure") {
            if (request.size()!=3 || !request["enabled"].isBool())
                return invalid;
            stored->insert("enabled",request["enabled"]);
            reply.insert("enabled",request["enabled"]);
        } else if (method=="invalidate") {
            const auto id=request["experienceId"].toString();
            if (request.size()!=3 || !operation.match(id).hasMatch())
                return invalid;
            if (!entries.contains(id))
                return denied;
            auto row=entries.value(id).toObject();
            row.insert("invalidated",true);
            entries.insert(id,row);
            reply.insert("experienceId",id);
        } else if (method=="propose") {
            if (!enabled || request["temporary"]!=false || request["scope"]!=scope_)
                return denied;
            if (entries.size()>=maxEntries)
                return unavailable;
            if (entries.contains(requestId))
                return stale;
            const auto row=proposal(request,requestId);
            if (const auto *error=std::get_if<Error>(&row))
                return *error;
            entries.insert(requestId,std::get<QJsonObject>(row));
            reply.insert("experienceId",requestId);
        } else {
            return invalid;
        }
        if (receipts.size()>=maxReceipts) {
            QString oldest;
            auto first=revision;
            for (auto it=receipts.begin();it!=receipts.end();++it) {
                const auto value=it.value().toObject()["result"].toObject()["revision"].toInt();
                if (value<=first) {
                    oldest=it.key();
                    first=value;
                }
            }
            receipts.remove(oldest);
        }
        receipts.insert(requestId,QJsonObject{{"fingerprint",fingerprint},{"result",reply}});
        stored->insert("entries",entries);
        stored->insert("receipts",receipts);
        stored->insert("revision",revision+1);
        return save(path_,*stored) ? Result<QJsonObject>(reply) : unavailable;
    }

private:
    QString path_,scope_;
    Corpus knowledge_,memory_;

    Result<QJsonObject> current(const QJsonObject &source)
    {
        auto &corpus=source["kind"]=="knowledge" ? knowledge_ : memory_;
        return corpus.call("check",{{"refs",QJsonArray{source}}});
    }

    Result<QJsonObject> proposal(const QJsonObject &request,const QString &id)
    {
        const auto source=request["source"].toObject(),condition=request["condition"].toObject();
        const auto correction=request["correction"].toString(),session=request["sessionId"].toString();
        const auto expires=request["expiresAt"];
        const auto now=QDateTime::currentSecsSinceEpoch();
        if (request.size()!=9 || !sourceRef(source,scope_) || !conditionValid(condition) ||
            !token.match(session).hasMatch() || correction.trimmed().isEmpty() ||
            correction.contains(QChar::Null) || correction.toUtf8().size()>1024 ||
            !integer(expires,now+1,now+maxDays*86400))
            return invalid;
        const auto checked=current(source);
        if (const auto *error=std::get_if<Error>(&checked))
            return *error;
        return QJsonObject{{"experienceId",id},{"scope",scope_},{"source",source},
            {"condition",condition},{"sessionId",session},{"correctionSha256",contentDigest(correction.toUtf8())},
            {"expiresAt",expires},{"invalidated",false}};
    }

    Result<QJsonObject> inspect(const QString &method,const QJsonObject &request,
                                const QJsonObject &entries,int revision,bool enabled)
    {
        if (!request.isEmpty())
            return invalid;
        QJsonObject result{{"enabled",enabled},{"revision",revision}};
        if (method=="status")
            return result;
        QJsonArray active;
        const auto now=QDateTime::currentSecsSinceEpoch();
        if (enabled) {
            for (const auto &value : entries) {
                const auto row=value.toObject();
                if (row["invalidated"]==true || row["expiresAt"].toDouble()<=now)
                    continue;
                auto checked=current(row["source"].toObject());
                if (std::holds_alternative<QJsonObject>(checked))
                    active.append(row);
                else if (std::get<Error>(checked).code!=ErrorCode::Denied)
                    return std::get<Error>(checked);
            }
        }
        result.insert("entries",active);
        return result;
    }

    bool valid(const QJsonObject &state) const
    {
        const auto entries=state["entries"].toObject(),receipts=state["receipts"].toObject();
        if (state.size()!=5 || state["format"]!=1 || !state["enabled"].isBool() ||
            !state["entries"].isObject() || !state["receipts"].isObject() ||
            !integer(state["revision"],0,maxRevision) || receipts.size()!=qMin(maxReceipts,state["revision"].toInt()) ||
            entries.size()>maxEntries)
            return false;
        for (auto it=entries.begin();it!=entries.end();++it) {
            const auto row=it.value().toObject();
            if (!operation.match(it.key()).hasMatch() || row.size()!=8 || row["experienceId"]!=it.key() ||
                row["scope"]!=scope_ || !sourceRef(row["source"].toObject(),scope_) ||
                !conditionValid(row["condition"].toObject()) || !token.match(row["sessionId"].toString()).hasMatch() ||
                !sha256.match(row["correctionSha256"].toString()).hasMatch() || !row["invalidated"].isBool() ||
                !integer(row["expiresAt"],1,4102444800LL))
                return false;
        }
        for (auto it=receipts.begin();it!=receipts.end();++it) {
            const auto receipt=it.value().toObject(),reply=receipt["result"].toObject();
            if (!operation.match(it.key()).hasMatch() || receipt.size()!=2 ||
                !sha256.match(receipt["fingerprint"].toString()).hasMatch() ||
                reply.size()!=2 || !integer(reply["revision"],state["revision"].toInt()-receipts.size()+1,
                                            state["revision"].toInt()) ||
                (!reply["enabled"].isBool() && !operation.match(reply["experienceId"].toString()).hasMatch()))
                return false;
        }
        return true;
    }
};

class Experience final : public Plugin {
public:
    Experience(Store &store,QString scope,QString writer,QString reader)
        :store_(store),scope_(std::move(scope)),writer_(std::move(writer)),reader_(std::move(reader)) {}

    Result<void> activate(Context &context) override
    {
        for (const auto &method : methods) {
            auto handle=context.provide(service,method,[this,method](InvokeContext &invoke,const JsonValue &args,Responder &reply) {
                const auto reading=method=="list" || method=="status";
                if (invoke.scope!=scope_ || (invoke.caller!=writer_ && !(reading && invoke.caller==reader_))) {
                    reply.error(denied.code,denied.message);
                    return;
                }
                if (invoke.cancelled())
                    return;
                const auto raw=args.toJson();
                const auto data=std::get_if<QByteArray>(&raw);
                const auto request=data && data->size()<=8192 ? parse(*data) : std::nullopt;
                const auto result=request ? store_.run(method,*request) : Result<QJsonObject>(invalid);
                if (const auto *error=std::get_if<Error>(&result)) {
                    reply.error(error->code,error->message);
                } else {
                    const auto response=JsonValue::parse(encode(std::get<QJsonObject>(result)));
                    if (const auto *value=std::get_if<JsonValue>(&response))
                        reply.result(*value);
                    else
                        reply.error(unavailable.code,unavailable.message);
                }
            });
            if (const auto *error=std::get_if<Error>(&handle))
                return *error;
            handles_.push_back(std::get<Handle>(std::move(handle)));
        }
        return std::monostate{};
    }
    void deactivate(StopReason) override {handles_.clear();}
private:
    Store &store_;
    QString scope_,writer_,reader_;
    std::vector<Handle> handles_;
};
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args=serviceArguments(app.arguments(),{"state","sources","authority","scope","writer","reader"});
    if (args.size()<6 || !project.match(args[5]).hasMatch())
        return 2;
    const auto state=stateDirectory(args[2]),sources=stateDirectory(args[3]),authority=stateDirectory(args[4]);
    if (state.isEmpty() || sources.isEmpty() || authority.isEmpty() || sources==authority ||
        state==sources || state==authority)
        return 2;
    Store store(state,sources,authority,args[5]);
    if (args[1]=="serve") {
        if (args.size()!=8 || !token.match(args[6]).hasMatch() || !token.match(args[7]).hasMatch())
            return 2;
        Experience plugin(store,args[5],args[6],args[7]);
        return runPlugin(plugin,{{service},{},{},{}});
    }
    if (args.size()!=6 || !methods.contains(args[1]))
        return 2;
    QFile input;
    if (!input.open(stdin,QIODevice::ReadOnly))
        return 2;
    const auto raw=input.read(8193);
    const auto request=raw.size()<=8192 ? parse(raw) : std::nullopt;
    if (!request)
        return 2;
    const auto result=store.run(args[1],*request);
    if (const auto *error=std::get_if<Error>(&result)) {
        std::fprintf(stderr,"%s\n",errorCodeName(error->code));
        return 3;
    }
    const auto bytes=encode(std::get<QJsonObject>(result));
    return std::fwrite(bytes.constData(),1,static_cast<size_t>(bytes.size()),stdout)==static_cast<size_t>(bytes.size()) ? 0 : 1;
}
