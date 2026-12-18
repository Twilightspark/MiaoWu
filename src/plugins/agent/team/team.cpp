#include "team.h"

#include <QJsonArray>
#include <QRegularExpression>
#include <QUuid>

namespace mw::team {
using namespace core;
namespace {
const Error invalid{ErrorCode::Invalid,"Invalid collaboration request"};
const Error denied{ErrorCode::Denied,"The task identity or capability is outside its grant"};
const Error conflict{ErrorCode::Conflict,"The collaboration task already exists or its revision changed"};
const Error busy{ErrorCode::Busy,"The collaboration budget is exhausted"};
const QRegularExpression name(R"(\A[A-Za-z][A-Za-z0-9_-]{0,95}\z)");
const QRegularExpression revision(R"(\A[0-9a-f]{64}\z)");
const QSet<QString> knownActions{"delegate","revoke","communicate","read","respond"};
constexpr int maxTasks=16;
constexpr int maxRoles=4;
constexpr int maxHistory=24;
constexpr int maxReads=32;


QString id(const QString &prefix) {return prefix+"-"+QUuid::createUuid().toString(QUuid::Id128);}
bool named(const QString &value) {return name.match(value).hasMatch();}
bool text(const QJsonValue &value,int limit)
{
    const auto string=value.toString();
    return !string.trimmed().isEmpty() && string.toUtf8().size()<=limit && !string.contains(QChar::Null);
}
std::optional<QSet<QString>> names(const QJsonValue &value)
{
    const auto input=value.toArray();
    if (!value.isArray() || input.size()>32)
        return {};
    QSet<QString> out;
    for (const auto &item : input) {
        const auto name=item.toString();
        if (!named(name) || out.contains(name))
            return {};
        out.insert(name);
    }
    return out;
}
QJsonArray ordered(const QSet<QString> &values)
{
    auto keys=values.values();
    keys.sort();
    return QJsonArray::fromStringList(keys);
}
QJsonObject proof(const QString &task,const QString &role,const QString &lease,int version)
{
    return {{"taskId",task},{"roleId",role},{"lease",lease},{"policyRevision",version}};
}
}

std::optional<Grants> Grants::parse(const QJsonObject &object)
{
    const auto models=names(object["models"]),skills=names(object["skills"]),requested=names(object["actions"]);
    if (object.size()!=4 || !models || !skills || !requested || !object["resources"].isObject() ||
        !knownActions.contains(*requested))
        return {};
    const auto pins=object["resources"].toObject();
    if (pins.size()>32)
        return {};
    QMap<QString,QString> resources;
    for (auto it=pins.begin();it!=pins.end();++it) {
        const auto version=it.value().toString();
        if (!named(it.key()) || !revision.match(version).hasMatch())
            return {};
        resources.insert(it.key(),version);
    }
    return Grants{*models,*skills,*requested,resources};
}

bool Grants::includes(const Grants &other) const
{
    if (!models.contains(other.models) || !skills.contains(other.skills) || !actions.contains(other.actions))
        return false;
    for (auto it=other.resources.begin();it!=other.resources.end();++it)
        if (resources.value(it.key())!=it.value())
            return false;
    return true;
}

QJsonObject Grants::view() const
{
    QJsonObject refs;
    for (auto it=resources.begin();it!=resources.end();++it)
        refs.insert(it.key(),it.value());
    return {{"models",ordered(models)},{"skills",ordered(skills)},{"actions",ordered(actions)},{"resources",refs}};
}

const Policy::Role *Policy::authorize(const Task &task,const QString &caller,const QJsonObject &auth) const
{
    if (auth.size()!=4 || auth["taskId"]!=task.id || auth["policyRevision"]!=task.version || task.stopped ||
        task.deadline.hasExpired())
        return nullptr;
    auto at=task.roles.constFind(auth["roleId"].toString());
    if (at==task.roles.constEnd() || at->actor!=caller || at->lease.isEmpty() || auth["lease"]!=at->lease)
        return nullptr;
    const auto *role=&at.value();
    while (at!=task.roles.constEnd()) {
        if (at->revoked)
            return nullptr;
        if (at->id==task.root)
            return role;
        at=task.roles.constFind(at->parent);
    }
    return nullptr;
}

bool Policy::valid(const QString &caller,const QJsonObject &auth) const
{
    const auto team=tasks_.constFind(auth["taskId"].toString());
    return team!=tasks_.constEnd() && team->conversation.active() && authorize(*team,caller,auth);
}

void Policy::sweep()
{
    for (auto at=tasks_.begin();at!=tasks_.end();) {
        if (at->deadline.hasExpired())
            at=tasks_.erase(at);
        else
            ++at;
    }
}

void Policy::clear() {tasks_.clear();}

Result<QJsonObject> Policy::invoke(const QString &caller,const QString &method,const QJsonObject &request)
{
    sweep();
    if (method=="open") {
        const auto task=request["taskId"].toString();
        const auto model=request["model"].toString();
        const auto grant=Grants::parse(request["grants"].toObject());
        if (caller!=coordinator_ || !grant || !ceiling_.includes(*grant))
            return denied;
        if (request.size()!=(request.contains("limits") ? 5 : 4) ||
            (request.contains("limits") && !request["limits"].isObject()) || !named(task) || !text(request["question"],4096) ||
            !grant->models.contains(model))
            return invalid;
        if (tasks_.contains(task))
            return conflict;
        if (tasks_.size()>=maxTasks)
            return busy;
        const auto root=id("role"), lease=id("lease");
        Task value;
        value.id=task;
        value.root=root;
        value.question=request["question"].toString();
        value.conversation=Conversation(state_);
        const auto opened=value.conversation.open(task,value.question,request["limits"].toObject());
        if (auto failure=std::get_if<Error>(&opened))
            return *failure;
        value.deadline=QDeadlineTimer(qMax(1000,value.conversation.elapsedLimitMs()));
        value.roles.insert(root,Role{root,{},caller,lease,model,{},*grant});
        tasks_.insert(task,value);
        return proof(task,root,lease,value.version);
    }

    if (method=="claimRead") {
        const auto key=request["permit"].toString();
        const auto task=tasks_.find(request["taskId"].toString());
        if (caller!=reader_ || task==tasks_.end() || request.size()!=2)
            return denied;
        const auto found=task->pending.find(key);
        if (found==task->pending.end())
            return denied;
        const auto read=*found;
        task->pending.erase(found);
        const auto role=authorize(*task,read.caller,read.proof);
        if (!role || !task->conversation.active() || !role->grant.actions.contains("read") ||
            role->grant.resources.value(read.resource)!=read.revision)
            return denied;
        return QJsonObject{{"resourceId",read.resource},{"resourceRevision",read.revision},{"roleId",role->id}};
    }

    const auto auth=request["identity"].toObject();
    auto task=tasks_.find(auth["taskId"].toString());
    const auto parent=task!=tasks_.end() ? authorize(*task,caller,auth) : nullptr;
    if (!parent)
        return denied;
    const auto root=parent->id==task->root && caller==coordinator_;
    const QSet<QString> collaboration{"conversation","send","saveDraft","reviewDraft","propose","selectAnswerer","finalize","resume","stop"};
    if (collaboration.contains(method)) {
        const auto role=parent->id;
        if ((method=="send" || method=="saveDraft" || method=="reviewDraft" || method=="propose") &&
            !parent->grant.actions.contains("communicate"))
            return denied;
        ConversationAccess access{role,root,parent->grant.resources,{},{}};
        auto predecessor=parent->predecessor;
        while (!predecessor.isEmpty() && task->roles.contains(predecessor)) {
            access.historical.insert(predecessor);
            predecessor=task->roles.value(predecessor).predecessor;
        }
        for (const auto &peer : task->roles) {
            if (peer.id!=role && !peer.revoked &&
                (root || peer.id==task->root || task->links.value(role).contains(peer.id)))
                access.recipients.insert(peer.id,peer.grant.resources);
        }
        auto fields=request;
        fields.remove("identity");
        auto result=task->conversation.run(method,access,fields);
        if (!task->conversation.active())
            task->pending.clear();
        return result;
    }
    if (!task->conversation.active() && method!="graph" && method!="close" && method!="revise" && method!="revoke")
        return denied;
    if (method=="delegate" || method=="replace") {
        if (!parent->grant.actions.contains("delegate"))
            return denied;
        const auto grant=Grants::parse(request["grants"].toObject());
        const auto actor=request["actor"].toString(), model=request["model"].toString();
        const auto replacing=method=="replace";
        const auto target=request["target"].toString();
        if (request.size()!=(replacing ? 6 : 5) || !grant || !text(request["description"],1024))
            return invalid;
        if (!workers_.contains(actor) || !parent->grant.includes(*grant) || !grant->models.contains(model))
            return denied;
        int active=0;
        for (const auto &role : task->roles)
            active+=!role.revoked;
        if ((!replacing && active>=maxRoles) || task->roles.size()>=maxHistory)
            return busy;
        const auto role=id("role"),lease=id("lease"),parentId=parent->id;
        if (replacing) {
            if (!root)
                return denied;
            const auto withdrawn=invoke(caller,"revoke",{{"identity",auth},{"target",target}});
            if (auto failure=std::get_if<Error>(&withdrawn))
                return *failure;
        }
        task->roles.insert(role,Role{role,parentId,actor,lease,model,request["description"].toString(),*grant,false,target});
        return proof(task->id,role,lease,task->version);
    }
    if (method=="revise") {
        const auto grant=Grants::parse(request["grants"].toObject());
        const auto model=request["model"].toString();
        if (!root || !grant || !ceiling_.includes(*grant) || !grant->models.contains(model))
            return denied;
        if (request.size()!=3)
            return invalid;
        for (auto &role : task->roles)
            if (role.id!=task->root)
                role.revoked=true;
        auto &rootRole=task->roles[task->root];
        rootRole.lease=id("lease");
        rootRole.grant=*grant;
        rootRole.model=model;
        task->pending.clear();
        ++task->version;
        return proof(task->id,rootRole.id,rootRole.lease,task->version);
    }
    if (method=="close") {
        if (!root || request.size()!=1)
            return denied;
        const auto closed=task->conversation.run("stop",{parent->id,true,parent->grant.resources,{}},{});
        if (const auto *failure=std::get_if<Error>(&closed))
            return *failure;
        task->stopped=true;
        task->pending.clear();
        return QJsonObject{{"state","stopped"}};
    }
    if (method=="revoke") {
        const auto target=request["target"].toString();
        if (request.size()!=2 || !parent->grant.actions.contains("revoke") ||
            !task->roles.contains(target) || task->roles.value(target).revoked || target==parent->id)
            return denied;
        auto cursor=target;
        while (task->roles.contains(cursor) && task->roles.value(cursor).parent!=parent->id)
            cursor=task->roles.value(cursor).parent;
        if (!task->roles.contains(cursor))
            return denied;
        // Revoke descendants in the same turn before any pending consumer can claim them.
        QSet<QString> revoked{target};
        for (const auto &role : task->roles) {
            auto current=role.parent;
            while (task->roles.contains(current)) {
                if (current==target) {
                    revoked.insert(role.id);
                    break;
                }
                current=task->roles.value(current).parent;
            }
        }
        for (const auto &role : revoked)
            task->roles[role].revoked=true;
        for (auto pending=task->pending.begin();pending!=task->pending.end();) {
            if (revoked.contains(pending->proof["roleId"].toString()))
                pending=task->pending.erase(pending);
            else
                ++pending;
        }
        return QJsonObject{{"revoked",ordered(revoked)}};
    }
    if (method=="link") {
        const auto target=request["target"].toString();
        if (request.size()!=2 || !parent->grant.actions.contains("communicate") ||
            !task->roles.contains(target) || task->roles.value(target).revoked || target==parent->id)
            return denied;
        const auto from=parent->id;
        task->links[from].insert(target);
        return QJsonObject{{"from",from},{"to",target}};
    }
    if (method=="queueRead") {
        const auto resource=request["resourceId"].toString(), version=request["resourceRevision"].toString();
        if (request.size()!=3 || !parent->grant.actions.contains("read") || !named(resource) ||
            !revision.match(version).hasMatch() || parent->grant.resources.value(resource)!=version)
            return denied;
        if (task->pending.size()>=maxReads)
            return busy;
        const auto permit=id("read");
        task->pending.insert(permit,{caller,resource,version,auth});
        return QJsonObject{{"taskId",task->id},{"permit",permit}};
    }
    if (method=="graph") {
        if (!root || request.size()!=1)
            return denied;
        QJsonArray roles,links;
        for (const auto &role : task->roles)
            roles.append(QJsonObject{{"id",role.id},{"parent",role.parent},{"actor",role.actor},{"model",role.model},
                {"description",role.description},{"grants",role.grant.view()},{"revoked",role.revoked},{"predecessor",role.predecessor}});
        for (auto at=task->links.begin();at!=task->links.end();++at)
            for (auto item : ordered(at.value()))
                links.append(QJsonObject{{"from",at.key()},{"to",item}});
        return QJsonObject{{"taskId",task->id},{"policyRevision",task->version},{"roles",roles},{"links",links},
            {"remainingCalls",task->conversation.modelRemaining()}};
    }
    if (method=="respond" || method=="autoPlan") {
        const auto requested=request["skills"];
        const auto skills=names(requested);
        if (request.size()!=2 || !skills || !parent->grant.actions.contains("respond") ||
            !parent->grant.skills.contains(*skills) ||
            (method=="autoPlan" && (!root || !parent->grant.actions.contains("delegate"))))
            return denied;
        const auto charged=task->conversation.modelUse();
        if (auto failure=std::get_if<Error>(&charged))
            return *failure;
        return QJsonObject{{"model",parent->model},{"question",task->question},{"description",parent->description},
            {"skills",ordered(*skills)},{"remainingMs",int(task->deadline.remainingTime())}};
    }
    return invalid;
}
}
