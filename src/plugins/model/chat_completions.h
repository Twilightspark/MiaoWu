#pragma once
#include "plugins/model/plan_contract.h"

namespace mw::model {
class ChatCompletions {
public:
    ChatCompletions() = default;
    explicit ChatCompletions(QSet<QString> resources) : plan_(Plan{std::move(resources)}) {}

    bool consume(const core::JsonValue &frame, QString &text)
    {
        using core::JsonValue;
        text.clear();
        const auto *event = string(frame,"event");
        const auto *data = string(frame,"data");
        if (done_ || !exact(frame,2) || !event || *event != "message" || !data)
            return reject("Unexpected Chat Completions event");
        if (*data == "[DONE]") {
            if (!plan_) {
                done_ = stopped_ && textBytes_ > 0;
                return done_ || reject("Chat Completions ended without a text answer");
            }
            return completePlan();
        }
        const auto bytes = data->toUtf8();
        if (bytes.size() > textLimit)
            return reject("Chat Completions event exceeds limit");
        const auto decoded = JsonValue::parse(bytes);
        const auto *payload = std::get_if<JsonValue>(&decoded);
        if (!payload || field(*payload,"error"))
            return reject("Invalid Chat Completions JSON or upstream stream error");
        const auto *value = field(*payload,"choices");
        const auto *choices = value ? value->array() : nullptr;
        if (!choices || choices->size() > 1)
            return reject("Invalid Chat Completions choices");
        if (choices->empty()) {
            const auto *usage = field(*payload,"usage");
            if (!stopped_ || usageSeen_ || !usage || !usage->object())
                return reject("Invalid Chat Completions usage trailer");
            usageSeen_ = true;
            return true;
        }
        if (stopped_)
            return reject("Chat Completions data after stop");
        const auto &choice = choices->front();
        const auto *index = field(choice,"index");
        const auto *delta = field(choice,"delta");
        const auto *finish = field(choice,"finish_reason");
        if (!index || !index->boundedInteger(0,0))
            return reject("Invalid Chat Completions choice index");
        if (finish && finish->type() != JsonValue::Type::Null &&
            (!finish->string() || (*finish->string() != "stop" && (!plan_ || *finish->string() != "tool_calls"))))
            return reject("Chat Completions did not stop normally");
        const bool stop = finish && finish->string();
        if (stop && plan_)
            plan_->toolFinish = *finish->string() == "tool_calls";
        if (stop && (!delta || delta->type() == JsonValue::Type::Null)) {
            stopped_ = true;
            return true;
        }
        if (!delta || !delta->object())
            return reject("Invalid Chat Completions delta object");
        const auto *tools = field(*delta,"tool_calls");
        const auto *refusal = field(*delta,"refusal");
        if ((refusal && refusal->type() != JsonValue::Type::Null && (!refusal->string() || !refusal->string()->isEmpty())) ||
            present(*delta,"function_call") || (plan_ && present(*delta,"server_tool_calls")))
            return reject("Chat Completions tool call or refusal unsupported");
        if (tools && tools->type() != JsonValue::Type::Null) {
            const auto *calls = tools->array();
            if (!calls || (!calls->empty() && (!plan_ || calls->size() != 1 || !toolDelta(calls->front()))))
                return reject("Invalid Chat Completions tool call delta");
        }
        if (const auto *role = field(*delta,"role"); role && role->type()!=JsonValue::Type::Null &&
            (!role->string() || *role->string() != "assistant"))
            return reject("Invalid Chat Completions role");
        if (const auto *content = field(*delta,"content"); content && content->type() != JsonValue::Type::Null) {
            if (!content->string())
                return reject("Invalid Chat Completions text");
            text = *content->string();
        }
        if (stop)
            stopped_ = true;
        textBytes_ += text.toUtf8().size();
        if (textBytes_ > textLimit)
            return reject("Chat Completions answer exceeds limit");
        if (plan_) {
            if (textBytes_ && !plan_->callId.isEmpty())
                return reject("Chat Completions mixed text and tool calls");
            plan_->text += text;
        }
        return true;
    }

    bool complete() const { return done_; }
    QString error() const { return error_; }
    const QString &answer() const { return plan_->text; }
    const std::optional<PlanProposal> &proposal() const { return plan_->proposal; }
    bool attemptedTool() const { return plan_->attemptedTool; }

private:
    struct Plan {
        QSet<QString> resources;
        QString text, callId;
        QByteArray arguments;
        bool toolFinish = false, attemptedTool = false;
        std::optional<PlanProposal> proposal;
    };

    bool toolDelta(const core::JsonValue &call)
    {
        using core::JsonValue;
        plan_->attemptedTool = true;
        const auto *index = field(call,"index");
        const auto *function = field(call,"function");
        if (plan_->resources.isEmpty() || !index || !index->boundedInteger(0,0) || !function ||
            !function->object())
            return false;
        const auto *arguments = field(*function,"arguments");
        if (arguments && arguments->type() != JsonValue::Type::Null) {
            if (!arguments->string() || arguments->string()->size() > 1024)
                return false;
            plan_->arguments += arguments->string()->toUtf8();
            if (plan_->arguments.size() > 1024)
                return false;
        }
        if (!plan_->callId.isEmpty())
            return !present(call,"id") && !present(call,"type") && !present(*function,"name");
        const auto *callId = string(call,"id");
        const auto *type = string(call,"type");
        const auto *name = string(*function,"name");
        if (!callId || !vendorCallId(*callId) || !type || *type != "function" || !name || *name != snapshotTool)
            return false;
        plan_->callId = *callId;
        return true;
    }

    bool completePlan()
    {
        using core::JsonValue;
        if (!stopped_)
            return reject("Chat Completions ended without a finish reason");
        if (!plan_->toolFinish) {
            done_ = plan_->callId.isEmpty() && textBytes_ > 0;
            return done_ || reject("Chat Completions ended without a text answer");
        }
        const auto decoded = JsonValue::parse(plan_->arguments);
        const auto *args = std::get_if<JsonValue>(&decoded);
        const auto *resource = args ? string(*args,"resourceId") : nullptr;
        if (plan_->callId.isEmpty() || !args || !exact(*args,1) || !resource || !plan_->resources.contains(*resource))
            return reject("Chat Completions returned invalid tool arguments");
        plan_->proposal = PlanProposal{plan_->callId,*resource};
        done_ = true;
        return true;
    }

    bool reject(const char *message)
    {
        error_ = QString::fromLatin1(message);
        return false;
    }

    static bool present(const core::JsonValue &value,const QString &key)
    {
        const auto *member = field(value,key);
        return member && member->type() != core::JsonValue::Type::Null;
    }

    int textBytes_ = 0;
    bool stopped_ = false, usageSeen_ = false, done_ = false;
    QString error_;
    std::optional<Plan> plan_;
};
} // namespace mw::model
