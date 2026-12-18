#pragma once
#include "authority.h"
#include "sdk/plugin_host.h"
#include <QApplication>
#include <QFileDialog>
#include <QFormLayout>
#include <QHBoxLayout>
#include <QJsonArray>
#include <QLabel>
#include <QLineEdit>
#include <QMessageBox>
#include <QPlainTextEdit>
#include <QProcess>
#include <QPushButton>
#include <QTreeWidget>
#include <QVBoxLayout>
#include <QUuid>
#include <QFileSystemWatcher>
#include <QTimer>

namespace {
using namespace mw::core;
using namespace mw::sdk;
using namespace mw::storage::knowledge;

class View final : public QWidget, public Plugin {
public:
    View(QString state,QString authority,QString scope)
        :state_(state),authority_(authority),scope_(scope)
    {
        setWindowTitle(u8"喵悟 · 知识空间");
        resize(800,620);
        auto layout=new QVBoxLayout(this);
        auto search=new QHBoxLayout;
        auto submit=new QPushButton(u8"查找");
        auto memory=new QPushButton(u8"用户偏好");
        memory->setCheckable(true);
        search->addWidget(query_);
        search->addWidget(submit);
        search->addWidget(memory);
        layout->addLayout(search);
        query_->setObjectName("sourceQuery");
        quote_->setObjectName("sourceQuote");
        results_->setHeaderLabels({u8"来源",u8"段落",u8"摘录"});
        results_->setRootIsDecorated(false);
        layout->addWidget(results_);
        quote_->setReadOnly(true);
        layout->addWidget(quote_,1);
        auto sourceActions=new QHBoxLayout;
        auto add=new QPushButton(u8"添加文件…");
        auto amend=new QPushButton(u8"更正…");
        auto revoke=new QPushButton(u8"撤销或忘记");
        sourceActions->addWidget(add);
        sourceActions->addWidget(amend);
        sourceActions->addWidget(revoke);
        sourceActions->addStretch();
        layout->addLayout(sourceActions);
        question_->setPlaceholderText(u8"输入要询问本机模型的问题");
        auto questionRow=new QHBoxLayout;
        questionRow->addWidget(question_);
        questionRow->addWidget(ask_);
        layout->addLayout(questionRow);
        status_->setTextFormat(Qt::PlainText);
        layout->addWidget(status_);
        ask_->setEnabled(false);
        watcher_.addPaths({state_,authority_});
        staleCheck_.setSingleShot(true);
        staleCheck_.setInterval(150);
        connect(&watcher_,&QFileSystemWatcher::directoryChanged,this,[this]{staleCheck_.start();});
        connect(&staleCheck_,&QTimer::timeout,this,[this]{
            const auto ref=selected();
            if (!ref.isEmpty() && !local("check",{{"refs",QJsonArray{ref}}})["current"].toBool())
                refresh();
        });
        connect(submit,&QPushButton::clicked,this,&View::refresh);
        connect(query_,&QLineEdit::returnPressed,this,&View::refresh);
        connect(memory,&QPushButton::toggled,this,[this](bool checked){
            kind_=checked ? "memory" : "knowledge";
            refresh();
        });
        connect(results_,&QTreeWidget::currentItemChanged,this,[this]{showLocation();});
        connect(add,&QPushButton::clicked,this,[this]{change("new");});
        connect(amend,&QPushButton::clicked,this,[this]{change("amend");});
        connect(revoke,&QPushButton::clicked,this,[this]{change("revoke");});
        connect(ask_,&QPushButton::clicked,this,&View::ask);
    }

    Result<void> activate(Context &ctx) override
    {
        context_=&ctx;
        show();
        ask_->setEnabled(true);
        return std::monostate{};
    }

    void deactivate(StopReason) override
    {
        context_=nullptr;
        pending_.reset();
        ask_->setEnabled(false);
        close();
    }

private:
    QJsonObject command(const QString &binary,QStringList args,const QJsonObject &body={})
    {
        QProcess process;
        auto env=QProcessEnvironment::systemEnvironment();
        env.insert("MW_KNOWLEDGE_AUTHORITY",authority_);
        process.setProcessEnvironment(env);
        process.start(QCoreApplication::applicationDirPath()+"/"+binary,args);
        if (!process.waitForStarted(5000))
            return {};
        if (!body.isEmpty())
            process.write(QJsonDocument(body).toJson(QJsonDocument::Compact));
        else
            process.write("{}");
        process.closeWriteChannel();
        if (!process.waitForFinished(12000) || process.exitStatus()!=QProcess::NormalExit || process.exitCode())
            return {};
        return QJsonDocument::fromJson(process.readAllStandardOutput()).object();
    }

    QJsonObject local(const QString &method,const QJsonObject &body)
    {
        return command("mw_knowledge_space",{method,state_,authority_,scope_,kind_},body);
    }

    QJsonObject selected() const
    {
        const auto *row=results_->currentItem();
        return row ? QJsonDocument::fromJson(row->data(0,Qt::UserRole).toByteArray()).object() : QJsonObject{};
    }

