#include "mailbox.h"
#include "handoff.h"
#include "sdk/entry_arguments.h"
#include "sdk/plugin_host.h"

#include <QCoreApplication>
#include <QCryptographicHash>
#include <QDateTime>
#include <QFile>
#include <QFileInfo>
#include <QJsonDocument>
#include <QLockFile>
#include <QTemporaryFile>
#include <QTimer>
#include <QUuid>
#include <cstdio>
#include <map>
#include <vector>

namespace {
using namespace mw::core;
using namespace mw::sdk;
using namespace mw::headless;
const QString service="headless.entry@1";

QByteArray bytes(const QJsonObject &object)
{
    return QJsonDocument(object).toJson(QJsonDocument::Compact);
}

QJsonObject object(const JsonValue &value)
{
    const auto raw=value.toJson();
    const auto *data=std::get_if<QByteArray>(&raw);
    return data ? QJsonDocument::fromJson(*data).object() : QJsonObject{};
}

QString taskId(const QString &scope,const QString &id)
{
    const auto digest=QCryptographicHash::hash((scope+"/"+id).toUtf8(),QCryptographicHash::Sha256).toHex().left(32);
    return "task-"+QString::fromLatin1(digest);
}

class Entry final : public Plugin {
public:
    Entry(QString directory,QString scope,QString mode,bool approval)
        : mailbox_(std::move(directory)),scope_(std::move(scope)),mode_(std::move(mode)),
          lock_(mailbox_.directory().filePath("headless.lock")),approval_(approval) {}

    Result<void> activate(Context &context) override
    {
        if (!mailbox_.valid() || QFileInfo(mailbox_.directory().filePath("headless.lock")).isSymLink())
            return Error{ErrorCode::Denied,"Headless mailbox is not local"};
        lock_.setStaleLockTime(0);
        if (!lock_.isLocked() && !lock_.tryLock(0))
            return Error{ErrorCode::Busy,"Headless workspace is already running"};
        if (!mailbox_.initialize())
            return Error{ErrorCode::Conflict,"Headless mailbox identity could not be verified"};
        generation_=QUuid::createUuid().toString(QUuid::Id128);
        if (mode_=="resident" && !pulse("ready"))
            return Error{ErrorCode::Conflict,"Could not publish the local instance lease"};
        context_=&context;
        auto registration=context.provide(service,"state",[this](InvokeContext &call,const JsonValue &query,Responder &reply) {
            if (call.scope!=scope_ || call.caller!="operator" || !query.object() || !query.object()->empty()) {
                reply.error(ErrorCode::Denied,"Headless state is local to the operator");
                return;
            }
            const auto state=JsonValue::parse(bytes({{"mode",mode_},{"inFlight",int(requests_.size())}}));
            reply.result(std::get<JsonValue>(state));
        });
        if (const auto failure=std::get_if<Error>(&registration))
            return *failure;
        handles_.push_back(std::get<Handle>(std::move(registration)));
        auto lost=context.onDisconnect([this]{requests_.clear();handoffs_.clear();generation_=QUuid::createUuid().toString(QUuid::Id128);});
        if (const auto failure=std::get_if<Error>(&lost))
            return *failure;
        handles_.push_back(std::get<Handle>(std::move(lost)));
        QObject::connect(&timer_,&QTimer::timeout,&timer_,[this]{poll();});
        timer_.start(100);
        return std::monostate{};
    }

    void deactivate(StopReason) override
    {
        timer_.stop();
        timer_.disconnect();
        requests_.clear();
        handoffs_.clear();
        handles_.clear();
        if (mode_=="resident" && lock_.isLocked()) pulse("stopped");
        lock_.unlock();
        context_=nullptr;
    }

private:
    Mailbox mailbox_;
    QString scope_,mode_;
    QLockFile lock_;
    QTimer timer_;
    Context *context_=nullptr;
    int quiet_=0;
    bool approval_=false,paused_=false;
    QString generation_;
    qint64 lastPulse_=0;
    std::map<QString,Request> requests_;
    QMap<QString,QString> handoffs_;
    std::vector<Handle> handles_;

