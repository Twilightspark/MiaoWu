#include "options.h"
#include "quarter.h"
#include "preferences.h"
#include "window.h"
#include "sdk/plugin_host.h"
#include "sdk/entry_arguments.h"

#include "workbench_font.h"

#include <QApplication>
#include <QDir>
#include <QFileInfo>
#include <QInputDialog>
#include <QJsonDocument>
#include <QLineEdit>
#include <QMessageBox>
#include <QProcess>
#include <QTimer>
#include <map>

namespace {
using namespace mw::core;
using namespace mw::sdk;
using namespace mw::workbench;

const QString workbenchService="ui.workbench@1";
const QString actionsService="work.actions@1";
const QString skillsService="work.skills@1";
const Error denied{ErrorCode::Denied,"Workbench request is outside the workspace grant"};
const Error invalid{ErrorCode::Invalid,"Invalid workbench request"};
const QSet<QString> workerAliases{"worker","workerb","workerc"};
const QSet<QString> workerMethods{"answer","delegate","link","send","conversation","saveDraft","reviewDraft","propose"};
const QMap<QString,QSet<QString>> toolMethods{
    {"sheet",{"inspect","reconcile","draft","diff"}},{"document",{"inspect","compose","diff"}},
    {"slides",{"inspect","compose"}},{"delivery",{"register"}},{"source",{"search","describe","status"}},
    {"patch",{"preview","copy"}},{"runner",{"probe","run"}},{"review",{"inspect"}},
    {"team",{"open","autoPlan","delegate","revoke","graph","respond","conversation","show","selectAnswerer","finalize","stop"}},
    {"policy",{"build","diff"}},{"evaluation",{"start","status","cancel"}},
    {"selection",{"status","trial","promote","pin","resolve","rollback","stop","backup","restore"}}
};
const QSet<QString> readMethods{"inspect","describe","search","status","diff","build","preview","probe","graph","conversation","show",
    "resolve","backup"};

QString label(const char *value) {return QString::fromUtf8(value);}
QByteArray encode(const QJsonObject &value) {return QJsonDocument(value).toJson(QJsonDocument::Compact);}
Result<JsonValue> pack(const QJsonObject &value) {return JsonValue::parse(encode(value));}

void answer(const Responder &reply,const Result<QJsonObject> &result)
{
    if (auto error=std::get_if<Error>(&result)) {
        reply.error(error->code,error->message);
    } else {
        const auto value=pack(std::get<QJsonObject>(result));
        if (auto json=std::get_if<JsonValue>(&value))
            reply.result(*json);
        else
            reply.error(ErrorCode::Unavailable,"Workbench response unavailable");
    }
}

QJsonObject object(const JsonValue &json)
{
    const auto raw=json.toJson();
    const auto data=std::get_if<QByteArray>(&raw);
    return data && data->size()<=256*1024 ? QJsonDocument::fromJson(*data).object() : QJsonObject{};
}

QStringList ordered(const QSet<QString> &set) {auto list=set.values();list.sort();return list;}

class Workbench final : public Plugin {
public:
    explicit Workbench(Options setup)
        : setup_(std::move(setup)),catalog_(setup_.catalog),index_(setup_.initialIndex),selected_(setup_.project),
          recent_{setup_.registry,setup_.state},window_(
              [this](const QString &target,const QString &key){navigate(target,key);},
              [this](const QString &path){chooseProject(path);},[this](const QString &key){chooseItem(key);},
              [this](const QString &key){runCommand(key);},[this](const QString &query){findKnowledge(query);})
    {
        access_.permissions=setup_.permissions;
        prefTimer_.setInterval(1200);
        sampleTimer_.setInterval(250);
        knowledgeTimer_.setInterval(1200);
        connectTimers();
    }

