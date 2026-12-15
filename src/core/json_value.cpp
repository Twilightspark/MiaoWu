#include "core/json_value.h"

#include <utility>

namespace mw::core {
JsonValue::JsonValue(bool value) : storage_(value) {}
JsonValue::JsonValue(QString value) : storage_(std::move(value)) {}
JsonValue::JsonValue(Array value) : storage_(std::make_shared<const Array>(std::move(value))) {}
JsonValue::JsonValue(Object value) : storage_(std::make_shared<const Object>(std::move(value))) {}
JsonValue::JsonValue(Number number) : storage_(std::move(number)) {}

JsonValue JsonValue::fromInteger(qint64 value)
{
    return JsonValue(Number{QByteArray::number(value)});
}

JsonValue::Type JsonValue::type() const noexcept
{
    return static_cast<Type>(storage_.index());
}

const bool *JsonValue::boolean() const noexcept { return std::get_if<bool>(&storage_); }
const QString *JsonValue::string() const noexcept { return std::get_if<QString>(&storage_); }

const QByteArray *JsonValue::numberLexeme() const noexcept
{
    const auto *number = std::get_if<Number>(&storage_);
    return number ? &number->token : nullptr;
}

// JSON Schema 的 integer 按数值判断。直接计算十进制位数，避免浮点取整误判。
std::optional<int> JsonValue::boundedInteger(int minimum, int maximum) const
{
    const auto *number = numberLexeme();
    if (!number)
        return std::nullopt;
    const auto &token = *number;
    QByteArray digits;
    int fractional = 0;
    bool afterPoint = false;
    const bool negativeNumber = token.startsWith('-');
    int i = negativeNumber ? 1 : 0;
    for (; i < token.size() && token.at(i) != 'e' && token.at(i) != 'E'; ++i) {
        if (token.at(i) == '.') {
            afterPoint = true;
            continue;
        }
        digits.append(token.at(i));
        if (afterPoint)
            ++fractional;
    }
    int first = 0;
    while (first < digits.size() && digits.at(first) == '0')
        ++first;
    if (first == digits.size())
        return minimum <= 0 && maximum >= 0 ? std::optional<int>(0) : std::nullopt;
    int last = digits.size() - 1;
    while (digits.at(last) == '0')
        --last;

    qint64 exponent = 0;
    if (i < token.size()) {
        ++i;
        const bool negative = token.at(i) == '-';
        if (negative || token.at(i) == '+')
            ++i;
        for (; i < token.size(); ++i) {
            exponent = exponent * 10 + token.at(i) - '0';
            if (exponent > qint64(token.size()) + 10)
                return std::nullopt;
        }
        if (negative)
            exponent = -exponent;
    }
    const qint64 zeros = exponent - fractional + digits.size() - 1 - last;
    if (zeros < 0 || qint64(last - first) + 1 + zeros > 10)
        return std::nullopt;
    qint64 result = 0;
    for (; first <= last; ++first)
        result = result * 10 + digits.at(first) - '0';
    for (qint64 j = 0; j < zeros; ++j)
        result *= 10;
    if (negativeNumber)
        result = -result;
    if (result < minimum || result > maximum)
        return std::nullopt;
    return int(result);
}

const JsonValue::Array *JsonValue::array() const noexcept
{
    const auto *data = std::get_if<std::shared_ptr<const Array>>(&storage_);
    return data ? data->get() : nullptr;
}

const JsonValue::Object *JsonValue::object() const noexcept
{
    const auto *data = std::get_if<std::shared_ptr<const Object>>(&storage_);
    return data ? data->get() : nullptr;
}

namespace {
bool appendString(QByteArray &out, const QString &value)
{
    // QString 可由调用者直接构造。先校验 UTF-16，以免转换时替换孤立代理项。
    for (int i = 0; i < value.size(); ++i) {
        const auto character = value.at(i);
        if (character.isLowSurrogate())
            return false;
        if (character.isHighSurrogate() && (++i == value.size() || !value.at(i).isLowSurrogate()))
            return false;
    }

    static constexpr char hex[] = "0123456789abcdef";
    out.append('"');
    const auto utf8 = value.toUtf8();
    int begin = 0;
    for (int i=0;i<utf8.size();++i) {
        const auto byte = static_cast<unsigned char>(utf8.at(i));
        if (byte >= 0x20 && byte != '"' && byte != '\\')
            continue;
        out.append(utf8.constData()+begin,i-begin);
        if (byte < 0x20)
            out.append("\\u00").append(hex[byte >> 4]).append(hex[byte & 0xf]);
        else
            out.append('\\').append(char(byte));
        begin = i+1;
    }
    out.append(utf8.constData()+begin,utf8.size()-begin);
    out.append('"');
    return true;
}

const char *encode(QByteArray &out, const JsonValue &value, int depth)
{
    switch (value.type()) {
    case JsonValue::Type::Null: out.append("null"); return nullptr;
    case JsonValue::Type::Boolean: out.append(*value.boolean() ? "true" : "false"); return nullptr;
    case JsonValue::Type::Number: out.append(*value.numberLexeme()); return nullptr;
    case JsonValue::Type::String:
        return appendString(out, *value.string()) ? nullptr : "Isolated surrogate in string";
    case JsonValue::Type::Array:
    case JsonValue::Type::Object:
        break;
    }
    if (depth >= JsonValue::maxNesting)
        return "JSON nesting limit exceeded";

    const auto *items = value.array();
    out.append(items ? '[' : '{');
    bool first = true;
    if (items) {
        for (const auto &item : *items) {
            if (!first)
                out.append(',');
            first = false;
            if (const char *error = encode(out, item, depth + 1))
                return error;
        }
    } else {
        for (const auto &member : *value.object()) {
            if (!first)
                out.append(',');
            first = false;
            if (!appendString(out, member.first))
                return "Isolated surrogate in object key";
            out.append(':');
            if (const char *error = encode(out, member.second, depth + 1))
                return error;
        }
    }
    out.append(items ? ']' : '}');
    return nullptr;
}
} // namespace

Result<QByteArray> JsonValue::toJson() const
{
    QByteArray encoded;
    if (const char *error = encode(encoded, *this, 0))
        return Error{ErrorCode::Invalid, QString::fromLatin1(error)};
    return encoded;
}
} // namespace mw::core
