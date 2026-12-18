#pragma once

#include "authority.h"
#include <QJsonArray>
#include <QHash>
#include <QLockFile>
#include <QSet>
#include <QVector>

namespace mw::storage::knowledge {
class Corpus {
public:
    Corpus(QString state,QString authority,QString scope,QString kind);
    core::Result<QJsonObject> call(const QString &method,const QJsonObject &request);

private:
    struct Entry {
        QString id, revision, heading, quote;
        int paragraph=0, offset=0;
    };

    bool refresh();
    QJsonObject reference(const Entry &entry) const;
    const Entry *resolve(const QJsonObject &ref) const;

    QString state_,authority_,scope_,kind_,fingerprint_;
    QVector<Entry> entries_;
    QHash<QString,QVector<int>> terms_;
    QHash<QString,QVector<int>> bySource_;
};
}
