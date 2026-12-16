#include "plugins/storage/session/session_log.h"

#include <QDir>
#include <QFileInfo>
#include <QRegularExpression>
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
} // namespace mw::storage::session
