#pragma once

#include "core/error.h"
#include "core/json_value.h"
#include "protocol/frame_encoder.h"

#include <QByteArray>
#include <QDateTime>
#include <QFile>
#include <QMap>
#include <QSet>
#include <QString>
#include <QStringList>
#include <QVector>
#include <functional>

namespace mw::storage::session {
struct AppendInput {
    QString sessionId;
    QString operationId;
    QString expectedSeq;
    QString turnId;
    QString kind;
    QString text;
};

class SessionLog {
public:
    enum class AppendStage { BeforeWrite, Written, Persisted };
    using AppendObserver = std::function<void(AppendStage)>;

    explicit SessionLog(QString root);
    ~SessionLog();
    SessionLog(const SessionLog &) = delete;
    SessionLog &operator=(const SessionLog &) = delete;

    core::Result<void> open();
    void close() noexcept;
    bool isOpen() const noexcept { return locked_; }
    const QString &root() const noexcept { return root_; }

    core::Result<QString> append(const QString &scope, const AppendInput &input,
                                 const AppendObserver &observer = {});
    core::Result<core::JsonValue> lookup(const QString &scope, const QString &sessionId,
                                         const QString &operationId);
    core::Result<core::JsonValue> list(const QString &scope, const QString &sessionId,
                                       const QString &after, int limit);
    core::Result<core::JsonValue> directory(const QString &scope);
    core::Result<core::JsonValue> fork(const QString &scope,const QString &source,
                                      const QString &target,const QString &through);
    core::Result<core::JsonValue> checkpoint(const QString &scope,const QString &sessionId,
                                            const QString &through,const QString &previous,
                                            const QString &expectedPrefix,const QString &summary);
    core::Result<core::JsonValue> planCheckpoint(const QString &scope,const QString &sessionId,
                                                const QString &through);
    core::Result<core::JsonValue> readCheckpoint(const QString &scope,const QString &sessionId);
    core::Result<core::JsonValue> compactContext(const QString &scope,const QString &sessionId,
                                                const QString &expectedLast);

    // 输入校验与序号格式化。序号始终以十进制字符串和精确整数表示。
    static bool validId(const QString &value);
    static bool validKind(const QString &value);
    static bool validSequence(const QString &value, quint64 *parsed = nullptr);
    static QString sequence(quint64 value);
    static bool resultEncodable(const core::JsonValue &value);
    static constexpr int pageBytes = 512 * 1024;
    // MW/2 帧体上限来自冻结协议；预留总线与内核封套字段的最大开销。
    static constexpr int maxFrameBodyBytes = mw::protocol::maxBodyBytes;
    static constexpr int responseEnvelopeReserve = 256;
    static constexpr int maxResponseDataBytes = maxFrameBodyBytes - responseEnvelopeReserve;

    using DirectorySyncHook = std::function<core::Result<void>(const QString &)>;
    struct IndexStats {
        quint64 bytesRead = 0;
        quint64 fullScans = 0;
        quint64 cacheHits = 0;
        quint64 incrementalUpdates = 0;
    };
    // 测试观察点：替换平台目录同步并清除已确认目录缓存。
    void setDirectorySyncHook(DirectorySyncHook hook);
    IndexStats indexStats() const noexcept { return stats_; }
    void resetIndexStats() noexcept { stats_ = IndexStats{}; }

private:
    struct Event {
        QString sessionId;
        QString operationId;
        QString turnId;
        QString kind;
        QString text;
        quint64 seq = 0;
    };
    struct Index {
        bool valid = true;
        bool present = false;
        int offset = -1;
        QString reason;
        QVector<qint64> offsets;
        QMap<QString, quint64> operations;
        quint64 last = 0;
        qint64 bytes = 0;
        QDateTime modified;
    };

    core::Result<void> acquireLock();
    core::Result<QString> sessionPath(const QString &scope, const QString &sessionId,
                                      bool create);
    core::Result<const Index *> scanFile(const QString &path, const QString &sessionId);
    core::Result<Event> decodeRecord(const QByteArray &raw, const QString &sessionId,
                                     quint64 expectedSeq) const;
    core::Result<Event> readIndexedEvent(QFile &file, const Index &index,
                                         const QString &sessionId, quint64 seq) const;
    core::Result<QString> prefixDigest(const QString &path,const QString &sessionId,quint64 through);
    core::Result<void> syncDirectoryChecked(const QString &directory);
    core::Result<void> ensureDirectoriesPersisted(const QString &scopeDirectory);
    void recordIndexedAppend(const QString &path, const QString &operationId, quint64 seq,
                             qint64 offset, qint64 lineSize);
    core::Error frozenError(int offset, const QString &reason) const;
    core::Error freeze(const QString &key, int offset, const QString &reason);
    core::Result<void> syncFile(const QString &path);
    static core::JsonValue eventValue(const Event &event);

    QString configuredRoot_;
    QString root_;
    QString dataRoot_;
    QFile lockFile_;
    bool locked_ = false;
    QMap<QString, core::Error> frozen_;
    QMap<QString, Index> indexes_;
    QSet<QString> syncedDirectories_;
    DirectorySyncHook directorySync_;
    IndexStats stats_;
};
} // namespace mw::storage::session