    Result<void> activate(Context &context) override
    {
        const auto bound=Preferences{setup_.state,setup_.workspace,catalog_,access_}.bind(setup_.profileStartup);
        if (auto error=std::get_if<Error>(&bound))
            return *error;
        context_=&context;
        const QStringList methods{"show","hide","state","visit","selectProject","openSession","replace","refreshPreferences","searchKnowledge"};
        for (const auto &method : methods)
            if (const auto error=provide(workbenchService,method,setup_.owner))
                return *error;
        if (const auto error=provide(actionsService,"proposals",setup_.coordinator))
            return *error;
        if (const auto error=provide(skillsService,"read",setup_.coordinator))
            return *error;

        for (auto it=setup_.bindings.begin();it!=setup_.bindings.end();++it) {
            const auto alias=it.key(), contract=it.value();
            handles_.push_back(context.watch(alias,[this,alias,contract](bool enabled){
                if (enabled)
                    active_.insert(alias);
                else
                    active_.remove(alias);
                bool present=false;
                for (const auto &current : active_)
                    present|=setup_.bindings.value(current)==contract;
                if (present)
                    access_.services.insert(contract);
                else
                    access_.services.remove(contract);
                ++epoch_;
                sync();
            }));
        }
        auto disconnected=context.onDisconnect([this] {
            ++epoch_;
            active_.clear();
            access_.services.clear();
            pending_.clear();
            sync();
        });
        if (auto error=std::get_if<Error>(&disconnected))
            return *error;
        handles_.push_back(std::get<Handle>(std::move(disconnected)));
        prefTimer_.start();
        sync();
        window_.show();
        return std::monostate{};
    }

    void deactivate(StopReason) override
    {
        ++epoch_;
        ++navigation_;
        prefTimer_.stop();
        sampleTimer_.stop();
        knowledgeTimer_.stop();
        samples_=0;
        context_=nullptr;
        pending_.clear();
        subscriptions_.clear();
        handles_.clear();
        stopTool(settings_);
        stopTool(artifacts_);
        window_.hide();
    }

private:
    using Done=std::function<void(Result<QJsonObject>)>;
    Options setup_;
    Catalog catalog_;
    QString index_,selected_,page_="projects",pageKey_="base/projects";
    Recent recent_;
    Access access_;
    Window window_;
    QTimer prefTimer_,sampleTimer_,knowledgeTimer_;
    QProcess settings_,artifacts_;
    QJsonArray knowledgeMatches_;
    QJsonObject knowledgeRef_;
    QString knowledgeQuote_;
    bool knowledgeCheckPending_=false;
    int samples_=0, zoom_=100;
    quint64 epoch_=0,next_=0,navigation_=0;
    Context *context_=nullptr;
    QSet<QString> active_;
    QMap<QString,std::shared_ptr<Handle>> subscriptions_;
    std::map<quint64,Request> pending_;
    std::vector<Handle> handles_;

    void connectTimers()
    {
        QObject::connect(&prefTimer_,&QTimer::timeout,&prefTimer_,[this]{refreshPreferences();});
        QObject::connect(&sampleTimer_,&QTimer::timeout,&sampleTimer_,[this]{samples_=qMin(samples_+1,1000000000);});
        QObject::connect(&knowledgeTimer_,&QTimer::timeout,&knowledgeTimer_,[this]{checkKnowledge();});
    }

    std::optional<Error> provide(const QString &service,const QString &method,const QString &caller)
    {
        auto registered=context_->provide(service,method,[this,method,caller](InvokeContext &invoke,const JsonValue &input,Responder &reply){
            if (invoke.scope!=setup_.workspace || invoke.caller!=caller) {
                answer(reply,denied);
                return;
            }
            if (invoke.cancelled())
                return;
            const auto args=object(input);
            if (!input.object() || input.object()->size()!=size_t(args.size())) {
                answer(reply,invalid);
                return;
            }
            if (method=="openSession") {
                if (args.size()!=1) {
                    answer(reply,invalid);
                    return;
                }
                selectSession(args["sessionId"].toString(),[reply](Result<QJsonObject> result){answer(reply,result);},invoke.id);
            } else if (method=="searchKnowledge") {
                if (args.size()!=1 || args["query"].toString().trimmed().isEmpty() || args["query"].toString().size()>128) {
                    answer(reply,invalid);
                    return;
                }
                if (!permittedPage("knowledge") || selected_!=setup_.project) {
                    answer(reply,denied);
                    return;
                }
                call("knowledge","find",args,[reply](Result<QJsonObject> result){answer(reply,result);},invoke.id);
            } else {
                answer(reply,operation(method,args));
            }
        });
        if (auto error=std::get_if<Error>(&registered))
            return *error;
        handles_.push_back(std::get<Handle>(std::move(registered)));
        return {};
    }

