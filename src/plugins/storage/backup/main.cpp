#include "bundle.h"

#include <QCoreApplication>
#include <QFile>
#include <QFileInfo>
#include <QJsonDocument>
#include <cstdio>
#include <optional>

namespace {
using namespace mw::core;
using namespace mw::backup;

std::optional<QJsonObject> parameters(const QString &path)
{
    const QFileInfo info(path);
    QFile file(path);
    if (!info.isAbsolute() || !info.isFile() || info.isSymLink() || info.size()>256*1024 ||
        !file.open(QIODevice::ReadOnly))
        return {};
    const auto bytes=file.read(256*1024+1);
    if (bytes.size()>256*1024 || !file.atEnd())
        return {};
    const auto data=QJsonDocument::fromJson(bytes);
    return data.isObject() ? std::optional<QJsonObject>(data.object()) : std::nullopt;
}

int output(const Result<QJsonObject> &result)
{
    if (const auto *failure=std::get_if<Error>(&result)) {
        std::fprintf(stderr,"%s\n",errorCodeName(failure->code));
        return 3;
    }
    const auto data=QJsonDocument(std::get<QJsonObject>(result)).toJson(QJsonDocument::Compact);
    return std::fwrite(data.constData(),1,size_t(data.size()),stdout)==size_t(data.size()) ? 0 : 1;
}
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args=app.arguments();
    if (args.size()<7 || args.size()>8)
        return 2;
    const auto mode=args[1];
    const Bundle backup{app.applicationDirPath()+"/mw_session_backup"
#ifdef Q_OS_WIN
        ".exe"
#endif
    };
    const auto options=parameters(args[5]);
    if (!options)
        return 2;
    if (mode=="export" && args.size()==7)
        return output(backup.backup(args[2],args[3],args[4],*options,args[6]));
    if (mode!="preflight" && mode!="restore")
        return 2;
    qint64 budget=0;
    bool disabled=false;
    if (args.size()==8) {
        if (mode=="restore") {
            disabled=args[7]=="--allow-disabled";
            if (!disabled)
                return 2;
        } else {
            if (!args[7].startsWith("--maximum-bytes="))
                return 2;
            bool number=false;
            budget=args[7].mid(16).toLongLong(&number);
            if (!number || budget<1)
                return 2;
        }
    }
    return output(backup.restore(args[2],args[3],args[4],*options,args[6],mode=="restore",disabled,budget));
}
