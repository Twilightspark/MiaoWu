#include "plugins/storage/session/session_log.h"

#include <QDir>
#include <QCryptographicHash>
#include <QFileInfo>
#include <QRegularExpression>
#include <QSaveFile>
#include <QUuid>
#include <algorithm>
#include <cerrno>
#include <cstddef>
#include <limits>
#include <utility>

#ifdef Q_OS_WIN
#include <io.h>
#include <windows.h>
#else
#include <fcntl.h>
#include <sys/file.h>
#include <unistd.h>
#endif

namespace mw::storage::session {
using namespace core;
namespace {
constexpr quint64 maxSequence = std::numeric_limits<quint64>::max();
constexpr int maxTurnBytes = 80;
constexpr int maxRecordTextBytes = 512 * 1024;
constexpr int maxEventJsonBytes = SessionLog::maxResponseDataBytes - 32;
constexpr int listResponseOverhead = 26;
constexpr int scanChunkBytes = 64 * 1024;

Error invalid(const QString &message, int offset = -1)
{
    return {ErrorCode::Invalid, message, offset};
}

Error unavailable(const QString &message)
{
    return {ErrorCode::Unavailable, message};
}

bool linkOrReparse(const QFileInfo &info)
{
    if (info.isSymLink())
        return true;
#ifdef Q_OS_WIN
    if (info.exists()) {
        const auto native = QDir::toNativeSeparators(info.absoluteFilePath());
        const DWORD attributes = GetFileAttributesW(reinterpret_cast<LPCWSTR>(native.utf16()));
        if (attributes != INVALID_FILE_ATTRIBUTES &&
            (attributes & FILE_ATTRIBUTE_REPARSE_POINT))
            return true;
    }
#endif
    return false;
}

bool reservedDeviceName(const QString &value)
{
    const QString upper = value.toUpper();
    if (upper == QStringLiteral("CON") || upper == QStringLiteral("PRN") ||
        upper == QStringLiteral("AUX") || upper == QStringLiteral("NUL") ||
        upper == QStringLiteral("CLOCK$"))
        return true;
    static const QRegularExpression serial(QStringLiteral("\\A(?:COM|LPT)[1-9]\\z"));
    return serial.match(upper).hasMatch();
}

QString pathComponent(const QString &value)
{
    // 协议标识符保持原语义；仅映射到文件名时避开 Windows 保留设备名。
    return reservedDeviceName(value) ? QStringLiteral("_") + value : value;
}

enum class EntryState { Missing, Exact, Conflict };

EntryState findEntry(const QString &directory, const QString &wanted, QString *actual)
{
    const QDir dir(directory);
    if (!dir.exists())
        return EntryState::Missing;
    const auto names = dir.entryList(QDir::AllEntries | QDir::Hidden | QDir::System |
                                         QDir::NoDotAndDotDot,
                                     QDir::Name);
    bool exact = false;
    bool otherCase = false;
    for (const auto &name : names) {
        if (name == wanted) {
            exact = true;
            *actual = name;
        } else if (name.compare(wanted, Qt::CaseInsensitive) == 0) {
            otherCase = true;
            *actual = name;
        }
    }
    if (exact && otherCase)
        return EntryState::Conflict;
    if (exact)
        return EntryState::Exact;
    if (otherCase)
        return EntryState::Conflict;
    return EntryState::Missing;
}

Result<void> persistFile(QFile &file)
{
    if (!file.flush())
        return unavailable(QStringLiteral("Cannot flush session log"));
#ifdef Q_OS_WIN
    const int descriptor = file.handle();
    const auto handle = reinterpret_cast<HANDLE>(_get_osfhandle(descriptor));
    if (descriptor < 0 || handle == INVALID_HANDLE_VALUE || !FlushFileBuffers(handle))
        return unavailable(QStringLiteral("Cannot persist session log"));
#else
    int result;
    do {
        result = ::fsync(file.handle());
    } while (result != 0 && errno == EINTR);
    if (result != 0)
        return unavailable(QStringLiteral("Cannot persist session log"));
#endif
    return std::monostate{};
}

Result<void> syncDirectory(const QString &directory)
{
#ifdef Q_OS_WIN
    Q_UNUSED(directory)
    return std::monostate{};
#else
    const auto name = QFile::encodeName(directory);
    const int descriptor = ::open(name.constData(), O_RDONLY | O_DIRECTORY | O_CLOEXEC);
    if (descriptor < 0)
        return unavailable(QStringLiteral("Cannot open session directory"));
    int result;
    do {
        result = ::fsync(descriptor);
    } while (result != 0 && errno == EINTR);
    ::close(descriptor);
    if (result != 0)
        return unavailable(QStringLiteral("Cannot persist session directory"));
    return std::monostate{};
#endif
}

const JsonValue *field(const JsonValue &value, const QString &key)
{
    const auto *object = value.object();
    if (!object)
        return nullptr;
    const auto it = object->find(key);
    return it == object->end() ? nullptr : &it->second;
}
} // namespace

SessionLog::SessionLog(QString root) : configuredRoot_(std::move(root)) {}

SessionLog::~SessionLog() { close(); }

bool SessionLog::validId(const QString &value)
{
    static const QRegularExpression pattern(QStringLiteral("\\A[A-Za-z][A-Za-z0-9_-]{0,95}\\z"));
    return pattern.match(value).hasMatch();
}

bool SessionLog::validKind(const QString &value)
{
    return value == QStringLiteral("user") || value == QStringLiteral("assistant") ||
        value == QStringLiteral("cancelled") || value == QStringLiteral("failed");
}

bool SessionLog::validSequence(const QString &value, quint64 *parsed)
{
    if (value.isEmpty() || (value.size() > 1 && value.at(0) == QLatin1Char('0')))
        return false;
    quint64 result = 0;
    for (const auto character : value) {
        if (character < QLatin1Char('0') || character > QLatin1Char('9'))
            return false;
        const quint64 digit = quint64(character.unicode() - QLatin1Char('0').unicode());
        if (result > (maxSequence - digit) / 10)
            return false;
        result = result * 10 + digit;
    }
    if (parsed)
        *parsed = result;
    return true;
}

QString SessionLog::sequence(quint64 value)
{
    return QString::number(value);
}

bool SessionLog::resultEncodable(const JsonValue &value)
{
    const auto encoded = value.toJson();
    return std::holds_alternative<QByteArray>(encoded) &&
        std::get<QByteArray>(encoded).size() <= maxResponseDataBytes;
}

void SessionLog::setDirectorySyncHook(DirectorySyncHook hook)
{
    directorySync_ = std::move(hook);
    syncedDirectories_.clear();
}

Result<void> SessionLog::syncDirectoryChecked(const QString &directory)
{
    if (directorySync_)
        return directorySync_(directory);
    return syncDirectory(directory);
}

Result<void> SessionLog::ensureDirectoriesPersisted(const QString &scopeDirectory)
{
    const QStringList chain{scopeDirectory, dataRoot_, root_};
    for (const auto &directory : chain) {
        if (directory.isEmpty() || syncedDirectories_.contains(directory))
            continue;
        const auto synced = syncDirectoryChecked(directory);
        if (const auto *error = std::get_if<Error>(&synced))
            return *error;
        syncedDirectories_.insert(directory);
    }
    return std::monostate{};
}

Error SessionLog::frozenError(int offset, const QString &reason) const
{
    return {ErrorCode::Internal,
            QStringLiteral("Session frozen at byte offset %1: %2").arg(offset).arg(reason),
            offset};
}

Error SessionLog::freeze(const QString &key, int offset, const QString &reason)
{
    const auto error = frozenError(offset, reason);
    frozen_.insert(key, error);
    return error;
}

Result<void> SessionLog::acquireLock()
{
    const QString path = root_ + QStringLiteral("/writer.lock");
    const QFileInfo info(path);
    if (linkOrReparse(info) || (info.exists() && !info.isFile()))
        return invalid(QStringLiteral("Writer lock path is not a regular file"));
    lockFile_.setFileName(path);
    if (!lockFile_.open(QIODevice::ReadWrite))
        return unavailable(QStringLiteral("Cannot open writer lock"));
#ifdef Q_OS_WIN
    OVERLAPPED position{};
    const int descriptor = lockFile_.handle();
    const auto handle = reinterpret_cast<HANDLE>(_get_osfhandle(descriptor));
    if (descriptor < 0 || handle == INVALID_HANDLE_VALUE ||
        !LockFileEx(handle, LOCKFILE_EXCLUSIVE_LOCK | LOCKFILE_FAIL_IMMEDIATELY,
                    0, 1, 0, &position)) {
        const DWORD error = GetLastError();
        lockFile_.close();
        if (error == ERROR_LOCK_VIOLATION)
            return Error{ErrorCode::Busy, QStringLiteral("Session writer lock is held")};
        return unavailable(QStringLiteral("Cannot acquire session writer lock"));
    }
#else
    if (::flock(lockFile_.handle(), LOCK_EX | LOCK_NB) != 0) {
        const int error = errno;
        lockFile_.close();
        if (error == EWOULDBLOCK || error == EAGAIN)
            return Error{ErrorCode::Busy, QStringLiteral("Session writer lock is held")};
        return unavailable(QStringLiteral("Cannot acquire session writer lock"));
    }
#endif
    locked_ = true;
    return std::monostate{};
}

Result<void> SessionLog::open()
{
    if (locked_)
        return Error{ErrorCode::Conflict, QStringLiteral("Session log is already open")};
    const QString &configured = configuredRoot_;
    if (configured.isEmpty() || !QDir::isAbsolutePath(configured) ||
        configured.startsWith(QStringLiteral("//")) ||
        configured.startsWith(QStringLiteral("\\\\")))
        return invalid(QStringLiteral("Storage root must be an absolute local path"));
    const QFileInfo rootInfo(configured);
    if (!rootInfo.exists() || !rootInfo.isDir() || linkOrReparse(rootInfo))
        return invalid(QStringLiteral("Storage root is not a regular directory"));
    const QString canonical = rootInfo.canonicalFilePath();
    if (canonical.isEmpty())
        return invalid(QStringLiteral("Storage root cannot be resolved"));
    root_ = canonical;
    const auto locked = acquireLock();
    if (const auto *error = std::get_if<Error>(&locked))
        return *error;
    dataRoot_ = root_ + QStringLiteral("/v1");
    QString actual;
    const auto state = findEntry(root_, QStringLiteral("v1"), &actual);
    if (state == EntryState::Conflict) {
        close();
        return invalid(QStringLiteral("Data directory name conflicts by case"));
    }
    if (state == EntryState::Missing) {
        if (!QDir(root_).mkdir(QStringLiteral("v1"))) {
            close();
            return unavailable(QStringLiteral("Cannot create session data directory"));
        }
    } else {
        const QFileInfo dataInfo(dataRoot_);
        if (!dataInfo.exists() || !dataInfo.isDir() || linkOrReparse(dataInfo)) {
            close();
            return invalid(QStringLiteral("Session data path is not a regular directory"));
        }
    }
    // v1 可能在本次或上次打开时新建；同步根目录以持久化其目录项。
    const auto rootSynced = syncDirectoryChecked(root_);
    if (const auto *error = std::get_if<Error>(&rootSynced)) {
        close();
        return *error;
    }
    syncedDirectories_.insert(root_);
    return std::monostate{};
}

void SessionLog::close() noexcept
{
    if (lockFile_.isOpen()) {
#ifndef Q_OS_WIN
        ::flock(lockFile_.handle(), LOCK_UN);
#endif
        lockFile_.close();
    }
    locked_ = false;
    frozen_.clear();
    indexes_.clear();
    syncedDirectories_.clear();
    root_.clear();
    dataRoot_.clear();
}

Result<QString> SessionLog::sessionPath(const QString &scope, const QString &sessionId,
                                        bool create)
{
    if (!locked_)
        return unavailable(QStringLiteral("Session log is not open"));
    if (!validId(scope) || !validId(sessionId))
        return invalid(QStringLiteral("Invalid scope or session identifier"));
    const QString wantedScope = pathComponent(scope);
    QString actualScope;
    const auto scopeState = findEntry(dataRoot_, wantedScope, &actualScope);
    if (scopeState == EntryState::Conflict)
        return invalid(QStringLiteral("Scope name conflicts by case"));
    const QString scopeName = scopeState == EntryState::Exact ? actualScope : wantedScope;
    const QString scopeDir = dataRoot_ + QLatin1Char('/') + scopeName;
    if (scopeState == EntryState::Exact) {
        const QFileInfo info(scopeDir);
        if (!info.isDir() || linkOrReparse(info))
            return invalid(QStringLiteral("Scope path is not a regular directory"));
    } else if (create) {
        if (!QDir(dataRoot_).mkdir(scopeName)) {
            const QFileInfo info(scopeDir);
            if (!info.isDir() || linkOrReparse(info))
                return unavailable(QStringLiteral("Cannot create scope directory"));
        }
        // 新建作用域目录后，其父目录 v1 的目录项仍需再次同步。
        syncedDirectories_.remove(dataRoot_);
    }
    const QString wanted = pathComponent(sessionId) + QStringLiteral(".jsonl");
    QString actualSession;
    const auto sessionState = findEntry(scopeDir, wanted, &actualSession);
    if (sessionState == EntryState::Conflict)
        return invalid(QStringLiteral("Session name conflicts by case"));
    const QString sessionName = sessionState == EntryState::Exact ? actualSession : wanted;
    const QString path = scopeDir + QLatin1Char('/') + sessionName;
    if (sessionState == EntryState::Exact) {
        const QFileInfo info(path);
        if (!info.isFile() || linkOrReparse(info))
            return invalid(QStringLiteral("Session path is not a regular file"));
    }
    return path;
}

JsonValue SessionLog::eventValue(const Event &event)
{
    return JsonValue(JsonValue::Object{
        {QStringLiteral("sessionId"), JsonValue(event.sessionId)},
        {QStringLiteral("operationId"), JsonValue(event.operationId)},
        {QStringLiteral("turnId"), JsonValue(event.turnId)},
        {QStringLiteral("kind"), JsonValue(event.kind)},
        {QStringLiteral("text"), JsonValue(event.text)},
        {QStringLiteral("seq"), JsonValue(sequence(event.seq))}});
}

Result<SessionLog::Event> SessionLog::decodeRecord(const QByteArray &raw, const QString &sessionId,
                                                   quint64 expectedSeq) const
{
    const auto parsed = JsonValue::parse(raw);
    if (const auto *error = std::get_if<Error>(&parsed))
        return Error{ErrorCode::Invalid,
                     QStringLiteral("Invalid JSON record: ") + error->message,
                     qMax(0, error->byteOffset)};
    const auto &value = std::get<JsonValue>(parsed);
    const auto *object = value.object();
    if (!object || object->size() != 6)
        return Error{ErrorCode::Invalid, QStringLiteral("Record must contain exactly six fields"), 0};
    const auto *session = field(value, QStringLiteral("sessionId"));
    const auto *operation = field(value, QStringLiteral("operationId"));
    const auto *turn = field(value, QStringLiteral("turnId"));
    const auto *kind = field(value, QStringLiteral("kind"));
    const auto *text = field(value, QStringLiteral("text"));
    const auto *seq = field(value, QStringLiteral("seq"));
    if (!session || !session->string() || !operation || !operation->string() || !turn ||
        !turn->string() || !kind || !kind->string() || !text || !text->string() || !seq ||
        !seq->string())
        return Error{ErrorCode::Invalid, QStringLiteral("Record fields must all be strings"), 0};
    if (*session->string() != sessionId)
        return Error{ErrorCode::Invalid, QStringLiteral("Record session does not match its file"), 0};
    if (!validId(*operation->string()) || !validId(*turn->string()) || !validKind(*kind->string()))
        return Error{ErrorCode::Invalid, QStringLiteral("Record identifier or kind is invalid"), 0};
    if (turn->string()->toUtf8().size() > maxTurnBytes)
        return Error{ErrorCode::Invalid, QStringLiteral("Record turnId exceeds 80 bytes"), 0};
    if (text->string()->toUtf8().size() > maxRecordTextBytes)
        return Error{ErrorCode::Invalid, QStringLiteral("Record text exceeds 512 KiB"), 0};
    quint64 number = 0;
    if (!validSequence(*seq->string(), &number))
        return Error{ErrorCode::Invalid, QStringLiteral("Record sequence is invalid"), 0};
    if (number != expectedSeq)
        return Error{ErrorCode::Invalid, QStringLiteral("Sequence gap or duplicate"), 0};
    return Event{*session->string(), *operation->string(), *turn->string(),
                 *kind->string(), *text->string(), number};
}

Result<const SessionLog::Index *> SessionLog::scanFile(const QString &path, const QString &sessionId)
{
    const QFileInfo info(path);
    if (linkOrReparse(info))
        return invalid(QStringLiteral("Session path is a link or reparse point"));
    if (!info.exists()) {
        auto inserted = indexes_.insert(path, Index{});
        return &inserted.value();
    }
    if (!info.isFile())
        return invalid(QStringLiteral("Session path is not a regular file"));
    const qint64 size = info.size();
    const QDateTime modified = info.lastModified();
    auto found = indexes_.find(path);
    if (found != indexes_.end() && found->present && found->bytes == size &&
        found->modified == modified) {
        ++stats_.cacheHits;
        return &found.value();
    }

    QFile file(path);
    if (!file.open(QIODevice::ReadOnly))
        return unavailable(QStringLiteral("Cannot open session log"));
    Index result;
    result.present = true;
    auto fail = [&](int offset, const QString &reason) {
        result.valid = false;
        result.offset = offset;
        result.reason = reason;
    };
    auto processLine = [&](const QByteArray &line, qint64 lineStart) {
        const int base = int(lineStart);
        if (base == 0 && line.startsWith(QByteArray("\xEF\xBB\xBF", 3))) {
            fail(0, QStringLiteral("UTF-8 BOM is not allowed"));
            return;
        }
        const int carriageReturn = line.indexOf('\r');
        if (carriageReturn >= 0) {
            fail(base + carriageReturn, QStringLiteral("Carriage return is not allowed"));
            return;
        }
        if (line.isEmpty()) {
            fail(base, QStringLiteral("Empty JSONL line"));
            return;
        }
        if (result.last == maxSequence) {
            fail(base, QStringLiteral("Sequence overflow"));
            return;
        }
        const auto decoded = decodeRecord(line, sessionId, result.last + 1);
        if (const auto *error = std::get_if<Error>(&decoded)) {
            fail(base + qMax(0, error->byteOffset), error->message);
            return;
        }
        const auto &event = std::get<Event>(decoded);
        if (result.operations.contains(event.operationId)) {
            fail(base, QStringLiteral("Duplicate operationId"));
            return;
        }
        result.offsets.push_back(lineStart);
        result.operations.insert(event.operationId, event.seq);
        result.last = event.seq;
    };
    QByteArray pending;
    qint64 pendingBase = 0;
    qint64 consumed = 0;
    while (result.valid) {
        // 分段读取，避免长日志一次读入内存。
        const QByteArray chunk = file.read(scanChunkBytes);
        if (chunk.isEmpty()) {
            if (file.error() != QFile::NoError)
                return unavailable(QStringLiteral("Cannot read session log"));
            break;
        }
        stats_.bytesRead += quint64(chunk.size());
        consumed += chunk.size();
        pending.append(chunk);
        int position = 0;
        while (result.valid) {
            const int newline = pending.indexOf('\n', position);
            if (newline < 0)
                break;
            processLine(pending.mid(position, newline - position), pendingBase + position);
            position = newline + 1;
        }
        // Bound an unterminated tail even when the file has no LF at all.
        if (result.valid && pending.size() - position > maxRecordTextBytes * 6 + 4096)
            fail(int(pendingBase + position), QStringLiteral("Oversized JSONL tail"));
        if (result.valid && position > 0) {
            pending.remove(0, position);
            pendingBase += position;
        }
    }
    if (result.valid && !pending.isEmpty()) {
        if (pendingBase == 0 && pending.startsWith(QByteArray("\xEF\xBB\xBF", 3)))
            fail(0, QStringLiteral("UTF-8 BOM is not allowed"));
        else
            fail(int(pendingBase), QStringLiteral("Truncated JSONL tail"));
    }
    result.bytes = consumed;
    result.modified = QFileInfo(path).lastModified();
    ++stats_.fullScans;
    auto inserted = indexes_.insert(path, result);
    return &inserted.value();
}

Result<SessionLog::Event> SessionLog::readIndexedEvent(QFile &file, const Index &index,
                                                     const QString &sessionId, quint64 seq) const
{
    if (seq == 0 || seq > quint64(index.offsets.size()))
        return Error{ErrorCode::Internal, QStringLiteral("Session index does not contain the event")};
    const qint64 start = index.offsets.at(int(seq - 1));
    const qint64 end = seq < quint64(index.offsets.size()) ? index.offsets.at(int(seq)) : index.bytes;
    if (start < 0 || end <= start || !file.seek(start))
        return unavailable(QStringLiteral("Cannot read session log"));
    const QByteArray raw = file.read(end - start);
    if (raw.size() != end - start)
        return unavailable(QStringLiteral("Cannot read session log"));
    QByteArray line = raw;
    if (line.endsWith('\n'))
        line.chop(1);
    return decodeRecord(line, sessionId, seq);
}

Result<void> SessionLog::syncFile(const QString &path)
{
    QFile file(path);
    if (!file.open(QIODevice::ReadWrite))
        return unavailable(QStringLiteral("Cannot reopen session log for persistence"));
    return persistFile(file);
}

void SessionLog::recordIndexedAppend(const QString &path, const QString &operationId, quint64 seq,
                                     qint64 offset, qint64 lineSize)
{
    auto found = indexes_.find(path);
    if (found == indexes_.end() || !found->valid ||
        (!found->present && offset != 0) || found->bytes != offset ||
        quint64(found->offsets.size()) != seq - 1) {
        indexes_.remove(path);
        return;
    }
    Index &index = found.value();
    index.present = true;
    index.offsets.push_back(offset);
    index.operations.insert(operationId, seq);
    index.last = seq;
    index.bytes = offset + lineSize;
    index.modified = QFileInfo(path).lastModified();
    ++stats_.incrementalUpdates;
}

Result<QString> SessionLog::append(const QString &scope, const AppendInput &input,
                                   const AppendObserver &observer)
{
    if (!locked_)
        return unavailable(QStringLiteral("Session log is not open"));
    if (!validId(scope) || !validId(input.sessionId) || !validId(input.operationId) ||
        !validId(input.turnId) || !validKind(input.kind))
        return invalid(QStringLiteral("Invalid append identifier or kind"));
    if (input.turnId.toUtf8().size() > maxTurnBytes)
        return invalid(QStringLiteral("turnId exceeds 80 bytes"));
    if (input.text.toUtf8().size() > maxRecordTextBytes)
        return invalid(QStringLiteral("text exceeds 512 KiB"));
    quint64 expected = 0;
    if (!validSequence(input.expectedSeq, &expected))
        return invalid(QStringLiteral("expectedSeq must be a decimal sequence string"));
    const QString key = scope + QLatin1Char('/') + input.sessionId;
    if (frozen_.contains(key))
        return frozen_.value(key);
    const auto pathResult = sessionPath(scope, input.sessionId, false);
    if (const auto *error = std::get_if<Error>(&pathResult))
        return *error;
    const QString path = std::get<QString>(pathResult);
    const auto scanned = scanFile(path, input.sessionId);
    if (const auto *error = std::get_if<Error>(&scanned))
        return *error;
    const Index &scan = *std::get<const Index *>(scanned);
    if (!scan.valid)
        return freeze(key, scan.offset, scan.reason);
    const auto existing = scan.operations.constFind(input.operationId);
    if (existing != scan.operations.cend()) {
        const quint64 existingSeq = existing.value();
        QFile file(path);
        if (!file.open(QIODevice::ReadOnly))
            return unavailable(QStringLiteral("Cannot reopen session log"));
        const auto decoded = readIndexedEvent(file, scan, input.sessionId, existingSeq);
        if (const auto *error = std::get_if<Error>(&decoded))
            return *error;
        const auto &event = std::get<Event>(decoded);
        file.close();
        if (event.sessionId != input.sessionId || event.turnId != input.turnId ||
            event.kind != input.kind || event.text != input.text)
            return Error{ErrorCode::Conflict, QStringLiteral("OperationId has different content")};
        // Complete any pending persistence of an existing record before acknowledging it.
        const auto synced = syncFile(path);
        if (const auto *error = std::get_if<Error>(&synced))
            return *error;
        const auto directories = ensureDirectoriesPersisted(QFileInfo(path).absolutePath());
        if (const auto *error = std::get_if<Error>(&directories))
            return *error;
        return sequence(existingSeq);
    }
    const quint64 lastSeq = scan.last;
    const qint64 previousBytes = scan.bytes;
    if (lastSeq == maxSequence)
        return Error{ErrorCode::Unavailable, QStringLiteral("Session sequence exhausted")};
    if (expected != lastSeq)
        return Error{ErrorCode::Conflict, QStringLiteral("expectedSeq does not match the log")};
    const quint64 next = lastSeq + 1;
    const Event event{input.sessionId, input.operationId, input.turnId, input.kind, input.text,
                      next};
    const auto encoded = eventValue(event).toJson();
    if (const auto *error = std::get_if<Error>(&encoded))
        return invalid(QStringLiteral("Cannot encode session record: ") + error->message);
    QByteArray line = std::get<QByteArray>(encoded);
    if (line.size() > maxEventJsonBytes)
        return invalid(QStringLiteral("Session record exceeds the encodable frame budget"));
    line.append('\n');
    if (observer)
        observer(AppendStage::BeforeWrite);
    const auto created = sessionPath(scope, input.sessionId, true);
    if (const auto *error = std::get_if<Error>(&created))
        return *error;
    const QString target = std::get<QString>(created);
    const QString scopeDirectory = QFileInfo(target).absolutePath();
    const bool existed = QFileInfo::exists(target);
    if (!existed)
        syncedDirectories_.remove(scopeDirectory);
    {
        QFile file(target);
        if (!file.open(QIODevice::WriteOnly | QIODevice::Append))
            return unavailable(QStringLiteral("Cannot open session log for append"));
        if (file.write(line) != line.size())
            return unavailable(QStringLiteral("Cannot write session record"));
        if (!file.flush())
            return unavailable(QStringLiteral("Cannot flush session record"));
        if (observer)
            observer(AppendStage::Written);
        const auto persisted = persistFile(file);
        if (const auto *error = std::get_if<Error>(&persisted))
            return *error;
    }
    recordIndexedAppend(path, input.operationId, next, previousBytes, line.size());
    const auto directories = ensureDirectoriesPersisted(scopeDirectory);
    if (const auto *error = std::get_if<Error>(&directories))
        return *error;
    if (observer)
        observer(AppendStage::Persisted);
    return sequence(next);
}

Result<JsonValue> SessionLog::lookup(const QString &scope, const QString &sessionId,
                                     const QString &operationId)
{
    if (!locked_)
        return unavailable(QStringLiteral("Session log is not open"));
    if (!validId(scope) || !validId(sessionId) || !validId(operationId))
        return invalid(QStringLiteral("Invalid lookup identifier"));
    const QString key = scope + QLatin1Char('/') + sessionId;
    if (frozen_.contains(key))
        return frozen_.value(key);
    const auto pathResult = sessionPath(scope, sessionId, false);
    if (const auto *error = std::get_if<Error>(&pathResult))
        return *error;
    const QString path = std::get<QString>(pathResult);
    const auto scanned = scanFile(path, sessionId);
    if (const auto *error = std::get_if<Error>(&scanned))
        return *error;
    const Index &scan = *std::get<const Index *>(scanned);
    if (!scan.valid)
        return freeze(key, scan.offset, scan.reason);
    const auto found = scan.operations.constFind(operationId);
    if (found == scan.operations.cend())
        return JsonValue(JsonValue::Object{{QStringLiteral("found"), JsonValue(false)}});
    QFile file(path);
    if (!file.open(QIODevice::ReadOnly))
        return unavailable(QStringLiteral("Cannot reopen session log"));
    const auto decoded = readIndexedEvent(file, scan, sessionId, found.value());
    if (const auto *error = std::get_if<Error>(&decoded))
        return *error;
    const auto &event = std::get<Event>(decoded);
    const auto encodedEvent = eventValue(event).toJson();
    if (const auto *error = std::get_if<Error>(&encodedEvent))
        return Error{ErrorCode::Internal,
                     QStringLiteral("Cannot encode session event: ") + error->message};
    if (std::get<QByteArray>(encodedEvent).size() > maxEventJsonBytes)
        return Error{ErrorCode::Internal,
                     QStringLiteral("Session event exceeds the encodable frame budget")};
    return JsonValue(JsonValue::Object{
        {QStringLiteral("found"), JsonValue(true)},
        {QStringLiteral("event"), eventValue(event)}});
}

Result<JsonValue> SessionLog::list(const QString &scope, const QString &sessionId,
                                   const QString &after, int limit)
{
    if (!locked_)
        return unavailable(QStringLiteral("Session log is not open"));
    if (!validId(scope) || !validId(sessionId))
        return invalid(QStringLiteral("Invalid list identifier"));
    if (limit < 1 || limit > 100)
        return invalid(QStringLiteral("limit must be an integer from 1 to 100"));
    quint64 cursor = 0;
    if (!validSequence(after, &cursor))
        return invalid(QStringLiteral("after must be a decimal sequence string"));
    const QString key = scope + QLatin1Char('/') + sessionId;
    if (frozen_.contains(key))
        return frozen_.value(key);
    const auto pathResult = sessionPath(scope, sessionId, false);
    if (const auto *error = std::get_if<Error>(&pathResult))
        return *error;
    const QString path = std::get<QString>(pathResult);
    const auto scanned = scanFile(path, sessionId);
    if (const auto *error = std::get_if<Error>(&scanned))
        return *error;
    const Index &scan = *std::get<const Index *>(scanned);
    if (!scan.valid)
        return freeze(key, scan.offset, scan.reason);
    const quint64 total = quint64(scan.offsets.size());
    if (cursor >= total)
        return JsonValue(JsonValue::Object{
            {QStringLiteral("events"), JsonValue(JsonValue::Array{})},
            {QStringLiteral("more"), JsonValue(false)}});
    QFile file(path);
    if (!file.open(QIODevice::ReadOnly))
        return unavailable(QStringLiteral("Cannot reopen session log"));
    JsonValue::Array events;
    int textBytes = 0;
    qint64 encodedBytes = listResponseOverhead;
    quint64 position = cursor;
    while (position < total && events.size() < std::size_t(limit)) {
        const quint64 seq = position + 1;
        const auto decoded = readIndexedEvent(file, scan, sessionId, seq);
        if (const auto *error = std::get_if<Error>(&decoded))
            return *error;
        const auto &event = std::get<Event>(decoded);
        const auto encodedEvent = eventValue(event).toJson();
        if (const auto *error = std::get_if<Error>(&encodedEvent))
            return Error{ErrorCode::Internal,
                         QStringLiteral("Cannot encode session event: ") + error->message};
        const int eventBytes = std::get<QByteArray>(encodedEvent).size();
        const int textSize = event.text.toUtf8().size();
        if (textBytes + textSize > pageBytes) {
            if (events.empty())
                return Error{ErrorCode::Internal,
                             QStringLiteral("Session event exceeds the 512 KiB page limit")};
            break;
        }
        const qint64 separator = events.empty() ? 0 : 1;
        if (eventBytes > maxEventJsonBytes ||
            encodedBytes + separator + eventBytes > maxResponseDataBytes) {
            if (events.empty())
                return Error{ErrorCode::Internal,
                             QStringLiteral("Session event exceeds the encodable frame budget")};
            break;
        }
        events.push_back(eventValue(event));
        textBytes += textSize;
        encodedBytes += separator + eventBytes;
        ++position;
    }
    const bool more = position < total;
    return JsonValue(JsonValue::Object{
        {QStringLiteral("events"), JsonValue(std::move(events))},
        {QStringLiteral("more"), JsonValue(more)}});
}
Result<JsonValue> SessionLog::directory(const QString &scope)
{
    const auto result=sessionPath(scope,"session-directory-probe",false);
    if (const auto *error=std::get_if<Error>(&result))
        return *error;
    const auto directory=QFileInfo(std::get<QString>(result)).absoluteDir();
    JsonValue::Array sessions;
    auto files=directory.entryInfoList({"*.jsonl"},QDir::Files | QDir::NoSymLinks,QDir::Name);
    for (const auto &file : files) {
        if (linkOrReparse(file))
            continue;
        auto name=file.completeBaseName();
        if (name.startsWith('_') && reservedDeviceName(name.mid(1)))
            name=name.mid(1);
        if (validId(name))
            sessions.push_back(JsonValue(name));
    }
    return JsonValue(JsonValue::Object{{"sessions",JsonValue(std::move(sessions))}});
}

Result<JsonValue> SessionLog::fork(const QString &scope,const QString &source,
                                  const QString &target,const QString &through)
{
    quint64 last=0;
    if (source.compare(target,Qt::CaseInsensitive)==0 || !validSequence(through,&last) || !last)
        return invalid("Branch requires a distinct session and a positive sequence");
    auto sourceResult=sessionPath(scope,source,false);
    auto targetResult=sessionPath(scope,target,false);
    if (const auto *error=std::get_if<Error>(&sourceResult))
        return *error;
    if (const auto *error=std::get_if<Error>(&targetResult))
        return *error;
    const auto sourcePath=std::get<QString>(sourceResult);
    const auto targetPath=std::get<QString>(targetResult);
    if (QFileInfo::exists(targetPath))
        return Error{ErrorCode::Conflict,"The requested branch already exists"};
    auto scanned=scanFile(sourcePath,source);
    if (const auto *error=std::get_if<Error>(&scanned))
        return *error;
    const auto &index=*std::get<const Index *>(scanned);
    if (!index.valid)
        return freeze(scope+"/"+source,index.offset,index.reason);
    if (last>index.last)
        return invalid("Branch sequence is past the end of the source");
    QFile file(sourcePath);
    if (!file.open(QIODevice::ReadOnly))
        return unavailable("Cannot read source session");
    const auto clean=readIndexedEvent(file,index,source,last);
    if (const auto *error=std::get_if<Error>(&clean))
        return *error;
    const auto &terminal=std::get<Event>(clean);
    if (terminal.kind!="assistant" && terminal.kind!="failed" && terminal.kind!="cancelled")
        return invalid("Branch point must be a completed turn");

    // Publish the journal last. Readers see a branch only after a complete prefix has been committed.
    const auto metadataPath=targetPath+".branch";
    QString existingMetadata;
    if (findEntry(QFileInfo(targetPath).absolutePath(),QFileInfo(metadataPath).fileName(),
                  &existingMetadata)==EntryState::Conflict ||
        linkOrReparse(QFileInfo(metadataPath)))
        return invalid("Branch metadata path conflicts");
    QSaveFile targetFile(targetPath);
    targetFile.setDirectWriteFallback(false);
    if (!targetFile.open(QIODevice::WriteOnly))
        return unavailable("Cannot stage session branch");
    QCryptographicHash prefix(QCryptographicHash::Sha256);
    QMap<QString,QString> inheritedTurns;
    QSet<QString> unfinished;
    for (quint64 seq=1;seq<=last;++seq) {
        auto decoded=readIndexedEvent(file,index,source,seq);
        if (const auto *error=std::get_if<Error>(&decoded))
            return *error;
        auto event=std::get<Event>(std::move(decoded));
        if (event.kind=="user") {
            if (inheritedTurns.contains(event.turnId))
                return invalid("Invalid repeated turn in branch prefix");
            unfinished.insert(event.turnId);
            inheritedTurns.insert(event.turnId,"fork-turn-"+sequence(seq));
        } else if (!unfinished.remove(event.turnId)) {
            return invalid("Branch prefix contains a terminal without a user message");
        }
        auto oldRecord=eventValue(event).toJson();
        if (!std::holds_alternative<QByteArray>(oldRecord))
            return invalid("Cannot encode source event");
        prefix.addData(std::get<QByteArray>(oldRecord)+'\n');
        event.sessionId=target;
        event.operationId="fork-event-"+sequence(seq);
        event.turnId=inheritedTurns.value(event.turnId);
        const auto rewritten=eventValue(event).toJson();
        const auto *encoded=std::get_if<QByteArray>(&rewritten);
        if (!encoded || encoded->size()>maxEventJsonBytes)
            return invalid("Branch event exceeds the journal limit");
        if (targetFile.write(*encoded+'\n')!=encoded->size()+1)
            return unavailable("Cannot write staged session branch");
    }
    if (!unfinished.isEmpty())
        return invalid("The branch prefix still has an unfinished turn");
    const auto metadata=JsonValue(JsonValue::Object{
        {"source",JsonValue(source)},{"target",JsonValue(target)},{"through",JsonValue(through)},
        {"sourcePrefixSha256",JsonValue(QString::fromLatin1(prefix.result().toHex()))}});
    auto encoded=metadata.toJson();
    const auto *bytes=std::get_if<QByteArray>(&encoded);
    if (!bytes)
        return invalid("Cannot encode branch metadata");
    QSaveFile metadataFile(metadataPath);
    metadataFile.setDirectWriteFallback(false);
    if (!metadataFile.open(QIODevice::WriteOnly) || metadataFile.write(*bytes)!=bytes->size() || !metadataFile.commit())
        return unavailable("Cannot commit session branch metadata");
    if (const auto synced=syncDirectoryChecked(QFileInfo(targetPath).absolutePath());
        std::holds_alternative<Error>(synced))
        return std::get<Error>(synced);
    if (!targetFile.commit())
        return unavailable("Cannot publish session branch");
    indexes_.remove(targetPath);
    if (const auto synced=syncDirectoryChecked(QFileInfo(targetPath).absolutePath());
        std::holds_alternative<Error>(synced))
        return std::get<Error>(synced);
    return metadata;
}

Result<QString> SessionLog::prefixDigest(const QString &path,const QString &sessionId,quint64 through)
{
    const auto scanned=scanFile(path,sessionId);
    if (const auto *error=std::get_if<Error>(&scanned))
        return *error;
    const auto &index=*std::get<const Index *>(scanned);
    if (!index.valid || !through || through>index.last)
        return invalid("The journal prefix is incomplete or invalid");
    QFile file(path);
    if (!file.open(QIODevice::ReadOnly))
        return unavailable("Cannot read checkpoint source journal");
    QCryptographicHash hash(QCryptographicHash::Sha256);
    QSet<QString> unfinished;
    for (quint64 seq=1;seq<=through;++seq) {
        const auto result=readIndexedEvent(file,index,sessionId,seq);
        if (const auto *error=std::get_if<Error>(&result))
            return *error;
        const auto &event=std::get<Event>(result);
        if (event.kind=="user")
            unfinished.insert(event.turnId);
        else if (!unfinished.remove(event.turnId))
            return invalid("The journal prefix contains an unmatched terminal");
        const auto encoded=eventValue(event).toJson();
        if (const auto *error=std::get_if<Error>(&encoded))
            return *error;
        hash.addData(std::get<QByteArray>(encoded)+'\n');
    }
    if (!unfinished.isEmpty())
        return invalid("The checkpoint would split a turn");
    return QString::fromLatin1(hash.result().toHex());
}

Result<JsonValue> SessionLog::readCheckpoint(const QString &scope,const QString &sessionId)
{
    const auto path=sessionPath(scope,sessionId,false);
    if (const auto *error=std::get_if<Error>(&path))
        return *error;
    const auto source=std::get<QString>(path);
    const auto storage=source+".checkpoint";
    const QFileInfo info(storage);
    if (linkOrReparse(info))
        return invalid("Checkpoint path is redirected");
    if (!info.exists())
        return Error{ErrorCode::NotFound,"No checkpoint is available"};
    QFile file(storage);
    if (!info.isFile() || !file.open(QIODevice::ReadOnly) || info.size()>32768)
        return unavailable("Cannot read checkpoint");
    const auto raw=file.read(32769);
    if (raw.size()>32768 || !file.atEnd())
        return invalid("Checkpoint exceeds the storage budget");
    const auto result=JsonValue::parse(raw);
    const auto *data=std::get_if<JsonValue>(&result);
    if (!data || !data->object() || data->object()->size()!=4)
        return invalid("Checkpoint format is invalid");
    const auto string=[data](const QString &key) -> const QString * {
        const auto *value=field(*data,key);
        return value ? value->string() : nullptr;
    };
    const auto *through=string("through");
    const auto *digest=string("prefixSha256");
    const auto *text=string("summary");
    const auto *version=string("version");
    quint64 sequence=0;
    if (!through || !validSequence(*through,&sequence) || !digest || !text || !version)
        return invalid("Checkpoint fields are invalid");
    const auto current=prefixDigest(source,sessionId,sequence);
    if (!std::holds_alternative<QString>(current) || std::get<QString>(current)!=*digest)
        return Error{ErrorCode::Conflict,"Checkpoint source prefix has changed"};
    return *data;
}

Result<JsonValue> SessionLog::planCheckpoint(const QString &scope,const QString &sessionId,const QString &through)
{
    quint64 last=0;
    if (!validSequence(through,&last))
        return invalid("Invalid checkpoint sequence");
    const auto path=sessionPath(scope,sessionId,false);
    if (const auto *error=std::get_if<Error>(&path))
        return *error;
    const auto digest=prefixDigest(std::get<QString>(path),sessionId,last);
    if (const auto *error=std::get_if<Error>(&digest))
        return *error;
    return JsonValue(JsonValue::Object{{"through",JsonValue(through)},
                                      {"prefixSha256",JsonValue(std::get<QString>(digest))}});
}

Result<JsonValue> SessionLog::checkpoint(const QString &scope,const QString &sessionId,
                                        const QString &through,const QString &previous,
                                        const QString &expectedPrefix,const QString &summary)
{
    quint64 sequence=0;
    if (!validSequence(through,&sequence) || !sequence || summary.isEmpty() || summary.toUtf8().size()>4096)
        return invalid("A checkpoint requires a bounded summary and a completed prefix");
    const auto path=sessionPath(scope,sessionId,false);
    if (const auto *error=std::get_if<Error>(&path))
        return *error;
    const auto source=std::get<QString>(path);
    const auto prior=readCheckpoint(scope,sessionId);
    if (const auto *error=std::get_if<Error>(&prior)) {
        if (error->code!=ErrorCode::NotFound)
            return *error;
        if (previous!="new")
            return Error{ErrorCode::Conflict,"Checkpoint revision has changed"};
    } else {
        const auto &data=std::get<JsonValue>(prior);
        quint64 sealed=0;
        if (*field(data,"version")->string()!=previous ||
            !validSequence(*field(data,"through")->string(),&sealed) || sequence<=sealed)
            return Error{ErrorCode::Conflict,"Checkpoint revision or sequence has changed"};
    }
    const auto digest=prefixDigest(source,sessionId,sequence);
    if (const auto *error=std::get_if<Error>(&digest))
        return *error;
    if (std::get<QString>(digest)!=expectedPrefix)
        return Error{ErrorCode::Conflict,"Checkpoint source changed during summary generation"};
    const auto version=QUuid::createUuid().toString(QUuid::Id128);
    const auto value=JsonValue(JsonValue::Object{{"through",JsonValue(through)},{"version",JsonValue(version)},
        {"prefixSha256",JsonValue(std::get<QString>(digest))},{"summary",JsonValue(summary)}});
    const auto encoded=value.toJson();
    const auto *bytes=std::get_if<QByteArray>(&encoded);
    if (!bytes)
        return invalid("Cannot encode checkpoint");
    QSaveFile file(source+".checkpoint");
    file.setDirectWriteFallback(false);
    if (!file.open(QIODevice::WriteOnly) || file.write(*bytes)!=bytes->size() || !file.commit())
        return unavailable("Cannot atomically publish checkpoint");
    const auto synced=syncDirectoryChecked(QFileInfo(source).absolutePath());
    if (const auto *error=std::get_if<Error>(&synced))
        return *error;
    return JsonValue(JsonValue::Object{{"through",JsonValue(through)},{"version",JsonValue(version)}});
}
} // namespace mw::storage::session