    QJsonArray pages() const
    {
        QJsonArray rows{QJsonObject{{"key","base/projects"},{"target","projects"},{"title",label(u8"项目")}}};
        if (active_.contains("sessions") && active_.contains("chat"))
            rows.append(QJsonObject{{"key","base/sessions"},{"target","sessions"},{"title",label(u8"会话")}});
        for (const auto &entry : catalog_.entries) {
            if (entry.kind!="page" || !entry.available(access_))
                continue;
            auto row=entry.view();
            row.insert("target",entry.target);
            rows.append(row);
        }
        return rows;
    }

    QJsonArray topics() const
    {
        QJsonArray queue;
        for (const auto &topic : subscriptions_.keys())
            queue.append(topic);
        return queue;
    }

    Result<QJsonObject> operation(const QString &method,const QJsonObject &args)
    {
        if (method=="show" && args.isEmpty()) {
            window_.show();
            window_.raise();
            refreshPage();
            return QJsonObject{{"visible",true}};
        }
        if (method=="hide" && args.isEmpty()) {
            window_.hide();
            return QJsonObject{{"visible",false}};
        }
        if (method=="state" && args.isEmpty()) {
            const auto prefs=Preferences{setup_.state,setup_.workspace,catalog_,access_}.show();
            const auto rows=std::get_if<QJsonObject>(&prefs);
            return QJsonObject{{"generation",catalog_.generation},{"pages",pages()},{"projectId",selected_},
                {"subscriptions",topics()},{"settings",rows ? rows->value("entries") : QJsonValue(QJsonArray{})},
                {"diagnosticsSamples",samples_},{"zoom",zoom_},{"actions",catalog_.project("action",access_)}};
        }
        if (method=="visit" && args.size()==1) {
            const auto *entry=catalog_.find("page",args["key"].toString(),access_);
            if (!entry)
                return denied;
            navigate(entry->target,entry->key());
            return QJsonObject{{"page",entry->target},{"key",entry->key()}};
        }
        if (method=="selectProject" && args.size()==1)
            return chooseProject(args["directory"].toString());
        if (method=="proposals" && args.isEmpty())
            return QJsonObject{{"generation",catalog_.generation},{"actions",catalog_.project("action",access_)}};
        if (method=="read" && args.size()==1)
            return catalog_.skill(args["key"].toString(),access_);
        if (method=="refreshPreferences" && args.isEmpty()) {
            refreshPreferences();
            return QJsonObject{{"samples",samples_},{"sampling",sampleTimer_.isActive()}};
        }
        if (method!="replace" || args.size()!=3 || !args["permissions"].isArray())
            return invalid;
        QSet<QString> reduced;
        for (const auto &row : args["permissions"].toArray()) {
            const auto permission=row.toString();
            if (!access_.permissions.contains(permission) || reduced.contains(permission))
                return denied;
            reduced.insert(permission);
        }
        const auto index=args["index"].toString();
        auto result=Catalog::load(catalog_.root,index,args["sha256"].toString());
        if (auto error=std::get_if<Error>(&result))
            return *error;
        auto replacement=std::get<Catalog>(std::move(result));
        if (replacement.generation<=catalog_.generation)
            return Error{ErrorCode::Conflict,"Contribution generation is stale"};
        const auto bound=Preferences{setup_.state,setup_.workspace,replacement,access_}.bind();
        if (const auto *error=std::get_if<Error>(&bound))
            return *error;
        ++epoch_;
        pending_.clear();
        stopTool(settings_);
        stopTool(artifacts_);
        access_.permissions=reduced;
        catalog_=std::move(replacement);
        index_=index;
        sync();
        return QJsonObject{{"generation",catalog_.generation},{"pages",pages()}};
    }

