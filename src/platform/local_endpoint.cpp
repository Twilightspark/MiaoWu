#include "platform/local_endpoint.h"

#include <QUuid>
#include <QRegularExpression>

namespace mw::platform {
core::Result<QString> LocalEndpoint::listen()
{
    return listen(uniqueName());
}

QString LocalEndpoint::uniqueName()
{
    return QStringLiteral("mw-") + QUuid::createUuid().toString(QUuid::WithoutBraces);
}

core::Result<QString> LocalEndpoint::listen(const QString &name)
{
    using namespace core;
    static const QRegularExpression pattern(QStringLiteral("\\A[A-Za-z][A-Za-z0-9_-]{0,95}\\z"));
    if (!pattern.match(name).hasMatch())
        return Error{ErrorCode::Invalid, QStringLiteral("Invalid local endpoint name")};
    if (server_.isListening())
        return Error{ErrorCode::Conflict, QStringLiteral("Local endpoint already listening")};
    server_.setSocketOptions(QLocalServer::UserAccessOption);
    if (!server_.listen(name))
        return Error{ErrorCode::Unavailable, QStringLiteral("Cannot open private local endpoint")};
    return name;
}
} // namespace mw::platform
