#include "team.h"
#include "view.h"
#include <QApplication>
#include "plugins/model/stream_contract.h"
#include "sdk/plugin_host.h"
#include "sdk/entry_arguments.h"

#include <QCoreApplication>
#include <QFile>
#include <QDir>
#include <QLockFile>
#include <QFileInfo>
#include <QJsonArray>
#include <QJsonDocument>
#include <QTimer>
#include <QUuid>

namespace {
using namespace mw::core;
using namespace mw::sdk;
using namespace mw::team;
using mw::model::id;

const QString service="agent.team@1";
const QStringList methods{"open","delegate","revise","link","queueRead","claimRead","revoke","graph","respond","close",
    "conversation","show","send","saveDraft","reviewDraft","propose","selectAnswerer","finalize","resume","stop","replace","autoPlan"};

QByteArray encode(const QJsonObject &value) {return QJsonDocument(value).toJson(QJsonDocument::Compact);}
Result<JsonValue> json(const QJsonObject &value) {return JsonValue::parse(encode(value));}

struct Settings {
    QString scope,coordinator,reader,state;
    QSet<QString> workers;
    Grants grants;
    QMap<QString,QString> aliases,skills;
};

std::optional<Settings> load(const QString &path,const QString &runtimeState={})
{
    const QFileInfo entry(path);
    QFile file(path);
    if (!entry.isAbsolute() || !entry.isFile() || entry.isSymLink() || !file.open(QIODevice::ReadOnly))
        return {};
    const auto bytes=file.read(65537);
    if (bytes.size()>65536 || !file.atEnd())
        return {};
    const auto document=QJsonDocument::fromJson(bytes);
    const auto root=document.object();
    const auto scope=root["workspace"].toString(),coordinator=root["coordinator"].toString(),
        reader=root["reader"].toString();
    const auto grants=Grants::parse(root["grants"].toObject());
    if (root.size()!=(root.contains("stateDir") ? 8 : 7) ||
        (root.contains("stateDir") && !root["stateDir"].isString()) || !id(scope) || !id(coordinator) || !id(reader) || !grants ||
        !root["workers"].isArray() || !root["modelAliases"].isObject() || !root["skillText"].isObject())
        return {};
    QString state;
    if (root.contains("stateDir") || !runtimeState.isEmpty()) {
        const auto parent=runtimeState.isEmpty() ? root["stateDir"].toString() : runtimeState;
        const QFileInfo directory(parent);
        if (!directory.isAbsolute() || !directory.isDir() || directory.isSymLink() ||
            directory.canonicalFilePath()!=parent)
            return {};
        state=parent+"/"+scope;
        if (!QDir().mkpath(state) || QFileInfo(state).canonicalFilePath()!=state)
            return {};
    }
    Settings result{scope,coordinator,reader,state,{},*grants,{},{}};
    for (const auto &value : root["workers"].toArray()) {
        const auto actor=value.toString();
        if (!id(actor) || result.workers.contains(actor) || actor==reader)
            return {};
        result.workers.insert(actor);
    }
    if (result.workers.size()>32)
        return {};
    const auto aliases=root["modelAliases"].toObject(), skills=root["skillText"].toObject();
    if (aliases.size()!=grants->models.size() || skills.size()!=grants->skills.size())
        return {};
    for (const auto &model : grants->models) {
        const auto alias=aliases.value(model).toString();
        if (!id(alias))
            return {};
        result.aliases.insert(model,alias);
    }
    for (const auto &skill : grants->skills) {
        const auto text=skills.value(skill).toString();
        if (text.trimmed().isEmpty() || text.toUtf8().size()>8192 || text.contains(QChar::Null))
            return {};
        result.skills.insert(skill,text);
    }
    return result;
}

void answer(const Responder &reply,const Result<QJsonObject> &result)
{
    if (const auto *failure=std::get_if<Error>(&result)) {
        reply.error(failure->code,failure->message);
        return;
    }
    const auto converted=json(std::get<QJsonObject>(result));
    if (const auto *value=std::get_if<JsonValue>(&converted))
        reply.result(*value);
    else
        reply.error(ErrorCode::Unavailable,"Team result could not be returned");
}

class Team final : public Plugin {
public:
    explicit Team(Settings settings,bool graphical) : settings_(std::move(settings)),
        policy_(settings_.coordinator,settings_.reader,settings_.workers,settings_.grants,settings_.state)
    {
        if (graphical)
            view_=std::make_unique<TeamView>();
        connectTimer();
    }

