#include "review.h"
#include "repository.h"
#include "../../storage/artifact/publication.h"
#include "platform/checked_project_file.h"

#include <QCryptographicHash>
#include <QDir>
#include <QJsonArray>
#include <QJsonDocument>
#include <QLockFile>
#include <QRegularExpression>
#include <QSaveFile>
#include <QSet>
#include <QTemporaryDir>

namespace mw::code {
using namespace core;
namespace {
const Error invalid{ErrorCode::Invalid,"Invalid review or release request"};
const Error stale{ErrorCode::Conflict,"The source, test report, review, or branch changed"};
const Error denied{ErrorCode::Denied,"The action requires a fresh matching user approval"};
const Error unavailable{ErrorCode::Unavailable,"A trusted release dependency is unavailable"};
const Error unknown{ErrorCode::UnknownOutcome,"Check the operation receipt before proceeding"};
constexpr int deliveryLimit=24*1024*1024;
const QRegularExpression digest(R"(\A[0-9a-f]{64}\z)");
const QRegularExpression oid(R"(\A[0-9a-f]{40}(?:[0-9a-f]{24})?\z)");
const QRegularExpression job(R"(\Ajob-[A-Za-z0-9]{6}\z)");
const QRegularExpression copyId(R"(\Acopy-[A-Za-z0-9]{6}\z)");
const QRegularExpression branchName(R"(\Amiaowu-review-[A-Za-z0-9_-]{1,64}\z)");
const QRegularExpression projectId(R"(\Ap-[0-9a-f]{32}\z)");

QByteArray encode(const QJsonObject &json) {return QJsonDocument(json).toJson(QJsonDocument::Compact);}
QString sha(const QByteArray &bytes) {return QString::fromLatin1(QCryptographicHash::hash(bytes,QCryptographicHash::Sha256).toHex());}

std::optional<QJsonObject> fileObject(const QString &dir,const QString &name)
{
    const auto file=platform::checkedFile(dir,name);
    if (!file)
        return {};
    const auto value=QJsonDocument::fromJson(file->bytes);
    return value.isObject() ? std::optional<QJsonObject>(value.object()) : std::nullopt;
}

QString sourceRoot(const Workspace &workspace)
{
    const auto registry=fileObject(workspace.state,"projects.json");
    const auto root=registry ? (*registry)["projects"].toObject()[workspace.project].toString() : QString{};
    return validDirectory(root) ? root : QString{};
}

bool sameDirectoryTree(const QString &a,const QString &b)
{
#ifdef Q_OS_WIN
    auto first=a.toCaseFolded();
    auto second=b.toCaseFolded();
#else
    const auto &first=a,&second=b;
#endif
    return first==second || first.startsWith(second+"/") || second.startsWith(first+"/");
}

bool save(const QString &path,const QJsonObject &data)
{
    const auto bytes=encode(data);
    QSaveFile file(path);
    file.setDirectWriteFallback(false);
    return file.open(QIODevice::WriteOnly) && file.write(bytes)==bytes.size() && file.commit();
}

Result<QJsonObject> inspect(const Review &review,const QJsonObject &request)
{
    const auto copy=request["copyId"].toString(), run=request["jobId"].toString();
    const auto reportPin=request["reportSha256"].toString(), opinion=request["opinion"].toString();
    if (request.size()!=8 || !copyId.match(copy).hasMatch() || opinion.trimmed().isEmpty() ||
        opinion.size()>4096 || opinion.contains(QChar::Null) ||
        !request["jobId"].isString() || !request["reportSha256"].isString() ||
        (!run.isEmpty() && (!job.match(run).hasMatch() || !digest.match(reportPin).hasMatch())) ||
        (run.isEmpty() && !reportPin.isEmpty()))
        return invalid;
    QJsonObject patch;
    for (const auto &key : {"projectId","binding","files","changes"})
        patch.insert(key,request[key]);
    const auto preview=review.workspace.run("preview",patch);
    const auto expected=std::get_if<QJsonObject>(&preview);
    if (!expected)
        return std::get<Error>(preview);
    const auto path=review.workspace.output+"/"+copy;
    const auto record=fileObject(path,"miaowu-copy.json");
    if (!record || (*record)["copyId"]!=copy)
        return stale;
    for (auto it=expected->begin();it!=expected->end();++it)
        if (record->value(it.key())!=it.value())
            return stale;

    QMap<QString,QString> before,after;
    for (const auto &item : request["files"].toArray()) {
        const auto row=item.toObject();
        before.insert(row["path"].toString(),row["sha256"].toString());
    }
    after=before;
    for (const auto &item : expected->value("changes").toArray()) {
        const auto row=item.toObject();
        after[row["path"].toString()]=row["afterSha256"].toString();
    }
    const auto inventory=record->value("files").toArray();
    if (inventory.size()!=before.size())
        return stale;
    QJsonArray files;
    QSet<QString> seen;
    for (const auto &item : inventory) {
        const auto row=item.toObject();
        const auto relative=row["path"].toString();
        const auto checked=platform::checkedFile(path,relative);
        if (!before.contains(relative) || seen.contains(relative) || !checked ||
            row["sha256"]!=after.value(relative) || row["beforeSha256"]!=before.value(relative) ||
            sha(checked->bytes)!=after.value(relative))
            return stale;
        seen.insert(relative);
        files.append(QJsonObject{{"path",relative},{"sha256",after.value(relative)}});
    }
    if (!run.isEmpty()) {
        const auto report=fileObject(review.runs+"/"+run,"runner-report.json");
        if (!report || sha(encode(*report))!=reportPin || (*report)["jobId"]!=run || (*report)["copyId"]!=copy ||
            (*report)["status"]!="passed" || (*report)["endedAtPhase"]!="test" ||
            (*report)["toolchainSha256"]!=review.toolchain || !digest.match(review.toolchain).hasMatch())
            return stale;
        QMap<QString,QString> tested;
        for (const auto &item : (*report)["files"].toArray()) {
            const auto row=item.toObject();
            const auto relative=row["path"].toString();
            if (row.size()!=2 || tested.contains(relative))
                return stale;
            tested.insert(relative,row["sha256"].toString());
        }
        if (tested!=after)
            return stale;
        const auto phases=report->value("phases").toArray();
        const QStringList required{"configure","build","test"};
        if (phases.size()!=required.size())
            return stale;
        for (int i=0;i<required.size();++i) {
            const auto phase=phases[i].toObject();
            if (phase["phase"]!=required[i] || phase["status"]!="passed" || phase["exit"].toInt(-1)!=0)
                return stale;
        }
    }

    return QJsonObject{{"projectId",review.workspace.project},{"binding",request["binding"]},
        {"sourceProof",expected->value("proof")},{"changes",expected->value("changes")},{"files",files},
        {"copyId",copy},{"jobId",run},{"reportSha256",reportPin},{"tested",!run.isEmpty()},
        {"opinion",opinion},{"reviewSha256",sha(encode(request))}};
}

QJsonObject makePatch(const QJsonObject &check)
{
    auto payload=check;
    payload.insert("format","miaowu-patch-v1");
    return payload;
}

Result<QJsonObject> receipt(const Review &review,const QString &id)
{
    if (!digest.match(id).hasMatch())
        return invalid;
    const auto record=fileObject(review.ledger,id+".json");
    if (!record)
        return Error{ErrorCode::NotFound,"No release receipt for this operation"};
    if ((*record)["operationId"]!=id)
        return unknown;
    auto result=*record;
    if (result["state"]!="pending")
        return result;
    if (result["action"]=="merge") {
        const auto root=sourceRoot(review.workspace);
        if (root.isEmpty() || result["root"]!=root)
            return unknown;
        const auto current=platform::checkedFile(root,result["name"].toString());
        if (!current || sha(current->bytes)!=result["sha256"].toString())
            return unknown;
        result["state"]="merged";
    } else if (result["action"]=="commit") {
        const auto root=sourceRoot(review.workspace);
        const Repository repo{review.workspace.git,root,result["ref"].toString(),{}};
        const auto candidate=result["commit"].toString(), current=repo.head();
        if (root==result["root"].toString() && oid.match(candidate).hasMatch() && !current.isEmpty() &&
            (current==candidate || repo.run({"merge-base","--is-ancestor",candidate,current})))
            result["state"]="committed";
        else
            return unknown;
    } else {
        const auto observed=artifact::inspect(review.ledger,result["name"].toString(),deliveryLimit);
        const auto file=std::get_if<artifact::ObservedFile>(&observed);
        if (!file || file->identity!=result["identity"].toString() || sha(file->bytes)!=result["sha256"].toString())
            return unknown;
        result["state"]="published";
    }
    return save(review.ledger+"/"+id+".json",result) ? Result<QJsonObject>(result) : unknown;
}

Result<QJsonObject> publish(const Review &review,const QString &id,const QString &action,
                           const QJsonObject &check,const std::function<bool()> &interrupt)
{
    const auto name=action+"-"+id+(action=="apply" ? ".copy.json" : ".patch.json");
    auto delivery=makePatch(check);
    if (action=="apply") {
        const auto copy=review.workspace.output+"/"+check["copyId"].toString();
        QJsonArray payload;
        int total=0;
        for (const auto &item : check["files"].toArray()) {
            auto row=item.toObject();
            const auto file=platform::checkedFile(copy,row["path"].toString());
            if (!file || sha(file->bytes)!=row["sha256"].toString())
                return stale;
            total+=file->bytes.size();
            if (total>16*1024*1024)
                return invalid;
            row.insert("base64",QString::fromLatin1(file->bytes.toBase64()));
            payload.append(row);
        }
        delivery.insert("format","miaowu-reviewed-copy-v1");
        delivery.insert("payload",payload);
    }
    const auto bytes=encode(delivery);
    QJsonObject row{{"operationId",id},{"action",action},{"state","pending"},{"name",name},{"sha256",sha(bytes)},
        {"reviewSha256",check["reviewSha256"]}};
    const auto file=review.ledger+"/"+id+".json";
    const auto result=artifact::publish(review.ledger,artifact::directoryIdentity(review.ledger),name,bytes,
        [&](const QString &identity){
            row.insert("identity",identity);
            return save(file,row);
        },deliveryLimit);
    if (std::holds_alternative<Error>(result))
        return std::get<Error>(result);
    if (interrupt && interrupt())
        return unknown;
    return receipt(review,id);
}

Result<QJsonObject> commit(const Review &review,const QString &id,const QJsonObject &check,
                           const QJsonObject &request,const Repository &repository,const QString &base,
                           const std::function<bool()> &interrupt)
{
    QTemporaryDir temp(review.ledger+"/git-XXXXXX");
    if (!temp.isValid() || !QDir().mkdir(temp.path()+"/hooks"))
        return unavailable;
    auto repo=repository;
    repo.scratch=temp.path();
    if (!repo.writable() || repo.head()!=base || !repo.run({"read-tree",base}))
        return stale;

    for (const auto &item : request["files"].toArray()) {
        const auto row=item.toObject();
        const auto path=row["path"].toString();
        const auto entry=repo.run({"ls-tree","-z",base,"--",path});
        if (!entry || entry->isEmpty() || !entry->endsWith('\0') || entry->count('\0')!=1)
            return stale;
        const auto tab=entry->indexOf('\t');
        const auto pieces=entry->left(tab).split(' ');
        if (tab<0 || pieces.size()!=3 || (pieces[0]!="100644" && pieces[0]!="100755") ||
            pieces[1]!="blob" || !oid.match(QString::fromLatin1(pieces[2])).hasMatch() ||
            entry->mid(tab+1,entry->size()-tab-2)!=path.toUtf8())
            return stale;
        const auto original=repo.run({"cat-file","blob",QString::fromLatin1(pieces[2])});
        if (!original || sha(*original)!=row["sha256"].toString())
            return stale;
    }
    const auto copy=review.workspace.output+"/"+check["copyId"].toString();
    for (const auto &item : check["changes"].toArray()) {
        const auto row=item.toObject();
        const auto path=row["path"].toString();
        const auto file=platform::checkedFile(copy,path);
        const auto entry=repo.run({"ls-tree","-z",base,"--",path});
        if (!file || !entry || sha(file->bytes)!=row["afterSha256"].toString())
            return stale;
        const auto blob=repo.run({"hash-object","-w","--stdin","--no-filters"},file->bytes);
        if (!blob || !oid.match(QString::fromLatin1(blob->trimmed())).hasMatch() ||
            !repo.run({"update-index","--cacheinfo",QString::fromLatin1(entry->left(6))+","+
                QString::fromLatin1(blob->trimmed())+","+path}))
            return unavailable;
    }
    const auto tree=repo.run({"write-tree"});
    if (!tree || !oid.match(QString::fromLatin1(tree->trimmed())).hasMatch())
        return unavailable;
    const auto commitName=repo.run({"commit-tree",QString::fromLatin1(tree->trimmed()),"-p",base,
        "-m","Apply reviewed MiaoWu patch","-m","MiaoWu operation "+id});
    if (!commitName || !oid.match(QString::fromLatin1(commitName->trimmed())).hasMatch())
        return unavailable;
    const auto latest=inspect(review,request);
    const auto verified=std::get_if<QJsonObject>(&latest);
    if (!verified || *verified!=check || !repo.writable() || repo.head()!=base ||
        sourceRoot(review.workspace)!=repo.root)
        return stale;
    const auto candidate=QString::fromLatin1(commitName->trimmed());
    QJsonObject record{{"state","pending"},{"action","commit"},{"operationId",id},{"commit",candidate},
        {"base",base},{"ref",repo.ref},{"root",repo.root},{"reviewSha256",check["reviewSha256"]}};
    const auto file=review.ledger+"/"+id+".json";
    if (!save(file,record))
        return unavailable;
    if (!repo.run({"update-ref","--no-deref",repo.ref,candidate,base})) {
        const auto resolved=receipt(review,id);
        if (std::holds_alternative<QJsonObject>(resolved))
            return resolved;
        return unknown;
    }
    if (interrupt && interrupt())
        return unknown;
    return receipt(review,id);
}
}

bool Review::ready() const
{
    const QStringList directories{workspace.state,workspace.output,runs,ledger};
    for (int i=0;i<directories.size();++i) {
        if (!validDirectory(directories[i]))
            return false;
        for (int j=0;j<i;++j)
            if (sameDirectoryTree(directories[i],directories[j]))
                return false;
    }
    return projectId.match(workspace.project).hasMatch() &&
        (toolchain.isEmpty() || digest.match(toolchain).hasMatch()) &&
        (branch.isEmpty() || branchName.match(branch).hasMatch());
}

Result<QJsonObject> Review::run(const QString &method,const QJsonObject &request,const QString &approved,
                               const std::function<bool()> &interrupt) const
{
    if (!ready())
        return invalid;
    const auto root=sourceRoot(workspace);
    if (root.isEmpty() || sameDirectoryTree(root,ledger) || sameDirectoryTree(root,runs))
        return denied;
    if (method=="inspect")
        return inspect(*this,request);
    QLockFile lock(ledger+"/ledger.lock");
    lock.setStaleLockTime(0);
    if (!lock.tryLock(0))
        return Error{ErrorCode::Busy,"Release ledger is busy"};
    if (method=="status")
        return request.size()==1 ? receipt(*this,request["operationId"].toString()) : invalid;
    const auto planning=method=="plan";
    const auto action=request["action"].toString();
    const auto merging=action=="merge";
    const auto op=merging ? sha(encode({{"request",request},{"root",root}})) : sha(encode(request));
    if (request.size()!=3 || !request["review"].isObject() || !request["base"].isString() ||
        (!merging && action!="export" && action!="apply" && action!="commit") || (!planning && method!=action))
        return invalid;
    if (!planning) {
        if (approved!=op)
            return denied;
        if (QFileInfo::exists(ledger+"/"+op+".json"))
            return receipt(*this,op);
    }
    const auto details=request["review"].toObject();
    const auto checked=inspect(*this,details);
    const auto check=std::get_if<QJsonObject>(&checked);
    if (!check)
        return std::get<Error>(checked);
    const auto base=request["base"].toString();
    const Repository repo{workspace.git,root,"refs/heads/"+branch,{}};
    if (action!="export" && !check->value("tested").toBool())
        return Error{ErrorCode::Disabled,"A matching successful test is required to apply or commit"};
    if (action=="commit") {
        if (branch.isEmpty() || !repo.writable())
            return Error{ErrorCode::Disabled,"Local review branch is unavailable; patch export remains available"};
        if (!oid.match(base).hasMatch() || repo.head()!=base)
            return stale;
        const auto apply=receipt(*this,sha(encode({{"review",details},{"action","apply"},{"base",""}})));
        const auto applied=std::get_if<QJsonObject>(&apply);
        if (!applied || applied->value("state")!="published")
            return denied;
        const auto observed=artifact::inspect(ledger,applied->value("name").toString(),deliveryLimit);
        const auto file=std::get_if<artifact::ObservedFile>(&observed);
        if (!file || file->identity!=applied->value("identity").toString() ||
            sha(file->bytes)!=applied->value("sha256").toString())
            return stale;
    } else if (!base.isEmpty()) {
        return invalid;
    }
    if (merging && check->value("changes").toArray().size()!=1)
        return Error{ErrorCode::Disabled,"Merge requires exactly one tested file"};
    if (planning) {
        auto plan=*check;
        plan.insert("operationId",op);
        plan.insert("action",action);
        plan.insert("base",base);
        plan.insert("ref",action=="commit" ? repo.ref : QString{});
        plan.insert("localDestination",(merging || action=="commit") ? root : ledger);
        return plan;
    }
    if (merging) {
        const auto change=check->value("changes").toArray().first().toObject();
        const auto path=change["path"].toString();
        const auto target=platform::checkedFile(root,path);
        const auto patch=platform::checkedFile(workspace.output+"/"+details["copyId"].toString(),path);
        if (!target || !patch || sha(target->bytes)!=change["beforeSha256"].toString() ||
            sha(patch->bytes)!=change["afterSha256"].toString())
            return stale;
        QSaveFile file(root+"/"+path);
        file.setDirectWriteFallback(false);
        if (!file.open(QIODevice::WriteOnly) || file.write(patch->bytes)!=patch->bytes.size())
            return unavailable;
        const QJsonObject pending{{"operationId",op},{"action",action},{"state","pending"},
            {"root",root},{"name",path},{"sha256",change["afterSha256"]},
            {"beforeSha256",change["beforeSha256"]},{"reviewSha256",check->value("reviewSha256")}};
        const auto current=platform::checkedFile(root,path);
        if (!current || current->identity!=target->identity || current->bytes!=target->bytes ||
            sourceRoot(workspace)!=root || !std::holds_alternative<QJsonObject>(inspect(*this,details)))
            return stale;
        if (!save(ledger+"/"+op+".json",pending))
            return unavailable;
        const auto last=platform::checkedFile(root,path);
        if (!last || last->identity!=target->identity || last->bytes!=target->bytes || !file.commit())
            return unknown;
        if (interrupt && interrupt())
            return unknown;
        return receipt(*this,op);
    }
    return action=="commit" ? commit(*this,op,*check,details,repo,base,interrupt) :
        publish(*this,op,action,*check,interrupt);
}
}
