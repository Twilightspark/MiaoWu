#include "plugins/model/stream_contract.h"
#include "plugins/storage/session/session_log.h"
#include "sdk/plugin_host.h"
#include <QCoreApplication>
#include <QDir>
#include <QFileInfo>
#include <vector>

namespace {
using namespace mw::core;
using namespace mw::model;
using namespace mw::sdk;
using mw::storage::session::SessionLog;

bool stage(const QString &value)
{
    return value == "requested" || value == "approved" || value == "denied" ||
           value == "completed" || value == "failed";
}

bool transition(const QString &prior,const QString &next)
{
    return (prior.isEmpty() && next == "requested") ||
           (prior == "requested" && (next == "approved" || next == "denied")) ||
           (prior == "approved" && (next == "completed" || next == "failed"));
}

bool digest(const QString &value)
{
    static const QRegularExpression pattern(QStringLiteral(R"(\A[0-9a-f]{64}\z)"));
    return pattern.match(value).hasMatch();
}

class Audit final : public Plugin {
public:
    Audit(QString root, QString workspace) : log_(std::move(root)), workspace_(std::move(workspace)) {}

    Result<void> activate(Context &context) override
    {
        const auto opened = log_.open();
        if (const auto *error = std::get_if<Error>(&opened))
            return *error;
        auto owned = context.provide("audit.append@1", "record",
            [this](InvokeContext &invoke, const JsonValue &args, Responder &reply) {
                const auto result = record(invoke,args);
                if (const auto *error = std::get_if<Error>(&result))
                    reply.error(error->code,error->message);
                else
                    reply.result(JsonValue(JsonValue::Object{}));
            });
        if (auto *error = std::get_if<Error>(&owned))
            return *error;
        registration_ = std::get<Handle>(std::move(owned));
        return std::monostate{};
    }

    void deactivate(StopReason) override { registration_.reset(); log_.close(); }

private:
    Result<void> record(const InvokeContext &invoke, const JsonValue &args)
    {
        const auto *scope = string(args,"scope");
        if (invoke.scope != workspace_ || (scope && *scope != invoke.scope))
            return Error{ErrorCode::Denied,"Audit belongs to another workspace"};
        const auto *operation = string(args,"operationId"), *caller = string(args,"caller");
        const auto *tool = string(args,"tool"), *hash = string(args,"argsDigest"), *next = string(args,"stage");
        if (!exact(args,6) || !scope || !operation || !id(*operation) || !caller || !id(*caller) ||
            !tool || *tool != "echo" || !hash || !digest(*hash) || !next || !stage(*next))
            return Error{ErrorCode::Invalid,"Invalid audit record"};

        auto page = log_.list(workspace_,*operation,"0",4);
        if (const auto *error = std::get_if<Error>(&page))
            return *error;
        const auto *events = field(std::get<JsonValue>(page),"events");
        if (!events || !events->array() || events->array()->size() > 3)
            return Error{ErrorCode::Internal,"Invalid audit journal"};
        const auto encoded = args.toJson();
        if (!std::holds_alternative<QByteArray>(encoded))
            return Error{ErrorCode::Invalid,"Cannot encode audit record"};
        const auto payload = QString::fromUtf8(std::get<QByteArray>(encoded));
        QString prior;
        for (const auto &event : *events->array()) {
            const auto *body = string(event,"text");
            auto parsed = body ? JsonValue::parse(body->toUtf8()) : Result<JsonValue>(Error{ErrorCode::Invalid,{}});
            const auto *value = std::get_if<JsonValue>(&parsed);
            const auto *storedStage = value ? string(*value,"stage") : nullptr;
            if (!storedStage || !transition(prior,*storedStage))
                return Error{ErrorCode::Internal,"Invalid audit journal stage"};
            for (const QString name : {"operationId","scope","caller","tool","argsDigest"}) {
                const auto *stored = string(*value,name);
                if (!stored || *stored != *string(args,name))
                    return Error{ErrorCode::Conflict,"Audit operation has different metadata"};
            }
            if (*storedStage == *next)
                // The journal also confirms durability on an idempotent append.
                return append(*operation,*next,payload,QString::number(events->array()->size()));
            prior = *storedStage;
        }
        if (!transition(prior,*next))
            return Error{ErrorCode::Conflict,"Audit stage does not follow recorded history"};
        return append(*operation,*next,payload,QString::number(events->array()->size()));
    }

    Result<void> append(const QString &operation,const QString &stage,const QString &data,const QString &seq)
    {
        // The durable journal is private to audit. The operation is the journal key,
        // the stage is its idempotency key, and the canonical record is the body.
        auto result = log_.append(workspace_,{operation,stage,seq,"audit","user",data});
        if (const auto *error = std::get_if<Error>(&result))
            return *error;
        return std::monostate{};
    }

    SessionLog log_;
    QString workspace_;
    Handle registration_;
};
}
int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args = app.arguments();
    if (args.size() != 3 || !args.at(1).startsWith("--workspace=") ||
        !id(args.at(1).mid(12)) || !args.at(2).startsWith("--audit-root=") ||
        !QDir::isAbsolutePath(args.at(2).mid(13)) || !QFileInfo(args.at(2).mid(13)).isDir())
        return 2;
    Audit audit(args.at(2).mid(13),args.at(1).mid(12));
    return runPlugin(audit,{{"audit.append@1"},{},{},{}});
}
