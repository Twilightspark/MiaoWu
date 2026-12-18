#pragma once
#include <QByteArray>
#include <QString>
#include <optional>

namespace mw::platform {
struct File {
    QByteArray bytes;
    QString identity;
};
std::optional<File> checkedFile(const QString &root,const QString &relative);
}
