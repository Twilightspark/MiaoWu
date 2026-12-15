#include "core/json_value.h"

#include <utility>

namespace mw::core {
namespace {
bool digit(char c) { return c >= '0' && c <= '9'; }

int hexDigit(char c)
{
    if (digit(c))
        return c - '0';
    if (c >= 'a' && c <= 'f')
        return c - 'a' + 10;
    if (c >= 'A' && c <= 'F')
        return c - 'A' + 10;
    return -1;
}
} // namespace

class JsonParser {
public:
    explicit JsonParser(const QByteArray &bytes) : bytes_(bytes) {}

    Result<JsonValue> parse()
    {
        JsonValue parsed;
        if (!value(parsed, 0))
            return error_;
        skipSpace();
        if (position_ != bytes_.size())
            return Error{ErrorCode::Invalid, QStringLiteral("Unexpected trailing JSON content"), position_};
        return parsed;
    }

private:
    bool fail(const char *message)
    {
        error_ = {ErrorCode::Invalid, QString::fromLatin1(message), position_};
        return false;
    }

    char peek() const
    {
        return position_ < bytes_.size() ? bytes_.at(position_) : '\0';
    }

    bool take(char expected)
    {
        if (position_ == bytes_.size() || peek() != expected)
            return false;
        ++position_;
        return true;
    }

    void skipSpace()
    {
        while (peek() == ' ' || peek() == '\t' || peek() == '\r' || peek() == '\n')
            ++position_;
    }

    bool literal(const char *keyword)
    {
        for (; *keyword; ++keyword)
            if (!take(*keyword))
                return fail("Invalid JSON literal");
        return true;
    }

    bool value(JsonValue &out, int depth)
    {
        skipSpace();
        const char next = peek();
        if (next == '{' || next == '[') {
            if (depth >= JsonValue::maxNesting)
                return fail("JSON nesting limit exceeded");
            ++position_;
            return next == '{' ? object(out, depth + 1) : array(out, depth + 1);
        }
        if (next == '"') {
            QString decoded;
            if (!string(decoded))
                return false;
            out = JsonValue(std::move(decoded));
            return true;
        }
        switch (next) {
        case 'n': return literal("null");
        case 't': out = JsonValue(true); return literal("true");
        case 'f': out = JsonValue(false); return literal("false");
        default: return number(out);
        }
    }

    bool number(JsonValue &out)
    {
        const int start = position_;
        take('-');
        if (take('0')) {
            if (digit(peek()))
                return fail("Leading zero in JSON number");
        } else if (!digits()) {
            return fail("Expected JSON value");
        }
        if (take('.') && !digits())
            return fail("Missing JSON fraction");
        if (take('e') || take('E')) {
            if (!take('+'))
                take('-');
            if (!digits())
                return fail("Missing JSON exponent");
        }
        out = JsonValue(JsonValue::Number{bytes_.mid(start, position_ - start)});
        return true;
    }

    bool digits()
    {
        const int start = position_;
        while (digit(peek()))
            ++position_;
        return position_ != start;
    }

    bool object(JsonValue &out, int depth)
    {
        JsonValue::Object members;
        skipSpace();
        if (!take('}')) {
            for (;;) {
                skipSpace();
                const int keyOffset = position_;
                QString key;
                if (!string(key))
                    return false;
                // 比较解码后的键，使直接字符和等价 Unicode 转义命中同一键。
                if (members.find(key) != members.end()) {
                    error_ = {ErrorCode::Invalid, QStringLiteral("Duplicate JSON object key"), keyOffset};
                    return false;
                }
                skipSpace();
                if (!take(':'))
                    return fail("Expected JSON member separator");
                JsonValue member;
                if (!value(member, depth))
                    return false;
                members.emplace(std::move(key), std::move(member));
                skipSpace();
                if (take('}'))
                    break;
                if (!take(','))
                    return fail("Expected JSON object separator");
            }
        }
        out = JsonValue(std::move(members));
        return true;
    }

    bool array(JsonValue &out, int depth)
    {
        JsonValue::Array items;
        skipSpace();
        if (!take(']')) {
            for (;;) {
                JsonValue item;
                if (!value(item, depth))
                    return false;
                items.push_back(std::move(item));
                skipSpace();
                if (take(']'))
                    break;
                if (!take(','))
                    return fail("Expected JSON array separator");
            }
        }
        out = JsonValue(std::move(items));
        return true;
    }

