#pragma once

#include "core/json_value.h"
#include <QJsonArray>
#include <QJsonObject>

namespace mw::policy {
QString hash(const QJsonObject &value);
bool project(const QString &scope);
bool digest(const QString &value);
bool rule(const QString &feature,const QString &sample,const QString &preference);
bool policy(const QJsonObject &value,const QString &scope);
QString selection(const QJsonObject &value,const QString &feature,const QString &sample);
core::Result<QJsonObject> candidate(const QString &scope,const QJsonObject &request,
                                    const QJsonArray &current,const QString &method);
bool pinned(const QJsonObject &value,const QString &scope);
}
