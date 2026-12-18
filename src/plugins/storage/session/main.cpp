#include "plugins/storage/session/session_log.h"
#include "sdk/plugin_host.h"
#ifdef MW_SESSION_TEMPORARY
#include "temporary_log.h"
#endif

#include <QCoreApplication>
#include <cstdio>
#include <initializer_list>
#include <utility>
#include <vector>

namespace {
using namespace mw::core;
using namespace mw::sdk;
using mw::storage::session::AppendInput;
using mw::storage::session::SessionLog;
#ifdef MW_SESSION_TEMPORARY
using StateLog=mw::storage::session::TemporaryLog;
#else
using StateLog=SessionLog;
#endif

Error invalid(const QString &message)
{
    return {ErrorCode::Invalid, message};
}

const JsonValue *member(const JsonValue &value, const QString &key)
{
    const auto *object = value.object();
    if (!object)
        return nullptr;
    const auto it = object->find(key);
    return it == object->end() ? nullptr : &it->second;
}

bool exactFields(const JsonValue &value, std::initializer_list<const char *> names)
{
    const auto *object = value.object();
    if (!object || object->size() != names.size())
        return false;
    for (const auto *name : names)
        if (object->find(QString::fromLatin1(name)) == object->end())
            return false;
    return true;
}

Result<JsonValue> appendResult(StateLog &log, const QString &scope, const JsonValue &params)
{
    if (!exactFields(params, {"sessionId", "operationId", "expectedSeq", "turnId", "kind", "text"}))
        return invalid(QStringLiteral("append requires exactly sessionId, operationId, expectedSeq, turnId, kind and text"));
    AppendInput input;
    const struct {
        const char *name;
        QString *target;
    } strings[] = {{"sessionId", &input.sessionId}, {"operationId", &input.operationId},
                   {"expectedSeq", &input.expectedSeq}, {"turnId", &input.turnId},
                   {"kind", &input.kind}, {"text", &input.text}};
    for (const auto &entry : strings) {
        const auto *value = member(params, QString::fromLatin1(entry.name));
        if (!value || !value->string())
            return invalid(QStringLiteral("append fields must all be strings"));
        *entry.target = *value->string();
    }
    const auto sequence = log.append(scope, input);
    if (const auto *error = std::get_if<Error>(&sequence))
        return *error;
    return JsonValue(JsonValue::Object{{QStringLiteral("seq"), JsonValue(std::get<QString>(sequence))}});
}

Result<JsonValue> lookupResult(StateLog &log, const QString &scope, const JsonValue &params)
{
    if (!exactFields(params, {"sessionId", "operationId"}))
        return invalid(QStringLiteral("lookup requires exactly sessionId and operationId"));
    const auto *session = member(params, QStringLiteral("sessionId"));
    const auto *operation = member(params, QStringLiteral("operationId"));
    if (!session || !session->string() || !operation || !operation->string())
        return invalid(QStringLiteral("lookup fields must all be strings"));
    return log.lookup(scope, *session->string(), *operation->string());
}

Result<JsonValue> listResult(StateLog &log, const QString &scope, const JsonValue &params)
{
    if (!exactFields(params, {"sessionId", "after", "limit"}))
        return invalid(QStringLiteral("list requires exactly sessionId, after and limit"));
    const auto *session = member(params, QStringLiteral("sessionId"));
    const auto *after = member(params, QStringLiteral("after"));
    const auto *limit = member(params, QStringLiteral("limit"));
    if (!session || !session->string() || !after || !after->string() || !limit)
        return invalid(QStringLiteral("list requires string sessionId and after plus integer limit"));
    const auto bounded = limit->boundedInteger(1, 100);
    if (!bounded)
        return invalid(QStringLiteral("limit must be an integer from 1 to 100"));
    return log.list(scope, *session->string(), *after->string(), *bounded);
}

class StorageSession final : public Plugin {
public:
    explicit StorageSession(QString root) : log_(std::move(root)) {}

