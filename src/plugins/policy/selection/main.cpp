#include "selection.h"
#include "plugins/policy/candidate/policy.h"
#include "sdk/entry_arguments.h"
#include "sdk/plugin_host.h"
#include <QCoreApplication>
#include <QFileInfo>
#include <QJsonArray>
#include <QJsonDocument>
#include <QRegularExpression>
#include <map>
#include <vector>

namespace {
using namespace mw::core;
using namespace mw::sdk;
using mw::policy::Selection;
const QString service="policy.select@1";
const QRegularExpression slot(R"(\A[A-Za-z][A-Za-z0-9_.-]{0,79}\z)");
const Error invalid{ErrorCode::Invalid,"Invalid policy control request"};
const Error denied{ErrorCode::Denied,"Policy control is outside the current workspace grant"};
const Error unavailable{ErrorCode::Unavailable,"Policy control response is unavailable"};
const QStringList methods{"status","trial","promote","pin","resolve","rollback","stop","release","backup","restore"};

Result<JsonValue> json(const QJsonObject &object)
{
    return JsonValue::parse(QJsonDocument(object).toJson(QJsonDocument::Compact));
}

std::optional<QJsonObject> decode(const JsonValue &value)
{
    const auto encoded=value.toJson();
    const auto *raw=std::get_if<QByteArray>(&encoded);
    return raw && raw->size()<=256*1024 && value.object() ?
        std::optional<QJsonObject>(QJsonDocument::fromJson(*raw).object()) : std::nullopt;
}

void answer(const Responder &reply,const Result<QJsonObject> &result)
{
    if (const auto *error=std::get_if<Error>(&result)) {
        reply.error(error->code,error->message);
    } else {
        const auto data=json(std::get<QJsonObject>(result));
        if (const auto *value=std::get_if<JsonValue>(&data))
            reply.result(*value);
        else
            reply.error(unavailable.code,unavailable.message);
    }
}

class Control final : public Plugin {
public:
    Control(Selection store,QString scope,QString owner,QString runner)
        :store_(std::move(store)),scope_(std::move(scope)),owner_(std::move(owner)),runner_(std::move(runner)) {}
    Result<void> activate(Context &context) override
    {
        for (const auto &method : methods) {
            auto handle=context.provide(service,method,[this,method,host=&context](InvokeContext &invoke,const JsonValue &value,Responder &reply){
                const bool runtime=method=="pin" || method=="resolve";
                if (invoke.scope!=scope_ || (invoke.caller!=owner_ && !(runtime && invoke.caller==runner_))) {
                    reply.error(denied.code,denied.message);
                    return;
                }
                if (invoke.cancelled())
                    return;
                const auto args=decode(value);
                if (!args) {
                    reply.error(invalid.code,invalid.message);
                    return;
                }
                const auto review=store_.review(method,*args);
                const auto *candidate=std::get_if<QJsonObject>(&review);
                if (!candidate) {
                    answer(reply,review);
                    return;
                }
                if (candidate->isEmpty()) {
                    answer(reply,store_.call(method,*args));
                    return;
                }
                QJsonArray selected;
                for (const auto &row : candidate->value("evidence").toArray())
                    selected.append(row.toObject()["experienceId"]);
                const auto fingerprint=candidate->value("candidateSha256").toString();
                const auto check=json({{"baseline",candidate->value("baseline")},{"experienceIds",selected},
                    {"candidateSha256",fingerprint}});
                const auto *request=std::get_if<JsonValue>(&check);
                if (!request) {
                    reply.error(unavailable.code,unavailable.message);
                    return;
                }
                const auto id=invoke.id;
                auto running=host->call("candidate","verify",*request,
                    [this,id,method,args=*args,fingerprint,reply,invoke](Result<JsonValue> outcome){
                        pending_.erase(id);
                        if (invoke.cancelled())
                            return;
                        const auto *value=std::get_if<JsonValue>(&outcome);
                        const auto proof=value ? decode(*value) : std::nullopt;
                        const auto live=proof && proof->size()==1 &&
                            proof->value("candidateSha256")==fingerprint ? fingerprint : QString{};
                        answer(reply,store_.call(method,args,live));
                    },qMin(invoke.timeoutMs,8000),invoke.id);
                if (auto error=std::get_if<Error>(&running))
                    reply.error(error->code,error->message);
                else
                    pending_.emplace(id,std::get<Request>(std::move(running)));
            });
            if (auto error=std::get_if<Error>(&handle))
                return *error;
            handles_.push_back(std::get<Handle>(std::move(handle)));
        }
        return std::monostate{};
    }
    void deactivate(StopReason) override {pending_.clear();handles_.clear();}
private:
    Selection store_;
    QString scope_,owner_,runner_;
    std::vector<Handle> handles_;
    std::map<QString,Request> pending_;
};
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args=serviceArguments(app.arguments(),{"state","reports","fixture","pin","scope","owner","runner"});
    if (args.size()!=9 || args[1]!="serve" || !mw::policy::project(args[6]) ||
        !slot.match(args[7]).hasMatch() || !slot.match(args[8]).hasMatch())
        return 2;
    const QFileInfo state(args[2]),reports(args[3]);
    if (!state.isAbsolute() || !state.isDir() || state.isSymLink() || !reports.isAbsolute() ||
        !reports.isDir() || reports.isSymLink() || state.canonicalFilePath()==reports.canonicalFilePath())
        return 2;
    auto fixture=mw::evaluation::loadFixture(args[4],args[5]);
    if (!std::holds_alternative<mw::evaluation::Fixture>(fixture))
        return 3;
    Control control(Selection(state.canonicalFilePath(),reports.canonicalFilePath(),args[6],
        std::get<mw::evaluation::Fixture>(std::move(fixture))),args[6],args[7],args[8]);
    return runPlugin(control,{{service},{"candidate"},{},{}});
}
