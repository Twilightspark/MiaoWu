#pragma once

#include "core/error.h"
#include <QJsonArray>
#include <QJsonObject>
#include <QSet>
#include <QStringList>
#include <QVector>

namespace mw::workbench {
struct Access {
    QSet<QString> services, permissions;
};

struct Entry {
    QString package,version,id,kind,title,summary,permission,packagePath,target,contentSha;
    QSet<QString> services;
    QJsonObject setting;
    QString key() const;
    bool available(const Access &) const;
    QJsonObject view() const;
};

struct Catalog {
    QString root,approved;
    int generation=0;
    QVector<Entry> entries;
    static core::Result<Catalog> load(const QString &root,const QString &index,const QString &approved);
    QJsonArray project(const QString &kind,const Access &) const;
    const Entry *find(const QString &kind,const QString &key,const Access &) const;
    core::Result<QJsonObject> skill(const QString &key,const Access &) const;
};

bool localDirectory(const QString &path);
bool token(const QString &value);
bool digest(const QString &value);
QString hash(const QByteArray &bytes);
}
