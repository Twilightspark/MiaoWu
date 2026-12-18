#pragma once

#include "plugins/office/package.h"
#include <QJsonObject>
#include <QRect>
#include <QStringList>

namespace mw::office::slides {
struct Box {
    QString name, text, font, color;
    QRect area;
    int size=1800;
    bool operator==(const Box &other) const
    {
        return name==other.name && text==other.text && font==other.font && color==other.color &&
               area==other.area && size==other.size;
    }
};
using Slide=QVector<Box>;
struct Deck {
    QSize size{12192000,6858000};
    QVector<Slide> pages;
    QStringList warnings;
};
Deck quarterTemplate();
core::Result<Deck> readPptx(const QByteArray &bytes);
core::Result<QByteArray> writePptx(const Deck &deck);
QJsonObject diagnostics(const Deck &deck);
Parts themeParts();
}
