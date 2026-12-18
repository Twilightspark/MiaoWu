#include "policy.h"
#include <QCryptographicHash>
#include <QJsonDocument>
#include <QMap>
#include <QRegularExpression>
#include <QSet>

namespace mw::policy {
using namespace core;
namespace {
const QRegularExpression projectPattern(R"(\Ap-[0-9a-f]{32}\z)");
const QRegularExpression digestPattern(R"(\A[0-9a-f]{64}\z)");
const QRegularExpression uuidPattern(R"(\A[0-9a-f]{32}\z)");
const QRegularExpression samplePattern(R"(\A[a-z][a-z0-9-]{0,39}\z)");
const QRegularExpression sourcePattern(R"(\A[A-Za-z][A-Za-z0-9_-]{0,63}\z)");
const QStringList features{"retrieval","role"};
const QSet<QString> rank{"exact","recent","authority"};
const QSet<QString> roles{"direct","reviewer","specialist"};
const Error invalid{ErrorCode::Invalid,"Invalid declarative policy"};
const Error denied{ErrorCode::Denied,"No current experience authorizes this candidate"};
const Error stale{ErrorCode::Conflict,"Candidate no longer matches its baseline or current evidence"};
constexpr int maxRules=32;

bool integer(const QJsonValue &value,qint64 minimum,qint64 maximum)
{
    const auto parsed=value.toDouble(-1);
    return parsed>=minimum && parsed<=maximum && parsed==static_cast<qint64>(parsed);
}

bool source(const QJsonObject &ref,const QString &scope)
{
    return ref.size()==7 && ref["scope"]==scope && (ref["kind"]=="memory" || ref["kind"]=="knowledge") &&
        sourcePattern.match(ref["id"].toString()).hasMatch() && uuidPattern.match(ref["revision"].toString()).hasMatch() &&
        digest(ref["sha256"].toString()) && integer(ref["paragraph"],1,65536) &&
        integer(ref["startUtf16"],0,65536);
}

std::optional<QJsonObject> document(const QJsonObject &baseline,const QJsonArray &evidence)
{
    const auto scope=baseline["scope"].toString();
    if (!policy(baseline,scope) || evidence.isEmpty() || evidence.size()>maxRules)
        return {};
    auto changed=baseline;
    QJsonArray differences;
    QString previous;
    QSet<QString> unique;
    for (const auto &value : evidence) {
        const auto row=value.toObject(),condition=row["condition"].toObject();
        const auto feature=condition["feature"].toString(),sample=condition["sample"].toString();
        const auto preference=condition["prefer"].toString(),id=row["experienceId"].toString();
        const auto key=feature+"/"+sample;
        if (row.size()!=4 || condition.size()!=3 || !rule(feature,sample,preference) ||
            !uuidPattern.match(id).hasMatch() || id<=previous || unique.contains(key) ||
            !source(row["source"].toObject(),scope) || !integer(row["expiresAt"],1,4102444800LL))
            return {};
        previous=id;
        unique.insert(key);
        const auto before=selection(baseline,feature,sample);
        if (before==preference)
            continue;
        auto overrides=changed[feature].toObject();
        overrides.insert(sample,preference);
        changed.insert(feature,overrides);
        differences.append(QJsonObject{{"feature",feature},{"sample",sample},{"before",before},{"after",preference}});
    }
    if (differences.isEmpty() || !policy(changed,scope))
        return {};
    QJsonObject document{{"format",1},{"scope",scope},{"baseline",baseline},{"baselineSha256",hash(baseline)},
        {"policy",changed},{"policySha256",hash(changed)},{"evidence",evidence},{"changes",differences}};
    document.insert("candidateSha256",hash(document));
    return document;
}
}

QString hash(const QJsonObject &value)
{
    return QString::fromLatin1(QCryptographicHash::hash(QJsonDocument(value).toJson(QJsonDocument::Compact),
                                                       QCryptographicHash::Sha256).toHex());
}
bool project(const QString &scope) {return projectPattern.match(scope).hasMatch();}
bool digest(const QString &value) {return digestPattern.match(value).hasMatch();}

bool rule(const QString &feature,const QString &sample,const QString &preference)
{
    return samplePattern.match(sample).hasMatch() &&
        ((feature=="retrieval" && rank.contains(preference)) || (feature=="role" && roles.contains(preference)));
}

bool policy(const QJsonObject &value,const QString &scope)
{
    if (value.size()!=4 || value["format"]!=1 || !project(scope) || value["scope"]!=scope)
        return false;
    int count=0;
    for (const auto &feature : features) {
        if (!value[feature].isObject())
            return false;
        const auto overrides=value[feature].toObject();
        count+=overrides.size();
        for (auto it=overrides.begin();it!=overrides.end();++it)
            if (!rule(feature,it.key(),it.value().toString()))
                return false;
    }
    return count<=maxRules;
}

QString selection(const QJsonObject &value,const QString &feature,const QString &sample)
{
    if (!features.contains(feature) || !samplePattern.match(sample).hasMatch())
        return {};
    const auto fallback=feature=="retrieval" ? QStringLiteral("exact") : QStringLiteral("direct");
    return value[feature].toObject()[sample].toString(fallback);
}

Result<QJsonObject> candidate(const QString &scope,const QJsonObject &request,const QJsonArray &current,const QString &method)
{
    const auto baseline=request["baseline"].toObject();
    const auto selection=request["experienceIds"].toArray();
    const auto comparing=method=="diff";
    if ((method!="build" && !comparing) || request.size()!=(comparing ? 3 : 2) ||
        !policy(baseline,scope) || !request["experienceIds"].isArray() || selection.isEmpty() ||
        selection.size()>maxRules || current.size()>128 ||
        (comparing && !digest(request["candidateSha256"].toString())))
        return invalid;
    QMap<QString,QJsonObject> evidence;
    for (const auto &value : selection) {
        const auto id=value.toString();
        if (!uuidPattern.match(id).hasMatch() || evidence.contains(id))
            return invalid;
        evidence.insert(id,{});
    }
    for (const auto &value : current) {
        const auto row=value.toObject();
        const auto id=row["experienceId"].toString();
        if (!evidence.contains(id))
            continue;
        if (!evidence.value(id).isEmpty() || row.size()!=8 || row["scope"]!=scope ||
            row["invalidated"]!=false || !digest(row["correctionSha256"].toString()))
            return denied;
        evidence[id]={{"experienceId",id},{"source",row["source"]},{"condition",row["condition"]},{"expiresAt",row["expiresAt"]}};
    }
    QJsonArray ordered;
    for (const auto &value : evidence) {
        if (value.isEmpty())
            return denied;
        ordered.append(value);
    }
    const auto result=document(baseline,ordered);
    if (!result)
        return invalid;
    if (comparing && result->value("candidateSha256")!=request["candidateSha256"])
        return stale;
    return *result;
}

bool pinned(const QJsonObject &value,const QString &scope)
{
    if (value["scope"]!=scope)
        return false;
    const auto expected=document(value["baseline"].toObject(),value["evidence"].toArray());
    return expected && *expected==value;
}
}
