#include "options.h"

#include <QFile>
#include <QFileInfo>
#include <QJsonDocument>
#include <QRegularExpression>
#include <functional>
#include <optional>

namespace mw::workbench {
using namespace core;
namespace {
const Error invalid{ErrorCode::Invalid,"Invalid workbench options"};
const QRegularExpression projectId(R"(\Ap-[0-9a-f]{32}\z)");
const QRegularExpression service(R"(\A[a-z][a-z0-9.-]{0,80}@[1-9][0-9]{0,3}\z)");
const QRegularExpression topic(R"(\A[a-z][a-z0-9.-]{0,80}\z)");

std::optional<QSet<QString>> names(const QJsonValue &value,const std::function<bool(const QString &)> &validate)
{
    const auto rows=value.toArray();
    if (!value.isArray() || rows.size()>48)
        return {};
    QSet<QString> entries;
    for (const auto &item : rows) {
        const auto name=item.toString();
        if (!validate(name) || entries.contains(name))
            return {};
        entries.insert(name);
    }
    return entries;
}
}

Result<Options> Options::read(const QString &path,const QString &runtimeState,
                              const QString &runtimeRegistry,const QString &runtimeIndex)
{
    const QFileInfo info(path);
    QFile input(path);
    if (!info.isAbsolute() || !info.isFile() || info.isSymLink() || !input.open(QIODevice::ReadOnly))
        return invalid;
    const auto bytes=input.read(128*1024+1);
    if (bytes.size()>128*1024 || !input.atEnd())
        return invalid;
    const auto row=QJsonDocument::fromJson(bytes).object();
    if (row.size()!=13 || row["format"]!=1)
        return invalid;
    const auto permissions=names(row["permissions"],token);
    const auto topics=names(row["topics"],[](const QString &value){return topic.match(value).hasMatch();});
    Options setup{path,row["registry"].toString(),row["state"].toString(),row["workspace"].toString(),
        row["projectId"].toString(),row["owner"].toString(),row["coordinator"].toString(),
        row["catalogIndex"].toString(),{},{},{},{}};
    auto catalogRoot=row["catalogRoot"].toString();
    if (!runtimeState.isEmpty() || !runtimeRegistry.isEmpty() || !runtimeIndex.isEmpty()) {
        const QFileInfo index(runtimeIndex);
        if (runtimeState.isEmpty() || runtimeRegistry.isEmpty() || !index.isAbsolute() ||
            !index.isFile() || index.isSymLink() || index.fileName()!=setup.initialIndex)
            return invalid;
        setup.state=runtimeState;
        setup.registry=runtimeRegistry;
        catalogRoot=index.absolutePath();
        setup.profileStartup=true;
    }
    if (!permissions || !topics || !localDirectory(setup.registry) || !localDirectory(setup.state) ||
        !token(setup.workspace) || !token(setup.owner) || !token(setup.coordinator) ||
        !projectId.match(setup.project).hasMatch() || !row["bindings"].isObject())
        return invalid;
    const auto bindings=row["bindings"].toObject();
    for (auto it=bindings.begin();it!=bindings.end();++it) {
        if (!token(it.key()) || !service.match(it.value().toString()).hasMatch())
            return invalid;
        setup.bindings.insert(it.key(),it.value().toString());
    }
    setup.permissions=*permissions;
    setup.topics=*topics;
    auto loaded=Catalog::load(catalogRoot,setup.initialIndex,row["catalogSha256"].toString());
    if (auto error=std::get_if<Error>(&loaded))
        return *error;
    setup.catalog=std::get<Catalog>(std::move(loaded));
    return setup;
}

Access Options::declared() const
{
    Access result{{},permissions};
    for (const auto &value : bindings)
        result.services.insert(value);
    return result;
}
}
