#include "sdk/entry_arguments.h"
#include "sdk/plugin_host.h"
#include <QCoreApplication>
#include <QCryptographicHash>
#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QRegularExpression>
#include <QUuid>
#include <map>
#include <memory>
#include <vector>

namespace {
using namespace mw::core;
using namespace mw::sdk;
const QString service="ui.view.extension@1";
const Error invalid{ErrorCode::Invalid,"Select an approved MWTable resource"};
const Error denied{ErrorCode::Denied,"This viewer belongs to another project or surface"};
const Error changed{ErrorCode::Conflict,"The selected resource changed"};
const Error unavailable{ErrorCode::Unavailable,"The selected viewer is unavailable"};
const QRegularExpression project(R"(\Ap-[0-9a-f]{32}\z)");
const QRegularExpression identifier(R"(\A[A-Za-z][A-Za-z0-9_.-]{0,79}\z)");
const QRegularExpression reference(R"(\Ar-[0-9a-f]{32}\z)");
const QRegularExpression revision(R"(\A[0-9a-f]{32}\z)");
const QRegularExpression digest(R"(\A[0-9a-f]{64}\z)");

std::optional<QJsonObject> decoded(const JsonValue &value)
{
    const auto raw=value.toJson();
    const auto *bytes=std::get_if<QByteArray>(&raw);
    if (!value.object() || !bytes || bytes->size()>128*1024)
        return {};
    return QJsonDocument::fromJson(*bytes).object();
}

Result<JsonValue> wire(const QJsonObject &value)
{
    return JsonValue::parse(QJsonDocument(value).toJson(QJsonDocument::Compact));
}

void finish(const Responder &reply,const Result<QJsonObject> &result)
{
    if (auto error=std::get_if<Error>(&result)) {
        reply.error(error->code,error->message);
    } else {
        const auto value=wire(std::get<QJsonObject>(result));
        if (auto payload=std::get_if<JsonValue>(&value))
            reply.result(*payload);
        else
            reply.error(unavailable.code,unavailable.message);
    }
}

class View final : public Plugin {
public:
    View(QString scope,QString desktop):scope_(std::move(scope)),desktop_(std::move(desktop)) {}
    Result<void> activate(Context &context) override
    {
        context_=&context;
        for (const auto &method : {QStringLiteral("open"),QStringLiteral("action")}) {
            auto handle=context.provide(service,method,[this,method](InvokeContext &invoke,const JsonValue &args,Responder &reply){
                const auto request=decoded(args);
                if (invoke.scope!=scope_ || invoke.caller!=desktop_) {
                    finish(reply,denied);
                    return;
                }
                if (invoke.cancelled())
                    return;
                if (!request) {
                    finish(reply,invalid);
                    return;
                }
                if (method=="open") {
                    open(*request,invoke,reply);
                } else {
                    action(*request,invoke,reply);
                }
            });
            if (const auto *error=std::get_if<Error>(&handle))
                return *error;
            handles_.push_back(std::get<Handle>(std::move(handle)));
        }
        auto lost=context.onDisconnect([this]{reset();});
        if (auto error=std::get_if<Error>(&lost))
            return *error;
        handles_.push_back(std::get<Handle>(std::move(lost)));
        return std::monostate{};
    }

    void deactivate(StopReason) override {reset();handles_.clear();context_=nullptr;}

private:
    struct Job {
        QJsonObject resource;
        QByteArray body;
        int expected=0;
        QString hash;
        InvokeContext invoke;
        Responder reply;
    };
    using Callback=std::function<void(Result<QJsonObject>)>;
    QString scope_,desktop_,view_,revision_;
    Context *context_=nullptr;
    std::vector<Handle> handles_;
    std::map<quint64,Request> pending_;
    quint64 serial_=0,epoch_=0;
    bool busy_=false;

    void reset()
    {
        ++epoch_;
        pending_.clear();
        view_.clear();
        revision_.clear();
        busy_=false;
    }

    void call(const QString &alias,const QString &method,const QJsonObject &object,
              const QString &parent,Callback callback)
    {
        const auto json=wire(object);
        const auto *value=std::get_if<JsonValue>(&json);
        if (!context_ || !value) {
            callback(unavailable);
            return;
        }
        const auto number=++serial_,epoch=epoch_;
        auto pending=context_->call(alias,method,*value,[this,number,epoch,callback](Result<JsonValue> result) {
            pending_.erase(number);
            if (epoch!=epoch_)
                return;
            if (const auto *failure=std::get_if<Error>(&result)) {
                callback(*failure);
            } else {
                const auto parsed=decoded(std::get<JsonValue>(result));
                callback(parsed ? Result<QJsonObject>(*parsed) : unavailable);
            }
        },12000,parent);
        if (auto *error=std::get_if<Error>(&pending))
            callback(*error);
        else
            pending_.emplace(number,std::get<Request>(std::move(pending)));
    }

    void open(const QJsonObject &request,const InvokeContext &invoke,const Responder &reply)
    {
        if (!request.isEmpty() || busy_) {
            finish(reply,invalid);
            return;
        }
        if (!view_.isEmpty()) {
            finish(reply,QJsonObject{{"viewId",view_}});
            return;
        }
        const auto newView="extension-"+QUuid::createUuid().toString(QUuid::Id128);
        const QJsonArray content{
            QJsonObject{{"type","input@1"},{"id","resource"},{"text",""}},
            QJsonObject{{"type","button@1"},{"id","preview"},{"text",QString::fromUtf8(u8"预览选定的 MWTable")},{"action","preview"}},
            QJsonObject{{"type","label@1"},{"id","table"},{"text",QString::fromUtf8(u8"输入已登记文件的项目引用。")}}
        };
        busy_=true;
        call("surface","mount",{{"viewId",newView},{"tree",QJsonObject{{"type","column@1"},{"id","mwtable"},{"children",content}}}},
            invoke.id,[this,newView,reply](Result<QJsonObject> mounted) {
                busy_=false;
                const auto *result=std::get_if<QJsonObject>(&mounted);
                if (!result || !result->value("revision").isString()) {
                    finish(reply,unavailable);
                    return;
                }
                view_=newView;
                revision_=result->value("revision").toString();
                finish(reply,QJsonObject{{"viewId",view_}});
            });
    }