    Result<void> activate(Context &context) override
    {
        context_=&context;
        for (const auto &method : methods) {
            auto handler=context.provide(service,method,[this,method](InvokeContext &invoke,const JsonValue &args,Responder &reply){
                receive(method,invoke,args,reply);
            });
            if (auto failure=std::get_if<Error>(&handler))
                return *failure;
            handles_.push_back(std::get<Handle>(std::move(handler)));
        }
        return std::monostate{};
    }

    void deactivate(StopReason) override
    {
        timer_.stop();
        viewIdentity_={};
        if (view_) {
            view_->render({});
            view_->hide();
        }
        policy_.clear();
        handles_.clear();
        const auto active=calls_.keys();
        for (const auto &key : active)
            cancel(key,"Collaboration service stopped");
        context_=nullptr;
    }

private:
    struct Call {
        InvokeContext invoke;
        Responder reply;
        QJsonObject identity;
        QString answer;
        std::optional<Request> ticket;
    };
    Settings settings_;
    Policy policy_;
    Context *context_=nullptr;
    QTimer timer_;
    std::unique_ptr<TeamView> view_;
    QJsonObject viewIdentity_;
    QMap<QString,std::shared_ptr<Call>> calls_;
    std::vector<Handle> handles_;

    void connectTimer()
    {
        timer_.setInterval(100);
        QObject::connect(&timer_,&QTimer::timeout,&timer_,[this] {
            checkCalls();
            if (view_ && view_->isVisible())
                refreshView();
            else if (calls_.isEmpty())
                timer_.stop();
        });
    }

    void cancel(const QString &key,const QString &message)
    {
        auto call=calls_.take(key);
        if (call->ticket)
            call->ticket->cancel();
        if (!call->invoke.cancelled())
            call->reply.error(ErrorCode::Cancelled,message);
        if (calls_.isEmpty() && (!view_ || !view_->isVisible()))
            timer_.stop();
    }

    void checkCalls()
    {
        for (const auto &key : calls_.keys()) {
            const auto call=calls_.value(key);
            if (call && (call->invoke.cancelled() || !policy_.valid(call->invoke.caller,call->identity)))
                cancel(key,"Task identity was cancelled, revoked or expired");
        }
    }

    void receive(const QString &method,InvokeContext &invoke,const JsonValue &args,Responder &reply)
    {
        if (invoke.scope!=settings_.scope) {
            reply.error(ErrorCode::Denied,"Team caller belongs to another workspace");
            return;
        }
        if (invoke.cancelled())
            return;
        const auto payload=args.toJson();
        const auto bytes=std::get_if<QByteArray>(&payload);
        if (!args.object() || !bytes || bytes->size()>32768) {
            reply.error(ErrorCode::Invalid,"Invalid team request payload");
            return;
        }
        const auto params=QJsonDocument::fromJson(*bytes).object();
        if (method=="show") {
            if (!view_) {
                reply.error(ErrorCode::Disabled,"Collaboration view is disabled on this host");
                return;
            }
            if (invoke.caller!=settings_.coordinator) {
                reply.error(ErrorCode::Denied,"Collaboration view belongs to the coordinator");
                return;
            }
            const auto projection=policy_.invoke(invoke.caller,"conversation",params);
            if (const auto *display=std::get_if<QJsonObject>(&projection)) {
                viewIdentity_=params;
                view_->render(*display);
                view_->show();
                timer_.start();
                answer(reply,QJsonObject{{"visible",true}});
            } else {
                answer(reply,projection);
            }
            return;
        }
        if (method!="respond" && method!="autoPlan") {
            const auto result=policy_.invoke(invoke.caller,method,params);
            if (method=="revoke" || method=="close" || method=="revise" || method=="stop" ||
                method=="replace" || method=="propose" || method=="finalize")
                checkCalls();
            if (view_ && view_->isVisible())
                refreshView();
            answer(reply,result);
            return;
        }
        const auto identity=params["identity"].toObject();
        const auto key=identity["taskId"].toString()+"/"+identity["roleId"].toString();
        if (!policy_.valid(invoke.caller,identity)) {
            reply.error(ErrorCode::Denied,"Model request has no current task lease");
            return;
        }
        if (calls_.contains(key) || calls_.size()>=4) {
            reply.error(ErrorCode::Busy,"All collaboration model slots are active");
            return;
        }
        const auto checked=policy_.invoke(invoke.caller,method,params);
        const auto model=std::get_if<QJsonObject>(&checked);
        if (!model) {
            answer(reply,checked);
            return;
        }
        respond(key,invoke,reply,identity,*model,method=="autoPlan");
    }

