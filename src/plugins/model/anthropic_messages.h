#pragma once
#include "plugins/model/stream_contract.h"

namespace mw::model {
class AnthropicMessages {
    using Value = core::JsonValue;

public:
    bool consume(const Value &frame,QString &text)
    {
        text.clear();
        const auto *event = string(frame,"event");
        const auto *data = string(frame,"data");
        if (complete_ || !exact(frame,2) || !event || !data || data->toUtf8().size() > textLimit)
            return false;

        const auto parsed = Value::parse(data->toUtf8());
        const auto *body = std::get_if<Value>(&parsed);
        const auto *type = body ? string(*body,"type") : nullptr;
        if (!type || (*event != "message" && *event != *type))
            return false;
        if (*type == "ping")
            return true;
        if (*type == "error")
            return false;
        if (*type == "message_start")
            return start(*body);
        if (!started_)
            return false;
        if (*type == "message_delta")
            return messageDelta(*body);

        if (*type == "message_stop") {
            complete_ = ended_ && !blockOpen_ && textBytes_ > 0;
            return complete_;
        }
        if (messageDeltaSeen_)
            return false;

        const auto *index = field(*body,"index");
        if (block_ >= 64 || !index || !index->boundedInteger(block_,block_))
            return false;
        if (*type == "content_block_start") {
            const auto *content = field(*body,"content_block");
            if (blockOpen_ || !content || !equals(*content,"type","text"))
                return false;
            blockOpen_ = true;
            return emitText(*content,text);
        }
        if (!blockOpen_)
            return false;
        if (*type == "content_block_delta") {
            const auto *delta = field(*body,"delta");
            return delta && equals(*delta,"type","text_delta") && emitText(*delta,text);
        }
        if (*type == "content_block_stop") {
            blockOpen_ = false;
            ++block_;
            return true;
        }
        return false;
    }

    bool complete() const { return complete_; }
    QString error() const { return QStringLiteral("Invalid, incomplete or unsupported Messages stream"); }

private:
    static bool equals(const Value &value,const QString &key,const QString &expected)
    {
        const auto *actual = string(value,key);
        return actual && *actual == expected;
    }

    bool start(const Value &event)
    {
        const auto *message = field(event,"message");
        if (started_ || !message || !equals(*message,"type","message") || !equals(*message,"role","assistant"))
            return false;
        const auto *identifier = string(*message,"id");
        const auto *content = field(*message,"content");
        const auto *reason = field(*message,"stop_reason");
        // MiniMax also issues numeric-leading hexadecimal message IDs.
        static const QRegularExpression messageId(QStringLiteral(R"(\A[A-Za-z0-9][A-Za-z0-9_-]{0,95}\z)"));
        if (!identifier || !messageId.match(*identifier).hasMatch() || !content || !content->array() || !content->array()->empty() ||
            (reason && reason->type() != Value::Type::Null))
            return false;
        started_ = true;
        return true;
    }

    bool messageDelta(const Value &event)
    {
        const auto *delta = field(event,"delta");
        if (blockOpen_ || !delta || !delta->object())
            return false;
        const auto *reason = field(*delta,"stop_reason");
        const auto *sequence = field(*delta,"stop_sequence");
        if (sequence && sequence->type() != Value::Type::Null)
            return false;
        messageDeltaSeen_ = true;
        if (!reason || reason->type() == Value::Type::Null)
            return true;
        if (ended_ || !equals(*delta,"stop_reason","end_turn"))
            return false;
        ended_ = true;
        return true;
    }

    bool emitText(const Value &value,QString &text)
    {
        const auto *part = string(value,"text");
        if (!part)
            return false;
        textBytes_ += part->toUtf8().size();
        if (textBytes_ > textLimit)
            return false;
        text = *part;
        return true;
    }

    int block_ = 0, textBytes_ = 0;
    bool started_ = false, blockOpen_ = false, messageDeltaSeen_ = false;
    bool ended_ = false, complete_ = false;
};
} // namespace mw::model