    void call(const QString &alias,const QString &method,const QJsonObject &args,Done done,const QString &parent={},
              int timeout=6000)
    {
        if (!context_ || !active_.contains(alias)) {
            done(Error{ErrorCode::Disabled,"This workbench service is unavailable"});
            return;
        }
        const auto value=pack(args);
        if (auto error=std::get_if<Error>(&value)) {
            done(*error);
            return;
        }
        const auto id=++next_, epoch=epoch_;
        auto ticket=context_->call(alias,method,std::get<JsonValue>(value),[this,id,epoch,done](Result<JsonValue> result){
            pending_.erase(id);
            if (epoch!=epoch_) {
                done(denied);
                return;
            }
            if (auto error=std::get_if<Error>(&result))
                done(*error);
            else
                done(object(std::get<JsonValue>(result)));
        },timeout,parent);
        if (auto error=std::get_if<Error>(&ticket))
            done(*error);
        else
            pending_.emplace(id,std::get<Request>(std::move(ticket)));
    }

    void sync()
    {
        if (!context_)
            return;
        QSet<QString> wanted;
        for (const auto &entry : catalog_.entries)
            if (entry.kind=="subscription" && entry.available(access_) && setup_.topics.contains(entry.target))
                wanted.insert(entry.target);
        for (auto at=subscriptions_.begin();at!=subscriptions_.end();)
            at=wanted.contains(at.key()) ? ++at : subscriptions_.erase(at);
        for (const auto &topic : wanted) {
            if (subscriptions_.contains(topic))
                continue;
            auto result=context_->subscribe(topic,[this,topic](const JsonValue &){
                if (subscriptions_.contains(topic))
                    refreshPage();
            });
            if (auto handle=std::get_if<Handle>(&result))
                subscriptions_.insert(topic,std::make_shared<Handle>(std::move(*handle)));
        }
        window_.pages(pages());
        window_.commands(catalog_.project("action",access_));
        if (pageKey_!="base/projects" &&
            ((pageKey_=="base/sessions" && !permittedPage("sessions")) ||
            (pageKey_!="base/sessions" && !catalog_.find("page",pageKey_,access_)))) {
            pageKey_="base/projects";
            page_="projects";
        }
        if (!canOpenArtifactViewer())
            stopTool(artifacts_);
        refreshPreferences();
        refreshPage();
    }

    void refreshPreferences()
    {
        const auto result=Preferences{setup_.state,setup_.workspace,catalog_,access_}.show();
        const auto prefs=std::get_if<QJsonObject>(&result);
        bool diagnostics=false;
        int wantedZoom=100;
        if (prefs) {
            for (const auto &item : prefs->value("entries").toArray()) {
                const auto entry=item.toObject();
                if (entry["key"]=="mw.core/diagnostics")
                    diagnostics=entry["value"].toBool();
                if (entry["key"]=="mw.core/zoom")
                    wantedZoom=qBound(70,entry["value"].toInt(100),180);
            }
        }
        if (wantedZoom!=zoom_) {
            zoom_=wantedZoom;
            auto font=QApplication::font();
            font.setPointSizeF(qMax(6.0,font.pointSizeF()*zoom_/100.0));
            window_.setFont(font);
        }
        if (diagnostics && !sampleTimer_.isActive())
            sampleTimer_.start();
        if (!diagnostics) {
            sampleTimer_.stop();
            samples_=0;
        }
    }

    bool permittedPage(const QString &page) const
    {
        if (page=="projects")
            return true;
        if (page=="sessions" && active_.contains("sessions") && active_.contains("chat"))
            return true;
        for (const auto &entry : catalog_.entries)
            if (entry.kind=="page" && entry.target==page && entry.available(access_))
                return true;
        return false;
    }

    void navigate(const QString &page,const QString &key)
    {
        if (!permittedPage(page))
            return;
        page_=page;
        pageKey_=key;
        refreshPage();
    }

    Result<QJsonObject> chooseProject(const QString &directory)
    {
        const auto canonical=QDir::cleanPath(QDir::fromNativeSeparators(directory));
        const auto result=recent_.select(canonical);
        if (auto value=std::get_if<QJsonObject>(&result)) {
            selected_=value->value("projectId").toString();
            if (selected_!=setup_.project)
                stopTool(artifacts_);
            window_.status(selected_==setup_.project ? label(u8"当前工作区项目已选择。") :
                label(u8"已记录最近项目。打开会话前需启用该项目的受信组合。"));
            refreshPage();
        } else {
            window_.status(std::get<Error>(result).message);
        }
        return result;
    }

