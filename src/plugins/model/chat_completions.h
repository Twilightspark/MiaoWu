#pragma once
#include "plugins/model/stream_contract.h"

namespace mw::model {
class ChatCompletions {
public:
    bool consume(const core::JsonValue &frame, QString &text)
    {
        using core::JsonValue;
        text.clear();
        const auto *event = string(frame,"event");
        const auto *data = string(frame,"data");
        if (done_ || !exact(frame,2) || !event || *event != "message" || !data)
            return reject("Unexpected Chat Completions event");
        if (*data == "[DONE]") {
            done_ = stopped_ && textBytes_ > 0;
            return done_ || reject("Chat Completions ended without a text answer");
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
            (!finish->string() || *finish->string() != "stop"))
            return reject("Chat Completions did not stop normally");
        const bool stop = finish && finish->string();
        if (stop && (!delta || delta->type() == JsonValue::Type::Null)) {
            stopped_ = true;
            return true;
        }
        if (!delta || !delta->object())
            return reject("Invalid Chat Completions delta object");
        const auto *tools = field(*delta,"tool_calls");
        const auto *refusal = field(*delta,"refusal");
        if ((tools && tools->type() != JsonValue::Type::Null && (!tools->array() || !tools->array()->empty())) ||
            (refusal && refusal->type() != JsonValue::Type::Null && (!refusal->string() || !refusal->string()->isEmpty())) ||
            present(*delta,"function_call"))
            return reject("Chat Completions tool call or refusal unsupported");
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
        return textBytes_ <= textLimit || reject("Chat Completions answer exceeds limit");
    }

    bool complete() const { return done_; }
    QString error() const { return error_; }

private:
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
};
} // namespace mw::model
