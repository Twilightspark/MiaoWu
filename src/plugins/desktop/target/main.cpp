#include "target.h"
#include "sdk/entry_arguments.h"
#include "sdk/plugin_host.h"
#include <QApplication>
#include <QDialog>
#include <QDialogButtonBox>
#include <QJsonDocument>
#include <QLabel>
#include <QListWidget>
#include <QPushButton>
#include <QVBoxLayout>
#include <cstdio>
#include <vector>

namespace {
using namespace mw::core;
using namespace mw::sdk;
using namespace mw::desktop;
const QString service="desktop.target@1";

void result(const QJsonObject &data,Responder &reply)
{
    const auto encoded=JsonValue::parse(QJsonDocument(data).toJson(QJsonDocument::Compact));
    if (const auto *value=std::get_if<JsonValue>(&encoded))
        reply.result(*value);
    else
        reply.error(ErrorCode::Unavailable,"Target response unavailable");
}

QString selectWindow(Targets &targets)
{
    QDialog dialog;
    dialog.setWindowTitle(QObject::tr("Select a window"));
    auto *layout=new QVBoxLayout(&dialog);
    auto *info=new QLabel(QObject::tr("Choose the window available to this workspace for 30 seconds."),&dialog);
    info->setTextFormat(Qt::PlainText);
    layout->addWidget(info);
    auto *list=new QListWidget(&dialog);
    layout->addWidget(list);
    const auto choices=windowChoices();
    for (const auto &choice : choices)
        list->addItem(choice.title.left(180)+QString(" (%1 / %2)").arg(choice.id.pid).arg(choice.id.thread));
    auto *buttons=new QDialogButtonBox(QDialogButtonBox::Ok|QDialogButtonBox::Cancel,&dialog);
    layout->addWidget(buttons);
    buttons->button(QDialogButtonBox::Ok)->setEnabled(false);
    QObject::connect(list,&QListWidget::currentRowChanged,buttons,[buttons](int row){
        buttons->button(QDialogButtonBox::Ok)->setEnabled(row>=0);
    });
    QObject::connect(buttons,&QDialogButtonBox::accepted,&dialog,&QDialog::accept);
    QObject::connect(buttons,&QDialogButtonBox::rejected,&dialog,&QDialog::reject);
    dialog.resize(560,320);
    if (dialog.exec()!=QDialog::Accepted || list->currentRow()<0)
        return {};
    return targets.choose(choices.at(list->currentRow()).id);
}

class Provider final : public Plugin {
public:
    Provider(QString scope,QString owner,QStringList observers)
        : scope_(std::move(scope)),owner_(std::move(owner)),observers_(std::move(observers)) {}
    Result<void> activate(Context &context) override
    {
        for (const auto &method : {QStringLiteral("probe"),QStringLiteral("choose"),QStringLiteral("inspect"),
                                   QStringLiteral("release"),QStringLiteral("resolveObserver")}) {
            auto handle=context.provide(service,method,[this,method](InvokeContext &call,const JsonValue &args,Responder &reply) {
                const bool trusted=method=="resolveObserver" ? observers_.contains(call.caller) : call.caller==owner_;
                if (call.caller.isEmpty() || call.scope!=scope_ || !trusted) {
                    reply.error(ErrorCode::Denied,"Target selection requires the trusted local workspace");
                    return;
                }
                const auto *object=args.object();
                if (!object || ((method=="choose" || method=="probe") && !object->empty())) {
                    reply.error(ErrorCode::Invalid,"Invalid desktop target request");
                    return;
                }
                if (method=="probe") {
                    auto report=capabilities();
                    report.insert("target",targets_.available());
                    result(report,reply);
                    return;
                }
                if (method=="choose") {
                    if (!targets_.available() || choosing_) {
                        reply.error(ErrorCode::Unavailable,"Local target selector unavailable");
                        return;
                    }
                    choosing_=true;
                    const auto reference=selectWindow(targets_);
                    choosing_=false;
                    if (reference.isEmpty() || call.cancelled()) {
                        targets_.release(reference);
                        reply.error(ErrorCode::Cancelled,"Window selection cancelled");
                        return;
                    }
                    result({{"targetRef",reference},{"lifetimeMs",30000}},reply);
                    return;
                }
                const auto entry=object->find(QStringLiteral("targetRef"));
                const auto *reference=entry==object->end() ? nullptr : entry->second.string();
                if (object->size()!=1 || !reference || reference->size()!=39) {
                    reply.error(ErrorCode::Invalid,"Unknown target reference");
                    return;
                }
                if (method=="release") {
                    result({{"released",targets_.release(*reference)}},reply);
                    return;
                }
                const auto live=targets_.inspect(*reference);
                if (!live) {
                    reply.error(ErrorCode::Conflict,"Window was closed, moved to another desktop or expired");
                    return;
                }
                if (method=="resolveObserver") {
                    result(nativeTarget(*live),reply);
                    return;
                }
                result({{"targetRef",*reference},{"current",true}},reply);
            });
            if (const auto error=std::get_if<Error>(&handle))
                return *error;
            handles_.push_back(std::get<Handle>(std::move(handle)));
        }
        auto disconnect=context.onDisconnect([this]{targets_.stop();});
        if (const auto error=std::get_if<Error>(&disconnect))
            return *error;
        handles_.push_back(std::get<Handle>(std::move(disconnect)));
        return std::monostate{};
    }
    void deactivate(StopReason) override {targets_.stop();handles_.clear();}
private:
    QString scope_,owner_;
    QStringList observers_;
    Targets targets_;
    std::vector<Handle> handles_;
    bool choosing_=false;
};
}

int main(int argc,char **argv)
{
    const bool probe=argc==2 && qstrcmp(argv[1],"probe")==0;
    if (probe) {
        QCoreApplication app(argc,argv);
        const auto report=QJsonDocument(capabilities()).toJson(QJsonDocument::Compact);
        std::puts(report.constData());
        return 0;
    }
    QApplication app(argc,argv);
    if (app.arguments()==QStringList{app.arguments().front(),QStringLiteral("diagnostics")}) {
        Targets targets;
        const auto report=capabilities();
        QDialog page;
        page.setWindowTitle(QObject::tr("Desktop capability diagnostics"));
        auto *layout=new QVBoxLayout(&page);
        auto *status=new QLabel(report["backend"].toString()+": "+report["reason"].toString(),&page);
        status->setTextFormat(Qt::PlainText);
        auto *choose=new QPushButton(QObject::tr("Select a window"),&page);
        choose->setEnabled(targets.available());
        layout->addWidget(status);
        layout->addWidget(choose);
        QObject::connect(choose,&QPushButton::clicked,&page,[&]{
            const auto reference=selectWindow(targets);
            status->setText(targets.inspect(reference) ? QObject::tr("Selected window is current") : QObject::tr("No window selected"));
            targets.release(reference);
        });
        return page.exec()==QDialog::Rejected ? 0 : 1;
    }
    const auto args=serviceArguments(app.arguments(),{"workspace","owner"},{"observer","clipboard-read","clipboard-write"});
    if (args.size()<4 || args.size()>7 || args[1]!="serve")
        return 2;
    Provider provider(args[2],args[3],args.mid(4));
    return runPlugin(provider,{{service},{},{},{}});
}
