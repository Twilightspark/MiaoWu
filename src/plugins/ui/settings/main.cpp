#include "plugins/ui/workbench/options.h"
#include "plugins/ui/workbench/preferences.h"

#include <QApplication>
#include <QCheckBox>
#include <QComboBox>
#include <QFormLayout>
#include <QJsonDocument>
#include <QLabel>
#include <QListWidget>
#include <QMessageBox>
#include <QPushButton>
#include <QSpinBox>
#include <QVBoxLayout>
#include <cstdio>

namespace {
using namespace mw::core;
using namespace mw::workbench;

QString label(const char *text) {return QString::fromUtf8(text);}

class SettingsWindow final : public QWidget {
public:
    explicit SettingsWindow(Options options) : options_(std::move(options)),
        preferences_{options_.state,options_.workspace,options_.catalog,options_.declared()}
    {
        setWindowTitle(label(u8"设置"));
        resize(630,430);
        auto *layout=new QVBoxLayout(this);
        settings_=new QListWidget(this);
        settings_->setAccessibleName(label(u8"可用设置"));
        layout->addWidget(settings_);
        auto *form=new QFormLayout;
        layout->addLayout(form);
        layer_=new QComboBox(this);
        form->addRow(label(u8"设置范围"),layer_);
        boolean_=new QCheckBox(label(u8"启用"),this);
        integer_=new QSpinBox(this);
        choices_=new QComboBox(this);
        form->addRow(label(u8"当前值"),boolean_);
        form->addRow(QString{},integer_);
        form->addRow(QString{},choices_);
        summary_=new QLabel(this);
        summary_->setWordWrap(true);
        layout->addWidget(summary_);
        apply_=new QPushButton(label(u8"保存设置"),this);
        layout->addWidget(apply_);
        status_=new QLabel(this);
        status_->setWordWrap(true);
        layout->addWidget(status_);
        connect(settings_,&QListWidget::currentRowChanged,this,[this](int index){ select(index); });
        connect(apply_,&QPushButton::clicked,this,[this]{ apply(); });
        load();
    }
private:
    Options options_;
    Preferences preferences_;
    QListWidget *settings_;
    QComboBox *layer_,*choices_;
    QCheckBox *boolean_;
    QSpinBox *integer_;
    QLabel *summary_,*status_;
    QPushButton *apply_;
    QJsonArray entries_;
    QJsonObject revisions_;

    void load()
    {
        const auto result=preferences_.show();
        if (auto error=std::get_if<Error>(&result)) {
            status_->setText(error->message);
            return;
        }
        const auto document=std::get<QJsonObject>(result);
        const auto selection=settings_->currentRow();
        entries_=document["entries"].toArray();
        revisions_=document["revisions"].toObject();
        settings_->clear();
        for (const auto &item : entries_) {
            const auto entry=item.toObject();
            settings_->addItem(entry["title"].toString()+"  ·  "+entry["package"].toString());
        }
        if (entries_.isEmpty())
            select(-1);
        else
            settings_->setCurrentRow(qBound(0,selection,entries_.size()-1));
    }

    void select(int index)
    {
        const auto entry=index>=0 && index<entries_.size() ? entries_[index].toObject() : QJsonObject{};
        const auto schema=entry["schema"].toObject();
        const auto type=schema["type"].toString();
        summary_->setText(entry["summary"].toString());
        apply_->setEnabled(!entry.isEmpty());
        layer_->clear();
        if (entry["kind"]!="grant" && schema["scope"]!="workspace" && !entry.isEmpty())
            layer_->addItem(label(u8"用户"),"user");
        if (schema["scope"]!="user" && !entry.isEmpty())
            layer_->addItem(label(u8"工作区"),"workspace");
        const auto current=layer_->findData(entry["layer"].toString());
        if (current>=0)
            layer_->setCurrentIndex(current);
        boolean_->setVisible(type=="boolean");
        integer_->setVisible(type=="integer");
        choices_->setVisible(type=="choice");
        if (type=="boolean") {
            boolean_->setChecked(entry["value"].toBool());
        } else if (type=="integer") {
            integer_->setRange(schema["min"].toInt(),schema["max"].toInt());
            integer_->setValue(entry["value"].toInt());
        } else if (type=="choice") {
            choices_->clear();
            for (const auto &item : schema["choices"].toArray())
                choices_->addItem(item.toString());
            choices_->setCurrentText(entry["value"].toString());
        }
    }

    void apply()
    {
        const auto index=settings_->currentRow();
        if (index<0 || index>=entries_.size())
            return;
        const auto setting=entries_[index].toObject();
        const auto type=setting["schema"].toObject()["type"].toString();
        const auto layer=layer_->currentData().toString();
        const QJsonValue value=type=="boolean" ? QJsonValue(boolean_->isChecked()) :
            type=="integer" ? QJsonValue(integer_->value()) : QJsonValue(choices_->currentText());
        const QJsonObject request{{"layer",layer},{"key",setting["key"]},{"value",value},{"revision",revisions_[layer]}};
        const auto planned=preferences_.plan(request);
        if (auto error=std::get_if<Error>(&planned)) {
            load();
            status_->setText(error->message);
            return;
        }
        const auto plan=std::get<QJsonObject>(planned);
        QString approval;
        if (plan["approvalRequired"].toBool()) {
            const auto model=plan["kind"]=="model";
            QMessageBox confirm(QMessageBox::Question,model ? label(u8"批准模型设置") : label(u8"批准授权设置"),
                label(u8"保存所示设置，供下次受信装配应用？"),QMessageBox::Yes|QMessageBox::No,this);
            confirm.setDefaultButton(QMessageBox::No);
            confirm.setEscapeButton(QMessageBox::No);
            confirm.setTextFormat(Qt::PlainText);
            const auto visible=QJsonDocument(request).toJson(QJsonDocument::Indented);
            confirm.setDetailedText(QString::fromUtf8(visible));
            if (confirm.exec()!=QMessageBox::Yes)
                return;
            approval=plan["proof"].toString();
        }
        const auto result=preferences_.apply(request,approval);
        load();
        if (auto error=std::get_if<Error>(&result))
            status_->setText(error->message);
        else
            status_->setText(plan["approvalRequired"].toBool() ? label(u8"已保存，等待受信装配应用。") : label(u8"设置已保存。"));
    }
};
}

int main(int argc,char **argv)
{
    QApplication app(argc,argv);
    const auto options=app.arguments();
    if (options.size()!=2 && options.size()!=6 && options.size()!=9)
        return 2;
    auto loaded=options.size()==9 ? Options::read(options[1],options[6],options[7],options[8]) :
        Options::read(options[1]);
    if (const auto *error=std::get_if<Error>(&loaded)) {
        std::fprintf(stderr,"%s\n",errorCodeName(error->code));
        return 3;
    }
    auto settings=std::get<Options>(std::move(loaded));
    if (options.size()>=6) {
        auto catalog=Catalog::load(settings.catalog.root,options[2],options[3]);
        if (std::holds_alternative<Error>(catalog))
            return 3;
        settings.catalog=std::get<Catalog>(std::move(catalog));
        QSet<QString> permissions;
        for (const auto &name : options[4].split(',',Qt::SkipEmptyParts))
            permissions.insert(name);
        settings.permissions.intersect(permissions);
        const auto services=options[5].split(',',Qt::SkipEmptyParts);
        for (auto at=settings.bindings.begin();at!=settings.bindings.end();)
            at=services.contains(at.value()) ? ++at : settings.bindings.erase(at);
    }
    SettingsWindow window(std::move(settings));
    window.show();
    return app.exec();
}
