#pragma once

#include "core/error.h"
#include <QByteArray>
#include <QMap>
#include <QXmlStreamReader>

namespace mw::office {
using Parts = QMap<QString,QByteArray>;

core::Result<Parts> unpack(const QByteArray &archive);
core::Result<QByteArray> pack(const Parts &parts);
bool safeXml(const QByteArray &part);
bool safeOfficeParts(const Parts &parts);
}
