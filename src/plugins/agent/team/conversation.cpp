#include "conversation.h"

#include <QCryptographicHash>
#include <QDateTime>
#include <QFile>
#include <QFileInfo>
#include <QJsonArray>
#include <QJsonDocument>
#include <QRegularExpression>
#include <QSaveFile>
#include <utility>

namespace mw::team {
using namespace core;
namespace {
const Error invalid{ErrorCode::Invalid,"Invalid collaboration record"};
const Error denied{ErrorCode::Denied,"Collaboration roles or evidence are outside their grants"};
const Error conflict{ErrorCode::Conflict,"Collaboration record or version changed"};
const Error busy{ErrorCode::Busy,"The collaboration journal budget is exhausted"};
const Error unavailable{ErrorCode::Unavailable,"Could not read or save collaboration state"};
const QRegularExpression name(R"(\A[A-Za-z][A-Za-z0-9_-]{0,95}\z)");
constexpr int journalBytes=2*1024*1024;
constexpr int recordLimit=64;

bool named(const QString &value) {return name.match(value).hasMatch();}
bool text(const QJsonValue &item,int max)
{
    const auto value=item.toString();
    return !value.trimmed().isEmpty() && value.toUtf8().size()<=max && !value.contains(QChar::Null);
}
QByteArray encode(const QJsonObject &obj) {return QJsonDocument(obj).toJson(QJsonDocument::Compact);}
QString sha(const QByteArray &bytes) {return QString::fromLatin1(QCryptographicHash::hash(bytes,QCryptographicHash::Sha256).toHex());}

bool permits(const QJsonValue &value,const QMap<QString,QString> &resources)
{
    const auto refs=value.toArray();
    if (!value.isArray() || refs.size()>8)
        return false;
    QSet<QString> seen;
    for (const auto &item : refs) {
        const auto ref=item.toObject();
        const auto id=ref["resourceId"].toString();
        if (ref.size()!=2 || seen.contains(id) || !resources.contains(id) || ref["resourceRevision"]!=resources.value(id))
            return false;
        seen.insert(id);
    }
    return true;
}

bool reads(const ConversationAccess &actor,const QJsonObject &row)
{
    const auto author=row["author"].toString();
    return actor.root || author==actor.role || actor.recipients.contains(author) || actor.historical.contains(author);
}

QJsonObject version(const QJsonObject &data,const QString &id,int expected)
{
    const auto versions=data["drafts"].toObject().value(id).toObject()["versions"].toArray();
    for (const auto &item : versions)
        if (item.toObject()["version"]==expected)
            return item.toObject();
    return {};
}

QJsonObject filtered(QJsonObject row,const ConversationAccess &actor)
{
    if (!permits(row["refs"],actor.resources)) {
        row.remove("text");
        row.remove("refs");
        row.insert("evidenceState","stale");
    }
    return row;
}

QJsonObject finalView(QJsonObject row,const ConversationAccess &actor)
{
    if (row.isEmpty())
        return row;
    row=filtered(row,actor);
    QJsonArray findings;
    for (const auto &item : row["findings"].toArray())
        findings.append(filtered(item.toObject(),actor));
    row.insert("findings",findings);
    return row;
}

QJsonArray project(const QJsonObject &rows,const ConversationAccess &actor,bool messages)
{
    QJsonArray visible;
    for (auto item=rows.begin();item!=rows.end();++item) {
        const auto row=item.value().toObject();
        const bool allowed=messages ? (actor.root || row["from"]==actor.role || row["to"]==actor.role) : reads(actor,row);
        if (allowed)
            visible.append(filtered(row,actor));
    }
    return visible;
}

bool validLimits(const QJsonObject &limits)
{
    if (limits.isEmpty())
        return true;
    const int calls=limits["modelCalls"].toInt(-1),time=limits["durationMs"].toInt(-1);
    return limits.size()==2 && calls>=1 && calls<=24 && time>=1000 && time<=600000;
}
}

Conversation::Conversation(QString state):state_(std::move(state)) {}

bool Conversation::save(const QJsonObject &next)
{
    const auto payload=encode(next);
    if (payload.size()>journalBytes)
        return false;
    if (!path_.isEmpty()) {
        QSaveFile file(path_);
        file.setDirectWriteFallback(false);
        if (!file.open(QIODevice::WriteOnly) || file.write(payload)!=payload.size() || !file.commit())
            return false;
    }
    data_=next;
    return true;
}

Result<QJsonObject> Conversation::open(const QString &task,const QString &question,const QJsonObject &limits)
{
    if (!validLimits(limits))
        return invalid;
    const auto identity=sha(question.toUtf8());
    if (!state_.isEmpty())
        path_=state_+"/task-"+sha(task.toUtf8())+".json";
    if (!path_.isEmpty() && QFileInfo(path_).isSymLink())
        return unavailable;
    if (!path_.isEmpty() && QFileInfo::exists(path_)) {
        QFile file(path_);
        if (QFileInfo(file).isSymLink() || !file.open(QIODevice::ReadOnly))
            return unavailable;
        const auto bytes=file.read(journalBytes+1);
        file.close();
        const auto saved=QJsonDocument::fromJson(bytes).object();
        if (bytes.size()>journalBytes || saved["format"]!=1 || saved["taskId"]!=task ||
            saved["questionSha256"]!=identity || !saved["messages"].isObject() ||
            !saved["drafts"].isObject() || !saved["reviews"].isObject() || !saved["limits"].isObject() ||
            !validLimits(saved["limits"].toObject()) || !saved["modelCalls"].isDouble() ||
            !saved["expires"].isDouble())
            return conflict;
        auto restored=saved;
        if (restored["phase"]=="active")
            restored.insert("phase","paused");
        restored.insert("selectedRole",QString{});
        if (restored.take("restoreRebind").toBool() && restored["phase"]=="paused") {
            const auto duration=restored["limits"].toObject()["durationMs"].toInt(600000);
            restored.insert("expires",double(QDateTime::currentMSecsSinceEpoch()+duration));
        }
        if (!save(restored))
            return unavailable;
        return QJsonObject{{"restored",true},{"phase",restored["phase"]}};
    }
    const auto budget=limits.isEmpty() ? QJsonObject{{"modelCalls",24},{"durationMs",600000}} : limits;
    const auto expires=QDateTime::currentMSecsSinceEpoch()+budget["durationMs"].toInt();
    const QJsonObject initial{{"format",1},{"taskId",task},{"questionSha256",identity},{"phase","active"},
        {"limits",budget},{"expires",double(expires)},{"modelCalls",0},{"count",0},{"repeat",0},{"lastProposal",""},
        {"selectedRole",""},{"messages",QJsonObject{}},{"drafts",QJsonObject{}},{"reviews",QJsonObject{}},
        {"final",QJsonObject{}},{"seenEvidence",QJsonObject{}}};
    if (!save(initial))
        return unavailable;
    return QJsonObject{{"restored",false},{"phase","active"}};
}

int Conversation::elapsedLimitMs() const
{
    const auto expires=qint64(data_["expires"].toDouble(0));
    return int(qBound<qint64>(0,expires-QDateTime::currentMSecsSinceEpoch(),600000));
}

int Conversation::modelRemaining() const
{
    return qMax(0,data_["limits"].toObject()["modelCalls"].toInt()-data_["modelCalls"].toInt());
}

bool Conversation::active() const {return data_["phase"]=="active" && elapsedLimitMs()>0;}

Result<int> Conversation::modelUse()
{
    if (!active())
        return denied;
    if (!modelRemaining())
        return busy;
    auto next=data_;
    next.insert("modelCalls",next["modelCalls"].toInt()+1);
    return save(next) ? Result<int>(modelRemaining()) : unavailable;
}

Result<QJsonObject> Conversation::run(const QString &method,const ConversationAccess &actor,const QJsonObject &request)
{
    if (method=="conversation") {
        if (!request.isEmpty())
            return invalid;
        QJsonArray visible;
        const auto drafts=data_["drafts"].toObject();
        for (auto at=drafts.begin();at!=drafts.end();++at) {
            const auto draft=at.value().toObject();
            for (const auto &item : draft["versions"].toArray()) {
                const auto row=item.toObject();
                if (reads(actor,row))
                    visible.append(filtered(row,actor));
            }
        }
        const auto final=data_["final"].toObject();
        const auto answer=finalView(final,actor);
        return QJsonObject{{"taskId",data_["taskId"]},{"phase",data_["phase"]},{"drafts",visible},
            {"messages",project(data_["messages"].toObject(),actor,true)},
            {"reviews",project(data_["reviews"].toObject(),actor,false)},{"final",answer},
            {"selectedRole",data_["selectedRole"]},{"remainingCalls",modelRemaining()}};
    }
    if (method=="finalize" && data_["phase"]=="completed") {
        const auto existing=data_["final"].toObject();
        if (actor.root && request.size()==3 && existing["operationId"]==request["operationId"] &&
            existing["draftId"]==request["draftId"] && existing["version"]==request["version"])
            return finalView(existing,actor);
        return conflict;
    }
    auto next=data_;
    QJsonObject result;
    if (method=="resume") {
        if (!actor.root || next["phase"]!="paused" || !request.isEmpty() || !elapsedLimitMs())
            return denied;
        next.insert("phase","active");
        next.insert("repeat",0);
        next.insert("lastProposal",QString{});
        result={{"phase","active"}};
    } else if (method=="stop") {
        if (!actor.root || !request.isEmpty() || next["phase"]=="completed")
            return denied;
        next.insert("phase","stopped");
        result={{"phase","stopped"}};
    } else if (!active()) {
        return denied;
    } else if (method=="selectAnswerer") {
        const auto selected=request["roleId"].toString();
        if (!actor.root || request.size()!=1 || (selected!=actor.role && !actor.recipients.contains(selected)))
            return denied;
        next.insert("selectedRole",selected);
        result={{"roleId",selected}};
    } else if (method=="send") {
        const auto to=request["to"].toString(),message=request["messageId"].toString();
        if (request.size()!=4 || !named(message) || !text(request["text"],4096))
            return invalid;
        if (!actor.recipients.contains(to) || !permits(request["refs"],actor.resources) ||
            !permits(request["refs"],actor.recipients.value(to)))
            return denied;
        auto messages=next["messages"].toObject();
        auto row=request;
        row.insert("from",actor.role);
        if (messages.contains(message))
            return messages.value(message).toObject()==row ? Result<QJsonObject>(row) : conflict;
        if (messages.size()>=recordLimit)
            return busy;
        messages.insert(message,row);
        next.insert("messages",messages);
        result=row;
    } else if (method=="saveDraft") {
        const auto id=request["draftId"].toString(),kind=request["fromDraft"].toString();
        const int expected=request["expected"].toInt(-1);
        const bool branching=request.contains("fromDraft");
        if (request.size()!=(branching ? 6 : 4) || !named(id) || expected<0 || !text(request["text"],8192) ||
            !permits(request["refs"],actor.resources))
            return invalid;
        auto drafts=next["drafts"].toObject();
        auto draft=drafts.value(id).toObject();
        auto versions=draft["versions"].toArray();
        const auto head=draft["head"].toInt();
        if (branching) {
            const auto origin=version(data_,kind,request["fromVersion"].toInt(-1));
            if (drafts.contains(id) || expected!=0 || origin.isEmpty() || !reads(actor,origin) ||
                !permits(origin["refs"],actor.resources))
                return denied;
        } else if (drafts.contains(id)) {
            const auto current=version(data_,id,head);
            if (current.isEmpty() || !reads(actor,current) || !permits(current["refs"],actor.resources))
                return denied;
        }
        if (expected>versions.size() || versions.size()>=recordLimit || next["count"].toInt()>=recordLimit)
            return conflict;
        auto row=request;
        row.insert("author",actor.role);
        for (const auto &item : versions) {
            auto existing=item.toObject();
            existing.remove("version");
            existing.remove("status");
            if (existing==row)
                return item.toObject();
        }
        const auto status=expected==head ? "current" : "conflict";
        row.insert("version",versions.size()+1);
        row.insert("status",status);
        if (expected==head)
            draft.insert("head",versions.size()+1);
        versions.append(row);
        draft.insert("versions",versions);
        drafts.insert(id,draft);
        next.insert("drafts",drafts);
        next.insert("count",next["count"].toInt()+1);
        result=row;
    } else if (method=="reviewDraft") {
        const auto id=request["reviewId"].toString(),finding=request["finding"].toString();
        const auto row=version(next,request["draftId"].toString(),request["version"].toInt(-1));
        if (request.size()!=6 || !named(id) || !text(request["text"],4096) ||
            (finding!="wrongMetric" && finding!="staleTest" && finding!="dispute" && finding!="verified"))
            return invalid;
        if (row.isEmpty() || !reads(actor,row) || !permits(request["refs"],actor.resources))
            return denied;
        auto reviews=next["reviews"].toObject();
        result=request;
        result.insert("author",actor.role);
        if (reviews.contains(id))
            return reviews.value(id).toObject()==result ? Result<QJsonObject>(result) : conflict;
        if (reviews.size()>=recordLimit)
            return busy;
        reviews.insert(id,result);
        next.insert("reviews",reviews);
    } else if (method=="propose") {
        if (request.size()!=2 || !text(request["text"],4096) || !permits(request["refs"],actor.resources))
            return invalid;
        auto seen=next["seenEvidence"].toObject();
        bool newEvidence=false;
        for (const auto &item : request["refs"].toArray()) {
            const auto citation=item.toObject();
            const auto resource=citation["resourceId"].toString(), revision=citation["resourceRevision"].toString();
            if (seen.value(resource)!=revision) {
                seen.insert(resource,revision);
                newEvidence=true;
            }
        }
        if (newEvidence) {
            next.insert("lastProposal",QString{});
            next.insert("seenEvidence",seen);
        }
        const auto signature=sha(encode(request));
        const int repeat=next["lastProposal"]==signature ? next["repeat"].toInt()+1 : 1;
        next.insert("lastProposal",signature);
        next.insert("repeat",repeat);
        if (repeat>=3)
            next.insert("phase","paused");
        result={{"phase",next["phase"]},{"repeat",repeat}};
    } else if (method=="finalize") {
        const auto draft=request["draftId"].toString(),operation=request["operationId"].toString();
        const auto selected=next["selectedRole"].toString();
        const auto expected=version(next,draft,request["version"].toInt(-1));
        if (request.size()!=3 || !actor.root || !named(operation) || expected.isEmpty() ||
            selected.isEmpty() || expected["author"]!=selected || !permits(expected["refs"],actor.resources) ||
            (selected!=actor.role && !actor.recipients.contains(selected)))
            return denied;
        const auto row=next["drafts"].toObject().value(draft).toObject();
        if (row["head"]!=request["version"])
            return conflict;
        const auto reviews=next["reviews"].toObject();
        QJsonArray findings;
        for (const auto &item : reviews) {
            const auto note=item.toObject();
            if (note["finding"]!="verified")
                findings.append(note);
        }
        result={{"operationId",operation},{"draftId",draft},{"version",expected["version"]},
            {"author",selected},{"text",expected["text"]},{"refs",expected["refs"]},{"findings",findings}};
        next.insert("final",result);
        next.insert("phase","completed");
    } else {
        return invalid;
    }
    if (!save(next))
        return unavailable;
    return method=="finalize" ? finalView(result,actor) : result;
}
}