    void publish(const QString &id,const QString &task,const QString &phase,const QString &reason,
                 const QJsonObject &details={})
    {
        if (!mailbox_.append(id,task,phase,reason,details)) {
            std::fputs("Headless receipt publication failed\n",stderr);
            QCoreApplication::exit(6);
        }
    }

    void poll()
    {
        if (mode_=="resident" && QDateTime::currentMSecsSinceEpoch()-lastPulse_>=500 &&
            !pulse(paused_ ? "paused" : "ready")) {
            QCoreApplication::exit(6);
            return;
        }
        bool changed=false;
        const auto ids=mailbox_.pending();
        for (const auto &id : ids) {
            const auto input=mailbox_.request(id);
            if (!input || requests_.find(id)!=requests_.end() || handoffs_.contains(id))
                continue;
            bool valid=false;
            const auto previous=mailbox_.latest(id,valid);
            if (!valid)
                continue;
            if (previous) {
                if (previous->value("state")=="running" || previous->value("state")=="waitingApproval") {
                    publish(id,previous->value("taskId").toString(),"needsReview","interruptedReceipt");
                    changed=true;
                }
                continue;
            }
            if (requests_.size()>=4)
                break;
            const auto action=input->value("action").toString();
            if (paused_ && (action=="start" || action=="resume" || action=="export"))
                continue;
            changed=true;
            dispatch(id,*input);
        }
        quiet_=changed || !requests_.empty() ? 0 : quiet_+1;
        if (mode_=="once" && quiet_>=15)
            QCoreApplication::quit();
    }

    bool pulse(const QString &state)
    {
        lastPulse_=QDateTime::currentMSecsSinceEpoch();
        return mailbox_.writeControl("resident.json",{{"format",1},{"workspace",scope_},{"generation",generation_},
               {"state",state},{"approval",approval_},{"expires",QString::number(lastPulse_+(state=="stopped" ? 0 : 3000))}});
    }

    void dispatch(const QString &id,const QJsonObject &input)
    {
        const auto task=taskId(scope_,id);
        const auto verb=input["action"].toString();
        auto target=input["target"].toObject();
        if (input["workspace"]!=scope_) {
            publish(id,task,"denied","wrongWorkspace");
            return;
        }
        if (verb=="pause" || verb=="unpause" || verb=="shutdown") {
            if (mode_!="resident" || !target.isEmpty()) {
                publish(id,task,"denied","residentControlUnavailable");
                return;
            }
            generation_=QUuid::createUuid().toString(QUuid::Id128);
            paused_=verb!="unpause";
            if (!pulse(verb=="shutdown" ? "stopped" : paused_ ? "paused" : "ready")) {
                QCoreApplication::exit(6);
                return;
            }
            publish(id,task,"completed",verb);
            if (verb=="shutdown") QCoreApplication::quit();
            return;
        }
        if (verb=="status" || verb=="cancel" || verb=="resume") {
            control(id,task,verb,target,input["expectedRevision"].toString());
            return;
        }
        if (verb=="export" || target["operation"]=="export") {
            publish(id,task,"waitingInput","localReviewRequired");
            return;
        }
        const auto readAction=target.value("operation");
        target.remove("operation");
        if (verb!="start" || readAction!="describe" || target.size()!=4 ||
            target["projectId"]!=scope_ || input["expectedRevision"]!="0") {
            publish(id,task,"denied","outsideReadOnlyPolicy");
            return;
        }
        if (!mailbox_.append(id,task,"running","dispatched")) {
            QCoreApplication::exit(6);
            return;
        }
        const auto json=JsonValue::parse(bytes(target));
        auto pending=context_->call("resources","describe",std::get<JsonValue>(json),
            [this,id,task](Result<JsonValue> response){
                requests_.erase(id);
                bool valid=false;
                const auto latest=mailbox_.latest(id,valid);
                if (!valid || !latest || latest->value("state")!="running")
                    return;
                if (const auto result=std::get_if<JsonValue>(&response)) {
                    const auto detail=object(*result);
                    publish(id,task,"completed","readOnlyResource",{{"resourceId",detail["resourceId"].toString()},
                            {"revision",detail["revision"].toString()},{"bytes",detail["bytes"].toInt()},
                            {"sha256",detail["sha256"].toString()}});
                } else {
                    const auto &failure=std::get<Error>(response);
                    publish(id,task,failure.code==ErrorCode::Denied ? "denied" : "failed","resourceReadUnavailable");
                }
            },10000);
        if (const auto error=std::get_if<Error>(&pending)) {
            Q_UNUSED(error)
            publish(id,task,"failed","resourceNotBound");
        } else {
            requests_.emplace(id,std::get<Request>(std::move(pending)));
        }
    }