    void selectSession(const QString &session,Done done,const QString &parent={})
    {
        if (selected_!=setup_.project || !permittedPage("sessions") || !token(session)) {
            done(denied);
            return;
        }
        call("chat","select",{{"sessionId",session}},[this,done](Result<QJsonObject> result){
            if (auto value=std::get_if<QJsonObject>(&result))
                window_.status(label(u8"已打开会话 ")+value->value("sessionId").toString());
            else
                window_.status(std::get<Error>(result).message);
            done(std::move(result));
        },parent);
    }

    void findKnowledge(const QString &query)
    {
        if (!canReadKnowledge() || query.trimmed().isEmpty() || query.size()>128)
            return;
        clearKnowledge();
        window_.status({});
        window_.content(label(u8"知识"),{});
        const auto marker=++navigation_;
        call("knowledge","find",{{"query",query}},[this,marker](Result<QJsonObject> result) {
            if (marker!=navigation_)
                return;
            if (auto value=std::get_if<QJsonObject>(&result)) {
                knowledgeMatches_=value->value("matches").toArray();
                QJsonArray matches;
                for (int i=0; i<knowledgeMatches_.size(); ++i) {
                    const auto row=knowledgeMatches_.at(i).toObject();
                    matches.append(QJsonObject{{"label",row["excerpt"]},{"detail",row["ref"].toObject()["id"]},
                        {"key",QString::number(i)}});
                }
                window_.content(label(u8"知识"),matches);
                if (matches.isEmpty())
                    window_.status(label(u8"没有匹配的在用来源。"));
            } else {
                window_.status(std::get<Error>(result).message);
            }
        });
    }

    bool canReadKnowledge() const
    {
        return selected_==setup_.project && page_=="knowledge" && permittedPage("knowledge") && active_.contains("knowledge");
    }

    void clearKnowledge()
    {
        knowledgeMatches_={};
        knowledgeRef_={};
        knowledgeQuote_.clear();
        knowledgeCheckPending_=false;
        knowledgeTimer_.stop();
        window_.knowledgeQuestion(false);
    }

    void checkKnowledge()
    {
        if (!canReadKnowledge() || knowledgeRef_.isEmpty() || knowledgeCheckPending_)
            return;
        const auto reference=knowledgeRef_;
        knowledgeCheckPending_=true;
        call("knowledge","check",{{"refs",QJsonArray{reference}}},[this,reference](Result<QJsonObject> result) {
            knowledgeCheckPending_=false;
            if (knowledgeRef_!=reference)
                return;
            if (const auto *error=std::get_if<Error>(&result); error && error->code!=ErrorCode::Busy) {
                ++navigation_;
                clearKnowledge();
                window_.content(label(u8"知识"),{});
                window_.status(label(u8"来源已变更或不可用，请重新查找。"));
            }
        });
    }

    void locateKnowledge(const QString &key)
    {
        bool valid=false;
        const auto index=key.toInt(&valid);
        if (!canReadKnowledge() || !valid || index<0 || index>=knowledgeMatches_.size())
            return;
        const auto ref=knowledgeMatches_.at(index).toObject()["ref"].toObject();
        if (ref.isEmpty())
            return;
        const auto marker=++navigation_;
        call("knowledge","locate",{{"ref",ref}},[this,marker,ref](Result<QJsonObject> result) {
            if (marker!=navigation_ || !canReadKnowledge())
                return;
            clearKnowledge();
            const auto *located=std::get_if<QJsonObject>(&result);
            if (!located || located->value("ref").toObject()!=ref) {
                window_.content(label(u8"知识"),{});
                window_.status(label(u8"来源已变更或不可用，请重新查找。"));
                return;
            }
            knowledgeRef_=ref;
            knowledgeQuote_=located->value("quote").toString();
            const auto location=label(u8"%1 · 第 %2 段").arg(ref["id"].toString()).arg(ref["paragraph"].toInt());
            window_.content(location,{QJsonObject{{"label",knowledgeQuote_}}});
            window_.knowledgeQuestion(access_.permissions.contains("work.run") && knowledgeQuote_.toUtf8().size()<=4096);
            window_.status({});
            knowledgeTimer_.start();
        });
    }

