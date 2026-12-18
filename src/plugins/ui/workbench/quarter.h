#pragma once

#include <QJsonArray>
#include <QJsonObject>
#include <cmath>

namespace mw::workbench {
inline QString quarterQuestion(const QJsonObject &figures,const QString &returnsCell)
{
    const auto gross=figures["gross"].toDouble(-1), net=figures["net"].toDouble(-1);
    const auto returned=figures["returns"].toDouble(-1);
    const auto unit=figures["unit"].toString();
    const auto sources=figures["sources"].toArray();
    if (figures["selectionRequired"]!=true || figures.contains("basis") || sources.size()<3 ||
        gross<0 || net<0 || returned<0 || std::abs(gross-returned-net)>1e-10*qMax(1.0,gross) ||
        unit.isEmpty() || unit.size()>40 || unit.contains('\n') || unit.contains('\r'))
        return {};
    // The final three references are finance gross, returns and net, in that order.
    const auto ref=sources.at(sources.size()-2).toObject();
    const auto tab=ref["sheet"].toString();
    if (tab.isEmpty() || tab.size()>31 || returnsCell.isEmpty() || ref["cell"]!=returnsCell)
        return {};
    return QString::fromUtf8(u8"总额 %1%2，扣除退货 %3%2（%4!%5）后，净额 %6%2。\n本次报告采用总额还是净额？")
        .arg(QString::number(gross,'g',15),unit,QString::number(returned,'g',15),tab,
             returnsCell,QString::number(net,'g',15));
}
}
