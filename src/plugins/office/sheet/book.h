#pragma once

#include "plugins/office/package.h"
#include <QDate>
#include <QJsonObject>
#include <optional>

namespace mw::office::sheet {
enum class Kind { Text, Number, Date, Boolean, Error, Formula };
using Address = QPair<int,int>;

struct Cell {
    Kind kind = Kind::Text;
    QString text;
    QString formula;
    std::optional<double> number;
};

using Table = QMap<Address,Cell>;
using Workbook = QMap<QString,Table>;

bool validTab(const QString &name);
std::optional<Address> address(const QString &ref);
QString label(Address address);
core::Result<Workbook> readCsv(QByteArray bytes);
core::Result<Workbook> readXlsx(const QByteArray &bytes);
core::Result<QByteArray> writeXlsx(const Workbook &workbook);
std::optional<double> calculate(const Table &sheet,Address where);
QJsonObject describe(const Table &sheet,Address where);
QJsonObject diff(const Table &previous,const Table &current);
}
