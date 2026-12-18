#include "observe.h"
#include "sdk/entry_arguments.h"
#include "sdk/plugin_host.h"

#include <QApplication>
#include <QDialog>
#include <QJsonDocument>
#include <QLabel>
#include <QMessageBox>
#include <QTimer>
#include <QUuid>
#include <QVBoxLayout>
#include <map>
#include <vector>

namespace {
using namespace mw::core;
using namespace mw::desktop;
using namespace mw::sdk;
const QString service="desktop.observe@1";

std::optional<QJsonObject> decoded(const JsonValue &value)
{
    const auto raw=value.toJson();
    const auto *body=std::get_if<QByteArray>(&raw);
    if (!body || !value.object() || body->size()>4096)
        return {};
    return QJsonDocument::fromJson(*body).object();
}

Result<JsonValue> encoded(const QJsonObject &data)
{
    return JsonValue::parse(QJsonDocument(data).toJson(QJsonDocument::Compact));
}

class Observation final : public Plugin {
public:
    Observation(QString workspace,QString owner):workspace_(std::move(workspace)),owner_(std::move(owner)) {}
    Result<void> activate(Context &context) override
    {
        context_=&context;
        for (const auto &method : {QStringLiteral("tree"),QStringLiteral("region")}) {
            auto registered=context.provide(service,method,[this,method](InvokeContext &call,const JsonValue &input,Responder &reply){
                observe(method,call,input,reply);
            });
            if (const auto error=std::get_if<Error>(&registered))
                return *error;
            handles_.push_back(std::get<Handle>(std::move(registered)));
        }
        auto disconnected=context.onDisconnect([this]{++epoch_;pending_.clear();});
        if (const auto error=std::get_if<Error>(&disconnected))
            return *error;
        handles_.push_back(std::get<Handle>(std::move(disconnected)));
        return std::monostate{};
    }
    void deactivate(StopReason) override {++epoch_;pending_.clear();handles_.clear();context_=nullptr;}

private:
    QString workspace_,owner_;
    Context *context_=nullptr;
    std::vector<Handle> handles_;
    std::map<quint64,Request> pending_;
    quint64 serial_=0,epoch_=0;
    bool approving_=false;

    void observe(const QString &method,const InvokeContext &call,const JsonValue &input,Responder &reply)
    {
        if (call.scope!=workspace_ || call.caller!=owner_) {
            reply.error(ErrorCode::Denied,"Observation requires the trusted desktop owner");
            return;
        }
        const auto request=decoded(input);
        const auto ref=request ? request->value("targetRef").toString() : QString{};
        QRect crop;
        if (request && method=="region")
            crop=QRect(request->value("x").toInt(-1),request->value("y").toInt(-1),
                       request->value("width").toInt(-1),request->value("height").toInt(-1));
        if (!request || ref.size()!=39 || request->size()!=(method=="tree" ? 1 : 5) ||
            (method=="region" && (crop.isEmpty() || crop.x()<0 || crop.y()<0 ||
                                  crop.x()>32767 || crop.y()>32767 || crop.width()>512 || crop.height()>512))) {
            reply.error(ErrorCode::Invalid,"Invalid desktop observation request");
            return;
        }
        const auto number=++serial_, epoch=epoch_;
        if (method=="region") {
            if (approving_) {
                reply.error(ErrorCode::Busy,"Another local capture approval is open");
                return;
            }
            approving_=true;
            const auto consent=QMessageBox::question(nullptr,QObject::tr("Preview a desktop selection"),
                QObject::tr("Allow one local preview of the chosen region? Return focus to the selected window."),
                QMessageBox::Yes|QMessageBox::No,QMessageBox::No);
            approving_=false;
            if (consent!=QMessageBox::Yes || epoch!=epoch_ || call.cancelled()) {
                reply.error(ErrorCode::Denied,"Local capture approval declined");
                return;
            }
        }
        const auto payload=encoded({{"targetRef",ref}});
        auto started=context_->call("target","resolveObserver",std::get<JsonValue>(payload),
            [this,number,epoch,call,reply,crop,method](Result<JsonValue> response) mutable {
                pending_.erase(number);
                if (epoch!=epoch_ || call.cancelled())
                    return;
                if (const auto failure=std::get_if<Error>(&response)) {
                    reply.error(failure->code,failure->message);
                    return;
                }
                const auto data=decoded(std::get<JsonValue>(response));
                const auto target=data ? nativeTarget(*data) : std::nullopt;
                if (!target) {
                    reply.error(ErrorCode::Conflict,"Selected window is no longer current");
                    return;
                }
                const auto output=method=="tree" ? tree(*target) : region(*target,crop);
                if (const auto result=std::get_if<JsonValue>(&output))
                    reply.result(*result);
                else {
                    const auto &error=std::get<Error>(output);
                    reply.error(error.code,error.message);
                }
            },5000,call.id);
        if (const auto failure=std::get_if<Error>(&started))
            reply.error(failure->code,failure->message);
        else
            pending_.emplace(number,std::get<Request>(std::move(started)));
    }

    Result<JsonValue> tree(const WindowIdentity &id)
    {
        const auto snapshot=observeControls(id);
        if (!snapshot)
            return Error{ErrorCode::Unavailable,"Read-only control tree unavailable"};
        return encoded({{"observationId","obs-"+QUuid::createUuid().toString(QUuid::Id128)},
                        {"coordinateSpace","target-client"},{"dpi",snapshot->dpi},{"controls",snapshot->controls},
                        {"previewOnly",true}});
    }

    Result<JsonValue> region(const WindowIdentity &id,const QRect &crop)
    {
        const auto image=captureRegion(id,crop);
        if (!image)
            return Error{ErrorCode::Denied,"Could not prove the selected region was safe and visible"};
        QDialog preview;
        preview.setWindowTitle(QObject::tr("Local desktop preview"));
        auto *layout=new QVBoxLayout(&preview);
        auto *label=new QLabel(&preview);
        label->setPixmap(QPixmap::fromImage(*image));
        layout->addWidget(label);
        QTimer::singleShot(10000,&preview,&QDialog::accept);
        preview.exec();
        return encoded({{"observationId","obs-"+QUuid::createUuid().toString(QUuid::Id128)},
                        {"coordinateSpace","target-client"},{"width",crop.width()},{"height",crop.height()},
                        {"previewOnly",true}});
    }
};
}

int main(int argc,char **argv)
{
    QApplication app(argc,argv);
    const auto args=serviceArguments(app.arguments(),{"workspace","owner"});
    if (args.size()!=4 || args[1]!="serve")
        return 2;
    Observation observer(args[2],args[3]);
    return runPlugin(observer,{{service},{"target"},{},{}});
}
