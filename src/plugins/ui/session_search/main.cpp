#include "plugins/model/stream_contract.h"
#include "sdk/plugin_host.h"

#include <QCoreApplication>
#include <QUuid>
#include <functional>

namespace {
using namespace mw::core;
using namespace mw::model;
using namespace mw::sdk;

JsonValue object(JsonValue::Object fields={}) { return JsonValue(std::move(fields)); }
JsonValue text(const QString &value) { return JsonValue(value); }
QString get(const JsonValue &value,const QString &key)
{
    const auto *entry=string(value,key);
    return entry ? *entry : QString();
}

class SearchPage final : public Plugin {
public:
    SearchPage(QString workspace,QString session)
        : workspace_(std::move(workspace)),session_(std::move(session)) {}

    Result<void> activate(Context &context) override
    {
        context_=&context;
        auto opening=context.provide("ui.view.search@1","open",
            [this](InvokeContext &invoke,const JsonValue &params,Responder &reply) {
                open(invoke,params,reply);
            });
        auto action=context.provide("ui.view.search@1","action",
            [this](InvokeContext &invoke,const JsonValue &params,Responder &reply) {
                search(invoke,params,reply);
            });
        auto disconnect=context.onDisconnect([this]{ reset(); });
        for (auto *result : {&opening,&action,&disconnect}) {
            if (auto *error=std::get_if<Error>(result))
                return *error;
            handles_.push_back(std::get<Handle>(std::move(*result)));
        }
        return std::monostate{};
    }

    void deactivate(StopReason) override
    {
        reset();
        handles_.clear();
        context_=nullptr;
    }

private:
    using Done=std::function<void(Result<JsonValue>)>;

    void reset()
    {
        request_.reset();
        owner_.clear();
        view_.clear();
        busy_=false;
    }

    void call(const QString &alias,const QString &method,JsonValue params,QString parent,Done done)
    {
        auto complete=[this,done](Result<JsonValue> result) {
            request_.reset();
            done(std::move(result));
        };
        auto request=context_->call(alias,method,std::move(params),complete,15000,parent);
        if (auto *started=std::get_if<Request>(&request))
            request_.emplace(std::move(*started));
        else
            complete(std::get<Error>(request));
    }

    void open(InvokeContext &invoke,const JsonValue &params,Responder reply)
    {
        if (invoke.scope!=workspace_ || (!owner_.isEmpty() && owner_!=invoke.caller)) {
            reply.error(ErrorCode::Denied,"Search belongs to another surface or workspace");
            return;
        }
        if (!exact(params,0) || busy_) {
            reply.error(busy_ ? ErrorCode::Busy : ErrorCode::Invalid,"Cannot open search now");
            return;
        }
        if (!view_.isEmpty()) {
            reply.result(object({{"viewId",text(view_)}}));
            return;
        }
        const auto node=[](QString type,QString id,QString label,QString action={}) {
            JsonValue::Object value{{"type",text(type)},{"id",text(id)},{"text",text(label)}};
            if (!action.isEmpty())
                value.emplace("action",text(action));
            return object(std::move(value));
        };
        JsonValue::Array children{
            node("label@1","title",QString::fromUtf8(u8"当前会话搜索")),
            node("input@1","query",{}),
            node("button@1","search",QString::fromUtf8(u8"搜索"),"search"),
            node("button@1","next",QString::fromUtf8(u8"继续查找"),"next"),
            node("label@1","matches",{})};
        const auto tree=object({{"type",text("column@1")},{"id",text("root")},
                                {"children",JsonValue(std::move(children))}});
        const auto view="search-"+QUuid::createUuid().toString(QUuid::WithoutBraces);
        busy_=true;
        owner_=invoke.caller;
        call("surface","mount",object({{"viewId",text(view)},{"tree",tree}}),invoke.id,
            [this,reply,view](Result<JsonValue> result) {
                busy_=false;
                auto *mounted=std::get_if<JsonValue>(&result);
                if (!mounted || get(*mounted,"revision")!="1") {
                    owner_.clear();
                    reply.error(ErrorCode::Unavailable,"Search surface could not be mounted");
                    return;
                }
                view_=view;
                revision_="1";
                query_.clear();
                more_=false;
                reply.result(object({{"viewId",text(view_)}}));
            });
    }

