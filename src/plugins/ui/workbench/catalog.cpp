#include "catalog.h"
#include "platform/checked_project_file.h"

#include <QCryptographicHash>
#include <QDir>
#include <QFileInfo>
#include <QJsonDocument>
#include <QRegularExpression>

namespace mw::workbench {
using namespace core;
namespace {
const Error invalid{ErrorCode::Invalid,"Invalid package contributions"};
const Error denied{ErrorCode::Denied,"This capability is unavailable in the current workspace"};
const Error changed{ErrorCode::Conflict,"The approved contribution data changed"};
const QRegularExpression id(R"(\A[A-Za-z][A-Za-z0-9_.-]{0,79}\z)");
const QRegularExpression version(R"(\A[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}(?:-[a-z0-9.-]{1,30})?\z)");
const QRegularExpression sha256(R"(\A[0-9a-f]{64}\z)");
const QRegularExpression kindPattern(R"(\A(?:page|action|skill|setting|subscription)\z)");
const QRegularExpression servicePattern(R"(\A[a-z][a-z0-9.-]{0,80}@[1-9][0-9]{0,3}\z)");
const QRegularExpression topicPattern(R"(\A[a-z][a-z0-9.-]{0,80}\z)");

bool text(const QJsonValue &item,int maximum)
{
    const auto raw=item.toString();
    return !raw.trimmed().isEmpty() && raw.toUtf8().size()<=maximum && !raw.contains(QChar::Null);
}

bool relative(const QString &path)
{
    static const QRegularExpression bad(R"([\\:*?"<>|\x00-\x1f])");
    if (path.isEmpty() || path.size()>220 || path.startsWith('/') ||
        bad.match(path).hasMatch() || QDir::cleanPath(path)!=path)
        return false;
    for (const auto &part : path.split('/'))
        if (part.isEmpty() || part=="." || part==".." || part.endsWith('.') || part.endsWith(' '))
            return false;
    return true;
}

std::optional<QJsonObject> read(const QString &root,const QString &name,const QString &pin)
{
    if (!relative(name) || !digest(pin))
        return {};
    const auto data=platform::checkedFile(root,name);
    if (!data || data->bytes.size()>256*1024 || hash(data->bytes)!=pin)
        return {};
    const auto object=QJsonDocument::fromJson(data->bytes);
    return object.isObject() ? std::optional<QJsonObject>(object.object()) : std::nullopt;
}

bool validSetting(const QJsonObject &schema,const QString &target)
{
    const auto scope=schema["scope"].toString(), type=schema["type"].toString();
    if ((scope!="user" && scope!="workspace" && scope!="both") || !schema.contains("default"))
        return false;
    if (type=="boolean")
        return schema.size()==3 && schema["default"].isBool() &&
            (target=="preference" || (target=="grant" && !schema["default"].toBool()));
    if (type=="choice") {
        const auto choices=schema["choices"].toArray();
        if (schema.size()!=4 || choices.isEmpty() || choices.size()>16 ||
            (target!="preference" && target!="model"))
            return false;
        QSet<QString> available;
        for (const auto &choice : choices) {
            const auto value=choice.toString();
            if (!token(value) || available.contains(value))
                return false;
            available.insert(value);
        }
        return available.contains(schema["default"].toString());
    }
    if (type=="integer") {
        const auto min=schema["min"].toInt(), max=schema["max"].toInt(), value=schema["default"].toInt();
        return target=="preference" && schema.size()==5 && schema["min"].isDouble() &&
            schema["max"].isDouble() && schema["default"].isDouble() &&
            schema["min"]==min && schema["max"]==max && schema["default"]==value &&
            min<=max && min<=value && value<=max;
    }
    return false;
}

std::optional<Entry> parse(const QJsonObject &object,const QString &package,const QString &release,const QString &path)
{
    Entry entry{package,release,object["id"].toString(),object["kind"].toString(),object["title"].toString(),
        object["summary"].toString(),object["permission"].toString(),path,object["target"].toString(),
        object["sha256"].toString(),{},object["setting"].toObject()};
    if (!token(entry.id) || !kindPattern.match(entry.kind).hasMatch() || !text(object["title"],200) ||
        !text(object["summary"],1200) || !object["permission"].isString() ||
        (!entry.permission.isEmpty() && !token(entry.permission)) || !object["requires"].isArray())
        return {};
    for (const auto &item : object["requires"].toArray()) {
        const auto requirement=item.toString();
        if (!servicePattern.match(requirement).hasMatch() || entry.services.contains(requirement))
            return {};
        entry.services.insert(requirement);
    }
    if (entry.services.size()>8 || object.size()!=(entry.kind=="skill" || entry.kind=="setting" ? 8 : 7))
        return {};
    if (entry.kind=="page") {
        const QSet<QString> pages{"projects","sessions","knowledge","artifacts","capabilities","settings","files","help"};
        if (!pages.contains(entry.target))
            return {};
    } else if (entry.kind=="action") {
        if (entry.permission.isEmpty() || !token(entry.target))
            return {};
    } else if (entry.kind=="skill") {
        if (!relative(entry.target) || !digest(entry.contentSha))
            return {};
    } else if (entry.kind=="setting") {
        if (entry.permission.isEmpty() || !validSetting(entry.setting,entry.target))
            return {};
    } else if (!topicPattern.match(entry.target).hasMatch() || entry.permission.isEmpty()) {
        return {};
    }
    return entry;
}
}

