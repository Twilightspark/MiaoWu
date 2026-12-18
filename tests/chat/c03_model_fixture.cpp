#include "plugins/model/stream_contract.h"
#include "sdk/plugin_host.h"
#include <QCoreApplication>
#include <QTimer>
#include <cstdlib>

namespace {
using namespace mw::core;
using namespace mw::model;
using namespace mw::sdk;

class FixtureModel final : public Plugin {
public:
    Result<void> activate(Context &context) override
    {
        auto method = context.provide("model.chat@1","generate",
            [this](InvokeContext &invoke,const JsonValue &input,Responder &reply) {
                const auto *messages = field(input,"messages");
                if (!messages || !messages->array() || messages->array()->empty()) {
                    reply.error(ErrorCode::Invalid,"Fixture requires at least one message");
                    return;
                }
                const auto &history = *messages->array();
                const auto *text = string(history.back(),"text");
                if (!text) {
                    reply.error(ErrorCode::Invalid,"Fixture requires text");
                    return;
                }
                const auto prefix = QString::fromUtf8(u8"测试回复 · ");
                const auto tail = QString::fromUtf8(u8" · 输入条数 ")+ QString::number(history.size());
                auto replyDelay=800;
                QTimer::singleShot(400,&timerContext_,[invoke,reply,prefix] {
                    if (!invoke.cancelled())
                        reply.chunk(JsonValue(JsonValue::Object{{"text",JsonValue(prefix)}}));
                });
#ifdef MW_C05_MODEL_FIXTURE
                if (*text == QStringLiteral("C05-model-exit")) {
                    QTimer::singleShot(600,&timerContext_,[] { std::_Exit(42); });
                    return;
                }
                if (text->startsWith(QStringLiteral("Answer the user request using this prior plan as context.\n")) &&
                    text->endsWith(QStringLiteral("F20-task-view-stop: organize synthetic notes.")))
                    replyDelay=6000;
#endif
                QTimer::singleShot(replyDelay,&timerContext_,[invoke,reply,message = *text+tail] {
                    if (invoke.cancelled())
                        return;
                    if (reply.chunk(JsonValue(JsonValue::Object{{"text",JsonValue(message)}})))
                        reply.result(JsonValue(JsonValue::Object{{"finish",JsonValue(QStringLiteral("stop"))}}));
                });
            },true);
        if (const auto *error = std::get_if<Error>(&method))
            return *error;
        method_ = std::get<Handle>(std::move(method));
        return std::monostate{};
    }

    void deactivate(StopReason) override { method_.reset(); }

private:
    QObject timerContext_;
    Handle method_;
};
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    FixtureModel model;
    return runPlugin(model,{{"model.chat@1"},{},{},{}});
}
