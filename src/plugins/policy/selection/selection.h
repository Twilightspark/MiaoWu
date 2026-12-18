#pragma once

#include "plugins/evaluation/runner/score.h"
#include <QString>

namespace mw::policy {
class Selection {
public:
    Selection(QString state,QString reports,QString scope,evaluation::Fixture fixture);
    core::Result<QJsonObject> review(const QString &method,const QJsonObject &arguments) const;
    core::Result<QJsonObject> call(const QString &method,const QJsonObject &arguments,const QString &live={}) const;

private:
    QString state_,reports_,scope_;
    evaluation::Fixture fixture_;
};
}