    void refreshView()
    {
        const auto display=policy_.invoke(settings_.coordinator,"conversation",viewIdentity_);
        if (const auto *projection=std::get_if<QJsonObject>(&display)) {
            view_->render(*projection);
        } else {
            view_->render({});
            view_->hide();
        }
    }

    void respond(const QString &key,const InvokeContext &invoke,const Responder &reply,
                 const QJsonObject &identity,const QJsonObject &model,bool planning)
    {
        auto question=model["question"].toString();
        const auto description=model["description"].toString();
        if (planning) {
            question=QString::fromUtf8(R"(Decide which temporary assistants would help answer the question.
Return a work plan of at most three brief tasks. Begin every task line with a hyphen and a space.
If the work can be done directly, return only DIRECT.
Question: %1)").arg(question);
        } else if (!description.isEmpty()) {
            question+="\n\nRole guidance\n"+description;
        }
        for (const auto &item : model["skills"].toArray())
            question+="\n\nSelected skill "+item.toString()+"\n"+settings_.skills.value(item.toString());
        if (question.toUtf8().size()>mw::model::textLimit) {
            reply.error(ErrorCode::Invalid,"Selected skill material exceeds the model input budget");
            return;
        }
        const auto turn="turn-"+QUuid::createUuid().toString(QUuid::Id128);
        const auto converted=json({{"turnId",turn},{"messages",QJsonArray{QJsonObject{{"role","user"},{"text",question}}}}});
        const auto params=std::get_if<JsonValue>(&converted);
        const auto timeout=qMin(qMin(invoke.timeoutMs,model["remainingMs"].toInt()),120000);
        if (!params || timeout<=0) {
            reply.error(ErrorCode::Timeout,"Collaboration model deadline reached");
            return;
        }
        auto call=std::make_shared<Call>(Call{invoke,reply,identity,{},std::nullopt});
        calls_.insert(key,call);
        auto started=context_->call(settings_.aliases.value(model["model"].toString()),"generate",*params,
            [this,key,planning,modelName=model["model"].toString(),weak=std::weak_ptr<Call>(call)](Result<JsonValue> result) {
                const auto current=weak.lock();
                if (!current || calls_.value(key)!=current)
                    return;
                if (current->invoke.cancelled() || !policy_.valid(current->invoke.caller,current->identity)) {
                    cancel(key,"Task identity was revoked before the model response");
                    return;
                }
                calls_.remove(key);
                if (calls_.isEmpty())
                    timer_.stop();
                if (const auto *failure=std::get_if<Error>(&result)) {
                    current->reply.error(failure->code,failure->message);
                    return;
                }
                const auto terminal=mw::model::string(std::get<JsonValue>(result),"finish");
                if (!terminal || *terminal!="stop" || current->answer.trimmed().isEmpty()) {
                    current->reply.error(ErrorCode::Protocol,"Model did not deliver a complete response");
                    return;
                }
                if (planning) {
                    answer(current->reply,applyPlan(*current,modelName));
                    return;
                }
                answer(current->reply,QJsonObject{{"text",current->answer},{"roleId",current->identity["roleId"]}});
            },timeout,invoke.id,[this,key,weak=std::weak_ptr<Call>(call)](quint64,const JsonValue &chunk) {
                const auto current=weak.lock();
                if (!current || calls_.value(key)!=current)
                    return;
                const auto text=mw::model::string(chunk,"text");
                if (!text || !mw::model::exact(chunk,1) || current->invoke.cancelled() ||
                    !policy_.valid(current->invoke.caller,current->identity)) {
                    cancel(key,"Model stream or task identity was no longer valid");
                    return;
                }
                current->answer+=*text;
                if (current->answer.toUtf8().size()>mw::model::textLimit)
                    cancel(key,"Model response exceeded the collaboration budget");
            });
        if (auto error=std::get_if<Error>(&started)) {
            calls_.remove(key);
            reply.error(error->code,error->message);
            return;
        }
        if (calls_.value(key)==call) {
            call->ticket=std::get<Request>(std::move(started));
            timer_.start();
        }
    }

