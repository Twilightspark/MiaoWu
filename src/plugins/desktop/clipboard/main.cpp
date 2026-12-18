#include "clipboard.h"
#include "plugins/desktop/guard/lease.h"
#include "sdk/entry_arguments.h"
#include "sdk/plugin_host.h"

#include <QApplication>
#include <QCryptographicHash>
#include <QJsonDocument>
#include <QUuid>
#include <QWidget>
#include <map>
#include <vector>

namespace {
using namespace mw::core;
using namespace mw::sdk;
using namespace mw::desktop;
const QString service="desktop.clipboard@1";
#ifdef MW_CLIPBOARD_WRITE
const QString operation="writeText";
#else
const QString operation="readText";
#endif

class ClipboardPlugin final : public Plugin {
public:
    ClipboardPlugin(QString scope,QString owner,QString lease)
        : scope_(std::move(scope)),owner_(std::move(owner)),lease_(std::move(lease)) {}
    Result<void> activate(Context &context) override
    {
        context_=&context;
        for (const auto &method : {QStringLiteral("prepare"),operation}) {
            auto handle=context.provide(service,method,[this,method](InvokeContext &invoke,const JsonValue &input,Responder &reply) {
                if (invoke.scope!=scope_ || invoke.caller!=owner_) {
                    reply.error(ErrorCode::Denied,"Clipboard access requires separate local approval");
                    return;
                }
                const auto raw=input.toJson();
                const auto *bytes=std::get_if<QByteArray>(&raw);
                if (!bytes || !input.object() || bytes->size()>32768) {
                    reply.error(ErrorCode::Invalid,"Invalid clipboard request");
                    return;
                }
                const auto args=QJsonDocument::fromJson(*bytes).object();
                if (method=="prepare") prepare(args,reply); else run(invoke,args,reply);
            });
            if (const auto err=std::get_if<Error>(&handle)) return *err;
            handles_.push_back(std::get<Handle>(std::move(handle)));
        }
        auto lost=context.onDisconnect([this]{++epoch_;plans_.clear();pending_.clear();});
        if (const auto error=std::get_if<Error>(&lost)) return *error;
        handles_.push_back(std::get<Handle>(std::move(lost)));
        return std::monostate{};
    }

    void deactivate(StopReason) override {++epoch_;pending_.clear();plans_.clear();handles_.clear();context_=nullptr;}

private:
    struct Plan {QString reference,text,generation; QByteArray hash; quint32 sequence; qint64 deadline;};
    QString scope_,owner_,lease_;
    QWidget nativeOwner_;
    Context *context_=nullptr;
    std::vector<Handle> handles_;
    QMap<QString,Plan> plans_;
    std::map<quint64,Request> pending_;
    quint64 serial_=0,epoch_=0;

    void send(Responder &reply,const QJsonObject &object)
    {
        const auto parsed=JsonValue::parse(QJsonDocument(object).toJson(QJsonDocument::Compact));
        if (const auto value=std::get_if<JsonValue>(&parsed))
            reply.result(*value);
        else
            reply.error(ErrorCode::Unavailable,"Clipboard response unavailable");
    }

