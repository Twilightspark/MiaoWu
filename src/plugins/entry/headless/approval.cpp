#include "handoff.h"
#include <QApplication>
#include <QDialog>
#include <QLabel>
#include <QPushButton>
#include <QVBoxLayout>

int main(int argc,char **argv)
{
    QApplication app(argc,argv);
    const auto args=app.arguments();
    if (args.size()!=3 || !mw::headless::requestId(args[2]))
        return 2;
    mw::headless::Mailbox mailbox(args[1]);
    const auto review=mw::headless::reviewable(mailbox,args[2]);
    if (review.isEmpty())
        return 3;
    QDialog dialog;
    dialog.setWindowTitle(QObject::tr("Review pending local export"));
    auto *layout=new QVBoxLayout(&dialog);
    auto *details=new QLabel(QObject::tr("Approve a local JSON export of resource metadata?\nProject %1\nTask %2\nResource %3")
        .arg(review["workspace"].toString(),review["taskId"].toString(),review["resourceId"].toString()),&dialog);
    details->setTextFormat(Qt::PlainText);
    auto *approve=new QPushButton(QObject::tr("Approve local export"),&dialog);
    auto *cancel=new QPushButton(QObject::tr("Cancel"),&dialog);
    auto *result=new QLabel(&dialog);
    result->setTextFormat(Qt::PlainText);
    layout->addWidget(details);
    layout->addWidget(approve);
    layout->addWidget(cancel);
    layout->addWidget(result);
    QObject::connect(approve,&QPushButton::clicked,&dialog,[&]{
        const auto id=mw::headless::authorize(mailbox,args[2],review["revision"].toInt());
        approve->setEnabled(false);
        result->setText(id.isEmpty() ? QObject::tr("The request changed. Reopen review.") : QObject::tr("Submitted. Receipt %1").arg(id));
    });
    QObject::connect(cancel,&QPushButton::clicked,&dialog,&QDialog::reject);
    dialog.resize(590,210);
    dialog.exec();
    return 0;
}
