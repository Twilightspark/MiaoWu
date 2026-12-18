#pragma once

#include <QByteArray>
#include <QStringList>
#include <optional>

namespace mw::code {
struct Repository {
    QString git, root, ref, scratch;
    bool available() const;
    bool writable() const;
    std::optional<QByteArray> run(const QStringList &args,const QByteArray &input={}) const;
    QString head() const;
};
}
