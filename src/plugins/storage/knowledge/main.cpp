#include "plugins/storage/knowledge/authority.h"

#include <QCoreApplication>
#include <QDir>
#include <QFile>
#include <QFileInfo>
#include <QLockFile>
#include <QRegularExpression>
#include <QSaveFile>
#include <QUuid>
#include <cstdio>
#include <memory>

namespace {
using namespace mw::core;
using namespace mw::storage::knowledge;
#ifdef MW_USER_PROJECT_MEMORY
const QString catalogSuffix=".memory.json";
const QString catalogKind="memory";
#else
const QString catalogSuffix=".knowledge.json";
const QString catalogKind="knowledge";
#endif

bool safeScope(const QString &scope)
{
#ifdef MW_USER_PROJECT_MEMORY
    static const QRegularExpression project(QStringLiteral("\\Ap-[0-9a-f]{32}\\z"));
    return scope=="personal" || project.match(scope).hasMatch();
#else
    return safeId(scope);
#endif
}

JsonValue object(JsonValue::Object fields) { return JsonValue(std::move(fields)); }
JsonValue text(const QString &value) { return JsonValue(value); }

int reject(const char *reason)
{
    std::fprintf(stderr,"%s\n",reason);
    return 3;
}

int output(const JsonValue &value)
{
    const auto encoded=value.toJson();
    const auto *bytes=std::get_if<QByteArray>(&encoded);
    if (!bytes)
        return reject("Cannot encode knowledge response");
    return std::fwrite(bytes->constData(),1,size_t(bytes->size()),stdout)==size_t(bytes->size()) ? 0 : 1;
}

std::optional<QByteArray> loadFile(const QString &path,int maximum)
{
    const QFileInfo info(path);
    QFile file(path);
    const auto canonical=QDir::fromNativeSeparators(info.canonicalFilePath());
    if (!info.isFile() || info.isSymLink() || canonical.startsWith("//") || !file.open(QIODevice::ReadOnly))
        return std::nullopt;
    auto bytes=file.read(maximum+1);
    if (bytes.size()>maximum || !file.atEnd())
        return std::nullopt;
    return bytes;
}

bool save(const QString &path,const JsonValue::Object &rows)
{
    const auto encoded=object(rows).toJson();
    const auto *bytes=std::get_if<QByteArray>(&encoded);
    QSaveFile file(path);
    file.setDirectWriteFallback(false);
    return bytes && bytes->size()<=catalogLimit && file.open(QIODevice::WriteOnly) &&
        file.write(*bytes)==bytes->size() && file.commit();
}

int query(const JsonValue::Object &rows,const QString &keyword)
{
    if (keyword.trimmed().isEmpty() || keyword.size()>128)
        return reject("Enter a search term between 1 and 128 characters");
    JsonValue::Array results;
    for (const auto &[id,row] : rows) {
        if (fieldText(row,"state")!="active")
            continue;
        const auto source=fieldText(row,"content");
        const int at=source.indexOf(keyword,0,Qt::CaseInsensitive);
        if (at<0)
            continue;
        int start=qMax(0,at-24), end=qMin(source.size(),at+keyword.size()+48);
        if (source.at(start).isLowSurrogate() && start)
            --start;
        if (end<source.size() && source.at(end).isLowSurrogate())
            ++end;
        results.push_back(object({{"id",text(id)},{"revision",text(fieldText(row,"revision"))},
                                  {"startUtf16",JsonValue::fromInteger(start)},
                                  {"excerpt",text(source.mid(start,end-start))}}));
        if (results.size()==20)
            break;
    }
    return output(object({{"matches",JsonValue(std::move(results))}}));
}

int run(const QStringList &args)
{
    if (args.size()<5)
        return 2;
    const auto cmd=args.at(1), scope=args.at(3), id=args.at(4);
    if (!safeScope(scope) || (cmd!="find" && !safeId(id)) ||
        (cmd=="find" ? args.size()!=5 :
         (cmd=="put" ? args.size()!=7 : (cmd=="get" || cmd=="revoke" || cmd=="adopt" ? args.size()!=6 : true))))
        return 2;
    const QString requested=QDir::cleanPath(QDir::fromNativeSeparators(args.at(2)));
    const QFileInfo root(requested);
    const QString canonical=root.canonicalFilePath();
#ifdef Q_OS_WIN
    const auto caseRule=Qt::CaseInsensitive;
#else
    const auto caseRule=Qt::CaseSensitive;
#endif
    if (!QDir::isAbsolutePath(requested) || !root.isDir() || root.isSymLink() ||
        canonical.startsWith("//") || canonical.compare(requested,caseRule)!=0)
        return reject("Knowledge catalog requires a local state directory");

    const auto authorityOption=qEnvironmentVariable("MW_KNOWLEDGE_AUTHORITY");
    QString authorityPath;
    std::unique_ptr<QLockFile> authorityLock;
    QJsonObject authority;
    if (!authorityOption.isEmpty()) {
        const auto authorityRoot=stateDirectory(authorityOption);
        if (authorityRoot.isEmpty() || authorityRoot.compare(canonical,Qt::CaseInsensitive)==0 || !scopeName(scope))
            return reject("Knowledge authority must be a separate trusted state directory");
        authorityPath=authorityFile(authorityRoot,scope,catalogKind);
        authorityLock=std::make_unique<QLockFile>(authorityPath+".lock");
        authorityLock->setStaleLockTime(0);
        if (!authorityLock->tryLock(0))
            return reject("Knowledge authority is busy");
        const auto approved=readAuthority(authorityPath);
        if (!approved)
            return reject("Knowledge authority is invalid");
        authority=*approved;
    }

    const auto wanted=scope+catalogSuffix;
    const auto path=QDir(canonical).filePath(wanted);
    QLockFile lock(path+".lock");
    lock.setStaleLockTime(0);
    if (!lock.tryLock(0))
        return reject("Knowledge catalog is unavailable or busy");
    // Windows case folding must not merge differently named scopes.
    const auto names=QDir(canonical).entryList({"*"+catalogSuffix},QDir::Files | QDir::System);
    for (const auto &name : names) {
        if (name!=wanted && name.compare(wanted,Qt::CaseInsensitive)==0)
            return reject("Knowledge scope name conflicts by case");
    }
    JsonValue::Object rows;
    const QFileInfo existing(path);
    if (existing.isSymLink())
        return reject("Knowledge catalog must be a regular file");
    if (existing.exists()) {
        const auto bytes=loadFile(path,catalogLimit);
        if (!bytes)
            return reject("Cannot read the knowledge catalog");
        const auto result=JsonValue::parse(*bytes);
        const auto *parsed=std::get_if<JsonValue>(&result);
        if (!parsed || !parsed->object())
            return reject("Knowledge catalog is malformed");
        if (!validCatalog(*parsed))
            return reject("Knowledge catalog record failed integrity validation");
        rows=*parsed->object();
    }
    if (cmd=="find") {
        if (!authorityPath.isEmpty()) {
            for (auto it=rows.begin();it!=rows.end();) {
                if (authority.value(it->first)!=fieldText(it->second,"revision"))
                    it=rows.erase(it);
                else
                    ++it;
            }
        }
        return query(rows,id);
    }
    const auto old=rows.find(id);
    const auto expected=args.at(5);
    if (cmd=="adopt") {
        if (authorityPath.isEmpty() || authority.contains(id) || old==rows.end() ||
            fieldText(old->second,"revision")!=expected || fieldText(old->second,"state")!="active")
            return reject("Cannot adopt a source with existing authority or stale revision");
        authority.insert(id,expected);
        if (!saveAuthority(authorityPath,authority))
            return reject("Cannot save knowledge authority");
        return output(object({{"id",text(id)},{"revision",text(expected)}}));
    }
    if (cmd=="get") {
        if (old==rows.end() || fieldText(old->second,"revision")!=expected || fieldText(old->second,"state")!="active" ||
            (!authorityPath.isEmpty() && authority.value(id)!=expected))
            return reject("Source is absent, revoked or no longer at the selected revision");
        return output(old->second);
    }
    if ((old==rows.end() && (expected!="new" || cmd=="revoke")) ||
        (old!=rows.end() && fieldText(old->second,"revision")!=expected))
        return reject("Source revision changed");
    const auto revision=QUuid::createUuid().toString(QUuid::Id128);
    JsonValue::Object replacement{{"id",text(id)},{"revision",text(revision)},
                                   {"state",text(cmd=="put" ? "active" : "revoked")}};
    if (cmd=="put") {
        const auto bytes=loadFile(args.at(6),documentLimit);
        if (!bytes)
            return reject("Source must be a bounded local file");
        const auto decoded=QString::fromUtf8(*bytes);
        if (decoded.toUtf8()!=*bytes || decoded.contains(QChar(0)))
            return reject("Source must be valid UTF-8 text");
        replacement.emplace("content",text(decoded));
        replacement.emplace("sha256",text(contentDigest(*bytes)));
    }
    if (!authorityPath.isEmpty()) {
        const auto accepted=authority.value(id);
        if (!accepted.isUndefined() && accepted!=expected)
            return reject("Cannot change a source from an older authority revision");
        // 先轮换授权，即使目录保存失败，旧副本也无法继续出现在知识空间中。
        authority.insert(id,revision);
        if (!saveAuthority(authorityPath,authority))
            return reject("Cannot save knowledge authority");
    }
    rows.insert_or_assign(id,object(std::move(replacement)));
    if (!save(path,rows))
        return reject("Cannot save knowledge catalog");
    return output(object({{"id",text(id)},{"revision",text(revision)}}));
}
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto result=run(app.arguments());
    if (result==2) {
#ifdef MW_USER_PROJECT_MEMORY
        std::fputs("Usage: mw_memory put STATE SCOPE ID EXPECTED FILE | "
#else
        std::fputs("Usage: mw_knowledge put STATE SCOPE ID EXPECTED FILE | "
#endif
                   "find STATE SCOPE TERM | get|revoke|adopt STATE SCOPE ID REVISION\n",stderr);
    }
    return result;
}