    void askKnowledge()
    {
        if (!canReadKnowledge() || !access_.permissions.contains("work.run") || knowledgeRef_.isEmpty() ||
            knowledgeQuote_.toUtf8().size()>4096)
            return;
        const auto reference=knowledgeRef_;
        const auto quote=knowledgeQuote_;
        const auto marker=++navigation_;
        bool supplied=false;
        const auto title=label(u8"询问本机模型");
        const auto question=QInputDialog::getText(&window_,title,label(u8"输入关于所选段落的问题"),
            QLineEdit::Normal,{},&supplied).trimmed();
        if (!supplied || marker!=navigation_ || question.isEmpty() || question.size()>1024)
            return;
        QMessageBox confirmation(QMessageBox::Question,label(u8"批准本机模型读取"),
            label(u8"允许本机模型为以下问题读取这一段原文？\n\n%1\n\n%2").arg(question,quote),
            QMessageBox::Yes|QMessageBox::No,&window_);
        confirmation.setTextFormat(Qt::PlainText);
        confirmation.setDefaultButton(QMessageBox::No);
        confirmation.setEscapeButton(QMessageBox::No);
        if (confirmation.exec()!=QMessageBox::Yes || marker!=navigation_ || !canReadKnowledge() ||
            !access_.permissions.contains("work.run") || knowledgeRef_!=reference)
            return;
        const QJsonObject request{{"ref",reference},{"question",question}};
        window_.knowledgeQuestion(false);
        window_.status(label(u8"等待本机模型…"));
        call("knowledge","grant",request,[this,request,reference,marker](Result<QJsonObject> permit) {
            if (marker!=navigation_ || !canReadKnowledge())
                return;
            const auto *value=std::get_if<QJsonObject>(&permit);
            if (!value || value->value("ref").toObject()!=reference || value->value("ticket").toString().isEmpty()) {
                window_.knowledgeQuestion(true);
                window_.status(label(u8"读取许可未建立，请检查来源。"));
                return;
            }
            auto approved=request;
            approved["ticket"]=value->value("ticket");
            call("knowledge","ask",approved,[this,reference,marker](Result<QJsonObject> result) {
                if (marker!=navigation_ || !canReadKnowledge())
                    return;
                window_.knowledgeQuestion(true);
                const auto *reply=std::get_if<QJsonObject>(&result);
                if (reply && reply->value("ref").toObject()==reference) {
                    const auto caption=label(u8"本机回答 · %1 · 第 %2 段").arg(reference["id"].toString())
                        .arg(reference["paragraph"].toInt());
                    window_.content(caption,{QJsonObject{{"label",reply->value("answer")}}});
                    window_.status({});
                } else {
                    window_.status(label(u8"本机回答未完成，请检查来源和本机模型。"));
                }
            },{},30000);
        });
    }

