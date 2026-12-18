#pragma once
#include <QApplication>
#include <QDir>
#include <QFileDialog>
#include <QHeaderView>
#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QLabel>
#include <QMessageBox>
#include <QProcess>
#include <QPushButton>
#include <QTreeWidget>
#include <QVBoxLayout>

namespace {
class Files : public QWidget {
    QString state, project, binding, root;
    QTreeWidget *tree = new QTreeWidget;
    QLabel *status = new QLabel;
    QPushButton *choose = new QPushButton(u8"选择文件…");
    QPushButton *revoke = new QPushButton(u8"撤销读取");
    QJsonObject run(const QString &method,const QStringList &extra={})
    {
        QProcess process;
        process.start(QCoreApplication::applicationDirPath()+"/mw_storage_resource",
                      QStringList{method,state,project}+extra);
        if (!process.waitForFinished(15000) || process.exitStatus()!=QProcess::NormalExit || process.exitCode()!=0)
            return {};
        return QJsonDocument::fromJson(process.readAllStandardOutput()).object();
    }
    void refresh()
    {
        tree->clear();
        const auto result=run("tree");
        binding=result["binding"].toString();
        root=result["root"].toString();
        choose->setEnabled(!binding.isEmpty());
        revoke->setEnabled(false);
        status->setText(binding.isEmpty() ? QString::fromUtf8(u8"项目不可用，请检查绑定后刷新。") : root+"  ·  "+project);
        for (auto value : result["items"].toArray()) {
            const auto row=value.toObject();
            auto parts=row["relative"].toString().split('/');
            auto name=parts.takeLast();
            auto parent=tree->invisibleRootItem();
            for (const auto &part : parts) {
                QTreeWidgetItem *folder=nullptr;
                for (int i=0;i<parent->childCount();++i)
                    if (parent->child(i)->text(0)==part && !parent->child(i)->data(0,Qt::UserRole).isValid())
                        folder=parent->child(i);
                parent=folder ? folder : new QTreeWidgetItem(parent,QStringList{part});
            }
            auto item=new QTreeWidgetItem(parent,{name,QString::number(row["bytes"].toInt()),row["resourceId"].toString()});
            item->setData(0,Qt::UserRole,row["resourceId"].toString());
            item->setToolTip(0,"SHA-256  "+row["sha256"].toString());
        }
        tree->expandAll();
    }
    void change(const QString &method,const QStringList &arguments)
    {
        const auto result=run(method,QStringList{binding}+arguments);
        refresh();
        if (result.isEmpty())
            status->setText(u8"操作未确认。请检查项目绑定、文件类型和大小后刷新。");
    }
public:
    Files(QString dir,QString id) : state(dir),project(id)
    {
        setWindowTitle(u8"喵悟 · 项目文件");
        resize(800,460);
        auto layout=new QVBoxLayout(this);
        status->setTextFormat(Qt::PlainText);
        status->setWordWrap(true);
        layout->addWidget(status);
        layout->addWidget(new QLabel(u8"仅列出已授权的文件快照。文件变化后请重新选择。上限 8 MiB。"));
        tree->setHeaderLabels({u8"项目文件",u8"字节",u8"资源编号"});
        tree->header()->resizeSection(0,280);
        layout->addWidget(tree);
        auto bar=new QHBoxLayout;
        auto reload=new QPushButton(u8"刷新");
        bar->addWidget(choose);
        bar->addWidget(revoke);
        bar->addStretch();
        bar->addWidget(reload);
        layout->addLayout(bar);
        connect(reload,&QPushButton::clicked,this,&Files::refresh);
        connect(tree,&QTreeWidget::currentItemChanged,this,[this](QTreeWidgetItem *item) {
            revoke->setEnabled(item && item->data(0,Qt::UserRole).isValid());
        });
        connect(revoke,&QPushButton::clicked,this,[this] {
            if (auto item=tree->currentItem())
                change("revoke",{item->data(0,Qt::UserRole).toString()});
        });
        connect(choose,&QPushButton::clicked,this,[this] {
            const auto path=QFileDialog::getOpenFileName(this,u8"选择项目根内的文件",root,{},nullptr,
                QFileDialog::DontResolveSymlinks | QFileDialog::DontUseNativeDialog);
            if (path.isEmpty())
                return;
            const auto relative=QDir(root).relativeFilePath(path);
            if (relative.startsWith("../") || QDir::isAbsolutePath(relative)) {
                status->setText(u8"只能选择当前项目内的文件。");
                return;
            }
            const auto preview=run("prepare",{binding,relative});
            if (preview.isEmpty()) {
                status->setText(u8"文件不可用。请选择项目内不超过 8 MiB 的普通文件。");
                return;
            }
            QMessageBox prompt(QMessageBox::Question,u8"确认只读授权",
                QString::fromUtf8(u8"允许本项目的受信读取方读取以下文件，直到撤销或版本变化？\n")+path+"\nSHA-256  "+preview["sha256"].toString(),
                QMessageBox::Yes | QMessageBox::No,this);
            prompt.setTextFormat(Qt::PlainText);
            prompt.setDefaultButton(QMessageBox::No);
            if (prompt.exec()==QMessageBox::Yes)
                change("choose",{relative,preview["proof"].toString()});
        });
        refresh();
    }
};
}
