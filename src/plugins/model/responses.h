#pragma once
#include "plugins/model/stream_contract.h"
#include <QSet>

namespace mw::model {
class Responses {
    using Value = core::JsonValue;
    struct Part {
        QString text;
        bool textDone = false, done = false;
        int emitted = 0;
    };
    struct Item {
        QString id;
        bool reasoning, done = false;
        std::vector<Part> parts;
    };
public:
    bool consume(const Value &frame, QString &text)
    {
        text.clear();
        const auto *event = string(frame,"event");
        const auto *data = string(frame,"data");
        if (!exact(frame,2) || !event || !data || sentinel_)
            return false;
        if (*data == "[DONE]" && *event == "message" && completed_) {
            sentinel_ = true;
            return true;
        }
        if (completed_)
            return false;
        const auto parsed = Value::parse(data->toUtf8());
        const auto *body = std::get_if<Value>(&parsed);
        if (!body)
            return false;
        const auto *type = string(*body,"type");
        const auto *sequence = field(*body,"sequence_number");
        if (!type || (*event != "message" && *event != *type) ||
            !sequence || !sequence->boundedInteger(sequence_,sequence_))
            return false;
        ++sequence_;

        if (*type == "response.created" || *type == "response.in_progress" || *type == "response.completed") {
            if (!lifecycle(*type,*body))
                return false;
            if (completed_)
                emitReady(text);
            return true;
        }
        if (responseId_.isEmpty())
            return false;
        if (*type == "error" || *type == "response.failed" || *type == "response.incomplete")
            return false;

        const auto index = position(*body,"output_index");
        if (!index)
            return false;
        if (*type == "response.output_item.added")
            return addItem(*index,*body);
        if (*index >= int(items_.size()) || items_[*index].done)
            return false;
        auto &item = items_[*index];
        if (*type == "response.output_item.done") {
            const auto *value = field(*body,"item");
            if (!value || !matchesItem(item,*value))
                return false;
            item.done = true;
        } else {
            const auto *identifier = string(*body,"item_id");
            if (!identifier || *identifier != item.id)
                return false;
            if (item.reasoning)
                return *type == "response.reasoning_summary_part.added" ||
                    *type == "response.reasoning_summary_part.done" ||
                    *type == "response.reasoning_summary_text.delta" ||
                    *type == "response.reasoning_summary_text.done" ||
                    *type == "response.reasoning_text.delta" || *type == "response.reasoning_text.done";
            if (!partEvent(item,*type,*body))
                return false;
        }
        emitReady(text);
        return true;
    }

    bool complete() const { return completed_; }
    QString error() const { return QStringLiteral("Invalid, incomplete or unsupported Responses stream"); }

private:
    static std::optional<int> position(const Value &value,const QString &key)
    {
        const auto *number = field(value,key);
        return number ? number->boundedInteger(0,63) : std::nullopt;
    }

    static bool equals(const Value &value,const QString &key,const QString &expected)
    {
        const auto *actual = string(value,key);
        return actual && *actual == expected;
    }

    static bool matchesText(const Value *value,const QString &text)
    {
        return value && equals(*value,"type","output_text") && equals(*value,"text",text);
    }

    static bool matchesItem(const Item &item,const Value &value)
    {
        if (!equals(value,"id",item.id))
            return false;
        if (item.reasoning) {
            const auto *status = field(value,"status");
            return equals(value,"type","reasoning") && (!status || status->type() == Value::Type::Null ||
                                                         equals(value,"status","completed"));
        }
        if (!equals(value,"type","message") || !equals(value,"role","assistant") ||
            !equals(value,"status","completed") || item.parts.empty())
            return false;
        const auto *content = field(value,"content");
        const auto *parts = content ? content->array() : nullptr;
        if (!parts || parts->size() != item.parts.size())
            return false;
        for (size_t i=0; i<parts->size(); ++i)
            if (!item.parts[i].done || !matchesText(&parts->at(i),item.parts[i].text))
                return false;
        return true;
    }

