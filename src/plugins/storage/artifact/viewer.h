#pragma once
#include <QApplication>
#include <QDir>
#include <QFileDialog>
#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QLabel>
#include <QMessageBox>
#include <QPlainTextEdit>
#include <QProcess>
#include <QPushButton>
#include <QSplitter>
#include <QTreeWidget>
#include <QVBoxLayout>

namespace {
class Viewer final : public QWidget {
    QString state,project;
    QLabel *status=new QLabel;
    QTreeWidget *rows=new QTreeWidget;
    QPlainTextEdit *before=new QPlainTextEdit, *after=new QPlainTextEdit;
    QPushButton *exportButton=new QPushButton(u8"批准导出…"), *locateButton=new QPushButton(u8"定位已导出文件…");
    int offset=0;

    QJsonObject call(const QString &method,const QStringList &args={})
    {
        QProcess backend;
        backend.start(QCoreApplication::applicationDirPath()+"/mw_storage_artifact",QStringList{method,state,project}+args);
        if (!backend.waitForFinished(15000) || backend.exitStatus()!=QProcess::NormalExit)
            return {{"error","UNAVAILABLE"}};
        if (backend.exitCode())
            return {{"error",QString::fromUtf8(backend.readAllStandardError()).trimmed()}};
        return QJsonDocument::fromJson(backend.readAllStandardOutput()).object();
    }

    QStringList reference() const
    {
        const auto item=rows->currentItem();
        return item ? QStringList{item->data(0,Qt::UserRole).toString(),item->data(1,Qt::UserRole).toString()}
                    : QStringList{};
    }

    void refresh()
    {
        rows->clear();
        const auto page=call("list",{QString::number(offset)});
        if (page.contains("error")) {
            status->setText(u8"无法打开产物目录。");
            return;
        }
        for (auto item : page["items"].toArray()) {
            const auto row=item.toObject();
            auto node=new QTreeWidgetItem(rows,{row["name"].toString(),QString::number(row["generation"].toInt()),
                row["status"].toString(),row["sha256"].toString()});
            node->setData(0,Qt::UserRole,row["artifactId"].toString());
            node->setData(1,Qt::UserRole,row["version"].toString());
        }
        auto next=findChild<QPushButton *>("next");
        next->setEnabled(page["more"].toBool());
        if (rows->topLevelItemCount())
            rows->setCurrentItem(rows->topLevelItem(0));
    }

    void preview()
    {
        const auto ref=reference();
        auto result=ref.isEmpty() ? QJsonObject{} : call("preview",ref);
        before->setPlainText(result["before"].toString());
        after->setPlainText(result["after"].toString());
        const auto summary=result["summary"].toObject();
        const auto state=summary["status"].toString();
        exportButton->setEnabled(state=="staged" || state=="conflict");
        locateButton->setEnabled(state=="missing" || state=="stale" || state=="needsRebind" || state=="published");
        status->setText(result["truncated"].toBool() ? QString::fromUtf8(u8"预览显示前 4096 字节。") : QString{});
    }

    void transfer(bool locate)
    {
        const auto ref=reference();
        if (ref.isEmpty())
            return;
        auto item=rows->currentItem();
        const auto path=locate ? QFileDialog::getOpenFileName(this,u8"定位已导出文件") :
            QFileDialog::getSaveFileName(this,u8"选择新文件位置",item->text(0),{},nullptr,QFileDialog::DontConfirmOverwrite | QFileDialog::DontUseNativeDialog);
        if (path.isEmpty())
            return;
        const QFileInfo file(path);
        const auto args=ref+QStringList{file.absolutePath(),file.fileName()};
        if (locate) {
            auto result=call("locate",args);
            refresh();
            if (result.contains("error")) status->setText(u8"无法核对该文件。");
            return;
        }
        const auto plan=call("plan",args);
        if (!plan.contains("proof")) {
            status->setText(u8"目标不可用。请选择一个新文件位置。");
            return;
        }
        QMessageBox question(QMessageBox::Question,u8"独立批准导出",
            QString::fromUtf8(u8"写入新文件\n")+path+"\nSHA-256  "+plan["sha256"].toString(),
            QMessageBox::Yes | QMessageBox::No,this);
        question.setTextFormat(Qt::PlainText);
        question.setDefaultButton(QMessageBox::No);
        if (question.exec()!=QMessageBox::Yes)
            return;
        const auto reply=call("approve",args+QStringList{plan["proof"].toString()});
        refresh();
        if (reply["status"]=="published")
            status->setText(u8"已导出。");
        else
            status->setText(QString::fromUtf8(u8"导出未确认  ")+reply["error"].toString());
    }
public:
    Viewer(const QString &dir,const QString &id) : state(dir),project(id)
    {
        setWindowTitle(u8"喵悟 · 项目产物");
        resize(960,580);
        auto layout=new QVBoxLayout(this);
        auto toolbar=new QHBoxLayout;
        auto first=new QPushButton(u8"首页");
        auto next=new QPushButton(u8"下一页");
        next->setObjectName("next");
        toolbar->addWidget(first);
        toolbar->addWidget(next);
        toolbar->addStretch();
        toolbar->addWidget(locateButton);
        toolbar->addWidget(exportButton);
        layout->addLayout(toolbar);
        exportButton->setObjectName("approveExport");
        rows->setHeaderLabels({u8"文件",u8"版本",u8"交付状态","SHA-256"});
        layout->addWidget(rows);
        auto split=new QSplitter;
        auto pane=[&](QPlainTextEdit *edit,const QString &label) {
            auto section=new QWidget;
            auto column=new QVBoxLayout(section);
            column->addWidget(new QLabel(label));
            edit->setReadOnly(true);
            column->addWidget(edit);
            split->addWidget(section);
        };
        pane(before,u8"上一版");
        pane(after,u8"本版");
        layout->addWidget(split,1);
        status->setTextFormat(Qt::PlainText);
        layout->addWidget(status);
        connect(first,&QPushButton::clicked,this,[this]{offset=0;refresh();});
        connect(next,&QPushButton::clicked,this,[this]{offset+=16;refresh();});
        connect(rows,&QTreeWidget::currentItemChanged,this,[this]{preview();});
        connect(exportButton,&QPushButton::clicked,this,[this]{transfer(false);});
        connect(locateButton,&QPushButton::clicked,this,[this]{transfer(true);});
        preview();
        refresh();
    }
};
}
