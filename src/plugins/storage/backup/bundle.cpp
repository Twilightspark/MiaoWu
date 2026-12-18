#include "bundle.h"
#include "publish_directory.h"
#include "../artifact/publication.h"
#include "platform/checked_project_file.h"

#include <QCryptographicHash>
#include <QDir>
#include <QFile>
#include <QFileInfo>
#include <QJsonArray>
#include <QJsonDocument>
#include <QLockFile>
#include <QProcess>
#include <QRegularExpression>
#include <QSaveFile>
#include <QSet>
#include <QStorageInfo>
#include <QTemporaryDir>
#include <optional>
#include <memory>

namespace mw::backup {
using namespace core;
namespace {
const Error invalid{ErrorCode::Invalid,"Invalid backup, scope or requested destination"};
const Error missing{ErrorCode::NotFound,"A selected backup entry or required package is unavailable"};
const Error corrupt{ErrorCode::Conflict,"The backup or scoped source changed"};
const Error busy{ErrorCode::Busy,"A scoped state owner is active"};
const Error unavailable{ErrorCode::Unavailable,"Backup or restore storage is unavailable"};
const Error cancelled{ErrorCode::Cancelled,"Restore was stopped before publication"};
const QRegularExpression project(R"(\Ap-[0-9a-f]{32}\z)");
const QRegularExpression id(R"(\A[A-Za-z][A-Za-z0-9_.-]{0,95}\z)");
const QRegularExpression settingKey(R"(\A[A-Za-z][A-Za-z0-9_.-]{0,79}/[A-Za-z][A-Za-z0-9_.-]{0,79}\z)");
const QRegularExpression digest(R"(\A[0-9a-f]{64}\z)");
const QRegularExpression privateName(R"((?:^|[./_-])(?:secret|secrets|token|tokens|credentials|credential|apikey|api_key|privatekey|private-key|permission|permissions|authorization|grants|api-key|password|passwords|lease|leases|cache|index)(?:$|[./_-]))",
                                    QRegularExpression::CaseInsensitiveOption);
constexpr int maximum=24*1024*1024;
constexpr int legacyMaximum=64*1024*1024;
constexpr int extraLimit=8*1024*1024;
const QString taskSnapshot="task-journal.json";

QByteArray encode(const QJsonObject &value) {return QJsonDocument(value).toJson(QJsonDocument::Compact);}
QString sha(const QByteArray &data) {return QString::fromLatin1(QCryptographicHash::hash(data,QCryptographicHash::Sha256).toHex());}
bool identifier(const QString &value) {return id.match(value).hasMatch();}

bool safeScope(const QString &kind,const QString &scope)
{
    return (kind=="user" && scope=="personal") || (kind=="project" && project.match(scope).hasMatch());
}

bool directory(const QString &path)
{
    const QFileInfo info(path);
#ifdef Q_OS_WIN
    const auto mode=Qt::CaseInsensitive;
#else
    const auto mode=Qt::CaseSensitive;
#endif
    return info.isAbsolute() && info.isDir() && !info.isSymLink() &&
        !path.startsWith("//") && !path.contains('\\') && info.canonicalFilePath().compare(path,mode)==0;
}

bool relative(const QString &path)
{
    if (path.isEmpty() || path.size()>180 || path.startsWith('/') || path!=QDir::cleanPath(path) ||
        path.contains('\\') || privateName.match(path).hasMatch())
        return false;
    for (const auto &part : path.split('/'))
        if (!artifact::validName(part) || part.startsWith('.'))
            return false;
    return true;
}

bool nextPath(const QString &path)
{
    const QFileInfo target(path);
    return target.isAbsolute() && !target.exists() && !target.isSymLink() &&
        artifact::validName(target.fileName()) && target.fileName()!="." && target.fileName()!=".." &&
        directory(target.absoluteDir().absolutePath()) && path==QDir::cleanPath(path);
}

std::optional<QByteArray> read(const QString &path,int limit)
{
    const QFileInfo info(path);
    QFile file(path);
    if (!info.isFile() || info.isSymLink() || info.size()>limit || !file.open(QIODevice::ReadOnly))
        return {};
    const auto bytes=file.read(limit+1);
    return bytes.size()<=limit && file.atEnd() ? std::optional<QByteArray>(bytes) : std::nullopt;
}

std::optional<QByteArray> readScoped(const QString &root,const QString &path)
{
    const auto file=platform::checkedFile(root,path);
    return file ? std::optional<QByteArray>(file->bytes) : std::nullopt;
}

bool write(const QString &path,const QByteArray &bytes)
{
    if (!nextPath(path))
        return false;
    QSaveFile file(path);
    file.setDirectWriteFallback(false);
    return file.open(QIODevice::WriteOnly) && file.write(bytes)==bytes.size() && file.commit();
}

QString settingName(const QString &kind,const QString &scope)
{
    return kind=="user" ? "settings-user.json" : "settings-workspace-"+scope+".json";
}

QString taskFile(const QString &scope,const QString &task)
{
    return "team/"+scope+"/task-"+sha(task.toUtf8())+".json";
}

bool value(const QJsonValue &item)
{
    if (item.isBool())
        return true;
    if (item.isDouble())
        return item==item.toInt();
    return item.isString() && identifier(item.toString()) && !privateName.match(item.toString()).hasMatch();
}

bool dependencies(const QJsonValue &input)
{
    const auto rows=input.toArray();
    if (!input.isArray() || rows.size()>64)
        return false;
    QSet<QString> known;
    for (const auto &item : rows) {
        const auto row=item.toObject();
        const auto name=row["id"].toString();
        if (row.size()!=3 || !identifier(name) || !row["version"].isString() ||
            row["version"].toString().isEmpty() || row["version"].toString().size()>40 ||
            !digest.match(row["sha256"].toString()).hasMatch() || known.contains(name.toCaseFolded()))
            return false;
        known.insert(name.toCaseFolded());
    }
    return true;
}

bool disjoint(const QSet<QString> &paths,const QString &name)
{
    const auto path=name.toCaseFolded();
    for (const auto &existing : paths)
        if (existing==path || existing.startsWith(path+"/") || path.startsWith(existing+"/"))
            return false;
    return true;
}

bool artifactEntry(const QJsonObject &row)
{
    const auto name=row["name"].toString();
    return row.size()==(row.contains("file") ? 5 : 4) && identifier(row["artifactId"].toString()) &&
        identifier(row["version"].toString()) && artifact::validName(name) && !name.startsWith('.') &&
        digest.match(row["sha256"].toString()).hasMatch() &&
        (!row.contains("file") || relative(row["file"].toString()));
}

bool stageLegacy(const QString &executable,const QStringList &args)
{
    const QFileInfo binary(executable);
    if (!binary.isAbsolute() || !binary.isFile() || binary.isSymLink())
        return false;
    QProcess process;
    process.start(executable,args);
    return process.waitForFinished(30000) && process.exitStatus()==QProcess::NormalExit && !process.exitCode();
}

QJsonObject entry(const QByteArray &bytes)
{
    return {{"bytes",bytes.size()},{"sha256",sha(bytes)},{"base64",QString::fromLatin1(bytes.toBase64())}};
}

std::optional<QByteArray> decode(const QJsonValue &value)
{
    const auto row=value.toObject();
    const auto encoded=row["base64"].toString().toLatin1();
    const auto total=row["bytes"].toInt(-1);
    if (row.size()!=3 || !row["base64"].isString() || row["bytes"]!=total || total<0 || total>maximum)
        return {};
    const auto bytes=QByteArray::fromBase64(encoded);
    if (bytes.size()!=total || bytes.toBase64()!=encoded || sha(bytes)!=row["sha256"].toString())
        return {};
    return bytes;
}

std::optional<QJsonObject> frozenTask(const QByteArray &bytes,const QString &task)
{
    if (bytes.size()>2*1024*1024)
        return {};
    auto row=QJsonDocument::fromJson(bytes).object();
    const auto phase=row["phase"].toString();
    if (row["format"]!=1 || row["taskId"]!=task || !digest.match(row["questionSha256"].toString()).hasMatch() ||
        !row["limits"].isObject() || !row["modelCalls"].isDouble() ||
        !row["messages"].isObject() || !row["drafts"].isObject() || !row["reviews"].isObject() ||
        (phase!="active" && phase!="paused" && phase!="stopped" && phase!="completed"))
        return {};
    for (const auto &key : row.keys())
        if (privateName.match(key).hasMatch())
            return {};
    row["selectedRole"]="";
    if (phase!="completed" && phase!="stopped") {
        row["phase"]="paused";
        row["expires"]=0;
        row["restoreRebind"]=true;
    }
    return row;
}

QJsonArray missingPackages(const QJsonArray &required,const QJsonArray &deployed)
{
    QJsonArray unavailable;
    for (const auto &item : required)
        if (!deployed.contains(item))
            unavailable.append(item);
    return unavailable;
}

bool settingsValid(const QJsonValue &input)
{
    const auto values=input.toObject();
    if (!input.isObject() || values.size()>64)
        return false;
    for (auto it=values.begin();it!=values.end();++it)
        if (!settingKey.match(it.key()).hasMatch() || privateName.match(it.key()).hasMatch() || !value(it.value()))
            return false;
    return true;
}

bool validTaskRefs(const QJsonArray &rows)
{
    if (rows.size()>48)
        return false;
    QSet<QString> seen;
    for (const auto &item : rows) {
        const auto name=item.toString();
        if (!identifier(name) || seen.contains(name.toCaseFolded()))
            return false;
        seen.insert(name.toCaseFolded());
    }
    return true;
}

QJsonObject emptyMetadata()
{
    return {{"dependencies",QJsonArray{}},{"settings",QJsonObject{}},{"tasks",QJsonArray{}},
        {"artifacts",QJsonArray{}},{"projects",QJsonArray{}},{"taskWriter",""}};
}

bool validProjects(const QJsonValue &input)
{
    const auto rows=input.toArray();
    if (!input.isArray() || rows.size()>128)
        return false;
    QSet<QString> ids;
    for (const auto &item : rows) {
        const auto row=item.toObject();
        const auto key=row["id"].toString(),name=row["name"].toString();
        if (row.size()!=2 || !project.match(key).hasMatch() || !artifact::validName(name) || ids.contains(key))
            return false;
        ids.insert(key);
    }
    return true;
}

bool policySnapshot(const QJsonValue &value,const QString &scope)
{
    auto snapshot=value.toObject();
    const auto fingerprint=snapshot.value("sha256").toString();
    snapshot.remove("sha256");
    const auto count=snapshot["generation"].toDouble(-1);
    const auto active=snapshot["active"].toString();
    const auto trial=snapshot["trial"].toObject();
    if (snapshot.size()!=5 || snapshot["format"]!=1 || snapshot["scope"]!=scope ||
        !snapshot["active"].isString() || !snapshot["trial"].isObject() ||
        (!active.isEmpty() && !digest.match(active).hasMatch()) ||
        count<0 || count>1000000000 || count!=int(count) || fingerprint!=sha(encode(snapshot)))
        return false;
    const auto expires=trial["expiresAt"].toDouble(-1);
    return trial.isEmpty() || (trial.size()==3 && digest.match(trial["candidateSha256"].toString()).hasMatch() &&
        identifier(trial["taskId"].toString()) && expires>0 && expires<=4102444800.0 && expires==qint64(expires));
}
}

Result<QJsonObject> Bundle::backup(const QString &kind,const QString &scope,const QString &profile,
                                   const QJsonObject &selection,const QString &output) const
{
    const bool hasPolicy=selection.contains("policySnapshot");
    if (!safeScope(kind,scope) || !directory(profile) || !nextPath(output) ||
        selection.size()!=4+int(selection.contains("taskWriter"))+int(hasPolicy) ||
        (hasPolicy && (kind!="project" || !policySnapshot(selection["policySnapshot"],scope))) ||
        (selection.contains("taskWriter") && !identifier(selection["taskWriter"].toString())) ||
        !dependencies(selection["dependencies"]) || !selection["settings"].isArray() ||
        !selection["tasks"].isArray() || !validTaskRefs(selection["tasks"].toArray()) ||
        !selection["artifacts"].isArray() || selection["artifacts"].toArray().size()>48)
        return invalid;
    const auto state=profile+"/state", sessions=profile+"/sessions";
    if (!directory(state) || !directory(sessions))
        return unavailable;
    QLockFile settings(state+"/settings.lock");
    settings.setStaleLockTime(0);
    if (!settings.tryLock(0))
        return busy;
    std::unique_ptr<QLockFile> tasksLock;
    const auto taskIds=selection["tasks"].toArray();
    if (!taskIds.isEmpty()) {
        const auto taskDirectory=profile+"/team/"+scope;
        if (!directory(taskDirectory))
            return missing;
        tasksLock=std::make_unique<QLockFile>(taskDirectory+"/team.lock");
        tasksLock->setStaleLockTime(0);
        if (!tasksLock->tryLock(0))
            return busy;
    }
    auto metadata=emptyMetadata();
    if (hasPolicy)
        metadata["policySnapshot"]=selection["policySnapshot"];
    metadata["dependencies"]=selection["dependencies"];
    metadata["tasks"]=taskIds;
    auto requested=selection["settings"].toArray();
    if (requested.size()>64)
        return invalid;
    if (!requested.isEmpty()) {
        const auto saved=readScoped(state,settingName(kind,scope));
        if (!saved)
            return missing;
        const auto source=QJsonDocument::fromJson(*saved).object();
        if (source["schemaVersion"]!=1 || !source["values"].isObject())
            return corrupt;
        const auto values=source["values"].toObject();
        QJsonObject selected;
        for (const auto &key : requested) {
            const auto name=key.toString();
            if (!values.contains(name) || selected.contains(name))
                return invalid;
            selected.insert(name,values.value(name));
        }
        if (!settingsValid(selected))
            return invalid;
        metadata["settings"]=selected;
    }
    if (kind=="user" && QFileInfo::exists(state+"/projects.json")) {
        QLockFile registry(state+"/projects.json.lock");
        registry.setStaleLockTime(0);
        if (!registry.tryLock(0))
            return busy;
        const auto bytes=readScoped(state,"projects.json");
        if (!bytes)
            return corrupt;
        const auto index=QJsonDocument::fromJson(*bytes).object();
        const auto records=index["projects"].toObject();
        if (index["format"]!=1 || !index["projects"].isObject())
            return corrupt;
        QJsonArray references;
        for (auto item=records.begin();item!=records.end();++item)
            references.append(QJsonObject{{"id",item.key()},{"name",QFileInfo(item.value().toString()).fileName()}});
        if (!validProjects(references))
            return corrupt;
        metadata["projects"]=references;
    }

    QJsonObject extras;
    int extraBytes=0;
    for (const auto &item : taskIds) {
        const auto path=taskFile(scope,item.toString());
        const auto bytes=readScoped(profile,path);
        if (!bytes)
            return missing;
        const auto task=frozenTask(*bytes,item.toString());
        if (!task)
            return corrupt;
        const auto normalized=encode(*task);
        extraBytes+=normalized.size();
        if (extraBytes>extraLimit)
            return invalid;
        extras.insert(path,entry(normalized));
    }
    QSet<QString> artifacts, files;
    for (const auto &item : selection["artifacts"].toArray()) {
        const auto row=item.toObject();
        const auto key=row["artifactId"].toString()+"/"+row["version"].toString();
        if (!artifactEntry(row) || artifacts.contains(key.toCaseFolded()))
            return invalid;
        artifacts.insert(key.toCaseFolded());
        if (!row.contains("file"))
            continue;
        const auto path="files/"+row["file"].toString();
        if (!disjoint(files,path))
            return invalid;
        files.insert(path.toCaseFolded());
        const auto bytes=readScoped(profile,path);
        if (!bytes)
            return missing;
        extraBytes+=bytes->size();
        if (extraBytes>extraLimit || sha(*bytes)!=row["sha256"].toString())
            return corrupt;
        extras.insert(path,entry(*bytes));
    }
    metadata["artifacts"]=selection["artifacts"];
    const QFileInfo target(output);
    QTemporaryDir staging(target.absoluteDir().filePath(".mw-work-export-XXXXXX"));
    if (!staging.isValid())
        return unavailable;
    const auto legacy=staging.filePath("legacy.json");
    if (!stageLegacy(legacyExecutable,{"export",kind,scope,sessions,legacy,state}))
        return unavailable;
    const auto taskRoot=profile+"/tasks";
    const auto taskPath=taskRoot+"/v1/"+scope+"/task-journal.jsonl";
    if (QFileInfo::exists(taskPath) || QFileInfo(taskPath).isSymLink()) {
        const auto destination=staging.filePath(taskSnapshot);
        const auto siblings=QDir(taskRoot+"/v1/"+scope).entryList({"*.jsonl","*.jsonl.branch"},QDir::Files);
        if (siblings!=QStringList{"task-journal.jsonl"} || !readScoped(taskRoot,"v1/"+scope+"/task-journal.jsonl") ||
            !stageLegacy(legacyExecutable,{"export",kind,scope,taskRoot,destination}))
            return corrupt;
        const auto input=read(destination,extraLimit-extraBytes);
        if (!input)
            return unavailable;
        extras.insert(taskSnapshot,entry(*input));
        metadata["taskWriter"]=selection.contains("taskWriter") ? selection["taskWriter"] : QJsonValue("agent");
    }
    const auto base=read(legacy,maximum);
    if (!base)
        return unavailable;
    QJsonObject manifest{{"format",3},{"kind",kind},{"scope",scope},{"metadata",metadata},
        {"base",entry(*base)},{"files",extras}};
    manifest.insert("manifestSha256",sha(encode(manifest)));
    const auto package=encode(manifest);
    const auto parent=target.absoluteDir().absolutePath();
    const auto saved=artifact::publish(parent,artifact::directoryIdentity(parent),target.fileName(),package,
        [](const QString &){return true;},maximum);
    if (const auto *error=std::get_if<Error>(&saved))
        return *error;
    return QJsonObject{{"scope",scope},{"kind",kind},{"sha256",sha(package)},{"bytes",package.size()},
        {"metadata",metadata}};
}

Result<QJsonObject> Bundle::restore(const QString &kind,const QString &scope,const QString &input,
                                    const QJsonObject &deployment,const QString &destination,bool publish,
                                    bool allowDisabled,qint64 budget,const std::function<bool()> &interrupted) const
{
    if (!safeScope(kind,scope) || budget<0 || deployment.size()!=1 ||
        !dependencies(deployment["packages"]) || !QFileInfo(input).isAbsolute())
        return invalid;
    const auto package=read(input,legacyMaximum);
    if (!package)
        return unavailable;
    if (!nextPath(destination)) {
        if (publish && directory(destination)) {
            const auto markers=readScoped(destination,"work-restore.json");
            const auto row=markers ? QJsonDocument::fromJson(*markers).object() : QJsonObject{};
            if (row["sourceSha256"]==sha(*package) && row["kind"]==kind && row["scope"]==scope &&
                row["target"]==destination && directory(destination+"/sessions/v1/"+scope))
                return row;
        }
        return invalid;
    }
    auto manifest=QJsonDocument::fromJson(*package).object();
    if (manifest["kind"]!=kind || manifest["scope"]!=scope)
        return invalid;
    const auto format=manifest["format"].toInt();
    auto metadata=emptyMetadata();
    QMap<QString,QByteArray> payload;
    QByteArray legacy;
    QByteArray pendingTasks;
    qint64 extras=0;
    if (format==2) {
        legacy=*package;
    } else if (format==3) {
        if (package->size()>maximum || manifest.size()!=7 || !manifest["metadata"].isObject() || !manifest["files"].isObject())
            return invalid;
        const auto seal=manifest.take("manifestSha256").toString();
        const auto baseline=decode(manifest["base"]);
        if (sha(encode(manifest))!=seal || !baseline)
            return Error{ErrorCode::Conflict,"Backup manifest or legacy snapshot digest changed"};
        legacy=*baseline;
        metadata=manifest["metadata"].toObject();
        const auto taskIds=metadata["tasks"].toArray(),artifacts=metadata["artifacts"].toArray();
        const bool hasPolicy=metadata.contains("policySnapshot");
        if (hasPolicy && (kind!="project" || !policySnapshot(metadata["policySnapshot"],scope)))
            return Error{ErrorCode::Conflict,"Policy snapshot digest or project scope changed"};
        if (metadata.size()!=6+int(hasPolicy) ||
            !metadata["taskWriter"].isString() ||
            (!metadata["taskWriter"].toString().isEmpty() && !identifier(metadata["taskWriter"].toString())) ||
            !dependencies(metadata["dependencies"]) || !settingsValid(metadata["settings"]) ||
            !metadata["tasks"].isArray() || !validTaskRefs(taskIds) ||
            !metadata["artifacts"].isArray() || artifacts.size()>48 || !validProjects(metadata["projects"]) ||
            (kind=="project" && !metadata["projects"].toArray().isEmpty()))
            return Error{ErrorCode::Conflict,"Backup metadata does not match the scoped format"};
        const auto listed=manifest["files"].toObject();
        QSet<QString> keys, artifactIds;
        for (const auto &item : taskIds) {
            const auto name=item.toString();
            const auto path=taskFile(scope,name);
            const auto bytes=decode(listed.value(path));
            const auto task=bytes ? frozenTask(*bytes,name) : std::nullopt;
            if (!task || keys.contains(path.toCaseFolded()))
                return corrupt;
            keys.insert(path.toCaseFolded());
            payload.insert(path,encode(*task));
            extras+=payload.value(path).size();
            if (extras>extraLimit)
                return corrupt;
        }
        for (const auto &item : artifacts) {
            const auto row=item.toObject();
            const auto id=(row["artifactId"].toString()+"/"+row["version"].toString()).toCaseFolded();
            if (!artifactEntry(row) || artifactIds.contains(id))
                return corrupt;
            artifactIds.insert(id);
            if (!row.contains("file"))
                continue;
            const auto path="files/"+row["file"].toString();
            const auto bytes=decode(listed.value(path));
            if (!bytes || !disjoint(keys,path) || sha(*bytes)!=row["sha256"].toString())
                return corrupt;
            keys.insert(path.toCaseFolded());
            payload.insert(path,*bytes);
            extras+=bytes->size();
            if (extras>extraLimit)
                return corrupt;
        }
        const auto writer=metadata["taskWriter"].toString();
        if (!writer.isEmpty()) {
            const auto bytes=decode(listed.value(taskSnapshot));
            if (!bytes || bytes->isEmpty())
                return corrupt;
            pendingTasks=*bytes;
            extras+=pendingTasks.size();
        }
        if (extras>extraLimit || listed.size()!=payload.size()+(pendingTasks.isEmpty() ? 0 : 1))
            return Error{ErrorCode::Conflict,"Backup inventory does not account for every file"};
    } else {
        return invalid;
    }
    const auto missingSet=missingPackages(metadata["dependencies"].toArray(),deployment["packages"].toArray());
    const auto target=QFileInfo(destination).absoluteDir();
    const QStorageInfo volume(target.absolutePath());
    const qint64 required=2LL*legacy.size()+2*extras+512*1024;
    const auto available=budget ? qMin(budget,volume.bytesAvailable()) : volume.bytesAvailable();
    if (available<required)
        return Error{ErrorCode::Unavailable,"Insufficient space for a consistent staged restore"};
    if (publish && !missingSet.isEmpty() && !allowDisabled)
        return missing;

    QTemporaryDir staging(target.filePath(".mw-work-restore-XXXXXX"));
    if (!staging.isValid())
        return unavailable;
    const auto source=staging.filePath("legacy.json"), root=staging.filePath("profile");
    if (!write(source,legacy) || !stageLegacy(legacyExecutable,{"restore-profile",kind,scope,source,root}))
        return Error{ErrorCode::Conflict,"Legacy project data could not be staged and checked"};
    if (!pendingTasks.isEmpty()) {
        const auto incoming=staging.filePath(taskSnapshot);
        const auto tasksPath=root+"/tasks";
        const auto taskTool=QFileInfo(legacyExecutable).absoluteDir().filePath(
#ifdef Q_OS_WIN
            "mw_storage_task.exe"
#else
            "mw_storage_task"
#endif
        );
        if (!write(incoming,pendingTasks) ||
            !stageLegacy(legacyExecutable,{"restore",kind,scope,incoming,tasksPath}) ||
            !stageLegacy(taskTool,{"--prepare-restore","--root="+tasksPath,"--workspace="+scope,
                "--writer="+metadata["taskWriter"].toString(),"--reader=restore-preview"}))
            return corrupt;
    }
    QJsonObject plan{{"scope",scope},{"kind",kind},{"format",format},{"sourceSha256",sha(*package)},
        {"state",missingSet.isEmpty() ? "ready" : "disabled"},{"missing",missingSet},{"requiredBytes",double(required)},
        {"metadata",metadata}};
    if (!publish)
        return plan;

    for (auto item=payload.begin();item!=payload.end();++item) {
        const auto path=root+"/"+item.key();
        if (!QDir().mkpath(QFileInfo(path).absolutePath()) || !write(path,item.value()))
            return unavailable;
    }
    const auto settings=metadata["settings"].toObject();
    if (!settings.isEmpty()) {
        const auto state=root+"/state";
        if (!QDir().mkpath(state) || !write(state+"/"+settingName(kind,scope),
            encode({{"schemaVersion",1},{"revision",0},{"values",settings}})))
            return unavailable;
    }
    if (metadata.contains("policySnapshot")) {
        const auto policy=root+"/policy-state";
        if (!QDir().mkpath(policy) || !write(policy+"/import-pending.json",encode(metadata["policySnapshot"].toObject())))
            return unavailable;
        plan["policyRestored"]="pending-review";
    }
    plan["target"]=destination;
    plan["rebindRequired"]=true;
    plan["authorizationRestored"]=false;
    if (!write(root+"/work-restore.json",encode(plan)))
        return unavailable;
    if (interrupted && interrupted())
        return cancelled;
    const auto committed=publishDirectory(root,destination);
    if (const auto *error=std::get_if<Error>(&committed))
        return *error;
    return plan;
}
}