    void refreshPage()
    {
        const auto marker=++navigation_;
        clearKnowledge();
        window_.knowledgeSearch(canReadKnowledge());
        if (page_=="projects") {
            const auto result=recent_.show();
            QJsonArray rows;
            if (auto value=std::get_if<QJsonObject>(&result)) {
                for (const auto &item : value->value("projects").toArray()) {
                    const auto row=item.toObject();
                    rows.append(QJsonObject{{"label",row["path"]},{"key",row["path"]},{"detail",row["id"]}});
                }
            }
            window_.content(label(u8"项目"),rows);
            return;
        }
        if (page_=="capabilities" || page_=="help" || page_=="settings") {
            QJsonArray rows;
            if (page_=="settings")
                rows.append(QJsonObject{{"label",label(u8"打开设置")},{"key","open-settings"}});
            const auto kind=page_=="settings" ? "setting" : page_=="help" ? "skill" : "action";
            for (const auto &item : catalog_.project(kind,access_)) {
                const auto row=item.toObject();
                rows.append(QJsonObject{{"label",row["title"].toString()+"  ·  "+row["package"].toString()},
                    {"detail",row["summary"]},{"key",page_=="help" ? row["key"] : QJsonValue()}});
            }
            window_.content(page_=="settings" ? label(u8"设置") : page_=="help" ? label(u8"帮助") : label(u8"能力"),rows);
            return;
        }
        if (page_=="knowledge") {
            window_.content(label(u8"知识"),{});
            return;
        }
        const bool sessions=page_=="sessions", files=page_=="files";
        const auto alias=sessions ? "sessions" : files ? "files" : "artifacts";
        const auto title=sessions ? label(u8"会话") : files ? label(u8"文件") : label(u8"产物");
        window_.content(title,{});
        if (selected_!=setup_.project)
            return;
        QJsonObject params;
        if (!sessions)
            params={{"projectId",setup_.project},{"offset",0},{"limit",16}};
        if (files)
            params.insert("version",QString{});
        call(alias,sessions ? "directory" : "list",params,[this,title,sessions,files,marker](Result<QJsonObject> result) {
            if (marker!=navigation_)
                return;
            if (auto value=std::get_if<QJsonObject>(&result)) {
                QJsonArray rows;
                for (const auto &item : value->value(sessions ? "sessions" : "items").toArray()) {
                    if (sessions)
                        rows.append(QJsonObject{{"label",item},{"key",item}});
                    else {
                        const auto row=item.toObject();
                        rows.append(QJsonObject{{"label",row[files ? "relative" : "name"]},{"detail",row["sha256"]}});
                    }
                }
                if (!sessions && !files && canOpenArtifactViewer())
                    rows.prepend(QJsonObject{{"label",label(u8"打开产物查看与批准导出")},{"key","open-artifacts"}});
                window_.content(title,rows);
            } else {
                window_.status(std::get<Error>(result).message);
            }
        });
    }

    static QString artifactViewer()
    {
        return QCoreApplication::applicationDirPath()+"/mw_ui_artifacts"
#ifdef Q_OS_WIN
            ".exe"
#endif
            ;
    }

    bool canOpenArtifactViewer() const
    {
        return selected_==setup_.project && permittedPage("artifacts") && active_.contains("delivery") &&
            access_.permissions.contains("work.run") && QFileInfo(artifactViewer()).isExecutable();
    }

    static void stopTool(QProcess &process)
    {
        if (process.state()==QProcess::NotRunning)
            return;
        process.terminate();
        if (!process.waitForFinished(500)) {
            process.kill();
            process.waitForFinished(500);
        }
    }

    void chooseItem(const QString &key)
    {
        if (page_=="projects") {
            chooseProject(key);
        } else if (page_=="knowledge") {
            if (key=="ask-knowledge")
                askKnowledge();
            else
                locateKnowledge(key);
        } else if (page_=="sessions") {
            selectSession(key,[](Result<QJsonObject>){});
        } else if (page_=="help") {
            const auto result=catalog_.skill(key,access_);
            if (auto body=std::get_if<QJsonObject>(&result))
                window_.content(body->value("title").toString(),{QJsonObject{{"label",body->value("body")}}});
        } else if (page_=="artifacts" && key=="open-artifacts" && canOpenArtifactViewer() &&
                   artifacts_.state()==QProcess::NotRunning) {
            artifacts_.start(artifactViewer(),{setup_.state,setup_.project});
        } else if (page_=="settings" && key=="open-settings" && permittedPage("settings") &&
                   settings_.state()==QProcess::NotRunning) {
            const auto name=QCoreApplication::applicationDirPath()+"/mw_ui_settings"
#ifdef Q_OS_WIN
                ".exe"
#endif
                ;
            settings_.start(name,{setup_.config,index_,catalog_.approved,ordered(access_.permissions).join(','),
                                  ordered(access_.services).join(','),setup_.state,setup_.registry,
                                  catalog_.root+"/"+setup_.initialIndex});
        }
    }