    void refresh()
    {
        pending_.reset();
        quote_->clear();
        results_->clear();
        status_->clear();
        if (query_->text().trimmed().isEmpty())
            return;
        const auto found=local("find",{{"query",query_->text()}});
        if (found.isEmpty()) {
            status_->setText(u8"查询未完成。");
            return;
        }
        for (const auto item : found["matches"].toArray()) {
            const auto hit=item.toObject();
            const auto ref=hit["ref"].toObject();
            auto row=new QTreeWidgetItem(results_,{ref["id"].toString(),
                QString::number(ref["paragraph"].toInt()),hit["excerpt"].toString()});
            row->setData(0,Qt::UserRole,QJsonDocument(ref).toJson(QJsonDocument::Compact));
        }
        if (results_->topLevelItemCount())
            results_->setCurrentItem(results_->topLevelItem(0));
        else
            status_->setText(u8"没有匹配的在用来源。");
    }

    void showLocation()
    {
        const auto ref=selected();
        const auto result=ref.isEmpty() ? QJsonObject{} : local("locate",{{"ref",ref}});
        quote_->setPlainText(result["quote"].toString());
        if (!ref.isEmpty() && result.isEmpty())
            status_->setText(u8"来源已变更或不可用。请重新查找。");
    }

    void change(const QString &operation)
    {
        const auto ref=selected();
        auto id=ref["id"].toString(), revision=ref["revision"].toString();
        if (id.isEmpty() && operation!="new")
            return;
        QStringList args;
        if (operation=="revoke") {
            QMessageBox warning(QMessageBox::Question,u8"确认撤销",
                QString::fromUtf8(u8"撤销以下来源的查询和模型访问？\n")+id,
                QMessageBox::Yes | QMessageBox::No,this);
            warning.setTextFormat(Qt::PlainText);
            warning.setDefaultButton(QMessageBox::No);
            if (warning.exec()!=QMessageBox::Yes)
                return;
            args=QStringList{"revoke",state_,scope_,id,revision};
        } else {
            const auto pick=QFileDialog::getOpenFileName(this,u8"选择 UTF-8 资料",{},u8"文本 (*.txt *.md);;所有文件 (*)");
            if (pick.isEmpty())
                return;
            if (operation=="new") {
                id="s-"+QUuid::createUuid().toString(QUuid::Id128);
                revision="new";
            }
            args=QStringList{"put",state_,scope_,id,revision,pick};
        }
        const auto result=command(kind_=="memory" ? "mw_memory" : "mw_knowledge",args);
        refresh();
        status_->setText(result.isEmpty() ? u8"变更未确认。" : u8"已保存来源变更。");
    }

    void ask()
    {
        const auto ref=selected();
        if (!context_ || pending_ || ref.isEmpty() || question_->text().trimmed().isEmpty())
            return;
        const auto found=local("locate",{{"ref",ref}});
        if (found.isEmpty()) {
            refresh();
            return;
        }
        QMessageBox confirmation(QMessageBox::Question,u8"批准本机模型读取",
            QString::fromUtf8(u8"允许本机模型本次读取以下片段？\n\n")+found["quote"].toString(),
            QMessageBox::Yes | QMessageBox::No,this);
        confirmation.setTextFormat(Qt::PlainText);
        confirmation.setDefaultButton(QMessageBox::No);
        if (confirmation.exec()!=QMessageBox::Yes)
            return;
        QJsonObject request{{"ref",ref},{"question",question_->text()}};
        const auto permit=local("grant",request);
        if (!permit.contains("ticket")) {
            status_->setText(u8"读取许可未建立。请重新查找。");
            return;
        }
        request.insert("ticket",permit["ticket"]);
        auto body=JsonValue::parse(QJsonDocument(request).toJson(QJsonDocument::Compact));
        const auto *call=std::get_if<JsonValue>(&body);
        if (!call)
            return;
        auto started=context_->call(kind_=="memory" ? "memory" : "knowledge","ask",*call,[this,ref](Result<JsonValue> reply){
            pending_.reset();
            if (selected()!=ref)
                return;
            if (auto result=std::get_if<JsonValue>(&reply)) {
                status_->setText(u8"本机回答 · 来源位置见上方列表");
                quote_->setPlainText(fieldText(*result,"answer"));
            } else {
                showLocation();
                status_->setText(u8"本机回答未完成。请检查来源和本机模型。");
            }
        },30000);
        if (auto request=std::get_if<Request>(&started)) {
            pending_.emplace(std::move(*request));
            status_->setText(u8"等待本机模型…");
        } else {
            status_->setText(u8"本机模型入口暂不可用。");
        }
    }

    QString state_,authority_,scope_,kind_="knowledge";
    QLineEdit *query_=new QLineEdit, *question_=new QLineEdit;
    QTreeWidget *results_=new QTreeWidget;
    QPlainTextEdit *quote_=new QPlainTextEdit;
    QLabel *status_=new QLabel;
    QPushButton *ask_=new QPushButton(u8"批准并提问…");
    Context *context_=nullptr;
    std::optional<Request> pending_;
    QFileSystemWatcher watcher_;
    QTimer staleCheck_;
};
}