    bool string(QString &out)
    {
        if (!take('"'))
            return fail("Expected JSON string");
        while (position_ != bytes_.size()) {
            const auto c = static_cast<unsigned char>(peek());
            if (take('"'))
                return true;
            if (take('\\')) {
                if (!escape(out))
                    return false;
            } else if (c < 0x20) {
                return fail("Unescaped control character in JSON string");
            } else if (c < 0x80) {
                const int begin = position_++;
                while (position_ < bytes_.size()) {
                    const auto next = static_cast<unsigned char>(bytes_.at(position_));
                    if (next < 0x20 || next >= 0x80 || next == '"' || next == '\\')
                        break;
                    ++position_;
                }
                out.append(QLatin1String(bytes_.constData()+begin,position_-begin));
            } else if (!utf8(out)) {
                return false;
            }
        }
        return fail("Unterminated JSON string");
    }

    bool escape(QString &out)
    {
        if (position_ == bytes_.size())
            return fail("Unterminated JSON escape");
        const char code = bytes_.at(position_++);
        switch (code) {
        case '"': case '\\': case '/': out.append(QLatin1Char(code)); return true;
        case 'b': out.append(QLatin1Char('\b')); return true;
        case 'f': out.append(QLatin1Char('\f')); return true;
        case 'n': out.append(QLatin1Char('\n')); return true;
        case 'r': out.append(QLatin1Char('\r')); return true;
        case 't': out.append(QLatin1Char('\t')); return true;
        case 'u': return unicodeEscape(out);
        default: --position_; return fail("Invalid JSON escape");
        }
    }

    bool codeUnit(ushort &out)
    {
        out = 0;
        for (int i = 0; i < 4; ++i) {
            const int hex = hexDigit(peek());
            if (hex < 0)
                return fail("Invalid JSON Unicode escape");
            out = ushort((out << 4) | hex);
            ++position_;
        }
        return true;
    }

    bool unicodeEscape(QString &out)
    {
        ushort first = 0;
        if (!codeUnit(first))
            return false;
        if (QChar::isLowSurrogate(first))
            return fail("Isolated JSON low surrogate");
        if (QChar::isHighSurrogate(first)) {
            ushort second = 0;
            if (!take('\\') || !take('u'))
                return fail("Missing JSON low surrogate");
            if (!codeUnit(second))
                return false;
            if (!QChar::isLowSurrogate(second))
                return fail("Invalid JSON surrogate pair");
            out.append(QChar(first));
            out.append(QChar(second));
        } else {
            out.append(QChar(first));
        }
        return true;
    }

    bool utf8(QString &out)
    {
        const auto lead = static_cast<unsigned char>(peek());
        int width;
        uint point;
        uint minimum;
        if (lead >= 0xc2 && lead <= 0xdf) {
            width = 2; point = lead & 0x1f; minimum = 0x80;
        } else if (lead >= 0xe0 && lead <= 0xef) {
            width = 3; point = lead & 0x0f; minimum = 0x800;
        } else if (lead >= 0xf0 && lead <= 0xf4) {
            width = 4; point = lead & 0x07; minimum = 0x10000;
        } else {
            return fail("Invalid UTF-8 lead byte");
        }
        if (bytes_.size() - position_ < width)
            return fail("Truncated UTF-8 sequence");
        for (int i = 1; i < width; ++i) {
            const auto byte = static_cast<unsigned char>(bytes_.at(position_ + i));
            if ((byte & 0xc0) != 0x80)
                return fail("Invalid UTF-8 continuation");
            point = (point << 6) | (byte & 0x3f);
        }
        if (point < minimum || point > 0x10ffff || (point >= 0xd800 && point <= 0xdfff))
            return fail("Invalid UTF-8 code point");
        if (point <= 0xffff) {
            out.append(QChar(ushort(point)));
        } else {
            out.append(QChar(QChar::highSurrogate(point)));
            out.append(QChar(QChar::lowSurrogate(point)));
        }
        position_ += width;
        return true;
    }

    const QByteArray &bytes_;
    int position_ = 0;
    Error error_{ErrorCode::Invalid, {}};
};

Result<JsonValue> JsonValue::parse(const QByteArray &utf8)
{
    return JsonParser(utf8).parse();
}
} // namespace mw::core
