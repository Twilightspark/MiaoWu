#pragma once

#include "core/json_value.h"
#include <QCryptographicHash>
#include <QRegularExpression>

namespace mw::storage::knowledge {
constexpr int documentLimit=64*1024;
constexpr int catalogLimit=2*1024*1024;

inline bool safeId(const QString &id)
{
    static const QRegularExpression pattern(QStringLiteral("\\A[A-Za-z][A-Za-z0-9_-]{0,63}\\z"));
    return pattern.match(id).hasMatch();
}

inline QString fieldText(const core::JsonValue &row,const QString &key)
{
    const auto *fields=row.object();
    if (!fields)
        return {};
    const auto it=fields->find(key);
    const auto *string=it!=fields->end() ? it->second.string() : nullptr;
    return string ? *string : QString();
}

inline QString contentDigest(const QByteArray &content)
{
    return QString::fromLatin1(QCryptographicHash::hash(content,QCryptographicHash::Sha256).toHex());
}

inline bool validRecord(const QString &id,const core::JsonValue &row)
{
    static const QRegularExpression revisionPattern(QStringLiteral("\\A[0-9a-f]{32}\\z"));
    const auto *fields=row.object();
    if (!fields || !safeId(id) || fieldText(row,"id")!=id ||
        !revisionPattern.match(fieldText(row,"revision")).hasMatch())
        return false;
    const auto state=fieldText(row,"state");
    if (state=="revoked")
        return fields->size()==3;
    if (state!="active" || fields->size()!=5)
        return false;
    const auto entry=fields->find("content");
    const auto *content=entry==fields->end() ? nullptr : entry->second.string();
    if (!content || content->contains(QChar(0)))
        return false;
    const auto bytes=content->toUtf8();
    return bytes.size()<=documentLimit && fieldText(row,"sha256")==contentDigest(bytes);
}

inline bool validCatalog(const core::JsonValue &catalog)
{
    const auto *rows=catalog.object();
    if (!rows)
        return false;
    for (const auto &[id,row] : *rows)
        if (!validRecord(id,row))
            return false;
    return true;
}
}