    void control(const QString &id,const QString &task,const QString &verb,const QJsonObject &target,const QString &revision)
    {
        const auto requested=target["requestId"].toString();
        bool verified=false;
        const auto current=mailbox_.latest(requested,verified);
        if (target.size()!=1 || !verified || !current || current->value("workspace")!=scope_) {
            publish(id,task,"denied","unknownWorkspaceTask");
            return;
        }
        const auto previous=current->value("state").toString();
        const auto sameTask=current->value("taskId").toString();
        if (verb=="status") {
            publish(id,sameTask,"completed","status",{{"state",previous},{"revision",current->value("revision")},
                    {"receiptRequestId",requested},{"result",current->value("result")}});
        } else if (revision!=QString::number(current->value("revision").toInt())) {
            publish(id,sameTask,"needsReview","revisionChanged");
        } else if (verb=="cancel" && (previous=="running" || previous=="waitingInput" || previous=="needsReview" || previous=="waitingApproval")) {
            publish(requested,sameTask,"cancelled","userCancelled");
            requests_.erase(requested);
            publish(id,sameTask,"cancelled","targetCancelled");
        } else if (verb=="resume" && approval_ && mode_=="resident") {
            resumeExport(id,requested,sameTask,*current);
        } else {
            publish(id,sameTask,"waitingInput","resumeRequiresLocalReview");
        }
    }