bool token(const QString &value) {return id.match(value).hasMatch();}
bool digest(const QString &value) {return sha256.match(value).hasMatch();}

QString hash(const QByteArray &bytes)
{
    return QString::fromLatin1(QCryptographicHash::hash(bytes,QCryptographicHash::Sha256).toHex());
}

bool localDirectory(const QString &path)
{
    const QFileInfo info(path);
#ifdef Q_OS_WIN
    const auto mode=Qt::CaseInsensitive;
#else
    const auto mode=Qt::CaseSensitive;
#endif
    return info.isAbsolute() && info.isDir() && !info.isSymLink() && !path.startsWith("//") &&
        !path.contains('\\') && info.canonicalFilePath().compare(path,mode)==0;
}

QString Entry::key() const {return package+"/"+id;}
bool Entry::available(const Access &access) const
{
    return access.services.contains(services) && (permission.isEmpty() || access.permissions.contains(permission));
}
QJsonObject Entry::view() const
{
    return {{"key",key()},{"package",package},{"version",version},{"title",title},{"summary",summary}};
}

Result<Catalog> Catalog::load(const QString &root,const QString &index,const QString &approved)
{
    if (!localDirectory(root))
        return denied;
    const auto registry=read(root,index,approved);
    if (!registry)
        return changed;
    const int generation=registry->value("generation").toInt();
    const auto packages=registry->value("packages").toArray();
    if (registry->size()!=3 || registry->value("format")!=1 || generation<1 ||
        registry->value("generation")!=generation || !registry->value("packages").isArray() || packages.size()>48)
        return invalid;
    Catalog catalog{root,approved,generation,{}};
    QSet<QString> seen,paths;
    for (const auto &item : packages) {
        const auto row=item.toObject();
        const auto package=row["id"].toString(),release=row["version"].toString(),path=row["path"].toString();
        if (row.size()!=4 || !token(package) || !version.match(release).hasMatch() || !relative(path) ||
            seen.contains(package.toCaseFolded()) || paths.contains(path.toCaseFolded()))
            return invalid;
        const auto manifest=read(root,path+"/contributions.json",row["sha256"].toString());
        if (!manifest)
            return changed;
        const auto contributions=manifest->value("entries").toArray();
        if (manifest->size()!=4 || manifest->value("format")!=1 || manifest->value("packageId")!=package ||
            manifest->value("version")!=release || !manifest->value("entries").isArray() ||
            contributions.size()>48 || catalog.entries.size()+contributions.size()>192)
            return invalid;
        QSet<QString> keys;
        for (const auto &value : contributions) {
            const auto entry=parse(value.toObject(),package,release,path);
            if (!entry || keys.contains(entry->id.toCaseFolded()))
                return invalid;
            catalog.entries.append(*entry);
            keys.insert(entry->id.toCaseFolded());
        }
        seen.insert(package.toCaseFolded());
        paths.insert(path.toCaseFolded());
    }
    return catalog;
}

QJsonArray Catalog::project(const QString &kind,const Access &access) const
{
    QJsonArray out;
    for (const auto &entry : entries)
        if (entry.kind==kind && entry.available(access))
            out.append(entry.view());
    return out;
}

const Entry *Catalog::find(const QString &kind,const QString &key,const Access &access) const
{
    for (const auto &entry : entries)
        if (entry.kind==kind && entry.key()==key && entry.available(access))
            return &entry;
    return nullptr;
}

Result<QJsonObject> Catalog::skill(const QString &key,const Access &access) const
{
    const auto *entry=find("skill",key,access);
    if (!entry)
        return denied;
    const auto file=platform::checkedFile(root,entry->packagePath+"/"+entry->target);
    if (!file || file->bytes.size()>32768 || hash(file->bytes)!=entry->contentSha)
        return changed;
    const auto body=QString::fromUtf8(file->bytes);
    if (body.contains(QChar::Null) || body.toUtf8()!=file->bytes)
        return invalid;
    auto out=entry->view();
    out.insert("body",body);
    out.insert("sha256",entry->contentSha);
    return out;
}
}
