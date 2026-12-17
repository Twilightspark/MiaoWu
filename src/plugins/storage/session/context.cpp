#include "plugins/storage/session/session_log.h"
#include <QRegularExpression>
#include <algorithm>

namespace mw::storage::session {
namespace {
using namespace mw::core;

constexpr quint64 recentRecords=12;
constexpr quint64 checkpointInterval=12;
constexpr int maxExcerptBytes=96;

QString get(const JsonValue &object,const QString &key)
{
    const auto entry=object.object()->find(key);
    return entry==object.object()->end() || !entry->second.string() ? QString{} : *entry->second.string();
}

QString excerpt(const QString &text)
{
    const auto clean=text.simplified();
    if (clean.toUtf8().size()<=maxExcerptBytes)
        return clean;
    int length=qMin(maxExcerptBytes,clean.size()-1);
    while (clean.left(length).toUtf8().size()>maxExcerptBytes-3)
        --length;
    if (length>0 && clean.at(length-1).isHighSurrogate())
        --length;
    return clean.left(length)+QStringLiteral("…");
}
}

core::Result<core::JsonValue> SessionLog::compactContext(const QString &scope,const QString &sessionId,
                                                        const QString &expectedLast)
{
    const auto resolved=sessionPath(scope,sessionId,false);
    if (const auto *error=std::get_if<Error>(&resolved))
        return *error;
    const auto path=std::get<QString>(resolved);
    const auto scanned=scanFile(path,sessionId);
    if (const auto *error=std::get_if<Error>(&scanned))
        return *error;
    const auto &index=*std::get<const Index *>(scanned);
    if (!index.valid || sequence(index.last)!=expectedLast)
        return Error{ErrorCode::Conflict,"Journal changed before context selection"};
    const auto prior=readCheckpoint(scope,sessionId);
    quint64 sealed=0;
    QString previous="new";
    if (const auto *stored=std::get_if<JsonValue>(&prior)) {
        if (!validSequence(get(*stored,"through"),&sealed))
            return Error{ErrorCode::Invalid,"Context checkpoint sequence is invalid"};
        previous=get(*stored,"version");
    } else if (std::get<Error>(prior).code!=ErrorCode::NotFound) {
        return std::get<Error>(prior);
    }
    if (index.last-sealed<recentRecords+checkpointInterval)
        return previous=="new" ? JsonValue(JsonValue::Object{{"through",JsonValue(QStringLiteral("0"))},
                                                            {"summary",JsonValue(QString{})}}) :
                                  std::get<JsonValue>(prior);

    QFile file(path);
    if (!file.open(QIODevice::ReadOnly))
        return Error{ErrorCode::Unavailable,"Cannot read chat history for context selection"};
    const auto limit=index.last-recentRecords;
    QSet<QString> unfinished;
    QStringList earliest,current,latest,priority;
    const QRegularExpression marker(QStringLiteral("^(?:constraint|correction|pending|约束|更正|待办)[:：]"),
                                    QRegularExpression::CaseInsensitiveOption);
    quint64 cutoff=0;
    for (quint64 seq=1;seq<=limit;++seq) {
        const auto loaded=readIndexedEvent(file,index,sessionId,seq);
        if (const auto *error=std::get_if<Error>(&loaded))
            return *error;
        const auto &event=std::get<Event>(loaded);
        if (event.kind=="user") {
            unfinished.insert(event.turnId);
            const auto line=QStringLiteral("#%1 %2").arg(sequence(seq),excerpt(event.text));
            current.append(line);
            if (current.size()>6)
                current.removeAt(2);
        } else if (!unfinished.remove(event.turnId)) {
            return Error{ErrorCode::Invalid,"Chat history contains an unmatched terminal"};
        }
        if (!unfinished.isEmpty())
            continue;
        cutoff=seq;
        for (const auto &line : current) {
            if (marker.match(line.section(' ',1)).hasMatch()) {
                priority.append(line);
                if (priority.size()>8)
                    priority.removeFirst();
            } else if (earliest.size()<2)
                earliest.append(line);
            else {
                latest.append(line);
                if (latest.size()>4)
                    latest.removeFirst();
            }
        }
        current.clear();
    }
    if (cutoff<=sealed)
        return previous=="new" ? JsonValue(JsonValue::Object{{"through",JsonValue(QStringLiteral("0"))},
                                                            {"summary",JsonValue(QString{})}}) :
                                  std::get<JsonValue>(prior);
    file.close();
    const auto digest=prefixDigest(path,sessionId,cutoff);
    if (const auto *error=std::get_if<Error>(&digest))
        return *error;
    const auto through=sequence(cutoff);
    auto selected=earliest+priority+latest;
    std::sort(selected.begin(),selected.end(),[](const QString &a,const QString &b) {
        return a.section(' ',0,0).mid(1).toULongLong()<b.section(' ',0,0).mid(1).toULongLong();
    });
    const auto summary=selected.join('\n');
    const auto published=checkpoint(scope,sessionId,through,previous,std::get<QString>(digest),summary);
    if (const auto *error=std::get_if<Error>(&published))
        return *error;
    return readCheckpoint(scope,sessionId);
}
}
