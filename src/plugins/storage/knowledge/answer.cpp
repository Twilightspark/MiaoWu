#include "plugins/storage/knowledge/authority.h"
#include "sdk/plugin_host.h"

#include <QCoreApplication>
#include <QDir>
#include <QFile>
#include <QLockFile>
#include <memory>

namespace {
using namespace mw::core;
using namespace mw::sdk;
using namespace mw::storage::knowledge;

class Answers final : public Plugin {
public:
    Answers(QString directory,QString authority) : directory_(std::move(directory)), authority_(std::move(authority)) {}

    Result<void> activate(Context &context) override
    {
        auto method=context.provide("knowledge.answer@1","ask",
            [this](InvokeContext &invoke,const JsonValue &args,Responder &reply) {
                const auto query=fieldText(args,"query").trimmed();
                const auto kind=fieldText(args,"kind");
                if (!safeId(invoke.scope) || !args.object() || args.object()->size()!=2 ||
                    query.isEmpty() || query.size()>128 || (kind!="knowledge" && kind!="memory")) {
                    reply.error(ErrorCode::Invalid,"Invalid local lookup");
                    return;
                }
                QJsonObject approved;
                std::unique_ptr<QLockFile> authorityLock;
                if (!authority_.isEmpty()) {
                    if (!scopeName(invoke.scope)) {
                        reply.error(ErrorCode::Denied,"Knowledge scope is not authorized");
                        return;
                    }
                    const auto authorityPath=authorityFile(authority_,invoke.scope,kind);
                    authorityLock=std::make_unique<QLockFile>(authorityPath+".lock");
                    authorityLock->setStaleLockTime(0);
                    if (!authorityLock->tryLock(0)) {
                        reply.error(ErrorCode::Busy,"Knowledge authority is busy");
                        return;
                    }
                    const auto ledger=readAuthority(authorityPath);
                    if (!ledger) {
                        reply.error(ErrorCode::Unavailable,"Knowledge authority unavailable");
                        return;
                    }
                    approved=*ledger;
                }
                const auto path=directory_+"/"+invoke.scope+"."+kind+".json";
                QLockFile lock(path+".lock");
                lock.setStaleLockTime(0);
                if (!lock.tryLock(0)) {
                    reply.error(ErrorCode::Busy,"Catalog is busy");
                    return;
                }
                QFile file(path);
                const QFileInfo info(path);
                if (!info.exists() && !info.isSymLink()) {
                    reply.result(JsonValue(JsonValue::Object{}));
                    return;
                }
                if (!info.isFile() || info.isSymLink() || info.canonicalFilePath()!=path ||
                    !file.open(QIODevice::ReadOnly) || file.size()>catalogLimit) {
                    reply.error(ErrorCode::Unavailable,"Cannot read scoped catalog");
                    return;
                }
                const auto bytes=file.read(catalogLimit+1);
                const auto parsed=JsonValue::parse(bytes);
                const auto *catalog=std::get_if<JsonValue>(&parsed);
                if (!catalog || bytes.size()>catalogLimit || !file.atEnd() || !validCatalog(*catalog)) {
                    reply.error(ErrorCode::Invalid,"Catalog integrity check failed");
                    return;
                }
                for (const auto &[id,row] : *catalog->object()) {
                    if (fieldText(row,"state")!="active" ||
                        (!authority_.isEmpty() && approved.value(id)!=fieldText(row,"revision")))
                        continue;
                    const auto text=fieldText(row,"content");
                    const int at=text.indexOf(query,0,Qt::CaseInsensitive);
                    if (at<0)
                        continue;
                    int start=qMax(0,at-100),end=qMin(text.size(),at+query.size()+220);
                    if (start && text.at(start).isLowSurrogate())
                        --start;
                    if (end<text.size() && text.at(end).isLowSurrogate())
                        ++end;
                    reply.result(JsonValue(JsonValue::Object{
                        {"id",JsonValue(id)},{"revision",JsonValue(fieldText(row,"revision"))},
                        {"offset",JsonValue(QString::number(start))},
                        {"quote",JsonValue(text.mid(start,end-start))}}));
                    return;
                }
                reply.result(JsonValue(JsonValue::Object{}));
            });
        if (const auto *error=std::get_if<Error>(&method))
            return *error;
        method_.emplace(std::get<Handle>(std::move(method)));
        return std::monostate{};
    }

    void deactivate(StopReason) override { method_.reset(); }

private:
    QString directory_;
    QString authority_;
    std::optional<Handle> method_;
};
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args=app.arguments();
    if (args.size()<2 || args.size()>3 || !args[1].startsWith("--state="))
        return 2;
    const QFileInfo root(args[1].mid(8));
    if (!root.isAbsolute() || !root.isDir() || root.isSymLink() || root.canonicalFilePath()!=root.absoluteFilePath())
        return 2;
    QString authority;
    if (args.size()==3) {
        if (!args[2].startsWith("--authority="))
            return 2;
        authority=stateDirectory(args[2].mid(12));
        if (authority.isEmpty() || authority.compare(root.canonicalFilePath(),Qt::CaseInsensitive)==0)
            return 2;
    }
    Answers plugin(root.canonicalFilePath(),authority);
    return runPlugin(plugin,{{"knowledge.answer@1"},{},{},{}});
}
