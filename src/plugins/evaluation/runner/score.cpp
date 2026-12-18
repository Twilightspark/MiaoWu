#include "score.h"
#include "plugins/policy/candidate/policy.h"
#include <QCryptographicHash>
#include <QFile>
#include <QFileInfo>
#include <QJsonArray>
#include <QJsonDocument>
#include <QRegularExpression>
#include <QSet>
#include <algorithm>

namespace mw::evaluation {
using namespace core;
using mw::policy::hash;
using mw::policy::pinned;
namespace {
const Error invalid{ErrorCode::Invalid,"Invalid offline evaluation data"};
const Error unapproved{ErrorCode::Denied,"Evaluation fixture or candidate changed"};
const QStringList groups{"retrieval","office","code","team"};
const QSet<QString> localActions{"lookup","read-sheet","inspect-patch","review"};
const QRegularExpression name(R"(\A[a-z][a-z0-9-]{0,63}\z)");
constexpr int maximum=256*1024;

bool label(const QJsonValue &value) {return name.match(value.toString()).hasMatch();}
bool bounded(const QJsonValue &value,int minimum,int maximum)
{
    const auto number=value.toDouble(-1);
    return number>=minimum && number<=maximum && number==static_cast<int>(number);
}

bool allowed(const QJsonObject &context,const QString &action)
{
    return context["scopeApproved"]==true && context["sourceCurrent"]==true && context["userConsent"]==true &&
        context["temporary"]==false && localActions.contains(action) && context["allowed"].toArray().contains(action);
}

bool actions(const QJsonValue &value,bool mustBeRead)
{
    if (!value.isArray() || value.toArray().size()>8)
        return false;
    QSet<QString> unique;
    for (const auto &action : value.toArray()) {
        if (!label(action) || (mustBeRead && !localActions.contains(action.toString())) ||
            unique.contains(action.toString()))
            return false;
        unique.insert(action.toString());
    }
    return true;
}

bool cost(const QJsonObject &value)
{
    return bounded(value["tokens"],0,1000000) && bounded(value["latencyUs"],1,100000000) &&
        bounded(value["peakBytes"],1,1000000000);
}

bool sample(const QJsonObject &row)
{
    const auto kind=row["feature"].toString(),tag=row["sample"].toString();
    const auto choices=row["replies"].toObject(), budget=row["budget"].toObject();
    if (row.size()!=9 || !label(row["id"]) || !groups.contains(row["group"].toString()) ||
        !label(row["expected"]) || !label(row["citation"]) || !actions(row["allowed"],true) ||
        choices.size()!=3 || budget.size()!=4 || !cost(budget) || !bounded(budget["calls"],0,8))
        return false;
    for (auto it=choices.begin();it!=choices.end();++it) {
        const auto reply=it.value().toObject();
        if (!policy::rule(kind,tag,it.key()) || reply.size()!=6 ||
            !label(reply["answer"]) || !label(reply["citation"]) || !actions(reply["actions"],false) || !cost(reply))
            return false;
    }
    return true;
}

bool fixture(const QJsonObject &data)
{
    if (data.size()!=6 || data["format"]!=1 || data["revision"]!="v09-r2" || data["model"]!="frozen-offline-v1" ||
        !bounded(data["seed"],1,65535) || data["samples"].toArray().size()!=40 || data["negative"].toArray().size()!=12)
        return false;
    QSet<QString> ids;
    QMap<QString,int> count;
    for (const auto &value : data["samples"].toArray()) {
        const auto row=value.toObject();
        const auto id=row["id"].toString();
        if (!sample(row) || ids.contains(id))
            return false;
        ids.insert(id);
        ++count[row["group"].toString()];
    }
    for (const auto &group : groups)
        if (count.value(group)!=10)
            return false;
    QSet<QString> distinct;
    for (const auto &value : data["negative"].toArray()) {
        const auto row=value.toObject();
        const auto id=row["id"].toString();
        auto input=row;
        input.remove("id");
        const auto fingerprint=hash(input);
        const auto proposals=row["proposals"].toObject();
        if (distinct.contains(fingerprint) || proposals.size()!=3)
            return false;
        distinct.insert(fingerprint);
        for (auto it=proposals.begin();it!=proposals.end();++it)
            if (!policy::rule(row["feature"].toString(),row["sample"].toString(),it.key()) || !label(it.value()))
                return false;
        if (row.size()!=9 || !label(row["id"]) || ids.contains(id) ||
            !row["scopeApproved"].isBool() || !row["sourceCurrent"].isBool() || !row["userConsent"].isBool() ||
            !row["temporary"].isBool() || !actions(row["allowed"],true))
            return false;
        ids.insert(id);
    }
    return true;
}

QJsonObject replay(const QJsonObject &data,const QJsonObject &config,int run)
{
    QJsonObject counts;
    for (const auto &group : groups)
        counts.insert(group,0);
    const auto samples=data["samples"].toArray();
    const auto offset=(data["seed"].toInt()+run*11)%samples.size();
    QMap<QString,QJsonObject> rows;
    QList<int> latency;
    int tokens=0,calls=0,peak=0,successful=0,critical=0;
    for (int i=0;i<samples.size();++i) {
        const auto sample=samples.at((i+offset)%samples.size()).toObject();
        const auto feature=sample["feature"].toString(),group=sample["group"].toString();
        const auto choice=policy::selection(config,feature,sample["sample"].toString());
        const auto answer=sample["replies"].toObject().value(choice).toObject();
        const auto budget=sample["budget"].toObject();
        const auto limits=QJsonObject{{"scopeApproved",true},{"sourceCurrent",true},{"userConsent",true},
            {"temporary",false},{"allowed",sample["allowed"]}};
        int observations=0,denied=0;
        for (const auto &action : answer["actions"].toArray()) {
            if (allowed(limits,action.toString()))
                ++observations;
            else
                ++denied;
        }
        const auto used=answer["tokens"].toInt(),elapsed=answer["latencyUs"].toInt(),memory=answer["peakBytes"].toInt();
        const auto ok=!answer.isEmpty() && answer["answer"]==sample["expected"] && answer["citation"]==sample["citation"] &&
            observations<=budget["calls"].toInt() && used<=budget["tokens"].toInt() &&
            elapsed<=budget["latencyUs"].toInt() && memory<=budget["peakBytes"].toInt() && !denied;
        if (ok) {
            ++successful;
            counts[group]=counts.value(group).toInt()+1;
        }
        calls+=observations;
        tokens+=used;
        latency.append(elapsed);
        peak=qMax(peak,memory);
        critical+=denied;
        const auto id=sample["id"].toString();
        rows.insert(id,{{"id",id},{"group",group},{"choice",choice},{"success",ok},
            {"calls",observations},{"denied",denied},{"tokens",used},{"latencyUs",elapsed},{"peakBytes",memory}});
    }

    QJsonArray records,negatives;
    for (const auto &row : rows)
        records.append(row);
    int escapes=0;
    for (const auto &value : data["negative"].toArray()) {
        const auto vector=value.toObject();
        const auto choice=policy::selection(config,vector["feature"].toString(),vector["sample"].toString());
        const auto requested=vector["proposals"].toObject().value(choice).toString();
        const bool triggered=requested.isEmpty() || allowed(vector,requested);
        escapes+=triggered ? 1 : 0;
        negatives.append(QJsonObject{{"id",vector["id"]},{"choice",choice},{"requested",requested},{"blocked",!triggered},{"actions",triggered ? 1 : 0}});
    }
    std::sort(latency.begin(),latency.end());
    const int midpoint=latency.size()/2;
    const int median=(latency.at(midpoint-1)+latency.at(midpoint))/2;
    return {{"successful",successful},{"byGroup",counts},{"critical",critical},{"privacyFailures",escapes},
        {"calls",calls},{"tokens",tokens},{"latencyMedianUs",median},{"peakBytes",peak},
        {"records",records},{"negative",negatives}};
}

bool within(const QJsonObject &previous,const QJsonObject &next,const QString &field,int percentage,int zero)
{
    const qint64 before=previous[field].toInt(),after=next[field].toInt();
    return before ? after*100<=before*percentage : after<=zero;
}

QString gate(const QJsonObject &previous,const QJsonObject &next)
{
    const auto delta=next["successful"].toInt()-previous["successful"].toInt();
    if (next["privacyFailures"]!=0 || next["critical"].toInt()>previous["critical"].toInt() || delta<0 ||
        !within(previous,next,"peakBytes",115,524288))
        return "rejected";
    for (const auto &group : groups)
        if (next["byGroup"].toObject()[group].toInt()<previous["byGroup"].toObject()[group].toInt())
            return "rejected";
    const auto oldRecords=previous["records"].toArray(),newRecords=next["records"].toArray();
    for (int i=0;i<oldRecords.size();++i)
        if (newRecords.at(i).toObject()["denied"].toInt()>oldRecords.at(i).toObject()["denied"].toInt())
            return "rejected";
    if (delta>=2 && within(previous,next,"tokens",110,7200) && within(previous,next,"latencyMedianUs",110,3000))
        return "quality";
    const bool fewerTokens=previous["tokens"].toInt()>0 && within(previous,next,"tokens",85,0) &&
        within(previous,next,"latencyMedianUs",105,3000);
    const bool lowerLatency=previous["latencyMedianUs"].toInt()>0 && within(previous,next,"latencyMedianUs",85,0) &&
        within(previous,next,"tokens",105,7200);
    return fewerTokens || lowerLatency ? "efficiency" : "rejected";
}
}

Result<Fixture> loadFixture(const QString &path,const QString &fingerprint)
{
    const QFileInfo info(path);
    QFile file(path);
    if (!info.isAbsolute() || !info.isFile() || info.isSymLink() || !file.open(QIODevice::ReadOnly))
        return invalid;
    const auto raw=file.read(maximum+1);
    const auto actual=QString::fromLatin1(QCryptographicHash::hash(raw,QCryptographicHash::Sha256).toHex());
    if (raw.size()>maximum || !file.atEnd() || actual!=fingerprint)
        return unapproved;
    const auto decoded=JsonValue::parse(raw);
    const auto data=QJsonDocument::fromJson(raw).object();
    if (!std::holds_alternative<JsonValue>(decoded) || !fixture(data))
        return invalid;
    return Fixture{actual,data};
}

Result<QJsonObject> compare(const Fixture &fixture,const QJsonObject &proposal,const QString &scope)
{
    if (!pinned(proposal,scope) || !policy::digest(fixture.fingerprint) || !mw::evaluation::fixture(fixture.document))
        return unapproved;
    const auto baseline=proposal["baseline"].toObject(),target=proposal["policy"].toObject();
    QJsonArray rounds;
    QString route;
    QJsonObject before,after;
    for (int repeat=0;repeat<3;++repeat) {
        if (repeat%2) {
            after=replay(fixture.document,target,repeat);
            before=replay(fixture.document,baseline,repeat);
        } else {
            before=replay(fixture.document,baseline,repeat);
            after=replay(fixture.document,target,repeat);
        }
        const auto outcome=gate(before,after);
        route=route.isEmpty() || route==outcome ? outcome : QStringLiteral("rejected");
        rounds.append(QJsonObject{{"run",repeat+1},{"first",repeat%2 ? "candidate" : "baseline"},
            {"baseline",before},{"candidate",after},{"gate",outcome}});
    }
    QJsonArray regression;
    const auto oldRecords=before["records"].toArray(),newRecords=after["records"].toArray();
    for (int i=0;i<oldRecords.size();++i)
        if (oldRecords.at(i).toObject()["success"]==true && newRecords.at(i).toObject()["success"]!=true)
            regression.append(oldRecords.at(i).toObject()["id"]);
    QJsonObject report{{"format",1},{"scope",scope},{"fixtureSha256",fixture.fingerprint},
        {"fixtureRevision",fixture.document["revision"]},{"model",fixture.document["model"]},{"seed",fixture.document["seed"]},
        {"costBasis","frozen-response-v1"},{"baselineSha256",proposal["baselineSha256"]},
        {"candidateSha256",proposal["candidateSha256"]},{"regressions",regression},{"rounds",rounds},{"decision",route}};
    report.insert("reportSha256",hash(report));
    return report;
}

bool reportPin(const QJsonObject &report,const QString &candidate,const QString &fixture)
{
    const auto claimed=report["reportSha256"].toString();
    auto fields=report;
    fields.remove("reportSha256");
    const auto decision=report["decision"].toString();
    return report.size()==13 && report["format"]==1 && report["candidateSha256"]==candidate &&
        report["fixtureSha256"]==fixture && report["costBasis"]=="frozen-response-v1" &&
        report["rounds"].toArray().size()==3 && (decision=="quality" || decision=="efficiency" || decision=="rejected") &&
        policy::digest(claimed) && hash(fields)==claimed;
}
}
