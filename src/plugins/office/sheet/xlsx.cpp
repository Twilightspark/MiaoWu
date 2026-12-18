#include "book.h"
#include <QDir>
#include <QDateTime>
#include <QRegularExpression>
#include <QSet>
#include <QXmlStreamWriter>
#include <cmath>
#include <functional>

namespace mw::office::sheet {
using namespace core;
namespace {
const Error invalid{ErrorCode::Invalid,"Workbook contains invalid or unsupported data"};
const QString sheetNs="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
const QString officeRel="http://schemas.openxmlformats.org/officeDocument/2006/relationships";
const QString packageRel="http://schemas.openxmlformats.org/package/2006/relationships";
const QString typesNs="http://schemas.openxmlformats.org/package/2006/content-types";
const QString sheetContent="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml";
const QString bookContent="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml";

QByteArray xml(const std::function<void(QXmlStreamWriter &)> &body)
{
    QByteArray output;
    QXmlStreamWriter writer(&output);
    writer.writeStartDocument();
    body(writer);
    writer.writeEndDocument();
    return output;
}

bool tabStart(QXmlStreamReader &reader,const QString &name)
{
    return reader.readNextStartElement() && reader.name()==name && reader.namespaceUri()==sheetNs;
}

QString partPath(QString from)
{
    if (from.startsWith("/xl/"))
        from=from.mid(1);
    else if (!from.startsWith('/'))
        from="xl/"+from;
    if (!from.startsWith("xl/worksheets/") || QDir::cleanPath(from)!=from || from.contains('\\') ||
        !from.endsWith(".xml"))
        return {};
    return from;
}

QMap<QString,QString> sheetLinks(const QByteArray &bytes)
{
    QMap<QString,QString> links;
    QXmlStreamReader xml(bytes);
    while (!xml.atEnd()) {
        xml.readNext();
        if (!xml.isStartElement() || xml.name()!="Relationship")
            continue;
        const auto attrs=xml.attributes();
        if (attrs.value("Type")!=officeRel+"/worksheet")
            continue;
        const auto id=attrs.value("Id").toString(), target=partPath(attrs.value("Target").toString());
        if (id.isEmpty() || target.isEmpty() || links.contains(id) || links.values().contains(target))
            return {};
        links.insert(id,target);
    }
    return links;
}

std::optional<QStringList> sharedText(const QByteArray &bytes)
{
    QStringList entries;
    if (bytes.isEmpty())
        return entries;
    QXmlStreamReader xml(bytes);
    if (!tabStart(xml,"sst"))
        return {};
    while (xml.readNextStartElement()) {
        if (xml.name()!="si" || entries.size()>=10000)
            return {};
        QString value;
        while (!xml.atEnd()) {
            xml.readNext();
            if (xml.isEndElement() && xml.name()=="si")
                break;
            if (xml.isStartElement() && xml.name()=="rPh") {
                xml.skipCurrentElement();
            } else if (xml.isStartElement() && xml.name()=="t") {
                value+=xml.readElementText();
                if (value.size()>32767)
                    return {};
            }
        }
        entries.append(value);
    }
    return xml.hasError() ? std::nullopt : std::optional<QStringList>(entries);
}

QSet<int> dateStyles(const QByteArray &bytes)
{
    QXmlStreamReader reader(bytes);
    QSet<int> dateFormats{14,15,16,17,18,19,20,21,22,45,46,47};
    QSet<int> styles;
    static const QRegularExpression literals("\"[^\"]*\"|\\\\.");
    int index=0;
    bool cellFormats=false;
    while (!reader.atEnd()) {
        reader.readNext();
        if (reader.isEndElement() && reader.name()=="cellXfs")
            cellFormats=false;
        if (!reader.isStartElement())
            continue;
        if (reader.name()=="numFmt") {
            const auto attrs=reader.attributes();
            auto format=attrs.value("formatCode").toString().toLower().remove(literals);
            if (format.contains('y') || format.contains('d') ||
                (format.contains('h') && format.contains('s')))
                dateFormats.insert(attrs.value("numFmtId").toInt());
        } else if (reader.name()=="cellXfs") {
            cellFormats=true;
        } else if (cellFormats && reader.name()=="xf") {
            if (dateFormats.contains(reader.attributes().value("numFmtId").toInt()))
                styles.insert(index);
            ++index;
        }
    }
    return styles;
}

QString serialDate(double serial,bool mac)
{
    if (!std::isfinite(serial) || serial<0 || serial>2958465)
        return {};
    const auto day=qint64(std::floor(serial));
    if (!mac && day==60)
        return "1900-02-29";
    const auto date=(mac ? QDate(1904,1,1) : QDate(1899,12,31)).addDays(day-(!mac && day>60 ? 1 : 0));
    const auto time=QTime(0,0).addMSecs(qRound((serial-day)*86399999));
    return serial==double(day) ? date.toString(Qt::ISODate) : date.toString(Qt::ISODate)+"T"+time.toString(Qt::ISODateWithMs);
}

std::optional<Table> readTab(const QByteArray &bytes,const QStringList &shared,
                             const QSet<int> &dates,bool mac)
{
    QXmlStreamReader xml(bytes);
    if (!tabStart(xml,"worksheet"))
        return {};
    Table cells;
    bool inData=false;
    while (!xml.atEnd()) {
        xml.readNext();
        if (xml.isEndElement() && xml.name()=="sheetData")
            inData=false;
        if (!xml.isStartElement())
            continue;
        if (xml.name()=="sheetData") {
            inData=true;
            continue;
        }
        if (!inData || xml.name()!="c")
            continue;
        const auto attrs=xml.attributes();
        const auto where=address(attrs.value("r").toString());
        const auto type=attrs.value("t").toString();
        const auto isDate=dates.contains(attrs.value("s").toInt());
        if (!where || cells.contains(*where) || cells.size()>=10000)
            return {};
        QString value,formula,inlineText;
        bool hasFormula=false, hasValue=false;
        while (!xml.atEnd()) {
            xml.readNext();
            if (xml.isEndElement() && xml.name()=="c")
                break;
            if (!xml.isStartElement())
                continue;
            if (xml.name()=="f") {
                if (hasFormula)
                    return {};
                hasFormula=true;
                formula=xml.readElementText().left(512);
            } else if (xml.name()=="v") {
                if (hasValue)
                    return {};
                hasValue=true;
                value=xml.readElementText();
            } else if (xml.name()=="t" && type=="inlineStr") {
                inlineText+=xml.readElementText();
                if (inlineText.size()>32767)
                    return {};
            }
        }

        if (value.size()>32767)
            return {};
        bool parsed=false;
        const auto number=value.toDouble(&parsed);
        const auto numeric=parsed && std::isfinite(number);
        Cell cell;
        if (hasFormula) {
            cell={Kind::Formula,{},formula,numeric && (type.isEmpty() || type=="n")
                ? std::optional<double>(number) : std::nullopt};
        } else if (type=="inlineStr") {
            cell={Kind::Text,inlineText,{},{}};
        } else if (type=="s") {
            bool ok=false;
            const auto index=value.toInt(&ok);
            if (!ok || index<0 || index>=shared.size())
                return {};
            cell={Kind::Text,shared[index],{},{}};
        } else if (type=="str") {
            cell={Kind::Text,value,{},{}};
        } else if (type=="b" && (value=="0" || value=="1")) {
            cell={Kind::Boolean,value=="1" ? "true" : "false",{},{}};
        } else if (type=="e") {
            cell={Kind::Error,value,{},{}};
        } else if (type=="d" && (QDate::fromString(value,Qt::ISODate).isValid() ||
                                  QDateTime::fromString(value,Qt::ISODate).isValid())) {
            cell={Kind::Date,value,{},{}};
        } else if (type.isEmpty() || type=="n") {
            if (!hasValue)
                continue;
            if (!numeric)
                return {};
            if (isDate) {
                const auto date=serialDate(number,mac);
                if (date.isEmpty())
                    return {};
                cell={Kind::Date,date,{},{}};
            } else {
                cell={Kind::Number,{}, {},number};
            }
        } else {
            return {};
        }
        cells.insert(*where,cell);
    }
    return xml.hasError() ? std::nullopt : std::optional<Table>(cells);
}

void relation(QXmlStreamWriter &writer,const QString &id,const QString &type,const QString &target)
{
    writer.writeEmptyElement("Relationship");
    writer.writeAttribute("Id",id);
    writer.writeAttribute("Type",officeRel+"/"+type);
    writer.writeAttribute("Target",target);
}

QByteArray writeTab(const Table &table)
{
    return xml([&](QXmlStreamWriter &writer){
        writer.writeStartElement("worksheet");
        writer.writeDefaultNamespace(sheetNs);
        writer.writeStartElement("sheetData");
        int row=-1;
        for (auto it=table.constBegin();it!=table.constEnd();++it) {
            if (row!=it.key().first) {
                if (row>0) writer.writeEndElement();
                row=it.key().first;
                writer.writeStartElement("row");
                writer.writeAttribute("r",QString::number(row));
            }
            const auto &cell=it.value();
            writer.writeStartElement("c");
            writer.writeAttribute("r",label(it.key()));
            if (cell.kind==Kind::Text) {
                writer.writeAttribute("t","inlineStr");
                writer.writeStartElement("is");
                writer.writeStartElement("t");
                writer.writeAttribute("xml:space","preserve");
                writer.writeCharacters(cell.text);
                writer.writeEndElement();
                writer.writeEndElement();
            } else if (cell.kind==Kind::Formula) {
                writer.writeTextElement("f",QString(cell.formula.startsWith('=') ? cell.formula.mid(1) : cell.formula));
                if (auto known=calculate(table,it.key()))
                    writer.writeTextElement("v",QString::number(*known,'g',17));
            } else if (cell.kind==Kind::Number) {
                writer.writeTextElement("v",QString::number(cell.number.value_or(0),'g',17));
            } else {
                writer.writeAttribute("t",cell.kind==Kind::Boolean ? "b" : cell.kind==Kind::Error ? "e" : "d");
                writer.writeTextElement("v",cell.kind!=Kind::Boolean ? cell.text : cell.text=="true" ? "1" : "0");
            }
            writer.writeEndElement();
        }
        if (row>0) writer.writeEndElement();
        writer.writeEndElement();
        writer.writeEndElement();
    });
}
}

Result<Workbook> readXlsx(const QByteArray &bytes)
{
    auto archive=unpack(bytes);
    const auto parts=std::get_if<Parts>(&archive);
    if (!parts || !safeOfficeParts(*parts))
        return invalid;
    const auto links=sheetLinks(parts->value("xl/_rels/workbook.xml.rels"));
    const auto text=sharedText(parts->value("xl/sharedStrings.xml"));
    QXmlStreamReader root(parts->value("xl/workbook.xml"));
    if (links.isEmpty() || !text || !tabStart(root,"workbook"))
        return invalid;
    const auto styles=dateStyles(parts->value("xl/styles.xml"));
    QSet<QString> tabs;
    Workbook book;
    bool mac=false;
    while (!root.atEnd()) {
        root.readNext();
        if (!root.isStartElement())
            continue;
        if (root.name()=="workbookPr") {
            const auto option=root.attributes().value("date1904");
            mac=option=="1" || option=="true";
        }
        if (root.name()!="sheet")
            continue;
        const auto attrs=root.attributes();
        const auto name=attrs.value("name").toString();
        const auto link=links.value(attrs.value(officeRel,"id").toString());
        if (book.size()>=16 || !validTab(name) || tabs.contains(name.toCaseFolded()) || !parts->contains(link))
            return invalid;
        auto cells=readTab(parts->value(link),*text,styles,mac);
        if (!cells)
            return invalid;
        book.insert(name,*cells);
        tabs.insert(name.toCaseFolded());
    }
    return !root.hasError() && !book.isEmpty() ? Result<Workbook>(book) : invalid;
}

Result<QByteArray> writeXlsx(const Workbook &book)
{
    if (book.isEmpty() || book.size()>16)
        return invalid;
    Parts parts;
    QSet<QString> names;
    int seq=0;
    for (auto it=book.constBegin();it!=book.constEnd();++it) {
        if (!validTab(it.key()) || names.contains(it.key().toCaseFolded()) || it->size()>10000)
            return invalid;
        for (auto cell=it->constBegin();cell!=it->constEnd();++cell) {
            if (!address(label(cell.key())) || cell->text.size()>32767 ||
                (cell->kind==Kind::Number && (!cell->number || !std::isfinite(*cell->number))) ||
                (cell->kind==Kind::Formula && !calculate(it.value(),cell.key())))
                return invalid;
        }
        names.insert(it.key().toCaseFolded());
        const auto bytes=writeTab(it.value());
        if (!safeXml(bytes))
            return invalid;
        parts.insert("xl/worksheets/sheet"+QString::number(++seq)+".xml",bytes);
    }
    parts.insert("[Content_Types].xml",xml([&](QXmlStreamWriter &writer){
        writer.writeStartElement("Types");
        writer.writeDefaultNamespace(typesNs);
        for (auto extension : {qMakePair(QString("rels"),QString("application/vnd.openxmlformats-package.relationships+xml")),
                              qMakePair(QString("xml"),QString("application/xml"))}) {
            writer.writeEmptyElement("Default");
            writer.writeAttribute("Extension",extension.first);
            writer.writeAttribute("ContentType",extension.second);
        }
        writer.writeEmptyElement("Override");
        writer.writeAttribute("PartName","/xl/workbook.xml");
        writer.writeAttribute("ContentType",bookContent);
        for (const auto &part : parts.keys()) {
            writer.writeEmptyElement("Override");
            writer.writeAttribute("PartName","/"+part);
            writer.writeAttribute("ContentType",sheetContent);
        }
        writer.writeEndElement();
    }));
    parts.insert("_rels/.rels",xml([](QXmlStreamWriter &writer){
        writer.writeStartElement("Relationships");
        writer.writeDefaultNamespace(packageRel);
        relation(writer,"rId1","officeDocument","xl/workbook.xml");
        writer.writeEndElement();
    }));
    parts.insert("xl/_rels/workbook.xml.rels",xml([&](QXmlStreamWriter &writer){
        writer.writeStartElement("Relationships");
        writer.writeDefaultNamespace(packageRel);
        for (int id=1;id<=seq;++id)
            relation(writer,"rId"+QString::number(id),"worksheet","worksheets/sheet"+QString::number(id)+".xml");
        writer.writeEndElement();
    }));
    parts.insert("xl/workbook.xml",xml([&](QXmlStreamWriter &writer){
        writer.writeStartElement("workbook");
        writer.writeDefaultNamespace(sheetNs);
        writer.writeNamespace(officeRel,"r");
        writer.writeStartElement("sheets");
        int id=0;
        for (const auto &name : book.keys()) {
            writer.writeEmptyElement("sheet");
            writer.writeAttribute("name",name);
            writer.writeAttribute("sheetId",QString::number(++id));
            writer.writeAttribute(officeRel,"id","rId"+QString::number(id));
        }
        writer.writeEndElement();
        writer.writeEndElement();
    }));
    return pack(parts);
}
}
