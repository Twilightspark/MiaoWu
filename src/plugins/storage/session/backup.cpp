#include "plugins/storage/session/session_log.h"
#include "plugins/storage/knowledge/catalog_format.h"

#include <QCoreApplication>
#include <QCryptographicHash>
#include <QDir>
#include <QFileInfo>
#include <QLockFile>
#include <QRegularExpression>
#include <QSaveFile>
#include <QTemporaryDir>
#include <cstdio>

namespace {
using namespace mw::core;
using mw::storage::session::SessionLog;
constexpr qint64 maxDocument=64*1024*1024;
constexpr int backupFormat=2;

int fail(const char *message)
{
    std::fprintf(stderr,"%s\n",message);
    return 3;
}

bool safeFileName(const QString &name)
{
    static const QRegularExpression pattern(QStringLiteral("\\A[A-Za-z_][A-Za-z0-9_-]{0,95}\\.jsonl(?:\\.branch)?\\z"));
    static const QRegularExpression device(QStringLiteral("\\A(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])\\z"),
                                           QRegularExpression::CaseInsensitiveOption);
    const auto id=name.section('.',0,0);
    return pattern.match(name).hasMatch() &&
        (id.startsWith('_') ? device.match(id.mid(1)).hasMatch() : !device.match(id).hasMatch());
}

QString sessionName(const QString &name)
{
    const auto suffix=name.indexOf('.');
    auto id=name.left(suffix);
    if (id.startsWith('_'))
        id.remove(0,1);
    return id;
}

bool scopeMatches(const QString &kind,const QString &scope)
{
    static const QRegularExpression project(QStringLiteral("\\Ap-[0-9a-f]{32}\\z"));
    return (kind=="user" && scope=="personal") || (kind=="project" && project.match(scope).hasMatch());
}

std::optional<QByteArray> readLimited(const QString &path,qint64 limit)
{
    QFile input(path);
    const QFileInfo info(path);
    if (!info.isFile() || info.isSymLink() || !input.open(QIODevice::ReadOnly))
        return std::nullopt;
    const auto bytes=input.read(limit+1);
    if (bytes.size()>limit || !input.atEnd())
        return std::nullopt;
    return bytes;
}

QByteArray sha(const QByteArray &bytes)
{
    return QCryptographicHash::hash(bytes,QCryptographicHash::Sha256).toHex();
}

JsonValue fileEntry(const QByteArray &bytes)
{
    return JsonValue(JsonValue::Object{{"sha256",JsonValue(QString::fromLatin1(sha(bytes)))},
                                       {"base64",JsonValue(QString::fromLatin1(bytes.toBase64()))}});
}

QStringList stateNames(const QString &scope)
{
    return {scope+".knowledge.json",scope+".memory.json"};
}

bool verifiedCatalog(const QByteArray &bytes)
{
    const auto decoded=JsonValue::parse(bytes);
    const auto *catalog=std::get_if<JsonValue>(&decoded);
    return catalog && mw::storage::knowledge::validCatalog(*catalog);
}

bool writeNew(const QString &path,const QByteArray &bytes)
{
    const QFileInfo info(path);
    if (info.exists() || info.isSymLink())
        return false;
    QSaveFile file(path);
    file.setDirectWriteFallback(false);
    return file.open(QIODevice::WriteOnly) && file.write(bytes)==bytes.size() && file.commit();
}

int exportScope(const QString &kind,const QString &scope,const QString &root,const QString &output,
                const QString &stateRoot)
{
    SessionLog log(root);
    if (std::holds_alternative<Error>(log.open()))
        return fail("Cannot acquire the session store for export");
    const auto listing=log.directory(scope);
    if (std::holds_alternative<Error>(listing))
        return fail("Cannot list the selected backup scope");
    const QDir directory(QDir(log.root()).filePath("v1/"+scope));
    const auto files=directory.entryInfoList({"*.jsonl","*.jsonl.branch"},QDir::Files | QDir::NoSymLinks);
    JsonValue::Object entries;
    qint64 total=0;
    for (const auto &file : files) {
        const auto name=file.fileName();
        if (!safeFileName(name))
            return fail("Session file name is outside the backup format");
        if (name.endsWith(".branch") && !directory.exists(name.chopped(7)))
            continue; // An interrupted branch without a journal is not published.
        const auto bytes=readLimited(file.absoluteFilePath(),maxDocument/2-total);
        if (!bytes)
            return fail("Cannot read an in-scope file within the export budget");
        total+=bytes->size();
        entries.emplace(name,fileEntry(*bytes));
    }
    JsonValue::Object manifest{
        {"format",JsonValue::fromInteger(backupFormat)},{"kind",JsonValue(kind)},{"scope",JsonValue(scope)},
        {"files",JsonValue(std::move(entries))}};
    if (!stateRoot.isEmpty()) {
        const QDir state(stateRoot);
        if (!QDir::isAbsolutePath(stateRoot) || state.isRoot() || !state.exists() ||
            state.canonicalPath()!=state.absolutePath() || state.canonicalPath().startsWith("//"))
            return fail("State export requires a local canonical directory");
        JsonValue::Object records;
        for (const auto &name : stateNames(scope)) {
            const auto path=state.filePath(name);
            QLockFile lock(path+".lock");
            lock.setStaleLockTime(0);
            if (!lock.tryLock(0))
                return fail("Cannot acquire the scoped state for export");
            const QFileInfo info(path);
            if (!info.exists() && !info.isSymLink())
                continue;
            const auto bytes=readLimited(path,qMin<qint64>(mw::storage::knowledge::catalogLimit,
                                                          maxDocument/2-total));
            if (!bytes || !verifiedCatalog(*bytes))
                return fail("Scoped state cannot be exported without a valid catalog");
            total+=bytes->size();
            records.emplace(name,fileEntry(*bytes));
        }
        manifest.emplace("state",JsonValue(std::move(records)));
    }
    const auto manifestData=JsonValue(manifest).toJson();
    const auto *manifestBytes=std::get_if<QByteArray>(&manifestData);
    if (!manifestBytes)
        return fail("Cannot encode backup manifest");
    manifest.emplace("manifestSha256",JsonValue(QString::fromLatin1(sha(*manifestBytes))));
    const auto data=JsonValue(std::move(manifest)).toJson();
    const auto *bytes=std::get_if<QByteArray>(&data);
    const QFileInfo destination(output);
    QTemporaryDir staging(destination.absoluteDir().filePath(".mw-export-XXXXXX"));
    if (!bytes || bytes->size()>maxDocument || !staging.isValid() ||
        !writeNew(staging.filePath("bundle"),*bytes) ||
        !QFile::rename(staging.filePath("bundle"),destination.absoluteFilePath()))
        return fail("Cannot publish export file");
    return 0;
}

const JsonValue *member(const JsonValue &value,const QString &key)
{
    const auto *object=value.object();
    if (!object)
        return nullptr;
    const auto it=object->find(key);
    return it!=object->end() ? &it->second : nullptr;
}

QString get(const JsonValue &value,const QString &key)
{
    const auto *field=member(value,key);
    const auto *string=field ? field->string() : nullptr;
    return string ? *string : QString();
}

std::optional<QByteArray> decodeFile(const JsonValue &value)
{
    if (!value.object() || value.object()->size()!=2)
        return std::nullopt;
    const auto *base64=member(value,"base64");
    const auto *string=base64 ? base64->string() : nullptr;
    if (!string)
        return std::nullopt;
    const auto encoded=string->toLatin1();
    const auto bytes=QByteArray::fromBase64(encoded);
    if (QString::fromLatin1(encoded)!=*string || bytes.toBase64()!=encoded ||
        QString::fromLatin1(sha(bytes))!=get(value,"sha256"))
        return std::nullopt;
    return bytes;
}

bool verifyJournal(SessionLog &log,const QString &scope,const QString &id)
{
    QString cursor="0";
    do {
        const auto list=log.list(scope,id,cursor,100);
        const auto *value=std::get_if<JsonValue>(&list);
        const auto *events=value ? member(*value,"events") : nullptr;
        const auto *more=value ? member(*value,"more") : nullptr;
        if (!events || !events->array() || !more || !more->boolean())
            return false;
        if (!*more->boolean())
            return true;
        if (events->array()->empty())
            return false;
        cursor=get(events->array()->back(),"seq");
    } while (!cursor.isEmpty());
    return false;
}

int restoreScope(const QString &kind,const QString &scope,const QString &source,const QString &requested)
{
    const QFileInfo dest(requested);
    if (!dest.isAbsolute() || dest.exists() || dest.isSymLink() || !dest.absoluteDir().exists())
        return fail("Restore requires a new directory with an existing parent");
    const auto raw=readLimited(source,maxDocument);
    if (!raw)
        return fail("Cannot read the backup file within the restore budget");
    const auto parsed=JsonValue::parse(*raw);
    const auto *data=std::get_if<JsonValue>(&parsed);
    const auto *version=data ? member(*data,"format") : nullptr;
    const auto *files=data ? member(*data,"files") : nullptr;
    const auto *state=data ? member(*data,"state") : nullptr;
    if (version && version->boundedInteger(1,1))
        return fail("Backup format 1 cannot detect missing files. Export again from the original store");
    if (!data || !data->object() || data->object()->size()!=(state ? 6 : 5) || !version ||
        !version->boundedInteger(backupFormat,backupFormat) || get(*data,"kind")!=kind ||
        get(*data,"scope")!=scope ||
        !files || !files->object() || (state && !state->object()))
        return fail("Backup format or scope does not match the requested restore");
    auto manifest=*data->object();
    manifest.erase("manifestSha256");
    const auto manifestData=JsonValue(std::move(manifest)).toJson();
    const auto *manifestBytes=std::get_if<QByteArray>(&manifestData);
    if (!manifestBytes || QString::fromLatin1(sha(*manifestBytes))!=get(*data,"manifestSha256"))
        return fail("Backup manifest digest does not match");
    QTemporaryDir stage(dest.absoluteDir().filePath(".mw-restore-XXXXXX"));
    if (!stage.isValid())
        return fail("Cannot create the restore workspace");
    const auto folder=stage.filePath("v1/"+scope);
    if (!QDir().mkpath(folder))
        return fail("Cannot stage the selected restore scope");
    QMap<QString,QByteArray> decoded;
    QSet<QString> caseFolded;
    qint64 total=0;
    for (const auto &[name,value] : *files->object()) {
        const auto entry=name.toCaseFolded();
        if (!safeFileName(name) || caseFolded.contains(entry))
            return fail("Backup contains an invalid or conflicting file name");
        caseFolded.insert(entry);
        const auto bytes=decodeFile(value);
        if (!bytes)
            return fail("Backup file digest does not match");
        total+=bytes->size();
        if (total>maxDocument/2)
            return fail("Backup exceeds the decoded restore budget");
        decoded.insert(name,*bytes);
    }
    if (state) {
        const auto allowed=stateNames(scope);
        if (!QDir().mkpath(stage.filePath("state")))
            return fail("Cannot stage scoped state");
        for (const auto &[name,value] : *state->object()) {
            if (!allowed.contains(name))
                return fail("Scoped state contains an unexpected file");
            const auto bytes=decodeFile(value);
            if (!bytes || bytes->size()>mw::storage::knowledge::catalogLimit || !verifiedCatalog(*bytes))
                return fail("Scoped state digest or size does not match");
            total+=bytes->size();
            if (total>maxDocument/2 || !writeNew(stage.filePath("state/"+name),*bytes))
                return fail("Cannot stage the scoped state within the restore budget");
        }
    }
    for (auto it=decoded.cbegin();it!=decoded.cend();++it)
        if ((it.key().endsWith(".branch") && !decoded.contains(it.key().chopped(7))) ||
            !writeNew(QDir(folder).filePath(it.key()),it.value()))
            return fail("Cannot stage a complete backup");
    SessionLog log(stage.path());
    if (std::holds_alternative<Error>(log.open()))
        return fail("Cannot verify the restored journal");
    for (auto it=decoded.cbegin();it!=decoded.cend();++it)
        if (!it.key().endsWith(".branch") && !verifyJournal(log,scope,sessionName(it.key())))
            return fail("Backup has invalid session records");
    log.close();
    // Reject logs whose contents were repaired by the ordinary tail recovery path.
    for (auto it=decoded.cbegin();it!=decoded.cend();++it)
        if (readLimited(QDir(folder).filePath(it.key()),it.value().size())!=std::optional<QByteArray>(it.value()))
            return fail("Backup does not contain a complete journal");
    const auto recovery=JsonValue(JsonValue::Object{{"kind",JsonValue(kind)},{"scope",JsonValue(scope)},
        {"manifestSha256",JsonValue(get(*data,"manifestSha256"))}}).toJson();
    const auto *receipt=std::get_if<QByteArray>(&recovery);
    if (!receipt || !writeNew(stage.filePath("restore-receipt.json"),*receipt))
        return fail("Cannot write the restore receipt");
    if (QFileInfo::exists(requested) || !QDir().rename(stage.path(),requested))
        return fail("Cannot publish restore without overwriting existing data");
    stage.setAutoRemove(false);
    return 0;
}

int restoreProfile(const QString &kind,const QString &scope,const QString &source,const QString &requested)
{
    const QFileInfo dest(requested);
    const auto parent=dest.absoluteDir();
    if (!dest.isAbsolute() || dest.exists() || dest.isSymLink() || !parent.exists() ||
        parent.canonicalPath()!=parent.absolutePath() || parent.absolutePath().startsWith("//"))
        return fail("Profile restore requires a new directory under a local canonical parent");
    QTemporaryDir staging(parent.filePath(".mw-profile-XXXXXX"));
    if (!staging.isValid())
        return fail("Cannot stage profile recovery");
    const auto sessions=staging.filePath("sessions");
    const int result=restoreScope(kind,scope,source,sessions);
    if (result)
        return result;
    if (QFileInfo::exists(sessions+"/state") && !QDir().rename(sessions+"/state",staging.filePath("state")))
        return fail("Cannot stage profile catalogs");
    if (QFileInfo::exists(requested) || QFileInfo(requested).isSymLink() ||
        !QDir().rename(staging.path(),requested))
        return fail("Cannot publish a new profile");
    staging.setAutoRemove(false);
    return 0;
}
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args=app.arguments();
    const bool exporting=(args.size()==6 || args.size()==7) && args.at(1)=="export";
    const bool restoring=args.size()==6 && args.at(1)=="restore";
    const bool profile=args.size()==6 && args.at(1)=="restore-profile";
    if ((!exporting && !restoring && !profile) ||
        !scopeMatches(args.at(2),args.at(3))) {
        std::fputs("Usage: mw_session_backup export user|project SCOPE STORAGE OUTPUT [STATE] | "
                   "restore user|project SCOPE INPUT NEW_STORAGE | restore-profile user|project SCOPE INPUT NEW_PROFILE\n",stderr);
        return 2;
    }
    if (profile)
        return restoreProfile(args.at(2),args.at(3),args.at(4),args.at(5));
    return exporting ? exportScope(args.at(2),args.at(3),args.at(4),args.at(5),
                                   args.size()==7 ? args.at(6) : QString{}) :
        restoreScope(args.at(2),args.at(3),args.at(4),args.at(5));
}
