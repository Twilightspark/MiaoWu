#pragma once

#include "catalog_format.h"
#include <QDir>
#include <QFile>
#include <QFileInfo>
#include <QJsonDocument>
#include <QJsonObject>
#include <QSaveFile>

namespace mw::storage::knowledge {
inline bool scopeName(const QString &scope)
{
    static const QRegularExpression project(QStringLiteral("\\Ap-[0-9a-f]{32}\\z"));
    return scope=="personal" || project.match(scope).hasMatch();
}

inline QString stateDirectory(const QString &argument)
{
    const auto path=QDir::fromNativeSeparators(argument);
    const QFileInfo info(path);
    const auto fixed=info.canonicalFilePath();
#ifdef Q_OS_WIN
    const auto mode=Qt::CaseInsensitive;
#else
    const auto mode=Qt::CaseSensitive;
#endif
    return info.isAbsolute() && info.isDir() && !info.isSymLink() && !fixed.startsWith("//") &&
        fixed.compare(path,mode)==0 ? fixed : QString{};
}

inline QString authorityFile(const QString &directory,const QString &scope,const QString &kind)
{
    return directory+"/"+scope+"."+kind+".authority.json";
}

inline std::optional<QJsonObject> readAuthority(const QString &path)
{
    const QFileInfo info(path);
    if (info.isSymLink())
        return std::nullopt;
    if (!info.exists())
        return QJsonObject{};
    QFile file(path);
    if (!info.isFile() || !file.open(QIODevice::ReadOnly))
        return std::nullopt;
    const auto data=file.read(catalogLimit+1);
    const auto parsed=core::JsonValue::parse(data);
    const auto *value=std::get_if<core::JsonValue>(&parsed);
    if (!value || !value->object() || data.size()>catalogLimit || !file.atEnd())
        return std::nullopt;
    static const QRegularExpression revision(QStringLiteral("\\A[0-9a-f]{32}\\z"));
    for (const auto &[name,field] : *value->object())
        if (!safeId(name) || !field.string() || !revision.match(*field.string()).hasMatch())
            return std::nullopt;
    return QJsonDocument::fromJson(data).object();
}

inline bool saveAuthority(const QString &path,const QJsonObject &fields)
{
    QSaveFile file(path);
    file.setDirectWriteFallback(false);
    const auto bytes=QJsonDocument(fields).toJson(QJsonDocument::Compact);
    return bytes.size()<=catalogLimit && file.open(QIODevice::WriteOnly) &&
        file.write(bytes)==bytes.size() && file.commit();
}
}
