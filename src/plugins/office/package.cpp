#include "package.h"
#include <QDir>
#include <QSet>
#include <QtEndian>
#include <optional>
#include <zlib.h>

namespace mw::office {
using namespace core;
namespace {
const Error invalid{ErrorCode::Invalid,"Invalid, unsupported or oversized Office package"};
constexpr int limit=16*1024*1024;
constexpr int entryLimit=128;
constexpr quint32 endMarker=0x06054b50, centralMarker=0x02014b50, localMarker=0x04034b50;

quint16 word(const QByteArray &raw,int at) {return qFromLittleEndian<quint16>(raw.constData()+at);}
quint32 dword(const QByteArray &raw,int at) {return qFromLittleEndian<quint32>(raw.constData()+at);}
void append16(QByteArray &raw,quint16 value)
{
    const auto le=qToLittleEndian(value);
    raw.append(reinterpret_cast<const char *>(&le),sizeof(le));
}
void append32(QByteArray &raw,quint32 value)
{
    const auto le=qToLittleEndian(value);
    raw.append(reinterpret_cast<const char *>(&le),sizeof(le));
}
quint32 crc(const QByteArray &bytes)
{
    return quint32(crc32(0,reinterpret_cast<const Bytef *>(bytes.constData()),uInt(bytes.size())));
}

bool nameAllowed(const QString &name)
{
    if (name.isEmpty() || name.size()>200 || name.startsWith('/') || name.contains('\\') ||
        name.contains(':') || name.contains(QChar(0)) || name!=QDir::cleanPath(name))
        return false;
    for (const auto &part : name.split('/'))
        if (part.isEmpty() || part=="." || part==".." || part.endsWith('.') || part.endsWith(' '))
            return false;
    return true;
}

std::optional<QByteArray> inflateEntry(const QByteArray &compressed,int size)
{
    z_stream stream{};
    if (inflateInit2(&stream,-MAX_WBITS)!=Z_OK)
        return {};
    QByteArray bytes(qMax(size,1),Qt::Uninitialized);
    stream.next_in=reinterpret_cast<Bytef *>(const_cast<char *>(compressed.constData()));
    stream.avail_in=uInt(compressed.size());
    stream.next_out=reinterpret_cast<Bytef *>(bytes.data());
    stream.avail_out=uInt(bytes.size());
    const auto result=inflate(&stream,Z_FINISH);
    inflateEnd(&stream);
    if (result!=Z_STREAM_END || stream.total_in!=uLong(compressed.size()) || stream.total_out!=uLong(size))
        return {};
    bytes.resize(size);
    return bytes;
}
}

Result<Parts> unpack(const QByteArray &raw)
{
    if (raw.size()<22 || raw.size()>limit)
        return invalid;
    int eocd=raw.size()-22;
    const int earliest=qMax(0,eocd-65535);
    for (;eocd>=earliest;--eocd)
        if (dword(raw,eocd)==endMarker && eocd+22+word(raw,eocd+20)==raw.size())
            break;
    if (eocd<earliest || word(raw,eocd+4) || word(raw,eocd+6))
        return invalid;
    const auto count=word(raw,eocd+10);
    const quint64 size=dword(raw,eocd+12), start=dword(raw,eocd+16);
    if (count==0 || count>entryLimit || word(raw,eocd+8)!=count || start+size!=quint64(eocd))
        return invalid;
    Parts parts;
    QSet<QString> names;
    QVector<QPair<quint64,quint64>> spans;
    int cursor=int(start), uncompressed=0;
    for (int i=0;i<count;++i) {
        if (cursor>eocd-46 || dword(raw,cursor)!=centralMarker || word(raw,cursor+34))
            return invalid;
        const auto flags=word(raw,cursor+8), method=word(raw,cursor+10), nameSize=word(raw,cursor+28);
        const auto checksum=dword(raw,cursor+16), compressed=dword(raw,cursor+20), expanded=dword(raw,cursor+24);
        const auto mode=dword(raw,cursor+38)>>16;
        const quint64 local=dword(raw,cursor+42);
        const auto next=cursor+46+nameSize+word(raw,cursor+30)+word(raw,cursor+32);
        if ((flags & ~quint16(0x080e)) || (method!=0 && method!=8) || next>eocd ||
            (mode & 0170000)==0120000 || expanded>quint32(limit-uncompressed) ||
            local+30>start || dword(raw,int(local))!=localMarker ||
            word(raw,int(local)+6)!=flags || word(raw,int(local)+8)!=method || word(raw,int(local)+26)!=nameSize)
            return invalid;
        const auto nameRaw=raw.mid(cursor+46,nameSize);
        const auto name=QString::fromUtf8(nameRaw);
        const auto folded=name.toCaseFolded();
        const auto payload=local+30+nameSize+word(raw,int(local)+28);
        if (payload+compressed>start || !nameAllowed(name) || names.contains(folded) ||
            name.toUtf8()!=nameRaw || raw.mid(int(local)+30,nameSize)!=nameRaw)
            return invalid;
        for (auto span : spans)
            if (local<span.second && span.first<payload+compressed)
                return invalid;
        spans.append({local,payload+compressed});
        const auto block=raw.mid(int(payload),int(compressed));
        const auto bytes=method==0 ? std::optional<QByteArray>(block) : inflateEntry(block,int(expanded));
        if (!bytes || quint32(bytes->size())!=expanded || crc(*bytes)!=checksum)
            return invalid;
        parts.insert(name,*bytes);
        names.insert(folded);
        cursor=next;
        uncompressed+=int(expanded);
    }
    return cursor==eocd ? Result<Parts>(parts) : invalid;
}

Result<QByteArray> pack(const Parts &parts)
{
    if (parts.isEmpty() || parts.size()>entryLimit)
        return invalid;
    constexpr quint16 utf8=0x0800;
    QByteArray out, directory;
    QSet<QString> names;
    for (auto it=parts.constBegin();it!=parts.constEnd();++it) {
        const auto name=it.key().toUtf8();
        const auto &bytes=it.value();
        if (!nameAllowed(it.key()) || names.contains(it.key().toCaseFolded()) ||
            out.size()+directory.size()+bytes.size()+2*name.size()+98>limit)
            return invalid;
        names.insert(it.key().toCaseFolded());
        const auto offset=quint32(out.size()), checksum=crc(bytes), size=quint32(bytes.size());
        append32(out,localMarker);
        append16(out,20);
        append16(out,utf8);
        append16(out,0);
        append32(out,0x00210000);
        append32(out,checksum);
        append32(out,size);
        append32(out,size);
        append16(out,quint16(name.size()));
        append16(out,0);
        out+=name;
        out+=bytes;

        append32(directory,centralMarker);
        append16(directory,20);
        append16(directory,20);
        append16(directory,utf8);
        append16(directory,0);
        append32(directory,0x00210000);
        append32(directory,checksum);
        append32(directory,size);
        append32(directory,size);
        append16(directory,quint16(name.size()));
        append16(directory,0);
        append16(directory,0);
        append16(directory,0);
        append16(directory,0);
        append32(directory,0);
        append32(directory,offset);
        directory+=name;
    }
    const auto offset=quint32(out.size());
    out+=directory;
    append32(out,endMarker);
    append16(out,0);
    append16(out,0);
    append16(out,quint16(parts.size()));
    append16(out,quint16(parts.size()));
    append32(out,quint32(directory.size()));
    append32(out,offset);
    append16(out,0);
    return out;
}

bool safeXml(const QByteArray &part)
{
    QXmlStreamReader reader(part);
    int depth=0;
    while (!reader.atEnd()) {
        const auto token=reader.readNext();
        if (token==QXmlStreamReader::DTD || token==QXmlStreamReader::EntityReference)
            return false;
        if (token==QXmlStreamReader::StartElement && ++depth>48)
            return false;
        if (token==QXmlStreamReader::EndElement)
            --depth;
    }
    return !reader.hasError() && depth==0;
}

bool safeOfficeParts(const Parts &parts)
{
    for (auto it=parts.constBegin();it!=parts.constEnd();++it) {
        const auto lower=it.key().toLower();
        if (lower.contains("vbaproject") || lower.contains("activex/") || lower.contains("externallinks/"))
            return false;
        if (lower.endsWith(".xml") || lower.endsWith(".rels")) {
            if (!safeXml(it.value()))
                return false;
        }
        if (!lower.endsWith(".rels") && lower!="[content_types].xml")
            continue;
        QXmlStreamReader xml(it.value());
        while (!xml.atEnd()) {
            xml.readNext();
            if (!xml.isStartElement())
                continue;
            const auto attrs=xml.attributes();
            if (attrs.value("TargetMode").compare(QLatin1String("External"),Qt::CaseInsensitive)==0 ||
                attrs.value("ContentType").contains("macroEnabled",Qt::CaseInsensitive) ||
                attrs.value("Target").contains(':'))
                return false;
        }
    }
    return parts.contains("[Content_Types].xml") && parts.contains("_rels/.rels");
}
}