    void prepare(const QJsonObject &args,Responder &reply)
    {
        const auto now=desktopClock();
        for (auto it=plans_.begin();it!=plans_.end();)
            if (it->deadline<=now) it=plans_.erase(it); else ++it;
        const auto target=args["targetRef"].toString();
        const auto text=args["text"].toString();
        const auto generation=args["generation"].toString();
        if (target.size()!=39 || plans_.size()>=16 ||
            (operation=="writeText" && (args.size()!=3 || text.isEmpty() || text.size()>4096 ||
                 !guardAllows(lease_,scope_,generation))) || (operation=="readText" && args.size()!=1)) {
            reply.error(ErrorCode::Denied,"Choose a current target and separately approve clipboard access");
            return;
        }
        const auto sequence=clipboardVersion();
        if (!sequence || now<0) {
            reply.error(ErrorCode::Unavailable,"Local clipboard backend unavailable");
            return;
        }
        const auto id="clip-"+QUuid::createUuid().toString(QUuid::Id128);
        QJsonObject proof{{"id",id},{"action",operation},{"scope",scope_},{"target",target},{"version",double(sequence)},
                          {"data",text},{"generation",generation},{"deadline",QString::number(now+10000)}};
        const auto digest=QCryptographicHash::hash(QJsonDocument(proof).toJson(QJsonDocument::Compact),
                                                   QCryptographicHash::Sha256).toHex();
        plans_.insert(id,{target,text,generation,digest,sequence,now+10000});
        send(reply,{{"operationId",id},{"operationSha256",QString::fromLatin1(digest)},{"version",double(sequence)},
                    {"approvalRequired",true}});
    }

    void run(const InvokeContext &invoke,const QJsonObject &args,Responder &reply)
    {
        const auto key=args["operationId"].toString();
        const auto item=plans_.find(key);
        if (args.size()!=2 || item==plans_.end() || item->deadline<=desktopClock() ||
            item->hash!=args["approvedSha256"].toString().toLatin1()) {
            reply.error(ErrorCode::Denied,"Missing current clipboard approval");
            return;
        }
        const auto plan=*item;
        plans_.erase(item);
        const auto json=JsonValue::parse(QJsonDocument(QJsonObject{{"targetRef",plan.reference}}).toJson(QJsonDocument::Compact));
        const auto serial=++serial_,epoch=epoch_;
        auto result=context_->call("target","resolveObserver",std::get<JsonValue>(json),
            [this,serial,epoch,invoke,reply,plan](Result<JsonValue> resolved) mutable {
                pending_.erase(serial);
                if (epoch!=epoch_ || invoke.cancelled())
                    return;
                const auto value=std::get_if<JsonValue>(&resolved);
                const auto raw=value ? value->toJson() : Result<QByteArray>(Error{ErrorCode::Denied,"Target not current"});
                const auto content=std::get_if<QByteArray>(&raw);
                const auto target=content ? nativeTarget(QJsonDocument::fromJson(*content).object()) : std::nullopt;
                if (!target || plan.deadline<=desktopClock()) {
                    reply.error(ErrorCode::Denied,"Select the target again before using the clipboard");
                    return;
                }
                const auto window=quintptr(nativeOwner_.winId());
                if (operation=="readText") {
                    auto data=readClipboard(window,*target,plan.sequence);
                    if (data) send(reply,{{"text",*data},{"version",double(plan.sequence)}});
                    else reply.error(ErrorCode::Conflict,"Clipboard or target changed");
                } else {
                    if (!guardAllows(lease_,scope_,plan.generation)) {
                        reply.error(ErrorCode::Denied,"Desktop control stopped");
                        return;
                    }
                    const auto status=writeClipboard(window,*target,plan.sequence,plan.text);
                    if (status==ClipboardResult::Applied || status==ClipboardResult::NeedsReview)
                        send(reply,{{"state",status==ClipboardResult::Applied ? "applied" : "needsReview"}});
                    else
                        reply.error(ErrorCode::Conflict,"Clipboard changed or target is no longer current");
                }
            },5000,invoke.id);
        if (const auto error=std::get_if<Error>(&result))
            reply.error(error->code,error->message);
        else
            pending_.emplace(serial,std::get<Request>(std::move(result)));
    }
};
}

int main(int argc,char **argv)
{
    QApplication app(argc,argv);
    const auto args=serviceArguments(app.arguments(),{"workspace","owner"},{"directory"});
    if (args.size()<4 || args.size()>5 || args[1]!="serve" || (operation=="writeText" && args.size()!=5))
        return 2;
    ClipboardPlugin clipboard(args[2],args[3],args.value(4));
    return runPlugin(clipboard,{{service},{"target"},{},{}});
}