    bool finishOutput(const Value::Array &output)
    {
        if (output.size() < items_.size() || output.size() > 64)
            return false;
        for (size_t i=0; i<output.size(); ++i) {
            const auto &value = output[i];
            const auto *identifier = string(value,"id");
            if (!identifier || !id(*identifier))
                return false;
            if (i == items_.size()) {
                if (itemIds_.contains(*identifier))
                    return false;
                itemIds_.insert(*identifier);
                items_.push_back({*identifier,equals(value,"type","reasoning"),false,{}});
            }
            auto &item = items_[i];
            if (item.id != *identifier)
                return false;
            if (item.done || item.reasoning) {
                if (!matchesItem(item,value))
                    return false;
                item.done = true;
                continue;
            }
            const auto *content = field(value,"content");
            const auto *parts = content ? content->array() : nullptr;
            if (!equals(value,"type","message") || !equals(value,"role","assistant") ||
                !equals(value,"status","completed") || !parts || parts->empty() ||
                parts->size() < item.parts.size() || parts->size() > 64)
                return false;
            item.parts.resize(parts->size());
            for (size_t partIndex=0; partIndex<parts->size(); ++partIndex) {
                auto &part = item.parts[partIndex];
                const auto &finalPart = parts->at(partIndex);
                const auto *finalText = string(finalPart,"text");
                if (!finalText || !equals(finalPart,"type","output_text") ||
                    !finalText->startsWith(part.text) || (part.textDone && *finalText != part.text))
                    return false;
                textBytes_ += finalText->toUtf8().size() - part.text.toUtf8().size();
                if (textBytes_ > textLimit)
                    return false;
                part.text = *finalText;
                part.textDone = part.done = true;
            }
            item.done = true;
        }
        return textBytes_ > 0;
    }

    bool lifecycle(const QString &type,const Value &event)
    {
        const auto *response = field(event,"response");
        const auto *identifier = response ? string(*response,"id") : nullptr;
        if (!identifier || !id(*identifier))
            return false;
        if (type == "response.created") {
            if (!responseId_.isEmpty() || !equals(*response,"status","in_progress"))
                return false;
            responseId_ = *identifier;
            return true;
        }
        if (*identifier != responseId_)
            return false;
        if (type == "response.in_progress") {
            if (inProgress_ || !items_.empty() || !equals(*response,"status","in_progress"))
                return false;
            inProgress_ = true;
            return true;
        }

        const auto *value = field(*response,"output");
        const auto *output = value ? value->array() : nullptr;
        if (!equals(*response,"status","completed") || !output || !finishOutput(*output))
            return false;
        completed_ = true;
        return true;
    }

    bool addItem(int index,const Value &body)
    {
        const auto *item = field(body,"item");
        const auto *identifier = item ? string(*item,"id") : nullptr;
        const auto *content = item ? field(*item,"content") : nullptr;
        if (index != int(items_.size()) || !identifier || !id(*identifier) || itemIds_.contains(*identifier))
            return false;
        const bool reasoning = equals(*item,"type","reasoning");
        if (!reasoning && (!equals(*item,"type","message") || !equals(*item,"role","assistant") ||
                           !content || !content->array() || !content->array()->empty()))
            return false;
        itemIds_.insert(*identifier);
        items_.push_back({*identifier,reasoning,false,{}});
        return true;
    }

    bool partEvent(Item &item,const QString &type,const Value &body)
    {
        const auto index = position(body,"content_index");
        if (!index)
            return false;
        if (type == "response.content_part.added") {
            if (*index != int(item.parts.size()) || !matchesText(field(body,"part"),QString{}))
                return false;
            item.parts.emplace_back();
            return true;
        }
        if (*index >= int(item.parts.size()) || item.parts[*index].done)
            return false;
        auto &part = item.parts[*index];
        if (type == "response.output_text.delta") {
            const auto *delta = string(body,"delta");
            if (part.textDone || !delta)
                return false;
            textBytes_ += delta->toUtf8().size();
            if (textBytes_ > textLimit)
                return false;
            part.text += *delta;
            return true;
        }
        if (type == "response.output_text.done" && !part.textDone && equals(body,"text",part.text)) {
            const auto *status = field(body,"status");
            if (status && !equals(body,"status","completed"))
                return false;
            part.textDone = true;
            return true;
        }
        if (type == "response.content_part.done" && part.textDone && matchesText(field(body,"part"),part.text)) {
            part.done = true;
            return true;
        }
        return false;
    }

    void emitReady(QString &text)
    {
        while (nextItem_ < items_.size()) {
            auto &item = items_[nextItem_];
            while (nextPart_ < item.parts.size()) {
                auto &part = item.parts[nextPart_];
                text += part.text.mid(part.emitted);
                part.emitted = part.text.size();
                if (!part.done)
                    return;
                ++nextPart_;
            }
            if (!item.done)
                return;
            ++nextItem_;
            nextPart_ = 0;
        }
    }

    QString responseId_;
    QSet<QString> itemIds_;
    std::vector<Item> items_;
    size_t nextItem_ = 0, nextPart_ = 0;
    int sequence_ = 0, textBytes_ = 0;
    bool completed_ = false, sentinel_ = false, inProgress_ = false;
};
} // namespace mw::model
