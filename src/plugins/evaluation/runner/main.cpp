#include "score.h"
#include "plugins/policy/candidate/policy.h"
#include "sdk/entry_arguments.h"
#include "sdk/plugin_host.h"
#include <QCoreApplication>
#include <QElapsedTimer>
#include <QFile>
#include <QFileInfo>
#include <QJsonDocument>
#include <QLockFile>
#include <QRegularExpression>
#include <QSaveFile>
#include <QTimer>
#include <cstdio>
#include <vector>

namespace {
using namespace mw::core;
using namespace mw::evaluation;
using namespace mw::sdk;
const QString service="evaluation.run@1";
const QRegularExpression id(R"(\A[0-9a-f]{32}\z)");
const QRegularExpression slot(R"(\A[A-Za-z][A-Za-z0-9_.-]{0,79}\z)");
const Error invalid{ErrorCode::Invalid,"Invalid offline evaluation request"};
const Error denied{ErrorCode::Denied,"Evaluation caller is outside the project grant"};
const Error conflict{ErrorCode::Conflict,"Evaluation request already binds a different candidate"};
const Error unavailable{ErrorCode::Unavailable,"Evaluation job or report is unavailable"};
constexpr int maxBytes=256*1024;

QByteArray bytes(const QJsonObject &value) {return QJsonDocument(value).toJson(QJsonDocument::Compact);}

std::optional<QJsonObject> decode(const QByteArray &raw)
{
    const auto parsed=JsonValue::parse(raw);
    const auto *value=std::get_if<JsonValue>(&parsed);
    return value && value->object() ? std::optional<QJsonObject>(QJsonDocument::fromJson(raw).object()) : std::nullopt;
}

bool publish(const QString &directory,const QJsonObject &report)
{
    const auto leaf=report["reportSha256"].toString();
    if (!mw::policy::digest(leaf))
        return false;
    const auto path=directory+"/"+leaf+".json";
    const auto raw=bytes(report);
    QLockFile lock(path+".lock");
    lock.setStaleLockTime(0);
    if (raw.size()>maxBytes || !lock.tryLock(0) || QFileInfo(path).isSymLink())
        return false;
    if (QFileInfo::exists(path)) {
        QFile existing(path);
        return existing.open(QIODevice::ReadOnly) && existing.read(maxBytes+1)==raw && existing.atEnd();
    }
    QSaveFile file(path);
    file.setDirectWriteFallback(false);
    return file.open(QIODevice::WriteOnly) && file.write(raw)==raw.size() && file.commit();
}

class Evaluation final : public Plugin {
public:
    Evaluation(Fixture fixture,QString scope,QString output,QString writer,QString reader)
        :fixture_(std::move(fixture)),scope_(std::move(scope)),output_(std::move(output)),writer_(std::move(writer)),
          reader_(std::move(reader)) {}

    Result<void> activate(Context &context) override
    {
        for (const auto &method : {QStringLiteral("start"),QStringLiteral("status"),QStringLiteral("cancel")}) {
            auto handler=context.provide(service,method,[this,method](InvokeContext &invoke,const JsonValue &args,Responder &reply) {
                if (invoke.scope!=scope_ || (invoke.caller!=writer_ && !(method=="status" && invoke.caller==reader_))) {
                    reply.error(denied.code,denied.message);
                    return;
                }
                if (invoke.cancelled())
                    return;
                const auto value=args.toJson();
                const auto raw=std::get_if<QByteArray>(&value);
                const auto request=raw && raw->size()<=maxBytes ? decode(*raw) : std::nullopt;
                const auto response=request ? call(method,*request) : Result<QJsonObject>(invalid);
                if (const auto *error=std::get_if<Error>(&response)) {
                    reply.error(error->code,error->message);
                } else {
                    const auto payload=JsonValue::parse(bytes(std::get<QJsonObject>(response)));
                    if (const auto *json=std::get_if<JsonValue>(&payload))
                        reply.result(*json);
                    else
                        reply.error(unavailable.code,unavailable.message);
                }
            });
            if (auto error=std::get_if<Error>(&handler))
                return *error;
            handles_.push_back(std::get<Handle>(std::move(handler)));
        }
        return std::monostate{};
    }