    Result<QJsonObject> applyPlan(const Call &call,const QString &defaultModel)
    {
        QJsonArray assistants;
        const Error unusable{ErrorCode::Invalid,"Model did not propose a valid bounded collaboration plan"};
        const auto output=call.answer.trimmed();
        if (output.startsWith('-')) {
            for (const auto &entry : output.split('\n',Qt::SkipEmptyParts)) {
                const auto line=entry.trimmed();
                if (!line.startsWith("- "))
                    return unusable;
                assistants.append(QJsonObject{{"description",line.mid(2)},{"model",defaultModel},{"skills",QJsonArray{}}});
            }
        } else if (output!="DIRECT") {
            const auto start=output.indexOf('{'),end=output.lastIndexOf('}');
            if (start<0 || end<start)
                return unusable;
            const auto plan=QJsonDocument::fromJson(output.mid(start,end-start+1).toUtf8()).object();
            if (plan.size()!=1 || !plan["assistants"].isArray())
                return unusable;
            assistants=plan["assistants"].toArray();
        }
        if (assistants.size()>3)
            return unusable;
        QSet<QByteArray> seen;
        QJsonArray distinct;
        for (const auto &item : assistants) {
            const auto definition=encode(item.toObject());
            if (!seen.contains(definition))
                distinct.append(item);
            seen.insert(definition);
        }
        assistants=distinct;
        if (assistants.isEmpty())
            return QJsonObject{{"roles",QJsonArray{}},{"mode","direct"}};
        const auto graph=policy_.invoke(call.invoke.caller,"graph",{{"identity",call.identity}});
        const auto view=std::get_if<QJsonObject>(&graph);
        if (!view)
            return std::get<Error>(graph);
        auto workers=settings_.workers;
        std::optional<Grants> granted;
        const auto existing=view->value("roles").toArray();
        int active=0;
        for (const auto &item : existing) {
            const auto role=item.toObject();
            if (role["id"]==call.identity["roleId"])
                granted=Grants::parse(role["grants"].toObject());
            if (!role["revoked"].toBool()) {
                ++active;
                workers.remove(role["actor"].toString());
            }
        }
        if (!granted || assistants.size()+active>4 || assistants.size()+existing.size()>24 ||
            workers.size()<assistants.size())
            return unusable;

        auto remaining=workers.values();
        remaining.sort();
        QList<QJsonObject> requests;
        for (const auto &item : assistants) {
            const auto role=item.toObject();
            const auto description=role["description"].toString(),model=role["model"].toString();
            const QJsonObject proposed{{"models",QJsonArray{model}},{"skills",role["skills"]},
                {"resources",QJsonObject{}},{"actions",QJsonArray::fromStringList(
                    granted->actions.contains("communicate") ? QStringList{"respond","communicate"} : QStringList{"respond"})}};
            const auto grant=Grants::parse(proposed);
            if (role.size()!=3 || description.trimmed().isEmpty() || description.contains(QChar::Null) ||
                description.toUtf8().size()>1024 || !grant || !granted->includes(*grant))
                return unusable;
            requests.append({{"identity",call.identity},{"actor",remaining.takeFirst()},{"model",model},
                {"description",description},{"grants",proposed}});
        }
        QJsonArray roles;
        for (const auto &request : requests) {
            const auto created=policy_.invoke(call.invoke.caller,"delegate",request);
            if (const auto *failure=std::get_if<Error>(&created))
                return *failure;
            roles.append(std::get<QJsonObject>(created));
        }
        return QJsonObject{{"roles",roles},{"mode","team"}};
    }
};
}

int main(int argc,char **argv)
{
    bool graphical=false;
    for (int i=1;i<argc;++i)
        graphical|=QByteArray(argv[i])=="--view" || QByteArray(argv[i])=="--view=on";
    std::unique_ptr<QCoreApplication> app;
    if (graphical)
        app=std::make_unique<QApplication>(argc,argv);
    else
        app=std::make_unique<QCoreApplication>(argc,argv);
    const auto args=serviceArguments(app->arguments(),{"config","state","view"},{},{});
    if (args.size()!=2 && !(args.size()==3 && args[2]=="--view") &&
        !(args.size()==4 && (args[3]=="on" || args[3]=="off")))
        return 2;
    const auto settings=load(args[1],args.size()==4 ? args[2] : QString{});
    if (!settings)
        return 2;
    QSet<QString> aliases;
    for (const auto &alias : settings->aliases)
        aliases.insert(alias);
    std::unique_ptr<QLockFile> lock;
    if (!settings->state.isEmpty()) {
        lock=std::make_unique<QLockFile>(settings->state+"/team.lock");
        lock->setStaleLockTime(0);
        if (!lock->tryLock(0))
            return 3;
    }
    if (graphical)
        QApplication::setQuitOnLastWindowClosed(false);
    Team team(*settings,graphical);
    return runPlugin(team,{{service},aliases,{},{}});
}
