#include "contracts/action.h"
#include "contracts/model_share.h"
#include "plugins/storage/session/session_log.h"
#include "sdk/plugin_host.h"

#include <QCoreApplication>
#include <QDir>
#include <QFileInfo>
#include <vector>

namespace {
using namespace mw::action;
using namespace mw::core;
using namespace mw::sdk;
using mw::storage::session::SessionLog;

bool transition(bool ledger, const QString &prior, const QString &previousOutcome,
                const QString &next, const QString &outcome)
{
    if (prior.isEmpty())
        return next == "requested" && outcome == "pending";
    if (next == "denied")
        return prior == "requested" && outcome == "DENIED";
    if (next == "cancelled")
        return outcome == "CANCELLED" && (prior == "requested" ||
            (ledger ? prior == "dispatching" : prior == "approved"));
    if (ledger) {
        if (prior == "requested")
            return next == "dispatching" && outcome == "pending";
        if (prior == "dispatching")
            return next == "observed" && observedOutcome(outcome);
        return prior == "observed" && previousOutcome == outcome &&
            next == (digest(outcome) ? "completed" : "failed");
    }
    if (prior == "requested")
        return next == "approved" && outcome == "pending";
    return prior == "approved" && ((next == "completed" && digest(outcome)) ||
                                  (next == "failed" && !digest(outcome) && observedOutcome(outcome)));
}

const QStringList metadata{"operationId","subject","action","argsDigest"};

class Journal final : public Plugin {
public:
    Journal(QString root, QString scope, QString writer, bool ledger)
        : log_(std::move(root)), scope_(std::move(scope)), writer_(std::move(writer)), ledger_(ledger) {}

    Result<void> activate(Context &context) override
    {
        auto opened = log_.open();
        if (auto *error = std::get_if<Error>(&opened))
            return *error;
        for (const QString method : {"record","lookup"}) {
            auto registration = context.provide(ledger_ ? ledgerService : auditService,method,
                [this,method](InvokeContext &invoke,const JsonValue &params,Responder &reply) {
                    if (invoke.scope != scope_ || invoke.caller != writer_) {
                        reply.error(ErrorCode::Denied,"Journal caller not authorized");
                        return;
                    }
                    const auto op = string(params,"operationId");
                    if (!id(op) || (method == "lookup" && !exact(params,1))) {
                        reply.error(ErrorCode::Invalid,"Invalid journal lookup");
                        return;
                    }
                    auto result = method == "lookup" ? lookup(op) : record(op,params);
                    if (const auto *error = std::get_if<Error>(&result))
                        reply.error(error->code,error->message);
                    else
                        reply.result(std::get<JsonValue>(std::move(result)));
                });
            if (auto *error = std::get_if<Error>(&registration))
                return *error;
            handles_.push_back(std::get<Handle>(std::move(registration)));
        }
        return std::monostate{};
    }

    void deactivate(StopReason) override { handles_.clear(); log_.close(); }

private:
    bool valid(const QString &op,const JsonValue &params) const
    {
        return exact(params,6) && string(params,"operationId") == op && id(string(params,"subject")) &&
               (string(params,"action") == operation || string(params,"action") == mw::share::actionName) &&
               digest(string(params,"argsDigest")) &&
               id(string(params,"stage")) && !string(params,"outcome").isEmpty();
    }

    Result<JsonValue> lookup(const QString &op)
    {
        auto page = log_.list(scope_,op,"0",6);
        if (const auto *error = std::get_if<Error>(&page))
            return *error;
        const auto *rows = field(std::get<JsonValue>(page),"events");
        if (!rows || !rows->array() || rows->array()->size() > 4)
            return Error{ErrorCode::Internal,"Invalid action journal"};
        JsonValue::Array events;
        QString prior, outcome;
        for (const auto &row : *rows->array()) {
            auto parsed = JsonValue::parse(string(row,"text").toUtf8());
            auto *event = std::get_if<JsonValue>(&parsed);
            if (!event || !valid(op,*event) || string(row,"operationId") != string(*event,"stage") ||
                !transition(ledger_,prior,outcome,string(*event,"stage"),string(*event,"outcome")))
                return Error{ErrorCode::Internal,"Invalid action journal transition"};
            if (!events.empty())
                for (const auto &name : metadata)
                    if (string(*event,name) != string(events.front(),name))
                        return Error{ErrorCode::Internal,"Invalid action journal identity"};
            prior = string(*event,"stage");
            outcome = string(*event,"outcome");
            events.push_back(std::move(*event));
        }
        return object({{"events",JsonValue(std::move(events))}});
    }

    Result<JsonValue> record(const QString &op,const JsonValue &params)
    {
        if (!valid(op,params))
            return Error{ErrorCode::Invalid,"Invalid action journal record"};
        auto read = lookup(op);
        if (auto *error = std::get_if<Error>(&read))
            return *error;
        const auto &events = *field(std::get<JsonValue>(read),"events")->array();
        const auto stage = string(params,"stage"), outcome = string(params,"outcome");
        bool duplicate = false;
        for (const auto &event : events) {
            for (const auto &name : metadata)
                if (string(event,name) != string(params,name))
                    return Error{ErrorCode::Conflict,"Action journal identity changed"};
            if (string(event,"stage") == stage) {
                if (string(event,"outcome") != outcome)
                    return Error{ErrorCode::Conflict,"Action journal outcome changed"};
                duplicate = true;
            }
        }
        const auto prior = events.empty() ? JsonValue{} : events.back();
        if (!duplicate && !transition(ledger_,string(prior,"stage"),string(prior,"outcome"),stage,outcome))
            return Error{ErrorCode::Conflict,"Invalid action journal transition"};
        const auto encoded = std::get<QByteArray>(params.toJson());
        auto result = log_.append(scope_,{op,stage,QString::number(events.size()),"action","user",QString::fromUtf8(encoded)});
        if (const auto *error = std::get_if<Error>(&result))
            return *error;
        return object({{"seq",str(std::get<QString>(result))},{"created",JsonValue(!duplicate)}});
    }

    SessionLog log_;
    const QString scope_, writer_;
    const bool ledger_;
    std::vector<Handle> handles_;
};
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args = options(app.arguments(),{"root","workspace","manager","kind"});
    if (!args || !id(args->value("workspace")) || !id(args->value("manager")) ||
        !QDir::isAbsolutePath(args->value("root")) || !QFileInfo(args->value("root")).isDir())
        return 2;
    const auto kind = args->value("kind");
    if (kind != "audit" && kind != "ledger")
        return 2;
    Journal journal(args->value("root"),args->value("workspace"),args->value("manager"),kind == "ledger");
    return runPlugin(journal,{{kind == "ledger" ? ledgerService : auditService},{},{},{}});
}