    void runCommand(const QString &key)
    {
        const auto *entry=catalog_.find("action",key,access_);
        if (!entry)
            return;
        for (const auto &item : pages()) {
            const auto row=item.toObject();
            if (row["target"]==entry->target) {
                navigate(entry->target,row["key"].toString());
                return;
            }
        }
        const auto target=entry->target.split('.');
        if (target.size()!=2 || !active_.contains(target[0]) || selected_!=setup_.project) {
            window_.status(entry->summary);
            return;
        }
        const bool assistant=workerAliases.contains(target[0]);
        if (!(assistant ? workerMethods : toolMethods.value(target[0])).contains(target[1])) {
            window_.status(entry->summary);
            return;
        }
        const auto title=entry->title;
        const auto marker=++navigation_;
        bool supplied=false;
        const auto request=QInputDialog::getMultiLineText(&window_,title,entry->summary,"{}",&supplied);
        if (!supplied || marker!=navigation_)
            return;
        const auto bytes=request.toUtf8();
        auto fields=QJsonDocument::fromJson(bytes);
        if (bytes.size()>32768 || !fields.isObject()) {
            window_.status(label(u8"请输入有效的 JSON 请求。"));
            return;
        }
        auto confirmation=label(u8"执行此动作及所示参数？");
        if (target[0]=="sheet" && target[1]=="draft") {
            auto input=fields.object();
            if (!input.contains("basis")) {
                const QStringList choices{label(u8"总额"),label(u8"净额")};
                bool chosen=false;
                const auto choice=QInputDialog::getItem(&window_,title,label(u8"本次报告采用哪种口径？"),
                    choices,0,false,&chosen);
                if (!chosen || marker!=navigation_ || !choices.contains(choice))
                    return;
                input.insert("basis",choice==choices.first() ? "gross" : "net");
                fields.setObject(input);
            }
            if (input["basis"]!="gross" && input["basis"]!="net") {
                window_.status(label(u8"请选择总额或净额。"));
                return;
            }
            confirmation=input["basis"]=="gross" ? label(u8"按总额生成草稿？") : label(u8"按净额生成草稿？");
        }
        if (!readMethods.contains(target[1])) {
            QMessageBox consent(QMessageBox::Question,title,confirmation,
                QMessageBox::Yes|QMessageBox::No,&window_);
            consent.setDefaultButton(QMessageBox::No);
            consent.setEscapeButton(QMessageBox::No);
            consent.setDetailedText(QString::fromUtf8(fields.toJson(QJsonDocument::Indented)));
            if (consent.exec()!=QMessageBox::Yes)
                return;
        }
        const auto *current=catalog_.find("action",key,access_);
        if (marker!=navigation_ || !current || current->target!=target.join('.') || selected_!=setup_.project ||
            !active_.contains(target[0]))
            return;
        const auto headline=current->title;
        const auto timeout=target[0]=="team" || assistant || target[0]=="runner" ? 120000 : 12000;
        const auto returnsCell=target[0]=="sheet" && target[1]=="reconcile"
            ? fields.object()["layout"].toObject()["returns"].toString() : QString{};
        call(target[0],target[1],fields.object(),[this,headline,marker,returnsCell](Result<QJsonObject> result) {
            if (marker!=navigation_)
                return;
            if (const auto *row=std::get_if<QJsonObject>(&result)) {
                const auto text=QString::fromUtf8(QJsonDocument(*row).toJson(QJsonDocument::Indented));
                const auto question=returnsCell.isEmpty() ? QString{} : quarterQuestion(*row,returnsCell);
                window_.content(question.isEmpty() ? headline : question,{QJsonObject{{"label",text}}});
            } else {
                window_.status(std::get<Error>(result).message);
            }
        },{},timeout);
    }
};
}

int main(int argc,char **argv)
{
    QApplication app(argc,argv);
    app.setQuitOnLastWindowClosed(false);
    const auto args=serviceArguments(app.arguments(),{"config","state","registry","catalog-index"},{},{});
    if (args.size()!=2 && args.size()!=5)
        return 2;
    auto loaded=args.size()==2 ? Options::read(args[1]) : Options::read(args[1],args[2],args[3],args[4]);
    if (std::holds_alternative<Error>(loaded))
        return 3;
    mw::workbench::applyWorkbenchFont();
    auto options=std::get<Options>(std::move(loaded));
    const auto topics=options.topics;
    QSet<QString> aliases;
    for (const auto &alias : options.bindings.keys())
        aliases.insert(alias);
    Workbench workbench(std::move(options));
    return runPlugin(workbench,{{workbenchService,actionsService,skillsService},aliases,topics,{}});
}
