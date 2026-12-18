#include "document.h"
#include <QRegularExpression>
#include <QSet>
#include <QXmlStreamWriter>
#include <functional>
#include <optional>

namespace mw::office::document {
using namespace core;
namespace {
const QString word="http://schemas.openxmlformats.org/wordprocessingml/2006/main";
const QString rel="http://schemas.openxmlformats.org/officeDocument/2006/relationships";
const QString relNs="http://schemas.openxmlformats.org/package/2006/relationships";
const Error invalid{ErrorCode::Invalid,"DOCX contains invalid or unsupported content"};
const QRegularExpression bookmark(R"(\A[A-Za-z][A-Za-z0-9_]{0,39}\z)");

QString attr(const QXmlStreamReader &reader,const QString &name)
{
    return reader.attributes().value(word,name).toString();
}

std::optional<Block> paragraph(QXmlStreamReader &reader,QStringList &warnings)
{
    Block block;
    while (!reader.atEnd()) {
        reader.readNext();
        if (reader.isEndElement() && reader.name()=="p")
            return block;
        if (!reader.isStartElement())
            continue;
        if (reader.name()=="pStyle") {
            block.style=attr(reader,"val");
            if (block.style=="Title" || block.style.startsWith("Heading"))
                block.kind=Block::Kind::Heading;
            else if (block.style!="Normal")
                warnings.append("Paragraph style "+block.style);
        } else if (reader.name()=="t") {
            block.text+=reader.readElementText();
            if (block.text.size()>16384)
                return {};
        } else if (reader.name()=="tab") {
            block.text+='\t';
        } else if (reader.name()=="br") {
            block.text+='\n';
        } else if (reader.name()=="bookmarkStart") {
            if (block.anchor.isEmpty())
                block.anchor=attr(reader,"name");
        } else if (reader.name()=="hyperlink") {
            block.link=attr(reader,"anchor");
            if (block.link.isEmpty())
                warnings.append("Hyperlink style");
        } else if (reader.name()=="instrText" || reader.name()=="fldSimple" || reader.name()=="altChunk" ||
                   reader.name()=="object" || reader.name()=="embeddedObject") {
            return {};
        } else if (reader.name()=="drawing" || reader.name()=="pict" || reader.name()=="del" ||
                   reader.name()=="ins") {
            warnings.append("Unsupported paragraph object "+reader.name().toString());
            reader.skipCurrentElement();
        }
    }
    return {};
}

std::optional<Block> table(QXmlStreamReader &reader,QStringList &warnings)
{
    Block block;
    block.kind=Block::Kind::Table;
    while (reader.readNextStartElement()) {
        if (reader.name()!="tr") {
            reader.skipCurrentElement();
            continue;
        }
        if (block.rows.size()>=100)
            return {};
        QStringList row;
        while (reader.readNextStartElement()) {
            if (reader.name()!="tc") {
                reader.skipCurrentElement();
                continue;
            }
            if (row.size()>=16)
                return {};
            QStringList paragraphs;
            while (reader.readNextStartElement()) {
                if (reader.name()=="p") {
                    const auto item=paragraph(reader,warnings);
                    if (!item)
                        return {};
                    paragraphs.append(item->text);
                } else {
                    if (reader.name()=="tbl")
                        warnings.append("Nested table");
                    reader.skipCurrentElement();
                }
            }
            row.append(paragraphs.join('\n'));
        }
        if (row.isEmpty())
            return {};
        block.rows.append(row);
    }
    return block.rows.isEmpty() ? std::nullopt : std::optional<Block>(block);
}

QByteArray xml(const std::function<void(QXmlStreamWriter &)> &build)
{
    QByteArray bytes;
    QXmlStreamWriter writer(&bytes);
    writer.writeStartDocument();
    build(writer);
    writer.writeEndDocument();
    return bytes;
}

void relationship(QXmlStreamWriter &writer,const QString &type,const QString &target)
{
    writer.writeStartElement("Relationships");
    writer.writeDefaultNamespace(relNs);
    writer.writeEmptyElement("Relationship");
    writer.writeAttribute("Id","rId1");
    writer.writeAttribute("Type",rel+"/"+type);
    writer.writeAttribute("Target",target);
    writer.writeEndElement();
}

void run(QXmlStreamWriter &writer,const QString &text)
{
    writer.writeStartElement("w:r");
    QString fragment;
    auto flush=[&]{
        if (fragment.isEmpty()) return;
        writer.writeStartElement("w:t");
        writer.writeAttribute("xml:space","preserve");
        writer.writeCharacters(fragment);
        writer.writeEndElement();
        fragment.clear();
    };
    for (const auto character : text) {
        if (character=='\n' || character=='\t') {
            flush();
            writer.writeEmptyElement(character=='\n' ? "w:br" : "w:tab");
        } else {
            fragment+=character;
        }
    }
    flush();
    writer.writeEndElement();
}

void writeParagraph(QXmlStreamWriter &writer,const Block &entry,int bookmarkId)
{
    writer.writeStartElement("w:p");
    if (entry.kind==Block::Kind::Heading) {
        writer.writeStartElement("w:pPr");
        writer.writeEmptyElement("w:pStyle");
        writer.writeAttribute("w:val",entry.style=="Title" ? "Title" : "Heading1");
        writer.writeEndElement();
    }
    if (!entry.anchor.isEmpty()) {
        writer.writeEmptyElement("w:bookmarkStart");
        writer.writeAttribute("w:id",QString::number(bookmarkId));
        writer.writeAttribute("w:name",entry.anchor);
    }
    if (!entry.link.isEmpty()) {
        writer.writeStartElement("w:hyperlink");
        writer.writeAttribute("w:anchor",entry.link);
    }
    run(writer,entry.text);
    if (!entry.link.isEmpty())
        writer.writeEndElement();
    if (!entry.anchor.isEmpty()) {
        writer.writeEmptyElement("w:bookmarkEnd");
        writer.writeAttribute("w:id",QString::number(bookmarkId));
    }
    writer.writeEndElement();
}

void writeTable(QXmlStreamWriter &writer,const QVector<QStringList> &rows)
{
    writer.writeStartElement("w:tbl");
    writer.writeStartElement("w:tblPr");
    writer.writeEmptyElement("w:tblW");
    writer.writeAttribute("w:w","0");
    writer.writeAttribute("w:type","auto");
    writer.writeStartElement("w:tblBorders");
    for (QString edge : {"top","left","bottom","right","insideH","insideV"}) {
        writer.writeEmptyElement("w:"+edge);
        writer.writeAttribute("w:val","single");
        writer.writeAttribute("w:sz","4");
        writer.writeAttribute("w:color","BBC7D3");
    }
    writer.writeEndElement();
    writer.writeEndElement();
    writer.writeStartElement("w:tblGrid");
    for (int column=0;column<rows.front().size();++column) {
        writer.writeEmptyElement("w:gridCol");
        writer.writeAttribute("w:w",QString::number(9000/rows.front().size()));
    }
    writer.writeEndElement();
    for (const auto &row : rows) {
        writer.writeStartElement("w:tr");
        for (const auto &cell : row) {
            writer.writeStartElement("w:tc");
            writeParagraph(writer,{Block::Kind::Paragraph,cell,{},{},{},{}},0);
            writer.writeEndElement();
        }
        writer.writeEndElement();
    }
    writer.writeEndElement();
}
}

Result<Document> readDocx(const QByteArray &raw)
{
    const auto bundle=unpack(raw);
    const auto *parts=std::get_if<Parts>(&bundle);
    if (!parts || !safeOfficeParts(*parts) || !parts->contains("word/document.xml"))
        return invalid;
    for (const auto &part : parts->keys())
        if (part.startsWith("word/embeddings/",Qt::CaseInsensitive))
            return invalid;
    QXmlStreamReader reader(parts->value("word/document.xml"));
    if (!reader.readNextStartElement() || reader.name()!="document" || reader.namespaceUri()!=word ||
        !reader.readNextStartElement() || reader.name()!="body")
        return invalid;
    Document document;
    while (reader.readNextStartElement()) {
        if (document.blocks.size()>=300)
            return invalid;
        if (reader.name()=="p" || reader.name()=="tbl") {
            const auto parsed=reader.name()=="p" ? paragraph(reader,document.warnings) : table(reader,document.warnings);
            if (!parsed)
                return invalid;
            document.blocks.append(*parsed);
        } else if (reader.name()=="altChunk") {
            return invalid;
        } else {
            if (reader.name()!="sectPr")
                document.warnings.append("Unsupported document element "+reader.name().toString());
            reader.skipCurrentElement();
        }
    }
    if (reader.hasError() || document.blocks.isEmpty())
        return invalid;
    document.warnings.removeDuplicates();
    return document;
}

Result<QByteArray> writeDocx(const Document &document)
{
    if (document.blocks.isEmpty() || document.blocks.size()>300)
        return invalid;
    QSet<QString> names;
    for (const auto &block : document.blocks) {
        if (block.text.size()>16384 || block.text.contains(QChar::Null))
            return invalid;
        if (!block.anchor.isEmpty()) {
            if (!bookmark.match(block.anchor).hasMatch() || names.contains(block.anchor))
                return invalid;
            names.insert(block.anchor);
        }
        if (block.kind==Block::Kind::Table) {
            if (block.rows.isEmpty() || block.rows.size()>100 || block.rows.front().isEmpty() ||
                block.rows.front().size()>16)
                return invalid;
            for (const auto &row : block.rows)
                if (row.size()!=block.rows.front().size())
                    return invalid;
        }
    }
    for (const auto &block : document.blocks)
        if (!block.link.isEmpty() && !names.contains(block.link))
            return invalid;
    Parts parts;
    parts["[Content_Types].xml"]=xml([](QXmlStreamWriter &writer){
        writer.writeStartElement("Types");
        writer.writeDefaultNamespace("http://schemas.openxmlformats.org/package/2006/content-types");
        for (const auto &pair : {qMakePair(QString("rels"),QString("application/vnd.openxmlformats-package.relationships+xml")),
                                qMakePair(QString("xml"),QString("application/xml"))}) {
            writer.writeEmptyElement("Default");
            writer.writeAttribute("Extension",pair.first);
            writer.writeAttribute("ContentType",pair.second);
        }
        writer.writeEmptyElement("Override");
        writer.writeAttribute("PartName","/word/document.xml");
        writer.writeAttribute("ContentType","application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml");
        writer.writeEmptyElement("Override");
        writer.writeAttribute("PartName","/word/styles.xml");
        writer.writeAttribute("ContentType","application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml");
        writer.writeEndElement();
    });
    parts["_rels/.rels"]=xml([](QXmlStreamWriter &writer){relationship(writer,"officeDocument","word/document.xml");});
    parts["word/_rels/document.xml.rels"]=xml([](QXmlStreamWriter &writer){relationship(writer,"styles","styles.xml");});
    parts["word/styles.xml"]=xml([](QXmlStreamWriter &writer){
        writer.writeStartElement("w:styles");
        writer.writeNamespace(word,"w");
        for (const QString name : {"Normal","Title","Heading1"}) {
            writer.writeStartElement("w:style");
            writer.writeAttribute("w:type","paragraph");
            writer.writeAttribute("w:styleId",name);
            writer.writeEmptyElement("w:name");
            writer.writeAttribute("w:val",name);
            writer.writeStartElement("w:rPr");
            if (name!="Normal") {
                writer.writeEmptyElement("w:b");
                writer.writeEmptyElement("w:color");
                writer.writeAttribute("w:val","183343");
            }
            writer.writeEmptyElement("w:sz");
            writer.writeAttribute("w:val",name=="Title" ? "40" : name=="Heading1" ? "30" : "22");
            writer.writeEndElement();
            writer.writeEndElement();
        }
        writer.writeEndElement();
    });
    parts["word/document.xml"]=xml([&](QXmlStreamWriter &writer){
        writer.writeStartElement("w:document");
        writer.writeNamespace(word,"w");
        writer.writeStartElement("w:body");
        int seq=1;
        for (const auto &entry : document.blocks) {
            if (entry.kind==Block::Kind::Table)
                writeTable(writer,entry.rows);
            else
                writeParagraph(writer,entry,seq++);
        }
        writer.writeStartElement("w:sectPr");
        writer.writeEmptyElement("w:pgSz");
        writer.writeAttribute("w:w","11906");
        writer.writeAttribute("w:h","16838");
        writer.writeEndElement();
        writer.writeEndElement();
        writer.writeEndElement();
    });
    if (!safeXml(parts.value("word/document.xml")))
        return invalid;
    return pack(parts);
}

QJsonObject location(const Document &doc,int sequence,int row,int column)
{
    if (sequence<1 || sequence>doc.blocks.size())
        return {};
    const auto &item=doc.blocks.at(sequence-1);
    if (item.kind==Block::Kind::Table) {
        if (row<1 || row>item.rows.size() || column<1 || column>item.rows.at(row-1).size())
            return {};
        return {{"block",sequence},{"kind","table"},{"row",row},{"column",column},{"text",item.rows.at(row-1).at(column-1)}};
    }
    if (row || column)
        return {};
    return {{"block",sequence},{"kind",item.kind==Block::Kind::Heading ? "heading" : "paragraph"},
        {"text",item.text},{"style",item.style},{"anchor",item.anchor},{"link",item.link}};
}

QStringList changes(const Document &before,const Document &after)
{
    QStringList differences;
    for (int i=0;i<qMax(before.blocks.size(),after.blocks.size());++i) {
        if (i>=before.blocks.size() || i>=after.blocks.size()) {
            differences.append(QString::number(i+1));
            continue;
        }
        const auto &a=before.blocks[i],&b=after.blocks[i];
        if (a.kind!=b.kind || a.text!=b.text || a.style!=b.style || a.rows!=b.rows ||
            a.anchor!=b.anchor || a.link!=b.link)
            differences.append(QString::number(i+1));
    }
    return differences;
}
}