    void search(InvokeContext &invoke,const JsonValue &params,Responder reply)
    {
        if (invoke.scope!=workspace_ || invoke.caller!=owner_ || view_.isEmpty() ||
            get(params,"viewId")!=view_) {
            reply.error(ErrorCode::Denied,"Search action is outside its mounted view");
            return;
        }
        const auto action=get(params,"action");
        if (action=="change") {
            reply.result(object());
            return;
        }
        const auto *values=field(params,"values");
        const auto query=values ? get(*values,"query").trimmed() : QString();
        if (!exact(params,3) || !values || !exact(*values,1) || query.isEmpty() ||
            query.size()>128 || (action!="search" && action!="next") ||
            (action=="next" && (!more_ || query!=query_))) {
            reply.error(ErrorCode::Invalid,"Enter a search term or start a new search");
            return;
        }
        if (busy_) {
            reply.error(ErrorCode::Busy,"Search page is loading");
            return;
        }
        busy_=true;
        const auto after=action=="next" ? cursor_ : QStringLiteral("0");
        call("read","list",object({{"sessionId",text(session_)},{"after",text(after)},
                                  {"limit",JsonValue::fromInteger(8)}}),invoke.id,
            [this,reply,query,after,parent=invoke.id](Result<JsonValue> result) {
                display(reply,query,after,parent,std::move(result));
            });
    }

    void display(Responder reply,const QString &query,QString after,const QString &parent,
                 Result<JsonValue> result)
    {
        const auto *value=std::get_if<JsonValue>(&result);
        const auto *events=value ? field(*value,"events") : nullptr;
        const auto *more=value ? field(*value,"more") : nullptr;
        if (!events || !events->array() || events->array()->size()>8 || !more || !more->boolean() ||
            (*more->boolean() && events->array()->empty())) {
            busy_=false;
            reply.error(ErrorCode::Unavailable,"Search could not read this history page");
            return;
        }
        QString matches;
        for (const auto &event : *events->array()) {
            after=get(event,"seq");
            const auto line=get(event,"text");
            const auto index=line.indexOf(query,0,Qt::CaseInsensitive);
            if (index>=0)
                matches+=QString("#%1  %2\n").arg(after,line.mid(qMax(index-24,0),query.size()+56));
        }
        if (matches.isEmpty())
            matches=QString::fromUtf8(u8"这一页没有匹配项。");
        matches+=*more->boolean() ? QString::fromUtf8(u8"\n可以继续查找。") : QString::fromUtf8(u8"\n已到会话末尾。");
        JsonValue::Array changes{object({{"id",text("matches")},{"text",text(matches)}})};
        const bool hasMore=*more->boolean();
        call("surface","patch",object({{"viewId",text(view_)},{"base",text(revision_)},
                                      {"changes",JsonValue(std::move(changes))}}),parent,
            [this,reply,query,after,hasMore](Result<JsonValue> updated) {
                busy_=false;
                if (const auto *value=std::get_if<JsonValue>(&updated)) {
                    revision_=get(*value,"revision");
                    query_=query;
                    cursor_=after;
                    more_=hasMore;
                    reply.result(object());
                } else {
                    const auto &error=std::get<Error>(updated);
                    reply.error(error.code,error.message);
                }
            });
    }

    QString workspace_,session_,owner_,view_,revision_,query_,cursor_;
    bool busy_=false,more_=false;
    Context *context_=nullptr;
    std::optional<Request> request_;
    std::vector<Handle> handles_;
};
} // namespace

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args=app.arguments();
    if (args.size()!=3 || !args.at(1).startsWith("--session=") || !id(args.at(1).mid(10)) ||
        !args.at(2).startsWith("--workspace=") || !id(args.at(2).mid(12)))
        return 2;
    SearchPage plugin(args.at(2).mid(12),args.at(1).mid(10));
    return runPlugin(plugin,{{"ui.view.search@1"},{"surface","read"},{},{}});
}
