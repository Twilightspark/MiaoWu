#include "preferences.h"
#include "platform/checked_project_file.h"

#include <QDir>
#include <QFileInfo>
#include <QJsonDocument>
#include <QLockFile>
#include <QRegularExpression>
#include <QSaveFile>

namespace mw::workbench {
using namespace core;
namespace {
const Error invalid{ErrorCode::Invalid,"Invalid preference or project selection"};
const Error denied{ErrorCode::Denied,"Setting or project is outside the approved scope"};
const Error stale{ErrorCode::Conflict,"Settings were edited or reassembled"};
const Error unavailable{ErrorCode::Unavailable,"Work area state is unavailable"};
const Error busy{ErrorCode::Busy,"Work area state is locked"};
const QRegularExpression projectId(R"(\Ap-[0-9a-f]{32}\z)");

QByteArray encode(const QJsonObject &object) {return QJsonDocument(object).toJson(QJsonDocument::Compact);}

std::optional<QJsonObject> read(const QString &directory,const QString &name)
{
    const auto file=platform::checkedFile(directory,name);
    if (!file || file->bytes.size()>256*1024)
        return {};
    const auto object=QJsonDocument::fromJson(file->bytes);
    return object.isObject() ? std::optional<QJsonObject>(object.object()) : std::nullopt;
}

bool save(const QString &directory,const QString &name,const QJsonObject &row)
{
    const auto bytes=encode(row);
    if (QFileInfo(directory+"/"+name).isSymLink() || bytes.size()>256*1024)
        return false;
    QSaveFile file(directory+"/"+name);
    file.setDirectWriteFallback(false);
    return file.open(QIODevice::WriteOnly) && file.write(bytes)==bytes.size() && file.commit();
}

std::optional<QJsonObject> layer(const QString &directory,const QString &name)
{
    const QFileInfo file(directory+"/"+name);
    if (file.isSymLink())
        return {};
    if (!file.exists())
        return QJsonObject{{"schemaVersion",1},{"revision",0},{"values",QJsonObject{}}};
    auto value=read(directory,name);
    if (!value || value->size()!=3 || value->value("schemaVersion")!=1 || !value->value("values").isObject() ||
        value->value("revision")!=value->value("revision").toInt(-1) || value->value("revision").toInt(-1)<0)
        return {};
    return value;
}

bool valueAllowed(const QJsonObject &schema,const QJsonValue &value)
{
    if (schema["type"]=="boolean")
        return value.isBool();
    if (schema["type"]=="integer") {
        const auto number=value.toInt();
        return value.isDouble() && value==number && number>=schema["min"].toInt() && number<=schema["max"].toInt();
    }
    return value.isString() && schema["choices"].toArray().contains(value);
}

QString file(const Preferences &settings,const QString &scope)
{
    return scope=="user" ? "settings-user.json" : "settings-workspace-"+settings.workspace+".json";
}

QString bindingFile(const Preferences &settings) {return "workbench-active-"+settings.workspace+".json";}

bool current(const Preferences &settings)
{
    const auto name=bindingFile(settings);
    const QFileInfo file(settings.state+"/"+name);
    if (file.isSymLink())
        return false;
    if (!file.exists())
        return true;
    const auto binding=read(settings.state,name);
    return binding && binding->value("catalog")==settings.catalog.approved &&
        binding->value("generation")==settings.catalog.generation;
}

bool permitsLayer(const Entry &entry,const QString &layer)
{
    const auto allowed=entry.setting["scope"].toString();
    return (allowed=="both" || allowed==layer) && (entry.target!="grant" || layer=="workspace");
}

Result<QJsonObject> planFor(const Preferences &settings,const QJsonObject &request)
{
    const auto name=request["key"].toString(), scope=request["layer"].toString();
    if (request.size()!=4 || (scope!="user" && scope!="workspace") || !request.contains("value") ||
        request["revision"]!=request["revision"].toInt(-1) || request["revision"].toInt(-1)<0)
        return invalid;
    const auto *entry=settings.catalog.find("setting",name,settings.access);
    if (!entry || !permitsLayer(*entry,scope))
        return denied;
    if (!valueAllowed(entry->setting,request["value"]))
        return invalid;
    const auto saved=layer(settings.state,file(settings,scope));
    if (!saved)
        return unavailable;
    if (saved->value("revision")!=request["revision"] || request["revision"].toInt()>=1000000000)
        return stale;
    auto proof=request;
    proof.insert("workspace",settings.workspace);
    proof.insert("catalog",settings.catalog.approved);
    proof.insert("kind",entry->target);
    proof.insert("packageVersion",entry->version);
    proof.insert("approvalRequired",entry->target!="preference");
    proof.insert("proof",hash(encode(proof)));
    return proof;
}

std::optional<QJsonObject> projects(const QString &directory)
{
    auto registry=read(directory,"projects.json");
    if (!registry || registry->value("format")!=1 || !registry->value("projects").isObject())
        return {};
    const auto paths=registry->value("projects").toObject();
    if (paths.size()>128)
        return {};
    for (auto it=paths.begin();it!=paths.end();++it)
        if (!projectId.match(it.key()).hasMatch() || !it.value().isString())
            return {};
    return paths;
}

std::optional<QJsonArray> recent(const QString &state)
{
    const QFileInfo info(state+"/recent-projects.json");
    if (info.isSymLink())
        return {};
    if (!info.exists())
        return QJsonArray{};
    const auto record=read(state,info.fileName());
    if (!record || record->size()!=2 || record->value("format")!=1 || !record->value("recent").isArray())
        return {};
    const auto rows=record->value("recent").toArray();
    if (rows.size()>16)
        return {};
    for (const auto &row : rows)
        if (!projectId.match(row.toString()).hasMatch())
            return {};
    return rows;
}
}

Result<void> Preferences::bind(bool profileStartup) const
{
    if (!localDirectory(state) || !token(workspace))
        return invalid;
    QLockFile lock(state+"/settings.lock");
    lock.setStaleLockTime(0);
    if (!lock.tryLock(0))
        return busy;
    const auto name=bindingFile(*this);
    const QFileInfo file(state+"/"+name);
    if (file.isSymLink())
        return unavailable;
    if (file.exists()) {
        const auto previous=read(state,name);
        if (!previous || previous->size()!=2 || !previous->value("generation").isDouble() ||
            !digest(previous->value("catalog").toString()))
            return unavailable;
        if (previous->value("generation")==catalog.generation && previous->value("catalog")==catalog.approved)
            return std::monostate{};
        if (!profileStartup && previous->value("generation").toInt()>=catalog.generation)
            return stale;
    }
    return save(state,name,{{"catalog",catalog.approved},{"generation",catalog.generation}}) ?
        Result<void>(std::monostate{}) : unavailable;
}

Result<QJsonObject> Preferences::show() const
{
    if (!localDirectory(state) || !token(workspace))
        return invalid;
    QLockFile lock(state+"/settings.lock");
    lock.setStaleLockTime(0);
    if (!lock.tryLock(0))
        return busy;
    if (!current(*this))
        return stale;
    const auto user=layer(state,file(*this,"user")), scope=layer(state,file(*this,"workspace"));
    if (!user || !scope)
        return unavailable;
    QJsonArray rows;
    const auto userValues=user->value("values").toObject(), workspaceValues=scope->value("values").toObject();
    for (const auto &entry : catalog.entries) {
        if (entry.kind!="setting" || !entry.available(access))
            continue;
        auto row=entry.view();
        auto value=entry.setting.value("default");
        QString source="default";
        for (const auto &which : {"user","workspace"}) {
            const auto current=which==QStringLiteral("user") ? userValues.value(entry.key()) : workspaceValues.value(entry.key());
            if (permitsLayer(entry,QString::fromLatin1(which)) && valueAllowed(entry.setting,current)) {
                value=current;
                source=QString::fromLatin1(which);
            }
        }
        row.insert("value",value);
        row.insert("layer",source);
        row.insert("kind",entry.target);
        row.insert("schema",entry.setting);
        rows.append(row);
    }
    return QJsonObject{{"workspace",workspace},{"entries",rows},
        {"revisions",QJsonObject{{"user",user->value("revision")},{"workspace",scope->value("revision")}}}};
}

Result<QJsonObject> Preferences::plan(const QJsonObject &request) const
{
    if (!localDirectory(state) || !token(workspace))
        return invalid;
    QLockFile lock(state+"/settings.lock");
    lock.setStaleLockTime(0);
    if (!lock.tryLock(0))
        return busy;
    return current(*this) ? planFor(*this,request) : stale;
}

Result<QJsonObject> Preferences::apply(const QJsonObject &request,const QString &approval) const
{
    if (!localDirectory(state) || !token(workspace))
        return invalid;
    QLockFile lock(state+"/settings.lock");
    lock.setStaleLockTime(0);
    if (!lock.tryLock(0))
        return busy;
    if (!current(*this))
        return stale;
    const auto checked=planFor(*this,request);
    const auto proposal=std::get_if<QJsonObject>(&checked);
    if (!proposal)
        return std::get<Error>(checked);
    if (proposal->value("approvalRequired").toBool() && approval!=proposal->value("proof").toString())
        return denied;
    const auto name=file(*this,request["layer"].toString());
    auto current=layer(state,name);
    if (!current || current->value("revision")!=request["revision"])
        return stale;
    auto values=current->value("values").toObject();
    values.insert(request["key"].toString(),request["value"]);
    current->insert("values",values);
    current->insert("revision",request["revision"].toInt()+1);
    if (!save(state,name,*current))
        return unavailable;
    return QJsonObject{{"revision",current->value("revision")},{"key",request["key"]},{"value",request["value"]},
        {"needsReassembly",proposal->value("approvalRequired")}};
}

Result<QJsonObject> Recent::show() const
{
    if (!localDirectory(registry) || !localDirectory(state))
        return invalid;
    const auto registered=projects(registry);
    const auto picks=recent(state);
    if (!registered || !picks)
        return unavailable;
    QJsonArray rows;
    QSet<QString> included;
    auto push=[&](const QString &id,bool recent) {
        const auto path=registered->value(id).toString();
        if (localDirectory(path) && !included.contains(id)) {
            rows.append(QJsonObject{{"id",id},{"path",path},{"recent",recent}});
            included.insert(id);
        }
    };
    for (const auto &id : *picks)
        push(id.toString(),true);
    for (auto it=registered->begin();it!=registered->end();++it)
        push(it.key(),false);
    return QJsonObject{{"projects",rows}};
}

Result<QJsonObject> Recent::select(const QString &directory) const
{
    if (!localDirectory(registry) || !localDirectory(state) || !localDirectory(directory))
        return invalid;
    QLockFile lock(state+"/recent.lock");
    lock.setStaleLockTime(0);
    if (!lock.tryLock(0))
        return busy;
    const auto registered=projects(registry);
    const auto picks=recent(state);
    if (!registered || !picks)
        return unavailable;
#ifdef Q_OS_WIN
    const auto mode=Qt::CaseInsensitive;
#else
    const auto mode=Qt::CaseSensitive;
#endif
    QString selected;
    for (auto it=registered->begin();it!=registered->end();++it)
        if (it.value().toString().compare(directory,mode)==0)
            selected=it.key();
    if (selected.isEmpty())
        return denied;
    QJsonArray updated{selected};
    for (const auto &id : *picks)
        if (id!=selected && updated.size()<16)
            updated.append(id);
    if (!save(state,"recent-projects.json",{{"format",1},{"recent",updated}}))
        return unavailable;
    return QJsonObject{{"projectId",selected},{"path",directory}};
}
}
