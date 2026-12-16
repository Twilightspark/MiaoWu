#pragma once

#include "plugins/model/stream_contract.h"
#include <QTextCodec>

namespace mw::model {
class SseDecoder {
public:
    // The receiver returns false when its stream can no longer accept a chunk.
    template<class Receiver>
    bool feed(const QByteArray &bytes, Receiver receive)
    {
        for (const char byte : bytes) {
            if (skipLf_) {
                skipLf_ = false;
                if (byte == '\n')
                    continue;
            }
            if (byte != '\r' && byte != '\n') {
                if (line_.size() >= lineLimit)
                    return false;
                line_.append(byte);
                continue;
            }
            skipLf_ = byte == '\r';
            if (initial_) {
                initial_ = false;
                if (line_.startsWith("\xef\xbb\xbf"))
                    line_.remove(0,3);
            }
            if (!line(line_,receive))
                return false;
            line_.clear();
        }
        return true;
    }

    bool complete() const { return line_.isEmpty() && !hasData_ && event_.isEmpty(); }

private:
    template<class Receiver>
    bool line(const QByteArray &bytes, Receiver &receive)
    {
        QTextCodec::ConverterState state(QTextCodec::IgnoreHeader);
        const auto input = QTextCodec::codecForName("UTF-8")->toUnicode(bytes.constData(),bytes.size(),&state);
        if (state.invalidChars || state.remainingChars)
            return false;
        if (input.isEmpty()) {
            if (hasData_ && !receive(event_.isEmpty() ? QStringLiteral("message") : event_,data_))
                return false;
            hasData_ = false;
            event_.clear();
            data_.clear();
            dataBytes_ = 0;
            return true;
        }
        if (input.startsWith(':'))
            return true;
        const auto separator = input.indexOf(':');
        const auto name = separator < 0 ? input : input.left(separator);
        auto value = separator < 0 ? QString{} : input.mid(separator+1);
        if (value.startsWith(' '))
            value.remove(0,1);
        if (name == "event") {
            if (value.size() > 96 || value.contains(QChar::Null))
                return false;
            event_ = value;
        } else if (name == "data") {
            dataBytes_ += value.toUtf8().size() + (hasData_ ? 1 : 0);
            if (dataBytes_ > textLimit)
                return false;
            if (hasData_)
                data_ += '\n';
            data_ += value;
            hasData_ = true;
        }
        return true;
    }

    QByteArray line_;
    QString event_,data_;
    int dataBytes_ = 0;
    bool skipLf_ = false, initial_ = true, hasData_ = false;
};
} // namespace mw::model
