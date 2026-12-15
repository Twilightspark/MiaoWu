#pragma once

#include "core/error.h"

#include <QByteArray>
#include <map>
#include <memory>
#include <optional>
#include <vector>

namespace mw::core {
class JsonParser;

class JsonValue {
public:
    using Array = std::vector<JsonValue>;
    using Object = std::map<QString, JsonValue>;

    enum class Type { Null, Boolean, Number, String, Array, Object };
    static constexpr int maxNesting = 32;

    JsonValue() = default;
    JsonValue(const JsonValue &) = default;
    JsonValue &operator=(const JsonValue &) = default;
    explicit JsonValue(bool value);
    JsonValue(const char *) = delete;
    template<typename T, std::enable_if_t<std::is_arithmetic_v<T> && !std::is_same_v<T, bool>, int> = 0>
    JsonValue(T) = delete;
    explicit JsonValue(QString value);
    explicit JsonValue(Array value);
    explicit JsonValue(Object value);
    static JsonValue fromInteger(qint64 value);

    static Result<JsonValue> parse(const QByteArray &utf8);
    Result<QByteArray> toJson() const;

    Type type() const noexcept;
    const bool *boolean() const noexcept;
    const QByteArray *numberLexeme() const noexcept;
    std::optional<int> boundedInteger(int minimum, int maximum) const;
    const QString *string() const noexcept;
    const Array *array() const noexcept;
    const Object *object() const noexcept;

private:
    friend class JsonParser;
    struct Number { QByteArray token; };

    explicit JsonValue(Number number);
    std::variant<std::monostate, bool, Number, QString,
                 std::shared_ptr<const Array>, std::shared_ptr<const Object>> storage_;
};
} // namespace mw::core
