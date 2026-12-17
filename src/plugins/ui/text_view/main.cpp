#include "plugins/model/stream_contract.h"
#include "sdk/plugin_host.h"

#include <QCoreApplication>
#include <QUuid>
#include <functional>

namespace {
using namespace mw::core;
using namespace mw::model;
using namespace mw::sdk;

JsonValue object(JsonValue::Object fields) { return JsonValue(std::move(fields)); }
JsonValue text(const QString &value) { return JsonValue(value); }

class TextView final : public Plugin {
public:
    explicit TextView(QString workspace) : workspace_(std::move(workspace)) {}

    Result<void> activate(Context &context) override
    {
        context_=&context;
        auto page=context.provide("ui.view.text@1","open",[this](InvokeContext &invoke,const JsonValue &params,Responder &reply) {
            open(invoke,params,reply);
        });
        auto action=context.provide("ui.view.text@1","action",[this](InvokeContext &invoke,const JsonValue &params,Responder &reply) {
            navigate(invoke,params,reply);
        });
        auto observer=context.onDisconnect([this]{ reset(); });
        for (auto *result : {&page,&action,&observer}) {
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
    void reset()
    {
        request_.reset();
        owner_.clear();
        view_.clear();
        pages_.clear();
        page_=0;
        opening_=false;
    }

    using Done=std::function<void(Result<JsonValue>)>;

    void call(const QString &alias,const QString &method,JsonValue params,const QString &parent,Done done)
    {
        auto complete=[this,done](Result<JsonValue> result) {
            request_.reset();
            done(std::move(result));
        };
        auto request=context_->call(alias,method,std::move(params),complete,10000,parent);
        if (auto *started=std::get_if<Request>(&request))
            request_.emplace(std::move(*started));
        else
            complete(std::get<Error>(request));
    }

    void open(InvokeContext &invoke,const JsonValue &params,Responder reply)
    {
        if (invoke.scope!=workspace_ || (!owner_.isEmpty() && owner_!=invoke.caller)) {
            reply.error(ErrorCode::Denied,"Document belongs to another surface or workspace");
            return;
        }
        if (!exact(params,0) || opening_) {
            reply.error(opening_ ? ErrorCode::Busy : ErrorCode::Invalid,"Cannot open document now");
            return;
        }
        if (!view_.isEmpty()) {
            reply.result(object({{"viewId",text(view_)}}));
            return;
        }
        opening_=true;
        owner_=invoke.caller;
        call("source","get",object({{"skillId",text("document")}}),invoke.id,
            [this,reply,parent=invoke.id](Result<JsonValue> result) {
                const auto *value=std::get_if<JsonValue>(&result);
                const auto *paragraph=value ? string(*value,"text") : nullptr;
                const auto label=paragraph ? *paragraph : QString::fromUtf8(u8"无法读取已批准的文本。");
                if (paragraph && label.toUtf8().size()>16*1024) {
                    reset();
                    reply.error(ErrorCode::Invalid,"Document exceeds its size bound");
                    return;
                }
                mount(reply,parent,label);
            });
    }

    void mount(Responder reply,const QString &parent,const QString &label)
    {
        const auto view="text-"+QUuid::createUuid().toString(QUuid::WithoutBraces);
        // The surface renders plain text. Display a bounded portion at a time so it fits in the window.
        int offset=0;
        pages_.clear();
        page_=0;
        do {
            int size=qMin(460,label.size()-offset);
            if (offset+size<label.size() && size && label.at(offset+size-1).isHighSurrogate())
                --size;
            pages_.push_back(label.mid(offset,size));
            offset+=size;
        } while (offset<label.size());
        JsonValue::Array children{object({{"type",text("label@1")},{"id",text("document")},
                                          {"text",text(pageText(0))}})};
        if (pages_.size()>1) {
            for (const auto &action : {qMakePair(QStringLiteral("back"),QString::fromUtf8(u8"上一页")),
                                        qMakePair(QStringLiteral("forward"),QString::fromUtf8(u8"下一页"))})
                children.push_back(object({{"type",text("button@1")},{"id",text(action.first)},
                                           {"text",text(action.second)},{"action",text(action.first)}}));
        }
        const auto tree=object({{"type",text("column@1")},{"id",text("textroot")},
                                {"children",JsonValue(std::move(children))}});
        call("surface","mount",object({{"viewId",text(view)},{"tree",tree}}),parent,
            [this,reply,view](Result<JsonValue> result) {
                opening_=false;
                if (const auto *error=std::get_if<Error>(&result)) {
                    owner_.clear();
                    reply.error(error->code,"Text surface could not be mounted");
                    return;
                }
                view_=view;
                revision_="1";
                reply.result(object({{"viewId",text(view_)}}));
            });
    }

    QString pageText(int index) const
    {
        return QString("%1 / %2\n%3").arg(index+1).arg(pages_.size()).arg(pages_.at(index));
    }

    void navigate(InvokeContext &invoke,const JsonValue &params,Responder reply)
    {
        const auto *view=string(params,"viewId");
        const auto *action=string(params,"action");
        const auto *values=field(params,"values");
        if (invoke.scope!=workspace_ || invoke.caller!=owner_ || !view || view_.isEmpty() || *view!=view_) {
            reply.error(ErrorCode::Denied,"Document action is outside its mounted view");
            return;
        }
        if (!exact(params,3) || !action || (*action!="forward" && *action!="back") || !values || !exact(*values,0)) {
            reply.error(ErrorCode::Invalid,"Invalid document navigation");
            return;
        }
        if (opening_) {
            reply.error(ErrorCode::Busy,"Document page is updating");
            return;
        }
        const auto next=qBound(0,page_+(*action=="forward" ? 1 : -1),pages_.size()-1);
        if (page_==next) {
            reply.result(object({}));
            return;
        }
        opening_=true;
        JsonValue::Array changes{object({{"id",text("document")},{"text",text(pageText(next))}})};
        call("surface","patch",object({{"viewId",text(view_)},{"base",text(revision_)},
                                      {"changes",JsonValue(std::move(changes))}}),invoke.id,
            [this,next,reply](Result<JsonValue> result) {
                opening_=false;
                const auto *value=std::get_if<JsonValue>(&result);
                const auto *revision=value ? string(*value,"revision") : nullptr;
                if (!revision) {
                    reply.error(ErrorCode::Unavailable,"Document page could not be updated");
                    return;
                }
                page_=next;
                revision_=*revision;
                reply.result(object({}));
            });
    }

    Context *context_=nullptr;
    QString workspace_,owner_,view_,revision_;
    QStringList pages_;
    int page_=0;
    bool opening_=false;
    std::optional<Request> request_;
    std::vector<Handle> handles_;
};
} // namespace

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args=app.arguments();
    if (args.size()!=2 || !args.at(1).startsWith("--workspace=") || !id(args.at(1).mid(12)))
        return 2;
    TextView plugin(args.at(1).mid(12));
    return runPlugin(plugin,{{"ui.view.text@1"},{"surface","source"},{},{}});
}