    Result<void> activate(Context &context) override
    {
        auto opened = log_.open();
        if (const auto *error = std::get_if<Error>(&opened))
            return *error;
        context_ = &context;
        const auto registerMethod = [&](const QString &service, const QString &method,
                                        auto invoke) -> Result<void> {
            auto handle = context.provide(service, method,
                [this, invoke](InvokeContext &ctx, const JsonValue &params, Responder &reply) {
                    if (!SessionLog::validId(ctx.scope)) {
                        reply.error(ErrorCode::Denied, QStringLiteral("Trusted scope is invalid"));
                        return;
                    }
                    const auto result = invoke(log_, ctx.scope, params);
                    if (const auto *error = std::get_if<Error>(&result)) {
                        reply.error(error->code, error->message);
                        return;
                    }
                    const auto &value = std::get<JsonValue>(result);
                    if (!SessionLog::resultEncodable(value)) {
                        reply.error(ErrorCode::Internal,
                                    QStringLiteral("Session result exceeds the encodable frame budget"));
                        return;
                    }
                    if (!reply.result(value))
                        reply.error(ErrorCode::Internal,
                                    QStringLiteral("Cannot send session result"));
                });
            if (const auto *error = std::get_if<Error>(&handle))
                return *error;
            handles_.push_back(std::get<Handle>(std::move(handle)));
            return std::monostate{};
        };
        for (const auto &method : {QStringLiteral("lookup"), QStringLiteral("list")})
            if (auto failed = registerMethod(QStringLiteral("session.read@1"), method,
                                             [method](StateLog &log, const QString &scope,
                                                      const JsonValue &params) {
                                                 return method == QStringLiteral("lookup")
                                                     ? lookupResult(log, scope, params)
                                                     : listResult(log, scope, params);
                                             });
                std::holds_alternative<Error>(failed))
                return std::get<Error>(failed);
        if (auto failed = registerMethod(QStringLiteral("session.write@1"), QStringLiteral("append"),
                                         appendResult);
            std::holds_alternative<Error>(failed))
            return std::get<Error>(failed);
#ifdef MW_SESSION_CONTEXT
        if (auto failed=registerMethod("session.manage@1","directory",
                [](StateLog &log,const QString &scope,const JsonValue &params) -> Result<JsonValue> {
                    if (!exactFields(params,{}))
                        return invalid("Directory takes no arguments");
                    return log.directory(scope);
                }); std::holds_alternative<Error>(failed))
            return std::get<Error>(failed);
        if (auto failed=registerMethod("session.manage@1","fork",
                [](StateLog &log,const QString &scope,const JsonValue &params) -> Result<JsonValue> {
                    if (!exactFields(params,{"source","target","through"}))
                        return invalid("Invalid branch request");
                    const auto *from=member(params,"source")->string();
                    const auto *to=member(params,"target")->string();
                    const auto *through=member(params,"through")->string();
                    if (!from || !to || !through)
                        return invalid("Invalid branch fields");
                    return log.fork(scope,*from,*to,*through);
                }); std::holds_alternative<Error>(failed))
            return std::get<Error>(failed);
        if (auto failed = registerMethod("session.context@1","compact",
               [](StateLog &log,const QString &scope,const JsonValue &params) -> Result<JsonValue> {
                   if (!exactFields(params,{"sessionId","lastSeq"}))
                       return Error{ErrorCode::Invalid,"Invalid context request"};
                   const auto *id=member(params,"sessionId")->string();
                   const auto *last=member(params,"lastSeq")->string();
                   if (!id || !last)
                       return Error{ErrorCode::Invalid,"Invalid context request"};
                   return log.compactContext(scope,*id,*last);
               });
            std::holds_alternative<Error>(failed))
            return std::get<Error>(failed);
#endif
        return std::monostate{};
    }

    void deactivate(StopReason) override
    {
        handles_.clear();
        context_ = nullptr;
        log_.close();
    }

private:
    StateLog log_;
    Context *context_ = nullptr;
    std::vector<Handle> handles_;
};
} // namespace

int main(int argc, char **argv)
{
    QCoreApplication app(argc, argv);
    const auto arguments = app.arguments().mid(1);
    QString root;
#ifdef MW_SESSION_TEMPORARY
    if (arguments!=QStringList{"--mode=temporary"})
        return 2;
#else
    for (const auto &argument : arguments) {
        if (!argument.startsWith(QStringLiteral("--storage-root=")) || !root.isEmpty()) {
            std::fputs("Usage: mw_storage_session --storage-root=<absolute directory>\n", stderr);
            return 2;
        }
        root = argument.mid(QStringLiteral("--storage-root=").size());
    }
    if (root.isEmpty()) {
        std::fputs("Usage: mw_storage_session --storage-root=<absolute directory>\n", stderr);
        return 2;
    }
#endif
    StorageSession plugin(std::move(root));
#ifdef MW_SESSION_CONTEXT
    return mw::sdk::runPlugin(plugin, {{"session.read@1", "session.write@1", "session.context@1",
                                        "session.manage@1"}, {}, {}});
#else
    return mw::sdk::runPlugin(plugin, {{"session.read@1", "session.write@1"}, {}, {}});
#endif
}
