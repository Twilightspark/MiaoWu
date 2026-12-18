#include "slides.h"
#include <QDir>
#include <QFontDatabase>
#include <QFontMetricsF>
#include <QJsonArray>
#include <QRegularExpression>
#include <QSet>
#include <QXmlStreamWriter>
#include <algorithm>
#include <functional>
#include <optional>

namespace mw::office::slides {
using namespace core;
namespace {
const QString p="http://schemas.openxmlformats.org/presentationml/2006/main";
const QString a="http://schemas.openxmlformats.org/drawingml/2006/main";
const QString r="http://schemas.openxmlformats.org/officeDocument/2006/relationships";
const QString rel="http://schemas.openxmlformats.org/package/2006/relationships";
const Error invalid{ErrorCode::Invalid,"Invalid or unsupported PPTX"};
const QRegularExpression color(R"(\A[0-9A-Fa-f]{6}\z)");

QByteArray xml(const std::function<void(QXmlStreamWriter &)> &body)
{
    QByteArray output;
    QXmlStreamWriter writer(&output);
    writer.writeStartDocument();
    body(writer);
    writer.writeEndDocument();
    return output;
}

void relationship(QXmlStreamWriter &writer,const QString &id,const QString &type,const QString &target)
{
    writer.writeEmptyElement("Relationship");
    writer.writeAttribute("Id",id);
    writer.writeAttribute("Type",r+"/"+type);
    writer.writeAttribute("Target",target);
}

QMap<QString,QString> links(const Parts &parts)
{
    QMap<QString,QString> entries;
    QXmlStreamReader xml(parts.value("ppt/_rels/presentation.xml.rels"));
    while (!xml.atEnd()) {
        xml.readNext();
        if (!xml.isStartElement() || xml.name()!="Relationship")
            continue;
        const auto attr=xml.attributes();
        if (attr.value("Type")!=r+"/slide")
            continue;
        const auto id=attr.value("Id").toString();
        auto target=attr.value("Target").toString();
        target=target.startsWith('/') ? target.mid(1) : "ppt/"+target;
        if (id.isEmpty() || entries.contains(id) || entries.values().contains(target) ||
            !target.startsWith("ppt/slides/") || target!=QDir::cleanPath(target) || !parts.contains(target))
            return {};
        entries.insert(id,target);
    }
    return entries;
}

std::optional<Box> readBox(QXmlStreamReader &xml,QStringList &warnings)
{
    Box box;
    box.font="Arial";
    box.color="182F3D";
    int x=-1,y=-1,w=0,h=0;
    QStringList paragraphs;
    QString line;
    bool paragraph=false;
    while (!xml.atEnd()) {
        xml.readNext();
        if (xml.isEndElement() && xml.name()=="sp") {
            if (box.name.isEmpty() || x<0 || y<0 || w<1 || h<1 || w>20000000 || h>20000000 ||
                x>20000000 || y>20000000 || box.size<500 || box.size>10000 || !color.match(box.color).hasMatch())
                return {};
            box.area={x,y,w,h};
            box.text=paragraphs.join('\n');
            return box;
        }
        if (xml.isEndElement() && xml.name()=="p" && xml.namespaceUri()==a && paragraph) {
            paragraphs.append(line);
            line.clear();
            paragraph=false;
        }
        if (!xml.isStartElement())
            continue;
        const auto name=xml.name();
        const auto attr=xml.attributes();
        if (name=="cNvPr") {
            box.name=attr.value("name").toString();
        } else if (name=="off" && xml.namespaceUri()==a) {
            x=attr.value("x").toInt();
            y=attr.value("y").toInt();
        } else if (name=="ext" && xml.namespaceUri()==a) {
            w=attr.value("cx").toInt();
            h=attr.value("cy").toInt();
        } else if (name=="p" && xml.namespaceUri()==a) {
            paragraph=true;
        } else if (name=="t" && xml.namespaceUri()==a && paragraph) {
            line+=xml.readElementText();
            if (line.size()>4096 || paragraphs.size()>96)
                return {};
        } else if (name=="br" && paragraph) {
            paragraphs.append(line);
            line.clear();
        } else if (name=="rPr" && attr.hasAttribute("sz")) {
            const auto size=attr.value("sz").toInt();
            if (!paragraphs.isEmpty() && box.size!=size)
                warnings.append("Mixed text sizes in "+box.name);
            box.size=size;
        } else if (name=="ea" && attr.hasAttribute("typeface")) {
            box.font=attr.value("typeface").toString();
        } else if (name=="srgbClr") {
            box.color=attr.value("val").toString();
        } else if (name=="hlinkClick" || name=="oleObj") {
            warnings.append("Unsupported text action "+box.name);
            xml.skipCurrentElement();
        }
    }
    return {};
}

std::optional<Slide> readPage(const QByteArray &bytes,QStringList &warnings)
{
    QXmlStreamReader xml(bytes);
    if (!xml.readNextStartElement() || xml.name()!="sld" || xml.namespaceUri()!=p)
        return {};
    Slide slide;
    QSet<QString> names;
    while (!xml.atEnd()) {
        xml.readNext();
        if (!xml.isStartElement())
            continue;
        const auto tag=xml.name();
        if (tag=="sp") {
            auto box=readBox(xml,warnings);
            if (!box || names.contains(box->name) || slide.size()>=40)
                return {};
            names.insert(box->name);
            slide.append(*box);
        } else if (tag=="pic" || tag=="graphicFrame" || tag=="grpSp" || tag=="cxnSp") {
            warnings.append("Unsupported slide object "+tag.toString());
            xml.skipCurrentElement();
        }
    }
    if (xml.hasError())
        return {};
    return slide;
}

void rootNamespaces(QXmlStreamWriter &writer)
{
    writer.writeNamespace(p,"p");
    writer.writeNamespace(a,"a");
    writer.writeNamespace(r,"r");
}

void shapeTree(QXmlStreamWriter &writer)
{
    writer.writeStartElement("p:spTree");
    writer.writeStartElement("p:nvGrpSpPr");
    writer.writeEmptyElement("p:cNvPr");
    writer.writeAttribute("id","1");
    writer.writeAttribute("name","");
    writer.writeEmptyElement("p:cNvGrpSpPr");
    writer.writeEmptyElement("p:nvPr");
    writer.writeEndElement();
    writer.writeEmptyElement("p:grpSpPr");
}

void shape(QXmlStreamWriter &writer,const Box &box,int id)
{
    writer.writeStartElement("p:sp");
    writer.writeStartElement("p:nvSpPr");
    writer.writeEmptyElement("p:cNvPr");
    writer.writeAttribute("id",QString::number(id));
    writer.writeAttribute("name",box.name);
    writer.writeEmptyElement("p:cNvSpPr");
    writer.writeAttribute("txBox","1");
    writer.writeEmptyElement("p:nvPr");
    writer.writeEndElement();

    writer.writeStartElement("p:spPr");
    writer.writeStartElement("a:xfrm");
    writer.writeEmptyElement("a:off");
    writer.writeAttribute("x",QString::number(box.area.x()));
    writer.writeAttribute("y",QString::number(box.area.y()));
    writer.writeEmptyElement("a:ext");
    writer.writeAttribute("cx",QString::number(box.area.width()));
    writer.writeAttribute("cy",QString::number(box.area.height()));
    writer.writeEndElement();
    writer.writeStartElement("a:prstGeom");
    writer.writeAttribute("prst","rect");
    writer.writeEmptyElement("a:avLst");
    writer.writeEndElement();
    writer.writeEmptyElement("a:noFill");
    writer.writeEndElement();

    writer.writeStartElement("p:txBody");
    writer.writeEmptyElement("a:bodyPr");
    for (const QString edge : {"lIns","rIns","tIns","bIns"}) writer.writeAttribute(edge,"0");
    writer.writeAttribute("wrap","none");
    writer.writeEmptyElement("a:lstStyle");
    for (const auto &line : box.text.split('\n')) {
        writer.writeStartElement("a:p");
        writer.writeStartElement("a:r");
        writer.writeStartElement("a:rPr");
        writer.writeAttribute("lang","zh-CN");
        writer.writeAttribute("sz",QString::number(box.size));
        writer.writeStartElement("a:solidFill");
        writer.writeEmptyElement("a:srgbClr");
        writer.writeAttribute("val",box.color);
        writer.writeEndElement();
        writer.writeEmptyElement("a:latin");
        writer.writeAttribute("typeface","Arial");
        writer.writeEmptyElement("a:ea");
        writer.writeAttribute("typeface",box.font);
        writer.writeEndElement();
        writer.writeTextElement("a:t",line);
        writer.writeEndElement();
        writer.writeEndElement();
    }
    writer.writeEndElement();
    writer.writeEndElement();
}
}

Deck quarterTemplate()
{
    Deck deck;
    for (int page=0;page<3;++page)
        deck.pages.append(Slide{
            {"title","TITLE","Microsoft YaHei","183343",{600000,530000,10800000,850000},3400},
            {"content","CONTENTS","Microsoft YaHei","226675",{650000,1590000,10600000,3730000},2200},
            {"footer","SOURCE","Microsoft YaHei","304A5C",{650000,5720000,10600000,600000},1250}});
    return deck;
}

Result<Deck> readPptx(const QByteArray &bytes)
{
    const auto unpacked=unpack(bytes);
    const auto parts=std::get_if<Parts>(&unpacked);
    if (!parts || !safeOfficeParts(*parts))
        return invalid;
    const auto relations=links(*parts);
    QXmlStreamReader xml(parts->value("ppt/presentation.xml"));
    if (relations.isEmpty() || !xml.readNextStartElement() || xml.name()!="presentation" ||
        xml.namespaceUri()!=p)
        return invalid;
    Deck deck;
    QSet<QString> ids;
    while (!xml.atEnd()) {
        xml.readNext();
        if (!xml.isStartElement())
            continue;
        if (xml.name()=="sldSz") {
            const auto attr=xml.attributes();
            deck.size={attr.value("cx").toInt(),attr.value("cy").toInt()};
        } else if (xml.name()=="sldId") {
            const auto id=xml.attributes().value(r,"id").toString();
            const auto filename=relations.value(id);
            if (filename.isEmpty() || ids.contains(id) || deck.pages.size()>=24)
                return invalid;
            ids.insert(id);
            auto page=readPage(parts->value(filename),deck.warnings);
            if (!page)
                return invalid;
            deck.pages.append(*page);
        }
    }
    if (xml.hasError() || deck.pages.isEmpty() || deck.size.width()<1 || deck.size.height()<1 ||
        deck.size.width()>20000000 || deck.size.height()>20000000)
        return invalid;
    deck.warnings.removeDuplicates();
    return deck;
}

Result<QByteArray> writePptx(const Deck &deck)
{
    if (deck.pages.isEmpty() || deck.pages.size()>24 || !deck.size.isValid() ||
        deck.size.width()>20000000 || deck.size.height()>20000000)
        return invalid;
    auto parts=themeParts();
    for (int index=0;index<deck.pages.size();++index) {
        const auto &page=deck.pages.at(index);
        QSet<QString> names;
        for (const auto &box : page) {
            if (box.name.isEmpty() || names.contains(box.name) || box.text.size()>8192 || !box.area.isValid() ||
                !QRect(QPoint{},deck.size).contains(box.area) || box.size<500 || box.size>10000 ||
                !color.match(box.color).hasMatch() || box.font.isEmpty())
                return invalid;
            names.insert(box.name);
        }
        const auto seq=QString::number(index+1);
        const auto payload=xml([&](QXmlStreamWriter &writer){
            writer.writeStartElement("p:sld");
            rootNamespaces(writer);
            writer.writeStartElement("p:cSld");
            shapeTree(writer);
            int id=2;
            for (const auto &box : page) shape(writer,box,id++);
            writer.writeEndElement();
            writer.writeEndElement();
            writer.writeStartElement("p:clrMapOvr");
            writer.writeEmptyElement("a:masterClrMapping");
            writer.writeEndElement();
            writer.writeEndElement();
        });
        if (!safeXml(payload))
            return invalid;
        parts["ppt/slides/slide"+seq+".xml"]=payload;
        parts["ppt/slides/_rels/slide"+seq+".xml.rels"]=xml([](QXmlStreamWriter &writer){
            writer.writeStartElement("Relationships");
            writer.writeDefaultNamespace(rel);
            relationship(writer,"rId1","slideLayout","../slideLayouts/slideLayout1.xml");
            writer.writeEndElement();
        });
    }
    parts["ppt/presentation.xml"]=xml([&](QXmlStreamWriter &writer){
        writer.writeStartElement("p:presentation");
        rootNamespaces(writer);
        writer.writeStartElement("p:sldMasterIdLst");
        writer.writeEmptyElement("p:sldMasterId");
        writer.writeAttribute("id","2147483648");
        writer.writeAttribute("r:id","rId1");
        writer.writeEndElement();
        writer.writeStartElement("p:sldIdLst");
        for (int i=0;i<deck.pages.size();++i) {
            writer.writeEmptyElement("p:sldId");
            writer.writeAttribute("id",QString::number(256+i));
            writer.writeAttribute("r:id","rId"+QString::number(i+2));
        }
        writer.writeEndElement();
        writer.writeEmptyElement("p:sldSz");
        writer.writeAttribute("cx",QString::number(deck.size.width()));
        writer.writeAttribute("cy",QString::number(deck.size.height()));
        writer.writeEmptyElement("p:notesSz");
        writer.writeAttribute("cx","6858000");
        writer.writeAttribute("cy","9144000");
        writer.writeEndElement();
    });
    parts["ppt/_rels/presentation.xml.rels"]=xml([&](QXmlStreamWriter &writer){
        writer.writeStartElement("Relationships");
        writer.writeDefaultNamespace(rel);
        relationship(writer,"rId1","slideMaster","slideMasters/slideMaster1.xml");
        for (int i=0;i<deck.pages.size();++i)
            relationship(writer,"rId"+QString::number(i+2),"slide","slides/slide"+QString::number(i+1)+".xml");
        writer.writeEndElement();
    });
    parts["_rels/.rels"]=xml([](QXmlStreamWriter &writer){
        writer.writeStartElement("Relationships");
        writer.writeDefaultNamespace(rel);
        relationship(writer,"rId1","officeDocument","ppt/presentation.xml");
        writer.writeEndElement();
    });
    parts["[Content_Types].xml"]=xml([&](QXmlStreamWriter &writer){
        writer.writeStartElement("Types");
        writer.writeDefaultNamespace("http://schemas.openxmlformats.org/package/2006/content-types");
        writer.writeEmptyElement("Default");
        writer.writeAttribute("Extension","rels");
        writer.writeAttribute("ContentType","application/vnd.openxmlformats-package.relationships+xml");
        writer.writeEmptyElement("Default");
        writer.writeAttribute("Extension","xml");
        writer.writeAttribute("ContentType","application/xml");
        for (const auto &part : parts.keys()) {
            QString type;
            if (part=="ppt/presentation.xml") type="presentationml.presentation.main";
            else if (part.startsWith("ppt/slides/slide")) type="presentationml.slide";
            else if (part.startsWith("ppt/slideMasters/slideMaster")) type="presentationml.slideMaster";
            else if (part.startsWith("ppt/slideLayouts/slideLayout")) type="presentationml.slideLayout";
            else if (part.startsWith("ppt/theme/")) type="theme";
            if (type.isEmpty())
                continue;
            writer.writeEmptyElement("Override");
            writer.writeAttribute("PartName","/"+part);
            writer.writeAttribute("ContentType","application/vnd.openxmlformats-officedocument."+type+"+xml");
        }
        writer.writeEndElement();
    });
    return pack(parts);
}

QJsonObject diagnostics(const Deck &deck)
{
    const auto available=QFontDatabase().families();
    QSet<QString> missing;
    QJsonArray overflow, pages;
    constexpr double emuPerPixel=9525.0;
    for (int i=0;i<deck.pages.size();++i) {
        QJsonArray page;
        for (const auto &box : deck.pages.at(i)) {
            if (!available.contains(box.font,Qt::CaseInsensitive))
                missing.insert(box.font);
            QFont font(box.font);
            font.setPixelSize(qMax(1,qRound(box.size*96.0/7200.0)));
            QFontMetricsF measure(font);
            const auto lines=box.text.split('\n');
            const auto fitsWidth=std::all_of(lines.begin(),lines.end(),[&](const QString &line){
                return measure.horizontalAdvance(line)*emuPerPixel<=box.area.width();
            });
            if (!QRect(QPoint{},deck.size).contains(box.area) || !fitsWidth ||
                measure.lineSpacing()*lines.size()*emuPerPixel>box.area.height()) {
                overflow.append(QJsonObject{{"page",i+1},{"name",box.name}});
            }
            page.append(QJsonObject{{"name",box.name},{"text",box.text},{"font",box.font},{"size",box.size},
                {"x",box.area.x()},{"y",box.area.y()},{"width",box.area.width()},{"height",box.area.height()}});
        }
        pages.append(page);
    }
    QStringList fonts=missing.values();
    fonts.sort();
    return {{"width",deck.size.width()},{"height",deck.size.height()},{"pages",pages},
        {"missingFonts",QJsonArray::fromStringList(fonts)},{"overflow",overflow},
        {"warnings",QJsonArray::fromStringList(deck.warnings)}};
}
}
