#pragma once

#include "plugins/office/package.h"
#include <QJsonObject>
#include <QStringList>

namespace mw::office::document {
struct Block {
    enum class Kind { Paragraph, Heading, Table };
    Kind kind=Kind::Paragraph;
    QString text, style;
    QVector<QStringList> rows;
    QString anchor, link;
};

struct Document {
    QVector<Block> blocks;
    QStringList warnings;
};

core::Result<Document> readDocx(const QByteArray &raw);
core::Result<QByteArray> writeDocx(const Document &document);
QJsonObject location(const Document &document,int block,int row=0,int column=0);
QStringList changes(const Document &before,const Document &after);
}
