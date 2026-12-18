#include "selection.h"
#include "plugins/policy/candidate/policy.h"
#include <QDateTime>
#include <QFile>
#include <QFileInfo>
#include <QJsonArray>
#include <QJsonDocument>
#include <QLockFile>
#include <QRegularExpression>
#include <QSaveFile>

namespace mw::policy {
using namespace core;
namespace {
const Error invalid{ErrorCode::Invalid,"Invalid policy selection request"};
const Error denied{ErrorCode::Denied,"Trial or policy approval is unavailable"};
const Error conflict{ErrorCode::Conflict,"Policy selection changed"};
const Error unavailable{ErrorCode::Unavailable,"Policy selection state is unavailable"};
const Error busy{ErrorCode::Busy,"Policy selection has another writer"};
const QRegularExpression token(R"(\A[a-z][a-z0-9-]{0,63}\z)");
const QRegularExpression operation(R"(\A[0-9a-f]{32}\z)");
constexpr int maxFile=1024*1024,maxPins=64,maxCandidates=16,maxReceipts=96,maxRevision=1000000000;

bool integer(const QJsonValue &value,qint64 lo,qint64 hi)
{
    const auto number=value.toDouble(-1);
    return number>=lo && number<=hi && number==static_cast<qint64>(number);
}

QJsonObject baseline(const QString &scope)
{
    return {{"format",1},{"scope",scope},{"role",QJsonObject{}},{"retrieval",QJsonObject{}}};
}

std::optional<QJsonObject> read(const QString &path)
{
    QFile file(path);
    const QFileInfo info(path);
    if (!info.isFile() || info.isSymLink() || !file.open(QIODevice::ReadOnly))
        return {};
    const auto raw=file.read(maxFile+1);
    const auto decoded=raw.size()<=maxFile && file.atEnd() ? JsonValue::parse(raw) : Result<JsonValue>(invalid);
    const auto *value=std::get_if<JsonValue>(&decoded);
    if (!value || !value->object())
        return {};
    return QJsonDocument::fromJson(raw).object();
}

bool keep(const QString &path,const QJsonObject &value)
{
    if (QFileInfo(path).isSymLink())
        return false;
    QSaveFile file(path);
    file.setDirectWriteFallback(false);
    const auto bytes=QJsonDocument(value).toJson(QJsonDocument::Compact);
    return bytes.size()<=maxFile && file.open(QIODevice::WriteOnly) &&
        file.write(bytes)==bytes.size() && file.commit();
}

bool reference(const QJsonValue &value,const QJsonObject &proposals)
{
    return value.isString() && (value.toString().isEmpty() || proposals.contains(value.toString()));
}

std::optional<QJsonObject> load(const QString &path,const QString &scope)
{
    const QFileInfo file(path);
    if (file.isSymLink())
        return {};
    if (!file.exists())
        return QJsonObject{{"format",1},{"scope",scope},{"revision",0},{"generation",0},{"floor",0},
            {"active",QString{}},{"trial",QJsonObject{}},{"proposals",QJsonObject{}},{"tasks",QJsonObject{}},
            {"receipts",QJsonObject{}},{"restoredFrom",QString{}}};
    const auto state=read(path);
    if (!state || state->size()!=11 || state->value("format")!=1 || state->value("scope")!=scope)
        return {};
    const auto revision=state->value("revision"),generation=state->value("generation"),floor=state->value("floor");
    if (!integer(revision,0,maxRevision) || !integer(generation,0,revision.toInt()) || !integer(floor,0,generation.toInt()) ||
        !state->value("trial").isObject() || !state->value("proposals").isObject() ||
        !state->value("tasks").isObject() || !state->value("receipts").isObject() ||
        !state->value("restoredFrom").isString())
        return {};
    const auto proposals=state->value("proposals").toObject(),trial=state->value("trial").toObject();
    const auto tasks=state->value("tasks").toObject(),receipts=state->value("receipts").toObject();
    if (!reference(state->value("active"),proposals) || proposals.size()>maxCandidates ||
        tasks.size()>maxPins || receipts.size()>maxReceipts)
        return {};
    for (auto it=proposals.begin();it!=proposals.end();++it) {
        const auto row=it.value().toObject();
        if (!pinned(row,scope) || row["candidateSha256"]!=it.key() || row["baseline"]!=baseline(scope))
            return {};
    }
    if (!trial.isEmpty() && (trial.size()!=3 || !reference(trial["candidateSha256"],proposals) ||
        trial["candidateSha256"].toString().isEmpty() || !token.match(trial["taskId"].toString()).hasMatch() ||
        !integer(trial["expiresAt"],1,4102444800LL)))
        return {};
    for (auto it=tasks.begin();it!=tasks.end();++it) {
        const auto row=it.value().toObject();
        if (!token.match(it.key()).hasMatch() || row.size()!=3 || !reference(row["candidateSha256"],proposals) ||
            !integer(row["generation"],0,generation.toInt()) || !integer(row["expiresAt"],0,4102444800LL))
            return {};
    }
    for (auto it=receipts.begin();it!=receipts.end();++it) {
        const auto row=it.value().toObject(),result=row["result"].toObject();
        if (!operation.match(it.key()).hasMatch() || row.size()!=2 || !digest(row["requestSha256"].toString()) ||
            !integer(result["revision"],1,revision.toInt()))
            return {};
    }
    const auto restored=state->value("restoredFrom").toString();
    return restored.isEmpty() || digest(restored) ? state : std::nullopt;
}

QJsonObject publicState(const QJsonObject &state)
{
    return {{"scope",state["scope"]},{"revision",state["revision"]},{"generation",state["generation"]},
        {"active",state["active"]},{"trial",state["trial"]},{"restoredFrom",state["restoredFrom"]}};
}

bool current(const QJsonObject &record,const QJsonObject &state,qint64 now)
{
    return (record["candidateSha256"].toString().isEmpty() || record["generation"].toInt()>=state["floor"].toInt()) &&
        (record["expiresAt"].toDouble()==0.0 || record["expiresAt"].toDouble()>now);
}

QJsonObject choice(const QJsonObject &state,const QString &task,qint64 now)
{
    const auto trial=state["trial"].toObject();
    if (!trial.isEmpty() && trial["taskId"]==task && trial["expiresAt"].toDouble()>now)
        return {{"candidateSha256",trial["candidateSha256"]},{"generation",state["generation"]},{"expiresAt",trial["expiresAt"]}};
    return {{"candidateSha256",state["active"]},{"generation",state["generation"]},{"expiresAt",0}};
}

Result<QJsonObject> wanted(const QJsonObject &state,const QString &reports,const QString &scope,
                          const evaluation::Fixture &fixture,const QString &method,const QJsonObject &args,qint64 now)
{
    if (method=="trial") {
        const auto proposal=args["candidate"].toObject();
        const auto reportDigest=args["reportSha256"].toString(),task=args["taskId"].toString();
        if (args.size()!=6 || !pinned(proposal,scope) || proposal["baseline"]!=baseline(scope) ||
            !digest(reportDigest) || !token.match(task).hasMatch() || !integer(args["expiresAt"],now+1,now+3600))
            return invalid;
        const auto actual=read(reports+"/"+reportDigest+".json");
        if (!actual || actual->value("reportSha256")!=reportDigest ||
            !evaluation::reportPin(*actual,proposal["candidateSha256"].toString(),fixture.fingerprint))
            return denied;
        const auto comparable=evaluation::compare(fixture,proposal,scope);
        const auto *expected=std::get_if<QJsonObject>(&comparable);
        if (!expected || *expected!=*actual || actual->value("decision")=="rejected")
            return denied;
        return proposal;
    }
    QString pin;
    if (method=="promote") {
        const auto trial=state["trial"].toObject();
        pin=args["candidateSha256"].toString();
        if (args.size()!=4 || pin.isEmpty() || trial["candidateSha256"]!=pin ||
            trial["taskId"]!=args["taskId"] || trial["expiresAt"].toDouble()<=now)
            return denied;
    } else if (method=="pin" || method=="resolve") {
        const auto task=args["taskId"].toString();
        if (!token.match(task).hasMatch() || args.size()!=(method=="pin" ? 1 : 3))
            return invalid;
        const auto tasks=state["tasks"].toObject();
        const auto saved=tasks.value(task).toObject();
        if (method=="resolve" && saved.isEmpty())
            return denied;
        const auto record=saved.isEmpty() ? choice(state,task,now) : saved;
        if (!current(record,state,now))
            return QJsonObject{};
        pin=record["candidateSha256"].toString();
    }
    return pin.isEmpty() ? QJsonObject{} : state["proposals"].toObject().value(pin).toObject();
}

QJsonObject backup(const QJsonObject &state)
{
    QJsonObject value{{"format",1},{"scope",state["scope"]},{"generation",state["generation"]},
        {"active",state["active"]},{"trial",state["trial"]}};
    value.insert("sha256",hash(value));
    return value;
}
}

Selection::Selection(QString state,QString reports,QString scope,evaluation::Fixture fixture)
    :state_(std::move(state)+"/"+scope+".selection.json"),reports_(std::move(reports)),scope_(std::move(scope)),
     fixture_(std::move(fixture)) {}

Result<QJsonObject> Selection::review(const QString &method,const QJsonObject &arguments) const
{
    QLockFile lock(state_+".lock");
    lock.setStaleLockTime(0);
    if (!lock.tryLock(0))
        return busy;
    const auto state=load(state_,scope_);
    if (!state)
        return unavailable;
    const auto prior=state->value("receipts").toObject().value(arguments["operationId"].toString()).toObject();
    if (!prior.isEmpty())
        return prior["requestSha256"]==hash({{"method",method},{"arguments",arguments}}) ?
            Result<QJsonObject>(QJsonObject{}) : conflict;
    return wanted(*state,reports_,scope_,fixture_,method,arguments,QDateTime::currentSecsSinceEpoch());
}

Result<QJsonObject> Selection::call(const QString &method,const QJsonObject &args,const QString &live) const
{
    QLockFile lock(state_+".lock");
    lock.setStaleLockTime(0);
    if (!lock.tryLock(0))
        return busy;
    auto state=load(state_,scope_);
    if (!state)
        return unavailable;
    if (method=="status" || method=="backup") {
        if (!args.isEmpty())
            return invalid;
        return method=="status" ? publicState(*state) : backup(*state);
    }
    const auto now=QDateTime::currentSecsSinceEpoch();
    auto tasks=state->value("tasks").toObject(),proposals=state->value("proposals").toObject();
    auto receipts=state->value("receipts").toObject();
    const auto revision=state->value("revision").toInt(),generation=state->value("generation").toInt();
    const auto requestId=args["operationId"].toString(),task=args["taskId"].toString();
    const auto fingerprint=hash({{"method",method},{"arguments",args}});
    if (method!="pin" && method!="resolve") {
        if (!operation.match(requestId).hasMatch() || !integer(args["expectedRevision"],0,maxRevision))
            return invalid;
        const auto prior=receipts.value(requestId).toObject();
        if (!prior.isEmpty())
            return prior["requestSha256"]==fingerprint ? Result<QJsonObject>(prior["result"].toObject()) : conflict;
        if (args["expectedRevision"]!=revision)
            return conflict;
    }
    const auto reviewed=wanted(*state,reports_,scope_,fixture_,method,args,now);
    if (const auto *error=std::get_if<Error>(&reviewed))
        return *error;
    const auto proposal=std::get<QJsonObject>(reviewed);
    const auto pin=proposal["candidateSha256"].toString();
    const auto liveMatches=pin.isEmpty() || pin==live;
    if (method=="resolve" || method=="pin") {
        const auto saved=tasks.value(task).toObject();
        const auto record=saved.isEmpty() ? choice(*state,task,now) : saved;
        if (!current(record,*state,now) || !liveMatches)
            return QJsonObject{{"taskId",task},{"state","paused"},{"generation",record["generation"]}};
        if (method=="resolve") {
            const auto &selected=pin.isEmpty() ? baseline(scope_) : proposal["policy"].toObject();
            const auto chosen=selection(selected,args["feature"].toString(),args["sample"].toString());
            if (chosen.isEmpty())
                return invalid;
            return QJsonObject{{"taskId",task},{"state","ready"},{"generation",record["generation"]},
                {"candidateSha256",pin},{"choice",chosen}};
        }
        if (saved.isEmpty()) {
            if (tasks.size()>=maxPins || revision>=maxRevision)
                return unavailable;
            tasks.insert(task,record);
            state->insert("revision",revision+1);
            state->insert("tasks",tasks);
            if (!keep(state_,*state))
                return unavailable;
        }
        return QJsonObject{{"taskId",task},{"state","ready"},{"generation",record["generation"]},{"candidateSha256",pin}};
    }

    if (revision>=maxRevision)
        return unavailable;
    if (method=="trial") {
        if (!liveMatches || tasks.contains(task) || state->value("trial").toObject()["expiresAt"].toDouble()>now ||
            (!proposals.contains(pin) && proposals.size()>=maxCandidates))
            return denied;
        proposals.insert(pin,proposal);
        state->insert("proposals",proposals);
        state->insert("trial",QJsonObject{{"candidateSha256",pin},{"taskId",task},{"expiresAt",args["expiresAt"]}});
        state->insert("generation",generation+1);
    } else if (method=="promote") {
        if (!liveMatches)
            return denied;
        const auto trialTask=tasks.value(task).toObject();
        if (trialTask.isEmpty() || trialTask["candidateSha256"]!=pin || !current(trialTask,*state,now))
            return denied;
        state->insert("active",pin);
        state->insert("trial",QJsonObject{});
        state->insert("generation",generation+1);
    } else if (method=="stop" || method=="rollback" || method=="restore") {
        if (args.size()!=(method=="restore" ? 3 : 2))
            return invalid;
        if (method=="restore") {
            auto incoming=args["snapshot"].toObject();
            const auto original=incoming.value("sha256").toString();
            incoming.remove("sha256");
            if (incoming.size()!=5 || incoming["scope"]!=scope_ || incoming["format"]!=1 ||
                !digest(original) || hash(incoming)!=original)
                return denied;
            state->insert("restoredFrom",original);
        }
        state->insert("active",QString{});
        state->insert("trial",QJsonObject{});
        state->insert("generation",generation+1);
        state->insert("floor",generation+1);
    } else if (method=="release") {
        if (args.size()!=3 || !token.match(task).hasMatch())
            return invalid;
        tasks.remove(task);
        state->insert("tasks",tasks);
    } else {
        return invalid;
    }

    state->insert("revision",revision+1);
    const auto reply=publicState(*state);
    if (receipts.size()>=maxReceipts) {
        auto oldest=receipts.begin();
        for (auto it=receipts.begin();it!=receipts.end();++it)
            if (it.value().toObject()["result"].toObject()["revision"].toInt()<
                oldest.value().toObject()["result"].toObject()["revision"].toInt())
                oldest=it;
        receipts.erase(oldest);
    }
    receipts.insert(requestId,QJsonObject{{"requestSha256",fingerprint},{"result",reply}});
    state->insert("receipts",receipts);
    return keep(state_,*state) ? Result<QJsonObject>(reply) : unavailable;
}
}
