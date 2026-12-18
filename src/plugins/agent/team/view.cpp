#include "view.h"

#include <QJsonArray>
#include <QPlainTextEdit>
#include <QTabWidget>
#include <QVBoxLayout>

namespace mw::team {
namespace {
QString label(const char *text) {return QString::fromUtf8(text);}

QString evidence(const QJsonObject &row)
{
    if (row["evidenceState"]=="stale")
        return label(u8"证据已失效");
    QStringList sources;
    for (const auto &item : row["refs"].toArray()) {
        const auto reference=item.toObject();
        sources.append(reference["resourceId"].toString()+"  "+reference["resourceRevision"].toString());
    }
    return sources.isEmpty() ? QString{} : label(u8"来源\n")+sources.join('\n');
}

QString rowText(const QJsonObject &row,const QString &heading)
{
    QStringList lines{heading,row["text"].toString(),evidence(row)};
    lines.removeAll(QString{});
    return lines.join('\n');
}

QString finding(const QString &key)
{
    if (key=="wrongMetric")
        return label(u8"口径错误");
    if (key=="staleTest")
        return label(u8"测试已过期");
    if (key=="verified")
        return label(u8"复核通过");
    return label(u8"分歧");
}
}

TeamView::TeamView()
{
    setWindowTitle(label(u8"协作问答"));
    resize(760,540);
    auto *layout=new QVBoxLayout(this);
    tabs_=new QTabWidget(this);
    layout->addWidget(tabs_);
    auto page=[&](const char *title,const char *name) {
        auto *text=new QPlainTextEdit(tabs_);
        text->setReadOnly(true);
        text->setObjectName(QString::fromLatin1(name));
        tabs_->addTab(text,label(title));
        return text;
    };
    answer_=page(u8"答复","teamAnswer");
    drafts_=page(u8"草稿","teamDrafts");
    reviews_=page(u8"复核与分歧","teamReviews");
    messages_=page(u8"消息","teamMessages");
}

void TeamView::render(const QJsonObject &conversation)
{
    const auto final=conversation["final"].toObject();
    auto result=rowText(final,final["author"].toString());
    QStringList drafts,reviews,messages;
    for (const auto &item : final["findings"].toArray()) {
        const auto note=item.toObject();
        result+="\n\n"+rowText(note,finding(note["finding"].toString())+"  "+note["draftId"].toString());
    }
    for (const auto &item : conversation["drafts"].toArray()) {
        const auto row=item.toObject();
        auto heading=row["draftId"].toString()+"  "+label(u8"版本 ")+QString::number(row["version"].toInt());
        if (row["status"]=="conflict")
            heading+="  "+label(u8"并发冲突");
        drafts.append(rowText(row,heading+"  "+row["author"].toString()));
    }
    for (const auto &item : conversation["reviews"].toArray()) {
        const auto row=item.toObject();
        const auto heading=finding(row["finding"].toString())+"  "+row["draftId"].toString()+
            "  "+label(u8"版本 ")+QString::number(row["version"].toInt());
        reviews.append(rowText(row,heading));
    }
    for (const auto &item : conversation["messages"].toArray()) {
        const auto row=item.toObject();
        messages.append(rowText(row,row["from"].toString()+" → "+row["to"].toString()));
    }
    if (conversation["phase"]=="paused" && final.isEmpty())
        result=label(u8"任务已暂停");
    const auto refresh=[](QPlainTextEdit *edit,const QString &value) {
        if (edit->toPlainText()!=value)
            edit->setPlainText(value);
    };
    refresh(answer_,result);
    refresh(drafts_,drafts.join("\n\n"));
    refresh(reviews_,reviews.join("\n\n"));
    refresh(messages_,messages.join("\n\n"));
}
}
