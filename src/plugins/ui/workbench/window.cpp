#include "window.h"

#include <QFileDialog>
#include <QHBoxLayout>
#include <QJsonObject>
#include <QLabel>
#include <QLineEdit>
#include <QListWidget>
#include <QPushButton>
#include <QSplitter>
#include <QSignalBlocker>
#include <QVBoxLayout>

namespace mw::workbench {
namespace {
QString label(const char *text) { return QString::fromUtf8(text); }
constexpr int keyRole=Qt::UserRole, targetRole=Qt::UserRole+1;
}

Window::Window(Navigate navigate,Pick chooseDirectory,Pick chooseRow,Pick command,Pick findKnowledge)
{
    setWindowTitle(label(u8"喵悟工作台"));
    resize(820,550);
    auto *layout=new QVBoxLayout(this);
    auto *toolbar=new QHBoxLayout;
    auto *browse=new QPushButton(label(u8"选择项目文件夹"),this);
    toolbar->addWidget(browse);
    search_=new QLineEdit(this);
    search_->setPlaceholderText(label(u8"搜索可用动作"));
    search_->setAccessibleName(label(u8"搜索可用动作"));
    toolbar->addWidget(search_,1);
    auto *openCommand=new QPushButton(label(u8"打开所选动作"),this);
    openCommand->hide();
    toolbar->addWidget(openCommand);
    layout->addLayout(toolbar);
    commands_=new QListWidget(this);
    commands_->hide();
    commands_->setMaximumHeight(130);
    layout->addWidget(commands_);
    auto *split=new QSplitter(this);
    navigation_=new QListWidget(split);
    navigation_->setAccessibleName(label(u8"工作台页面"));
    auto *main=new QWidget(split);
    auto *mainLayout=new QVBoxLayout(main);
    title_=new QLabel(main);
    title_->setWordWrap(true);
    mainLayout->addWidget(title_);
    auto *knowledgeControls=new QHBoxLayout;
    knowledge_=new QLineEdit(main);
    knowledge_->setPlaceholderText(label(u8"输入要查找的知识"));
    knowledge_->setAccessibleName(label(u8"输入要查找的知识"));
    findKnowledge_=new QPushButton(label(u8"查找知识"),main);
    openKnowledge_=new QPushButton(label(u8"查看所选来源"),main);
    askKnowledge_=new QPushButton(label(u8"询问本机模型"),main);
    openKnowledge_->setEnabled(false);
    knowledgeControls->addWidget(knowledge_,1);
    knowledgeControls->addWidget(findKnowledge_);
    knowledgeControls->addWidget(openKnowledge_);
    knowledgeControls->addWidget(askKnowledge_);
    mainLayout->addLayout(knowledgeControls);
    knowledgeSearch(false);
    connect(findKnowledge_,&QPushButton::clicked,this,[this,findKnowledge]{findKnowledge(knowledge_->text());});
    connect(knowledge_,&QLineEdit::returnPressed,this,[this,findKnowledge]{findKnowledge(knowledge_->text());});
    items_=new QListWidget(main);
    items_->setAccessibleName(label(u8"当前页面条目"));
    items_->setWordWrap(true);
    mainLayout->addWidget(items_,1);
    split->setStretchFactor(1,3);
    layout->addWidget(split,1);
    status_=new QLabel(this);
    status_->setWordWrap(true);
    layout->addWidget(status_);
    connect(browse,&QPushButton::clicked,this,[this,chooseDirectory] {
        const auto path=QFileDialog::getExistingDirectory(this,label(u8"选择已登记项目"));
        if (!path.isEmpty())
            chooseDirectory(path);
    });
    connect(navigation_,&QListWidget::currentItemChanged,this,[navigate](QListWidgetItem *item) {
        if (item)
            navigate(item->data(targetRole).toString(),item->data(keyRole).toString());
    });
    connect(items_,&QListWidget::itemActivated,this,[chooseRow](QListWidgetItem *item) {
        if (item && !item->data(keyRole).toString().isEmpty())
            chooseRow(item->data(keyRole).toString());
    });
    connect(items_,&QListWidget::currentItemChanged,this,[this](QListWidgetItem *item) {
        openKnowledge_->setEnabled(item && !item->data(keyRole).toString().isEmpty());
    });
    connect(openKnowledge_,&QPushButton::clicked,this,[this,chooseRow] {
        if (const auto *item=items_->currentItem())
            chooseRow(item->data(keyRole).toString());
    });
    connect(askKnowledge_,&QPushButton::clicked,this,[chooseRow]{chooseRow(QStringLiteral("ask-knowledge"));});
    connect(commands_,&QListWidget::itemActivated,this,[command](QListWidgetItem *item) {
        if (item && !item->data(keyRole).toString().isEmpty())
            command(item->data(keyRole).toString());
    });
    connect(openCommand,&QPushButton::clicked,this,[this,command] {
        const auto item=commands_->currentItem();
        if (item && !item->isHidden())
            command(item->data(keyRole).toString());
    });
    connect(search_,&QLineEdit::textChanged,this,[this,openCommand](const QString &value) {
        const auto term=value.trimmed();
        QListWidgetItem *first=nullptr;
        for (int row=0;row<commands_->count();++row) {
            auto *item=commands_->item(row);
            const auto matches=!term.isEmpty() && item->text().contains(term,Qt::CaseInsensitive);
            item->setHidden(!matches);
            if (matches && !first)
                first=item;
        }
        commands_->setCurrentItem(first);
        commands_->setVisible(first!=nullptr);
        openCommand->setVisible(first!=nullptr);
    });
    connect(search_,&QLineEdit::returnPressed,this,[this] {
        if (commands_->currentItem())
            commands_->setFocus();
    });
}

void Window::pages(const QJsonArray &pages)
{
    const auto previous=navigation_->currentItem() ? navigation_->currentItem()->data(keyRole).toString() : QString{};
    QSignalBlocker blocker(navigation_);
    navigation_->clear();
    QListWidgetItem *selected=nullptr;
    for (const auto &item : pages) {
        const auto row=item.toObject();
        auto title=row["title"].toString();
        if (!row["package"].toString().isEmpty())
            title+="  ·  "+row["package"].toString();
        auto *entry=new QListWidgetItem(title,navigation_);
        entry->setData(keyRole,row["key"].toString());
        entry->setData(targetRole,row["target"].toString());
        if (row["key"]==previous)
            selected=entry;
    }
    if (selected)
        navigation_->setCurrentItem(selected);
}

void Window::commands(const QJsonArray &actions)
{
    search_->clear();
    commands_->clear();
    for (const auto &item : actions) {
        const auto row=item.toObject();
        auto *entry=new QListWidgetItem(row["title"].toString()+"  ·  "+row["package"].toString(),commands_);
        entry->setData(keyRole,row["key"].toString());
        entry->setHidden(true);
    }
    commands_->hide();
}

void Window::content(const QString &title,const QJsonArray &rows)
{
    title_->setTextFormat(Qt::PlainText);
    title_->setText(title);
    items_->clear();
    for (const auto &item : rows) {
        const auto row=item.toObject();
        auto *entry=new QListWidgetItem(row["label"].toString(),items_);
        entry->setData(keyRole,row["key"].toString());
        entry->setToolTip(row["detail"].toString().toHtmlEscaped());
    }
}

void Window::knowledgeSearch(bool enabled)
{
    knowledge_->setVisible(enabled);
    findKnowledge_->setVisible(enabled);
    openKnowledge_->setVisible(enabled);
    knowledgeQuestion(false);
    if (!enabled)
        knowledge_->clear();
}

void Window::knowledgeQuestion(bool enabled)
{
    askKnowledge_->setVisible(enabled);
    openKnowledge_->setVisible(!enabled && !knowledge_->isHidden());
}

void Window::status(const QString &message)
{
    status_->setTextFormat(Qt::PlainText);
    status_->setText(message);
}
}