    void resumeExport(const QString &id,const QString &source,const QString &task,const QJsonObject &current)
    {
        const auto allowed=reviewable(mailbox_,source);
        const auto ticket=mailbox_.readControl(id+".approval.json");
        const auto sourceInput=mailbox_.request(source);
        if (allowed.isEmpty() || !sourceInput || ticket["format"].toInt()!=1 || ticket["resumeId"]!=id ||
            ticket["source"]!=source || ticket["generation"]!=generation_ || ticket["taskId"]!=task ||
            ticket["workspace"]!=scope_ || ticket["revision"]!=current["revision"] ||
            ticket["expires"].toString().toLongLong()<=QDateTime::currentMSecsSinceEpoch()) {
            publish(id,task,"denied","freshDesktopApprovalRequired");
            return;
        }
        auto ref=sourceInput->value("target").toObject();
        ref.remove("operation");
        if (!mailbox_.append(id,task,"running","handoffAccepted") ||
            !mailbox_.append(source,task,"waitingApproval","desktopApproved")) {
            QCoreApplication::exit(6);
            return;
        }
        handoffs_.insert(source,id);
        const auto generation=generation_;
        const auto json=JsonValue::parse(bytes(ref));
        auto started=context_->call("resources","describe",std::get<JsonValue>(json),
            [this,id,source,task,generation](Result<JsonValue> result){
                requests_.erase(id);
                handoffs_.remove(source);
                bool valid=false;
                const auto latest=mailbox_.latest(source,valid);
                if (!valid || !latest || latest->value("state")!="waitingApproval") {
                    publish(id,task,"cancelled","sourceNoLongerApproved");
                    return;
                }
                if (paused_ || generation!=generation_) {
                    publish(source,task,"needsReview","residentLeaseChanged");
                    publish(id,task,"needsReview","residentLeaseChanged");
                    return;
                }
                const auto detail=std::get_if<JsonValue>(&result);
                if (!detail) {
                    publish(source,task,"needsReview","approvedResourceChanged");
                    publish(id,task,"needsReview","approvedResourceChanged");
                    return;
                }
                const auto body=object(*detail);
                const auto file=task+".export.json";
                const auto output=mailbox_.directory().filePath(file);
                const auto bytesOut=bytes({{"format",1},{"taskId",task},{"resourceId",body["resourceId"].toString()},
                    {"revision",body["revision"].toString()},{"bytes",body["bytes"].toInt()},{"sha256",body["sha256"].toString()}});
                QTemporaryFile staging(mailbox_.directory().filePath(".export-XXXXXX"));
                bool exported=staging.open() && staging.write(bytesOut)==bytesOut.size() && staging.flush();
                if (exported) {
                    staging.close();
                    exported=!QFileInfo::exists(output) && !QFileInfo(output).isSymLink() && staging.rename(output);
                    if (exported) staging.setAutoRemove(false);
                }
                if (!exported) {
                    publish(source,task,"needsReview","exportPublicationUncertain");
                    publish(id,task,"needsReview","exportPublicationUncertain");
                    return;
                }
                const QJsonObject receipt{{"export",file},{"sha256",QString::fromLatin1(QCryptographicHash::hash(bytesOut,QCryptographicHash::Sha256).toHex())}};
                publish(source,task,"completed","approvedMetadataExport",receipt);
                publish(id,task,"completed","approvedMetadataExport",receipt);
            },10000);
        if (std::holds_alternative<Error>(started)) {
            handoffs_.remove(source);
            publish(source,task,"needsReview","resourceNotBound");
            publish(id,task,"needsReview","resourceNotBound");
        } else {
            requests_.emplace(id,std::get<Request>(std::move(started)));
        }
    }
};

int cli(const QStringList &args)
{
    if (args.size()!=4)
        return 2;
    Mailbox mailbox(args[2]);
    if (args[1]=="submit") {
        const QFileInfo input(args[3]);
        QFile file(input.absoluteFilePath());
        if (!input.isFile() || input.isSymLink() || !file.open(QIODevice::ReadOnly) || file.size()>8192)
            return 2;
        const auto data=file.read(8193);
        const auto validated=JsonValue::parse(data);
        if (!std::holds_alternative<JsonValue>(validated) || !mailbox.enqueue(QJsonDocument::fromJson(data).object()))
            return 3;
        const auto value=QJsonDocument::fromJson(data).object();
        std::puts(bytes({{"requestId",value["requestId"].toString()},{"state","queued"}}).constData());
        return 4;
    }
    if (args[1]!="receipt" || !requestId(args[3]))
        return 2;
    bool valid=false;
    const auto result=mailbox.latest(args[3],valid);
    if (!valid)
        return 3;
    if (!result)
        return 4;
    std::puts(bytes(*result).constData());
    return exitCode(result->value("state").toString());
}
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto input=app.arguments();
    if (input.size()>1 && (input[1]=="submit" || input[1]=="receipt"))
        return cli(input);
    const auto args=serviceArguments(input,{"inbox","workspace","mode"},{"approval"});
    if (args.size()<5 || args.size()>6 || args[1]!="serve" || !workspaceId(args[3]) ||
        (args[4]!="once" && args[4]!="resident") || (args.size()==6 && (args[4]!="resident" || args[5]!="on")))
        return 2;
    Entry entry(args[2],args[3],args[4],args.value(5)=="on");
    return runPlugin(entry,{{service},{"resources"},{},{}});
}