    void action(const QJsonObject &request,const InvokeContext &invoke,const Responder &reply)
    {
        const auto values=request["values"].toObject();
        if (busy_ || view_.isEmpty() || request.size()!=3 || request["viewId"]!=view_ ||
            request["action"]!="preview" || values.size()!=1) {
            finish(reply,invalid);
            return;
        }
        const auto bytes=values["resource"].toString().toUtf8();
        const auto parsed=bytes.size()<=1024 ? JsonValue::parse(bytes) : Result<JsonValue>(invalid);
        const auto *value=std::get_if<JsonValue>(&parsed);
        const auto row=value ? decoded(*value) : std::nullopt;
        if (!row || row->size()!=4 || row->value("projectId")!=scope_ ||
            !reference.match(row->value("resourceId").toString()).hasMatch() ||
            !revision.match(row->value("revision").toString()).hasMatch() ||
            !revision.match(row->value("binding").toString()).hasMatch()) {
            finish(reply,denied);
            return;
        }
        busy_=true;
        auto job=std::make_shared<Job>(Job{*row,{},0,{},invoke,reply});
        call("resources","describe",*row,invoke.id,[this,job](Result<QJsonObject> result){
            const auto *descriptor=std::get_if<QJsonObject>(&result);
            if (!descriptor || job->invoke.cancelled()) {
                fail(job,descriptor ? unavailable : std::get<Error>(result));
                return;
            }
            job->expected=descriptor->value("bytes").toInt();
            job->hash=descriptor->value("sha256").toString();
            if (job->expected<1 || job->expected>65536 || !digest.match(job->hash).hasMatch()) {
                fail(job,invalid);
                return;
            }
            part(job);
        });
    }

    void fail(const std::shared_ptr<Job> &job,const Error &error)
    {
        busy_=false;
        finish(job->reply,error);
    }

    void part(const std::shared_ptr<Job> &job)
    {
        auto request=job->resource;
        const auto offset=job->body.size(),count=qMin(32768,job->expected-offset);
        request.insert("offset",offset);
        request.insert("length",count);
        request.insert("sha256",job->hash);
        call("resources","slice",request,job->invoke.id,[this,job,offset,count](Result<QJsonObject> result) {
            const auto *slice=std::get_if<QJsonObject>(&result);
            const auto encoded=slice ? slice->value("base64").toString().toLatin1() : QByteArray{};
            const auto data=QByteArray::fromBase64(encoded);
            if (!slice || job->invoke.cancelled() || slice->value("offset")!=offset ||
                slice->value("sha256")!=job->hash || data.size()!=count || data.toBase64()!=encoded) {
                fail(job,changed);
                return;
            }
            job->body+=data;
            if (job->body.size()<job->expected)
                part(job);
            else
                preview(job);
        });
    }

    void preview(const std::shared_ptr<Job> &job)
    {
        const auto hash=QCryptographicHash::hash(job->body,QCryptographicHash::Sha256).toHex();
        if (hash!=job->hash.toLatin1()) {
            fail(job,changed);
            return;
        }
        call("format","preview",{{"base64",QString::fromLatin1(job->body.toBase64())},{"sha256",job->hash}},job->invoke.id,
            [this,job](Result<QJsonObject> result) {
                const auto *preview=std::get_if<QJsonObject>(&result);
                if (!preview || job->invoke.cancelled()) {
                    fail(job,preview ? unavailable : std::get<Error>(result));
                    return;
                }
                const auto rows=preview->value("rows").toArray(),headers=preview->value("headers").toArray();
                if (headers.isEmpty() || headers.size()>8 || rows.size()>20) {
                    fail(job,changed);
                    return;
                }
                auto cells=[](const QJsonArray &input) {
                    QStringList values;
                    for (const auto &value : input)
                        values.append(value.toString().left(40));
                    return values.join(" | ");
                };
                auto display=QString("%1 / %2\n%3").arg(rows.size()).arg(preview->value("totalRows").toInt()).arg(cells(headers));
                for (const auto &row : rows)
                    display+="\n"+cells(row.toArray());
                display=display.left(900);
                const auto changes=QJsonArray{QJsonObject{{"id","table"},{"text",display}}};
                call("surface","patch",{{"viewId",view_},{"base",revision_},{"changes",changes}},job->invoke.id,
                    [this,job](Result<QJsonObject> patched) {
                        busy_=false;
                        if (const auto *state=std::get_if<QJsonObject>(&patched))
                            revision_=state->value("revision").toString();
                        finish(job->reply,patched);
                    });
            });
    }
};
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args=serviceArguments(app.arguments(),{"workspace","desktop"});
    if (args.size()!=4 || args[1]!="serve" || !project.match(args[2]).hasMatch() || !identifier.match(args[3]).hasMatch())
        return 2;
    View view(args[2],args[3]);
    return runPlugin(view,{{service},{"surface","resources","format"},{},{}});
}
