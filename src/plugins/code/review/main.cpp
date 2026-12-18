#include "review.h"
#include "sdk/plugin_host.h"
#include "sdk/entry_arguments.h"

#include <QApplication>
#include <QFile>
#include <QJsonArray>
#include <QJsonDocument>
#include <QMessageBox>
#include <QRegularExpression>
#include <cstdio>
#include <memory>

namespace {
using namespace mw::code;
using namespace mw::core;
using namespace mw::sdk;
constexpr auto inputLimit=192*1024;
const QString service="code.review@1";
const QRegularExpression slot(R"(\A[A-Za-z][A-Za-z0-9_-]{0,95}\z)");

QByteArray encode(const QJsonObject &object) {return QJsonDocument(object).toJson(QJsonDocument::Compact);}

class Reviewer final : public Plugin {
public:
    Reviewer(Review review,QString scope,QString caller) : review_(review),scope_(scope),caller_(caller) {}
    Result<void> activate(Context &context) override
    {
        auto result=context.provide(service,"inspect",[this](InvokeContext &invoke,const JsonValue &args,Responder &reply){
            if (invoke.scope!=scope_ || invoke.caller!=caller_) {
                reply.error(ErrorCode::Denied,"Review caller or workspace is outside its grant");
                return;
            }
            if (invoke.cancelled())
                return;
            const auto raw=args.toJson();
            const auto bytes=std::get_if<QByteArray>(&raw);
            if (!args.object() || !bytes || bytes->size()>inputLimit) {
                reply.error(ErrorCode::Invalid,"Invalid review request");
                return;
            }
            const auto result=review_.run("inspect",QJsonDocument::fromJson(*bytes).object());
            if (auto error=std::get_if<Error>(&result)) {
                reply.error(error->code,error->message);
                return;
            }
            const auto converted=JsonValue::parse(encode(std::get<QJsonObject>(result)));
            if (auto value=std::get_if<JsonValue>(&converted))
                reply.result(*value);
            else
                reply.error(ErrorCode::Unavailable,"Review result could not be returned");
        });
        if (auto error=std::get_if<Error>(&result))
            return *error;
        handle_=std::get<Handle>(std::move(result));
        return std::monostate{};
    }
    void deactivate(StopReason) override {handle_.reset();}
private:
    Review review_;
    QString scope_,caller_;
    std::optional<Handle> handle_;
};

bool confirm(const QJsonObject &plan)
{
    const auto action=plan["action"].toString();
    QMessageBox box(QMessageBox::Question,QObject::tr("MiaoWu code release"),{},
        QMessageBox::Yes|QMessageBox::No);
    box.setDefaultButton(QMessageBox::No);
    box.setEscapeButton(QMessageBox::No);
    box.setTextFormat(Qt::PlainText);
    if (action=="commit")
        box.setText(QObject::tr("Commit tested changes to this local review branch?\n%1\n%2\nBase %3")
                    .arg(plan["localDestination"].toString(),plan["ref"].toString(),plan["base"].toString()));
    else if (action=="merge")
        box.setText(QObject::tr("Replace this original project file with the tested revision?\n%1/%2")
                    .arg(plan["localDestination"].toString(),plan["changes"].toArray().first().toObject()["path"].toString()));
    else if (action=="apply")
        box.setText(QObject::tr("Approve the tested patch as an independent delivery?\n%1")
                    .arg(plan["localDestination"].toString()));
    else
        box.setText(QObject::tr("Export the patch for manual review?\n%1")
                    .arg(plan["localDestination"].toString()));
    QStringList paths;
    for (const auto &item : plan["changes"].toArray())
        paths.append(item.toObject()["path"].toString());
    box.setInformativeText(QObject::tr("%1 selected files. Open details to verify the review and modifications.").arg(paths.size()));
    box.setDetailedText(QString::fromUtf8(QJsonDocument(plan).toJson(QJsonDocument::Indented)));
    return box.exec()==QMessageBox::Yes;
}

int output(const Result<QJsonObject> &result)
{
    if (auto error=std::get_if<Error>(&result)) {
        std::fprintf(stderr,"%s\n",errorCodeName(error->code));
        return 3;
    }
    const auto bytes=encode(std::get<QJsonObject>(result));
    return std::fwrite(bytes.constData(),1,size_t(bytes.size()),stdout)==size_t(bytes.size()) ? 0 : 1;
}
}

int main(int argc,char **argv)
{
    const auto direct=argc>1 ? QByteArray(argv[1]) : QByteArray{};
    const bool releasing=direct=="merge" || direct=="commit" || direct=="apply" || direct=="export";
    std::unique_ptr<QCoreApplication> app;
    if (releasing)
        app=std::make_unique<QApplication>(argc,argv);
    else
        app=std::make_unique<QCoreApplication>(argc,argv);
    const auto args=serviceArguments(app->arguments(),
        {"state","project","copies","runs","ledger","toolchain","git","branch","workspace","coordinator"});
    const auto command=args.size()>1 ? args[1].toLatin1() : QByteArray{};
    if ((command=="serve" && args.size()!=12) || (command!="serve" && args.size()!=10))
        return 2;
    Review review{{args[2],args[3],args[4],args[8]},args[5],args[6],args[7],args[9]};
    if (!review.ready())
        return 2;
    if (command=="serve" && slot.match(args[10]).hasMatch() && slot.match(args[11]).hasMatch()) {
        Reviewer plugin(review,args[10],args[11]);
        return runPlugin(plugin,{{service},{},{},{}});
    }
    if (!releasing && command!="inspect" && command!="plan" && command!="status")
        return 2;
    QFile input;
    if (!input.open(stdin,QIODevice::ReadOnly))
        return 2;
    const auto raw=input.read(inputLimit+1);
    const auto request=QJsonDocument::fromJson(raw);
    if (raw.size()>inputLimit || !request.isObject())
        return 2;
    if (!releasing)
        return output(review.run(QString::fromLatin1(command),request.object()));
    if (request.object()["action"]!=QString::fromLatin1(command))
        return 2;
    const auto plan=review.run("plan",request.object());
    const auto details=std::get_if<QJsonObject>(&plan);
    if (!details)
        return output(plan);
    if (!confirm(*details))
        return output(Error{ErrorCode::Denied,"Release rejected"});
    return output(review.run(QString::fromLatin1(command),request.object(),details->value("operationId").toString()));
}
