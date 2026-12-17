#pragma once

#include "core/json_value.h"
#include <QCryptographicHash>
#include <QMap>
#include <QRegularExpression>
#include <QSet>
#include <QStringList>
#include <QtEndian>

namespace mw::action {
using core::JsonValue;

inline const QString operation = QStringLiteral("snapshot.read");
inline const QString dispatchService = QStringLiteral("action.dispatch@1");
inline const QString ledgerService = QStringLiteral("action.ledger@1");
inline const QString auditService = QStringLiteral("action.audit@1");
inline const QString approvalService = QStringLiteral("action.approval@1");

inline JsonValue object(JsonValue::Object fields = {}) { return JsonValue(std::move(fields)); }
inline JsonValue str(const QString &value) { return JsonValue(value); }
inline const JsonValue *field(const JsonValue &value, const QString &name)
{
    const auto *fields = value.object();
    if (!fields)
        return nullptr;
    const auto it = fields->find(name);
    return it == fields->end() ? nullptr : &it->second;
}
inline QString string(const JsonValue &value, const QString &name)
{
    const auto *member = field(value,name);
    return member && member->string() ? *member->string() : QString{};
}
inline bool exact(const JsonValue &value, std::size_t count)
{
    return value.object() && value.object()->size() == count;
}
inline bool id(const QString &value)
{
    static const QRegularExpression pattern(QStringLiteral(R"(\A[A-Za-z][A-Za-z0-9_-]{0,63}\z)"));
    return pattern.match(value).hasMatch();
}
inline bool digest(const QString &value)
{
    static const QRegularExpression pattern(QStringLiteral(R"(\A[0-9a-f]{64}\z)"));
    return pattern.match(value).hasMatch();
}
inline QString hash(const QByteArray &value)
{
    return QString::fromLatin1(QCryptographicHash::hash(value, QCryptographicHash::Sha256).toHex());
}
inline QString fingerprint(const QStringList &fields)
{
    QByteArray encoded;
    for (const auto &field : fields) {
        const auto content = field.toUtf8();
        char length[4];
        qToBigEndian(quint32(content.size()), length);
        encoded.append(length,4);
        encoded.append(content);
    }
    return hash(encoded);
}
inline std::optional<QMap<QString,QString>> options(const QStringList &arguments, QSet<QString> required)
{
    QMap<QString,QString> values;
    for (const auto &arg : arguments.mid(1)) {
        const auto split = arg.indexOf('=');
        if (!arg.startsWith("--") || split < 3)
            return {};
        const auto key = arg.mid(2, split-2);
        if (!required.remove(key) || arg.size() == split+1)
            return {};
        values.insert(key,arg.mid(split+1));
    }
    return required.isEmpty() ? std::optional<QMap<QString,QString>>(std::move(values)) : std::nullopt;
}
inline bool observedOutcome(const QString &value)
{
    return digest(value) || value == "INVALID" || value == "DENIED" || value == "NOT_FOUND" || value == "CONFLICT";
}
inline bool validSnapshot(const JsonValue &value,const QString &op,const QString &resource,const QString &sha)
{
    const auto *bytes = field(value,"bytes"), *text = field(value,"text");
    if (!exact(value,5) || string(value,"operationId") != op || string(value,"resourceId") != resource ||
        string(value,"sha256") != sha || !bytes || !text || !text->string() || text->string()->contains(QChar(0)))
        return false;
    const auto length = bytes->boundedInteger(0,16384);
    const auto raw = text->string()->toUtf8();
    if (!length)
        return false;
    if (*length == raw.size())
        return hash(raw) == sha;
    return *length == raw.size()+3 && hash(QByteArray("\xef\xbb\xbf")+raw) == sha;
}
}
