#include "kernel/update_transaction.h"
#include "core/json_value.h"

#include <QCryptographicHash>
#include <QDir>
#include <QDirIterator>
#include <QFile>
#include <QFileInfo>
#include <QRegularExpression>
#include <QSysInfo>
#include <limits>

namespace mw::kernel {
using namespace core;
namespace {
constexpr qint64 maxJsonBytes = 1024*1024;
Error error(ErrorCode code,const char *text) { return {code,QString::fromLatin1(text)}; }

Result<QByteArray> readSmall(const QString &path)
{
    QFileInfo info(path);
    if (info.isSymLink() || (info.exists() && !info.isFile()))
        return error(ErrorCode::Denied,"Unsafe transaction file");
    QFile file(path);
    if (!file.open(QIODevice::ReadOnly))
        return error(info.exists() ? ErrorCode::Unavailable : ErrorCode::NotFound,"Cannot read transaction file");
    auto bytes = file.read(maxJsonBytes+1);
    if (bytes.size() > maxJsonBytes || file.error() != QFileDevice::NoError)
        return error(ErrorCode::Unavailable,"Transaction file exceeds readable bounds");
    return bytes;
}

QString string(const JsonValue::Object &obj,const QString &name)
{
    const auto it = obj.find(name);
    return it != obj.end() && it->second.string() ? *it->second.string() : QString{};
}

bool id(const QString &value)
{
    static const QRegularExpression shape(QStringLiteral("\\A[A-Za-z][A-Za-z0-9_-]{0,95}\\z"));
    return shape.match(value).hasMatch();
}

bool digest(const QByteArray &value)
{
    return value.size() == 64 && QByteArray::fromHex(value).toHex() == value;
}

bool relative(const QString &value)
{
#ifdef Q_OS_WIN
    if (value == QStringLiteral("libstdc++-6.dll"))
        return true;
#endif
    for (const auto &part : value.split('/')) {
        static const QRegularExpression shape(QStringLiteral("\\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}\\z"));
        if (!shape.match(part).hasMatch() || part.endsWith('.') || part.contains(".."))
            return false;
    }
    return true;
}

QString bundle(const QString &root,const QString &release)
{
    return root+QStringLiteral("/bundles/")+release;
}

QByteArray fingerprint(const Release &row)
{
    QCryptographicHash hash(QCryptographicHash::Sha256);
    for (const auto &part : QStringList{row.id,row.platform,row.dataFormat,row.entry}) {
        hash.addData(part.toUtf8());
        hash.addData("\0",1);
    }
    for (auto it = row.files.cbegin();it != row.files.cend();++it) {
        hash.addData(it.key().toUtf8());
        hash.addData("\0",1);
        hash.addData(it.value());
    }
    return hash.result().toHex();
}

JsonValue snapshot(const Selection &slot)
{
    if (!slot.generation)
        return {};
    return JsonValue(JsonValue::Object{{"generation",JsonValue(QString::number(slot.generation))},
        {"release",JsonValue(slot.release)},{"digest",JsonValue(QString::fromLatin1(slot.digest))}});
}

Result<Selection> parseSelection(const JsonValue &value)
{
    const auto *obj = value.object();
    if (!obj || obj->size() != 3)
        return error(ErrorCode::Invalid,"Invalid selection shape");
    const auto gen = string(*obj,"generation");
    const auto number = gen.toULongLong();
    const auto name = string(*obj,"release");
    const auto hash = string(*obj,"digest").toLatin1();
    if (!number || gen != QString::number(number) || !id(name) || !digest(hash))
        return error(ErrorCode::Invalid,"Invalid selection fields");
    return Selection{number,name,hash};
}

Result<void> writeJson(const QString &path,const JsonValue &value,platform::AtomicObserver observer = {})
{
    const auto encoded = value.toJson();
    if (const auto *e = std::get_if<Error>(&encoded))
        return *e;
    return platform::replaceFile(path,std::get<QByteArray>(encoded),std::move(observer));
}
}

UpdateTransaction::UpdateTransaction(QString root,QString platformName,QString dataFormat,QMap<QString,Release> approved)
    : root_(QDir(root).absolutePath()),platform_(std::move(platformName)),dataFormat_(std::move(dataFormat)),
      approved_(std::move(approved)),lease_(root_+"/instance.lock")
{
    lease_.setStaleLockTime(0);
}

Result<void> UpdateTransaction::acquire()
{
    if (!QFileInfo(root_).isDir() || QFileInfo(root_).canonicalFilePath() != root_)
        return error(ErrorCode::Denied,"Update root must be an existing canonical directory");
    if (!lease_.tryLock(0))
        return error(ErrorCode::Busy,"Installation instance is already locked");
    return std::monostate{};
}

Result<Release> UpdateTransaction::verify(const Selection &selection) const
{
    const auto row = approved_.constFind(selection.release);
    if (row == approved_.cend() || row->id != selection.release || !id(row->id) || !row->approved ||
        row->platform != platform_ || platform_.isEmpty() || row->dataFormat != dataFormat_ ||
        dataFormat_.isEmpty() || fingerprint(*row) != selection.digest)
        return error(ErrorCode::Denied,"Release not verified for current platform and data");
    const auto folder = bundle(root_,row->id);
    if (QFileInfo(folder).canonicalFilePath() != folder || !row->files.contains(row->entry) ||
        !row->files.contains("lock.json") || !QFileInfo(folder+"/"+row->entry).isExecutable())
        return error(ErrorCode::Denied,"Release missing trusted entry or lock");
    QSet<QString> seen;
    QDirIterator entries(folder,QDir::AllEntries | QDir::NoDotAndDotDot | QDir::Hidden | QDir::System,
                         QDirIterator::Subdirectories);
    while (entries.hasNext()) {
        const auto path = entries.next();
        const auto info = entries.fileInfo();
        if (info.isSymLink() || info.canonicalFilePath() != path)
            return error(ErrorCode::Denied,"Release contains a redirected path");
        if (info.isDir())
            continue;
        const auto name = path.mid(folder.size()+1);
        const auto expected = row->files.constFind(name);
        if (!info.isFile() || !relative(name) || expected == row->files.cend() || !digest(*expected))
            return error(ErrorCode::Denied,"Unexpected release file");
        QFile file(path);
        QCryptographicHash hasher(QCryptographicHash::Sha256);
        if (!file.open(QIODevice::ReadOnly) || !hasher.addData(&file) ||
            hasher.result().toHex() != *expected)
            return error(ErrorCode::Denied,"Release file differs from approved digest");
        seen.insert(name);
    }
    if (seen.size() != row->files.size())
        return error(ErrorCode::Denied,"Release files missing");
    return *row;
}

Result<UpdateTransaction::Journal> UpdateTransaction::journal() const
{
    const auto bytes = readSmall(root_+"/transaction.json");
    if (const auto *e = std::get_if<Error>(&bytes))
        return *e;
    const auto parsed = JsonValue::parse(std::get<QByteArray>(bytes));
    const auto *value = std::get_if<JsonValue>(&parsed);
    const auto *obj = value ? value->object() : nullptr;
    if (!obj || obj->size() != 4 || !obj->count("old") || !obj->count("candidate") || !obj->count("slots"))
        return error(ErrorCode::Conflict,"Unverified transaction journal");
    const auto state = string(*obj,"phase");
    if (state != "PREPARED" && state != "COMPLETED")
        return error(ErrorCode::Conflict,"Unknown transaction phase");
    const auto next = parseSelection(obj->at("candidate"));
    const auto before = obj->at("old").type() == JsonValue::Type::Null ? Result<Selection>(Selection{}) :
                        parseSelection(obj->at("old"));
    const auto *newSlot = std::get_if<Selection>(&next);
    const auto *oldSlot = std::get_if<Selection>(&before);
    const auto *affectedSlots = obj->at("slots").array();
    if (!newSlot || !oldSlot || !affectedSlots || oldSlot->generation >= newSlot->generation)
        return error(ErrorCode::Conflict,"Invalid journal generations");
    QStringList affected;
    for (const auto &item : *affectedSlots) {
        if (!item.string() || !id(*item.string()) || affected.contains(*item.string()))
            return error(ErrorCode::Conflict,"Invalid journal affectedSlots");
        affected.append(*item.string());
    }
    return Journal{*oldSlot,*newSlot,affected,state=="COMPLETED"};
}

Result<void> UpdateTransaction::writeJournal(const Journal &record) const
{
    JsonValue::Array affected;
    for (const auto &slot : record.affectedSlots)
        affected.emplace_back(slot);
    return writeJson(root_+"/transaction.json",JsonValue(JsonValue::Object{
        {"old",snapshot(record.old)},{"candidate",snapshot(record.candidate)},{"slots",JsonValue(std::move(affected))},
        {"phase",JsonValue(record.completed ? QStringLiteral("COMPLETED") : QStringLiteral("PREPARED"))}}));
}

Result<void> UpdateTransaction::writeActive(const Selection &selection,const Maintenance *hooks) const
{
    return writeJson(root_+"/active.json",snapshot(selection),[hooks](platform::AtomicPoint phase) {
        if (!hooks || !hooks->observe)
            return;
        switch (phase) {
        case platform::AtomicPoint::Written: hooks->observe(UpdatePoint::PointerWritten); break;
        case platform::AtomicPoint::Flushed: hooks->observe(UpdatePoint::PointerFlushed); break;
        case platform::AtomicPoint::Replaced: hooks->observe(UpdatePoint::PointerReplaced); break;
        }
    });
}

Result<Selection> UpdateTransaction::recover()
{
    if (!lease_.isLocked())
        return error(ErrorCode::Busy,"Instance lock required");
    const auto recorded = journal();
    const auto active = readSmall(root_+"/active.json");
    const auto *r = std::get_if<Journal>(&recorded);
    const auto *bytes = std::get_if<QByteArray>(&active);
    if (!r) {
        const auto &e = std::get<Error>(recorded);
        if (e.code == ErrorCode::NotFound && !bytes && std::get<Error>(active).code == ErrorCode::NotFound)
            return error(ErrorCode::NotFound,"Installation is empty");
        return error(ErrorCode::Conflict,"Selection cannot be verified without its journal");
    }
    if (bytes) {
        const auto parsed = JsonValue::parse(*bytes);
        if (const auto *object = std::get_if<JsonValue>(&parsed)) {
            const auto selected = parseSelection(*object);
            if (const auto *slot = std::get_if<Selection>(&selected)) {
                if (!(*slot == r->candidate) && !(*slot == r->old))
                    return error(ErrorCode::Conflict,"Unknown generation or conflicting digest");
                const auto checked = verify(*slot);
                return std::holds_alternative<Release>(checked) ? selected : Result<Selection>(std::get<Error>(checked));
            }
            // 完整 JSON 中的有效代际不能作为损坏指针静默降级。
            if (object->object() && object->object()->count("generation"))
                return error(ErrorCode::Conflict,"Invalid selection with declared generation");
        }
    } else if (std::get<Error>(active).code != ErrorCode::NotFound) {
        return std::get<Error>(active);
    }

    if (!r->old.generation)
        return !bytes && !r->completed ? error(ErrorCode::NotFound,"First install not committed") :
                                        error(ErrorCode::Conflict,"No verified fallback");
    const auto old = verify(r->old);
    if (const auto *e = std::get_if<Error>(&old))
        return *e;
    if (r->candidate.generation == std::numeric_limits<quint64>::max())
        return error(ErrorCode::Conflict,"Generation exhausted");
    auto restored = r->old;
    restored.generation = r->candidate.generation+1;
    const auto note = writeJournal({r->old,restored,r->affectedSlots,false});
    if (const auto *e = std::get_if<Error>(&note))
        return *e;
    const auto applied = writeActive(restored);
    if (const auto *e = std::get_if<Error>(&applied))
        return *e;
    return restored;
}

Result<Selection> UpdateTransaction::update(const QString &release,const QStringList &affected,
                                           const Maintenance &maintenance)
{
    if (!lease_.isLocked() || onlineInFlight_)
        return error(ErrorCode::Busy,"Exclusive maintenance transaction required");
    const auto previous = recover();
    Selection old;
    if (const auto *p = std::get_if<Selection>(&previous))
        old = *p;
    else if (std::get<Error>(previous).code != ErrorCode::NotFound)
        return std::get<Error>(previous);
    QSet<QString> affectedSlots;
    for (const auto &slot : affected) {
        if (!id(slot) || affectedSlots.contains(slot))
            return error(ErrorCode::Invalid,"Unexpected affected slot");
        affectedSlots.insert(slot);
    }
    const auto row = approved_.constFind(release);
    const auto recorded = journal();
    quint64 highest = old.generation;
    if (const auto *r = std::get_if<Journal>(&recorded))
        highest = qMax(highest,r->candidate.generation);
    if (highest == std::numeric_limits<quint64>::max() || row == approved_.cend())
        return error(ErrorCode::Denied,"Candidate unknown or generation exhausted");
    const Selection next{highest+1,release,fingerprint(*row)};
    const auto candidate = verify(next);
    const auto *verified = std::get_if<Release>(&candidate);
    if (!verified)
        return std::get<Error>(candidate);
    if (old.release == next.release && old.digest == next.digest)
        return old;
    if (affected.isEmpty() || !maintenance.quiesce || !maintenance.verifyIsolated ||
        (old.generation && !maintenance.resumeOld))
        return error(ErrorCode::Invalid,"Maintenance hooks and affected affectedSlots required");
    if (const auto result = writeJournal({old,next,affected,false}); std::holds_alternative<Error>(result))
        return std::get<Error>(result);
    if (maintenance.observe)
        maintenance.observe(UpdatePoint::Prepared);
    if (const auto stopped = maintenance.quiesce(affected); std::holds_alternative<Error>(stopped))
        return std::get<Error>(stopped);
    const auto trial = maintenance.verifyIsolated(*verified);
    const auto rechecked = verify(next);
    const auto checkOld = old.generation ? verify(old) : Result<Release>(Release{});
    if (const auto *e = std::get_if<Error>(&checkOld))
        return *e;
    if (std::holds_alternative<Error>(trial) || std::holds_alternative<Error>(rechecked)) {
        if (old.generation)
            if (const auto resumed = maintenance.resumeOld(); std::holds_alternative<Error>(resumed))
                return std::get<Error>(resumed);
        return std::holds_alternative<Error>(trial) ? std::get<Error>(trial) : std::get<Error>(rechecked);
    }
    if (maintenance.observe)
        maintenance.observe(UpdatePoint::CandidateVerified);
    if (const auto result = writeActive(next,&maintenance); std::holds_alternative<Error>(result))
        return std::get<Error>(result);
    if (const auto result = writeJournal({old,next,affected,true}); std::holds_alternative<Error>(result))
        return std::get<Error>(result);
    if (maintenance.observe)
        maintenance.observe(UpdatePoint::Completed);
    return next;
}

Result<Selection> UpdateTransaction::rollback(const Maintenance &maintenance)
{
    if (onlineInFlight_)
        return error(ErrorCode::Busy,"Online update in progress");
    const auto current = recover();
    if (const auto *e = std::get_if<Error>(&current))
        return *e;
    const auto record = journal();
    const auto *known = std::get_if<Journal>(&record);
    if (!known || !known->old.generation || !(known->candidate == std::get<Selection>(current)))
        return error(ErrorCode::Conflict,"No previous committed release to roll back to");
    const auto verified = verify(known->old);
    if (const auto *e = std::get_if<Error>(&verified))
        return *e;
    return update(known->old.release,known->affectedSlots,maintenance);
}

Result<UpdateTransaction::OnlineSelection> UpdateTransaction::prepareOnline(
    const QString &release,const QString &slot,const QString &temporarySlot,const QString &runningEntry)
{
    if (onlineInFlight_)
        return error(ErrorCode::Busy,"Online update in progress");
    if (!id(slot) || !id(temporarySlot) || slot == temporarySlot)
        return error(ErrorCode::Invalid,"Invalid online update slots");
    const auto previous = recover();
    const auto *old = std::get_if<Selection>(&previous);
    if (!old)
        return std::get<Error>(previous);
    const auto entry = executable(*old);
    const auto *oldEntry = std::get_if<QString>(&entry);
    const auto row = approved_.constFind(release);
    const auto recorded = journal();
    const auto *record = std::get_if<Journal>(&recorded);
    if (!oldEntry || *oldEntry != runningEntry || !record || row == approved_.cend() || release == old->release)
        return error(ErrorCode::Denied,"Running or candidate release cannot be selected");
    const auto high = qMax(old->generation,record->candidate.generation);
    if (high >= std::numeric_limits<quint64>::max()-1)
        return error(ErrorCode::Conflict,"Release generation exhausted");
    const Selection candidate{high+1,release,fingerprint(*row)};
    const auto checked = executable(candidate);
    const auto *candidateEntry = std::get_if<QString>(&checked);
    if (!candidateEntry)
        return std::get<Error>(checked);
    const auto result = writeJournal({*old,candidate,{slot,temporarySlot},false});
    if (const auto *failure = std::get_if<Error>(&result))
        return *failure;
    onlineInFlight_ = true;
    return OnlineSelection{*old,candidate,*candidateEntry};
}

Result<void> UpdateTransaction::commitOnline(const OnlineSelection &selection)
{
    const auto current = recover();
    const auto *active = std::get_if<Selection>(&current);
    const auto recorded = journal();
    const auto *record = std::get_if<Journal>(&recorded);
    if (!onlineInFlight_ || !active || !(*active == selection.old) || !record || !(record->candidate == selection.candidate))
        return error(ErrorCode::Conflict,"Online update is no longer prepared");
    const auto checked = executable(selection.candidate);
    const auto *entry = std::get_if<QString>(&checked);
    if (!entry || *entry != selection.entry)
        return error(ErrorCode::Denied,"Candidate release changed before commit");
    // active.json 移动即为提交点。预写日志已经包含重启恢复所需的两份选择。
    return writeActive(selection.candidate);
}

Result<void> UpdateTransaction::abortOnline(const OnlineSelection &selection)
{
    const auto current = recover();
    const auto *active = std::get_if<Selection>(&current);
    if (!active)
        return std::get<Error>(current);
    if (active->release == selection.old.release && active->digest == selection.old.digest)
        return std::monostate{};
    const auto recorded = journal();
    const auto *record = std::get_if<Journal>(&recorded);
    if (!(*active == selection.candidate) || !record || !(record->old == selection.old))
        return error(ErrorCode::Conflict,"Online selection changed before rollback");
    const auto checked = verify(selection.old);
    if (const auto *failure = std::get_if<Error>(&checked))
        return *failure;
    auto restored = selection.old;
    restored.generation = selection.candidate.generation+1;
    const auto result = writeJournal({selection.candidate,restored,record->affectedSlots,false});
    if (const auto *failure = std::get_if<Error>(&result))
        return *failure;
    return writeActive(restored);
}

Result<QString> UpdateTransaction::executable(const Selection &selection) const
{
    if (!lease_.isLocked())
        return error(ErrorCode::Busy,"Instance lock required");
    const auto row = verify(selection);
    if (const auto *e = std::get_if<Error>(&row))
        return *e;
    return bundle(root_,selection.release)+"/"+std::get<Release>(row).entry;
}

Result<QMap<QString,Release>> readPinnedReleaseIndex(const QString &path,const QByteArray &trustedHash)
{
    const auto source = readSmall(path);
    if (const auto *e = std::get_if<Error>(&source))
        return *e;
    const auto &bytes = std::get<QByteArray>(source);
    if (!digest(trustedHash) || QCryptographicHash::hash(bytes,QCryptographicHash::Sha256).toHex() != trustedHash)
        return error(ErrorCode::Denied,"Release index does not match the trusted digest");
    const auto parsed = JsonValue::parse(bytes);
    const auto *value = std::get_if<JsonValue>(&parsed);
    const auto *items = value ? value->array() : nullptr;
    if (!items || items->empty())
        return error(ErrorCode::Invalid,"Invalid release index");
    QMap<QString,Release> rows;
    for (const auto &item : *items) {
        const auto *obj = item.object();
        if (!obj || obj->size() != 6 || !obj->count("approved") || !obj->count("files") ||
            !obj->at("approved").boolean() || !obj->at("files").object())
            return error(ErrorCode::Invalid,"Invalid release declaration");
        Release row{string(*obj,"id"),string(*obj,"platform"),string(*obj,"data"),
                    *obj->at("approved").boolean(),string(*obj,"entry"),{}};
        if (!id(row.id) || rows.contains(row.id) || !relative(row.entry) ||
            row.platform.isEmpty() || row.dataFormat.isEmpty())
            return error(ErrorCode::Invalid,"Ambiguous release declaration");
        for (const auto &entry : *obj->at("files").object()) {
            if (!relative(entry.first) || !entry.second.string() || !digest(entry.second.string()->toLatin1()))
                return error(ErrorCode::Invalid,"Invalid release file record");
            row.files.insert(entry.first,entry.second.string()->toLatin1());
        }
        rows.insert(row.id,row);
    }
    return rows;
}

QString hostReleasePlatform()
{
    if (QSysInfo::currentCpuArchitecture() != "x86_64")
        return {};
#ifdef Q_OS_WIN
    return QStringLiteral("windows-x64-")+QSysInfo::kernelVersion();
#else
    if (QSysInfo::productType() == "debian")
        return QStringLiteral("debian-x64-")+QSysInfo::productVersion().section('.',0,0);
    return {};
#endif
}
} // namespace mw::kernel
