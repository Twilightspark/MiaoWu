#pragma once

#include "core/json_value.h"
#include <QJsonObject>

namespace mw::evaluation {
struct Fixture {
    QString fingerprint;
    QJsonObject document;
};
core::Result<Fixture> loadFixture(const QString &path,const QString &fingerprint);
core::Result<QJsonObject> compare(const Fixture &fixture,const QJsonObject &proposal,const QString &scope);
bool reportPin(const QJsonObject &report,const QString &candidate,const QString &fixture);
}