    void deactivate(StopReason) override
    {
        ++epoch_;
        jobs_.clear();
        handles_.clear();
    }

private:
    struct Job {
        QJsonObject candidate,report;
        QString state="queued";
        qint64 elapsed=0;
    };
    Fixture fixture_;
    QString scope_,output_,writer_,reader_;
    QMap<QString,Job> jobs_;
    std::vector<Handle> handles_;
    QObject lifetime_;
    quint64 epoch_=0;

    Result<QJsonObject> call(const QString &method,const QJsonObject &request)
    {
        const auto key=request["requestId"].toString();
        if (!id.match(key).hasMatch() || request.size()!=(method=="start" ? 2 : 1))
            return invalid;
        if (method=="start") {
            const auto proposal=request["candidate"].toObject();
            if (!mw::policy::pinned(proposal,scope_))
                return denied;
            if (jobs_.contains(key) && jobs_.value(key).candidate!=proposal)
                return conflict;
            if (!jobs_.contains(key)) {
                if (jobs_.size()>=32)
                    return unavailable;
                jobs_.insert(key,Job{proposal,{}});
                QTimer::singleShot(300,&lifetime_,[this,key,epoch=epoch_]{
                    if (epoch==epoch_)
                        run(key);
                });
            }
        }
        auto record=jobs_.find(key);
        if (record==jobs_.end())
            return unavailable;
        if (method=="cancel" && record->state=="queued")
            record->state="cancelled";
        QJsonObject response{{"requestId",key},{"state",record->state}};
        if (!record->report.isEmpty()) {
            response.insert("report",record->report);
            response.insert("evaluationWallMs",static_cast<double>(record->elapsed));
        }
        return response;
    }

    void run(const QString &key)
    {
        auto job=jobs_.find(key);
        if (job==jobs_.end() || job->state!="queued")
            return;
        QElapsedTimer clock;
        clock.start();
        const auto compared=compare(fixture_,job->candidate,scope_);
        const auto *report=std::get_if<QJsonObject>(&compared);
        if (!report || !publish(output_,*report)) {
            job->state="failed";
            return;
        }
        job->elapsed=clock.elapsed();
        job->report=*report;
        job->state="completed";
    }
};
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args=serviceArguments(app.arguments(),{"fixture","pin","scope","reports","writer","reader"});
    if (args.size()<5 || !mw::policy::project(args[4]))
        return 2;
    auto loaded=loadFixture(args[2],args[3]);
    if (const auto *error=std::get_if<Error>(&loaded)) {
        std::fprintf(stderr,"%s\n",errorCodeName(error->code));
        return 3;
    }
    auto fixture=std::get<Fixture>(std::move(loaded));
    if (args[1]=="serve" && args.size()==8) {
        const QFileInfo output(args[5]);
        if (!output.isAbsolute() || !output.isDir() || output.isSymLink() ||
            !slot.match(args[6]).hasMatch() || !slot.match(args[7]).hasMatch())
            return 2;
        Evaluation run(std::move(fixture),args[4],output.canonicalFilePath(),args[6],args[7]);
        return runPlugin(run,{{service},{},{},{}});
    }
    if (args.size()!=5 || args[1]!="compare")
        return 2;
    QFile stream;
    if (!stream.open(stdin,QIODevice::ReadOnly))
        return 2;
    const auto raw=stream.read(maxBytes+1);
    const auto proposal=raw.size()<=maxBytes ? decode(raw) : std::nullopt;
    if (!proposal)
        return 2;
    const auto report=compare(fixture,*proposal,args[4]);
    if (const auto *error=std::get_if<Error>(&report)) {
        std::fprintf(stderr,"%s\n",errorCodeName(error->code));
        return 3;
    }
    const auto payload=bytes(std::get<QJsonObject>(report));
    return std::fwrite(payload.constData(),1,static_cast<size_t>(payload.size()),stdout)==static_cast<size_t>(payload.size()) ? 0 : 1;
}
