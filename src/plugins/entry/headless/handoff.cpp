#include "handoff.h"
#include <QDateTime>
#include <QUuid>

namespace mw::headless {

QJsonObject reviewable(const Mailbox &mailbox,const QString &id)
{
    bool valid=false;
    const auto current=mailbox.latest(id,valid);
    const auto request=mailbox.request(id);
    const auto lease=mailbox.readControl("resident.json");
    const auto now=QDateTime::currentMSecsSinceEpoch();
    if (!valid || !current || !request || (current->value("state")!="waitingInput" && current->value("state")!="needsReview") ||
        lease["state"]!="ready" || lease["approval"]!=true || lease["expires"].toString().toLongLong()<=now ||
        current->value("workspace")!=lease["workspace"] || (request->value("action")!="export" &&
        request->value("target").toObject().value("operation")!="export"))
        return {};
    auto target=request->value("target").toObject();
    target.remove("operation");
    if (target.size()!=4 || target["projectId"]!=lease["workspace"] || !target["resourceId"].isString() ||
        !target["revision"].isString() || !target["binding"].isString())
        return {};
    return {{"workspace",current->value("workspace")},{"taskId",current->value("taskId")},
            {"revision",current->value("revision")},{"resourceId",target["resourceId"]},{"resourceRevision",target["revision"]},
            {"generation",lease["generation"]}};
}

QString authorize(Mailbox &mailbox,const QString &target,int revision)
{
    const auto review=reviewable(mailbox,target);
    if (review.isEmpty() || review["revision"].toInt()!=revision)
        return {};
    const auto id="req-"+QUuid::createUuid().toString(QUuid::Id128);
    const auto end=QString::number(QDateTime::currentMSecsSinceEpoch()+20000);
    const QJsonObject ticket{{"format",1},{"resumeId",id},{"source",target},{"revision",revision},
                             {"generation",review["generation"]},{"taskId",review["taskId"]},
                             {"workspace",review["workspace"]},{"expires",end}};
    if (!mailbox.writeControl(id+".approval.json",ticket))
        return {};
    const QJsonObject submission{{"format",1},{"requestId",id},{"workspace",review["workspace"]},
                                 {"action","resume"},{"expectedRevision",QString::number(revision)},
                                 {"target",QJsonObject{{"requestId",target}}}};
    return mailbox.enqueue(submission) ? id : QString{};
}

}
