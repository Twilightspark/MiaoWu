#include "plugins/storage/session/session_log.h"

#include <QCoreApplication>
#include <QFileInfo>
#include <cstdio>

namespace {
using namespace mw::core;
using mw::storage::session::SessionLog;

int rejected(const Error &error)
{
    std::fprintf(stderr,"%s\n",errorCodeName(error.code));
    return 3;
}
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args=app.arguments();
    const bool list=args.size()==4 && args.at(1)=="list";
    const bool fork=args.size()==7 && args.at(1)=="fork";
    const bool show=args.size()==5 && args.at(1)=="read-checkpoint";
    const bool plan=args.size()==6 && args.at(1)=="plan-checkpoint";
    const bool compact=args.size()==6 && args.at(1)=="compact-context";
    const bool checkpoint=args.size()==9 && args.at(1)=="checkpoint";
    if (!list && !fork && !show && !plan && !checkpoint && !compact) {
        std::fputs("Usage: mw_session_maintenance list STORAGE SCOPE | "
                   "fork STORAGE SCOPE SOURCE TARGET THROUGH | read-checkpoint STORAGE SCOPE SESSION | "
                   "plan-checkpoint STORAGE SCOPE SESSION THROUGH | compact-context STORAGE SCOPE SESSION LAST | "
                   "checkpoint STORAGE SCOPE SESSION THROUGH PREVIOUS PREFIX SUMMARY_FILE\n",stderr);
        return 2;
    }
    SessionLog log(args.at(2));
    const auto opened=log.open();
    if (const auto *error=std::get_if<Error>(&opened))
        return rejected(*error);
    const auto run=[&]() -> Result<JsonValue> {
        if (list)
            return log.directory(args.at(3));
        if (fork)
            return log.fork(args.at(3),args.at(4),args.at(5),args.at(6));
        if (show)
            return log.readCheckpoint(args.at(3),args.at(4));
        if (plan)
            return log.planCheckpoint(args.at(3),args.at(4),args.at(5));
        if (compact)
            return log.compactContext(args.at(3),args.at(4),args.at(5));
        const QFileInfo info(args.at(8));
        QFile file(info.absoluteFilePath());
        if (!info.isFile() || info.isSymLink() || !file.open(QIODevice::ReadOnly))
            return Error{ErrorCode::Invalid,"Summary must be a regular UTF-8 file"};
        const auto bytes=file.read(4097);
        const auto summary=QString::fromUtf8(bytes);
        if (bytes.size()>4096 || !file.atEnd() || summary.toUtf8()!=bytes || summary.contains(QChar(0)))
            return Error{ErrorCode::Invalid,"Summary must be a bounded UTF-8 file"};
        return log.checkpoint(args.at(3),args.at(4),args.at(5),args.at(6),args.at(7),summary);
    };
    const auto value=run();
    if (const auto *error=std::get_if<Error>(&value))
        return rejected(*error);
    const auto encoded=std::get<JsonValue>(value).toJson();
    if (const auto *error=std::get_if<Error>(&encoded))
        return rejected(*error);
    const auto bytes=std::get<QByteArray>(encoded)+'\n';
    return std::fwrite(bytes.constData(),1,size_t(bytes.size()),stdout)==size_t(bytes.size()) ? 0 : 1;
}
