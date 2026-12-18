#pragma once

#include <QMap>
#include <QStringList>

namespace mw::sdk {
// Profile manifests provide named arguments. Direct operator commands keep their positional form.
inline QStringList serviceArguments(const QStringList &args,const QStringList &required,
                                    const QStringList &optional={},const QString &verb=QStringLiteral("serve"))
{
    if (!args.contains(QStringLiteral("--service=on")))
        return args;
    QMap<QString,QString> values;
    for (const auto &argument : args.mid(1)) {
        const auto equals=argument.indexOf('=');
        if (!argument.startsWith("--") || equals<3)
            return {};
        const auto name=argument.mid(2,equals-2),value=argument.mid(equals+1);
        if (values.contains(name) || (name!="service" && !required.contains(name) && !optional.contains(name)))
            return {};
        values.insert(name,value);
    }
    if (values.value("service")!="on")
        return {};
    QStringList result{args.first()};
    if (!verb.isEmpty())
        result.append(verb);
    for (const auto &name : required) {
        if (!values.contains(name))
            return {};
        result.append(values.value(name));
    }
    for (const auto &name : optional) {
        if (values.contains(name))
            result.append(values.value(name));
    }
    return result;
}
}
