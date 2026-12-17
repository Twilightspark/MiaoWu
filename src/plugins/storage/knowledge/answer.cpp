#include "plugins/storage/knowledge/catalog_format.h"
#include "sdk/plugin_host.h"

#include <QCoreApplication>
#include <QDir>
#include <QFile>
#include <QLockFile>

namespace {
using namespace mw::core;
using namespace mw::sdk;
using namespace mw::storage::knowledge;

class Answers final : public Plugin {
public:
    explicit Answers(QString directory) : directory_(std::move(directory)) {}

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
                    if (fieldText(row,"state")!="active")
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
    std::optional<Handle> method_;
};
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args=app.arguments();
    if (args.size()!=2 || !args.last().startsWith("--state="))
        return 2;
    const QFileInfo root(args.last().mid(8));
    if (!root.isAbsolute() || !root.isDir() || root.isSymLink() || root.canonicalFilePath()!=root.absoluteFilePath())
        return 2;
    Answers plugin(root.canonicalFilePath());
    return runPlugin(plugin,{{"knowledge.answer@1"},{},{},{}});
}
