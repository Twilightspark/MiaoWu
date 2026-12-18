#include "temporary_log.h"

namespace mw::storage::session {
using namespace core;
namespace {
const Error invalid{ErrorCode::Invalid,"Invalid temporary session event"};
const Error conflict{ErrorCode::Conflict,"Temporary session changed"};
const Error closed{ErrorCode::Unavailable,"Temporary session host is closed"};
const Error full{ErrorCode::Busy,"Temporary session capacity reached"};
constexpr int sessionLimit=32;
constexpr int eventLimit=512;
constexpr int byteLimit=4*1024*1024;
constexpr int idleMs=30*60*1000;

JsonValue page(JsonValue::Array events,bool more)
{
    return JsonValue(JsonValue::Object{{"events",JsonValue(std::move(events))},{"more",JsonValue(more)}});
}
}

TemporaryLog::TemporaryLog(QString)
{
    idle_.setSingleShot(true);
    idle_.setInterval(idleMs);
    QObject::connect(&idle_,&QTimer::timeout,&idle_,[this]{discard();});
}

Result<void> TemporaryLog::open()
{
    discard();
    open_=true;
    return std::monostate{};
}

void TemporaryLog::close()
{
    open_=false;
    idle_.stop();
    discard();
}

void TemporaryLog::discard()
{
    sessions_.clear();
    bytes_=0;
    events_=0;
}

void TemporaryLog::touch() {idle_.start();}

JsonValue TemporaryLog::Event::view() const
{
    return JsonValue(JsonValue::Object{{"sessionId",JsonValue(input.sessionId)},{"operationId",JsonValue(input.operationId)},
        {"turnId",JsonValue(input.turnId)},{"kind",JsonValue(input.kind)},{"text",JsonValue(input.text)},{"seq",JsonValue(seq)}});
}

Result<QString> TemporaryLog::append(const QString &scope,const AppendInput &record)
{
    if (!open_)
        return closed;
    quint64 expected=0;
    const auto textBytes=record.text.toUtf8().size();
    if (!SessionLog::validId(scope) || !SessionLog::validId(record.sessionId) || !SessionLog::validId(record.operationId) ||
        !SessionLog::validId(record.turnId) || record.turnId.toUtf8().size()>80 || !SessionLog::validKind(record.kind) ||
        textBytes>SessionLog::pageBytes || !SessionLog::validSequence(record.expectedSeq,&expected))
        return invalid;
    const auto key=scope+"/"+record.sessionId;
    const auto found=sessions_.constFind(key);
    const auto size=found==sessions_.constEnd() ? 0 : found->size();
    if (found!=sessions_.constEnd()) {
        for (const auto &event : *found) {
            if (event.input.operationId!=record.operationId)
                continue;
            if (event.input.turnId!=record.turnId || event.input.kind!=record.kind || event.input.text!=record.text)
                return conflict;
            touch();
            return event.seq;
        }
    }
    if (expected!=quint64(size))
        return conflict;
    Event event{record,QString::number(size+1),0};
    const auto packed=event.view().toJson();
    const auto bytes=std::get_if<QByteArray>(&packed);
    if (!bytes || bytes->size()>SessionLog::maxResponseDataBytes-64)
        return invalid;
    if (events_>=eventLimit || bytes_+bytes->size()>byteLimit || (!size && sessions_.size()>=sessionLimit))
        return full;
    event.bytes=bytes->size();
    sessions_[key].append(event);
    bytes_+=event.bytes;
    ++events_;
    touch();
    return event.seq;
}

Result<JsonValue> TemporaryLog::lookup(const QString &scope,const QString &session,const QString &operation)
{
    if (!open_)
        return closed;
    if (!SessionLog::validId(scope) || !SessionLog::validId(session) || !SessionLog::validId(operation))
        return invalid;
    const auto found=sessions_.constFind(scope+"/"+session);
    if (found!=sessions_.constEnd())
        for (const auto &event : *found)
            if (event.input.operationId==operation) {
                touch();
                return JsonValue(JsonValue::Object{{"found",JsonValue(true)},{"event",event.view()}});
            }
    return JsonValue(JsonValue::Object{{"found",JsonValue(false)}});
}

Result<JsonValue> TemporaryLog::list(const QString &scope,const QString &session,const QString &after,int limit)
{
    if (!open_)
        return closed;
    quint64 cursor=0;
    if (!SessionLog::validId(scope) || !SessionLog::validId(session) || !SessionLog::validSequence(after,&cursor) ||
        limit<1 || limit>100)
        return invalid;
    const auto found=sessions_.constFind(scope+"/"+session);
    if (found==sessions_.constEnd() || cursor>=quint64(found->size()))
        return page({},false);
    JsonValue::Array events;
    int bytes=32,text=0;
    while (cursor<quint64(found->size()) && events.size()<size_t(limit)) {
        const auto &event=found->at(int(cursor));
        text+=event.input.text.toUtf8().size();
        bytes+=event.bytes+1;
        if (text>SessionLog::pageBytes || bytes>SessionLog::maxResponseDataBytes)
            break;
        events.push_back(event.view());
        ++cursor;
    }
    touch();
    return page(std::move(events),cursor<quint64(found->size()));
}
}
