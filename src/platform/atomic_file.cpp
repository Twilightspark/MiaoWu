#include "platform/atomic_file.h"

#include <QFileInfo>
#include <QTemporaryFile>
#ifdef Q_OS_WIN
#include <windows.h>
#else
#include <unistd.h>
#include <fcntl.h>
#include <cerrno>
#endif

namespace mw::platform {
namespace {
core::Error io(const char *stage)
{
    return {core::ErrorCode::Unavailable,QStringLiteral("Atomic file failed at ")+QString::fromLatin1(stage)};
}
#ifndef Q_OS_WIN
bool durable(int fd)
{
    int result;
    do { result = ::fsync(fd); } while (result < 0 && errno == EINTR);
    return result == 0;
}
#endif
}

core::Result<void> replaceFile(const QString &target,const QByteArray &data,AtomicObserver observer)
{
    const QFileInfo info(target);
    if (!info.isAbsolute() || info.isSymLink() || (info.exists() && !info.isFile()))
        return io("target");
    struct Cleanup {
        QString path;
        ~Cleanup() { if (!path.isEmpty()) QFile::remove(path); }
    } cleanup;
    {
        QTemporaryFile temp(info.absolutePath()+QStringLiteral("/.mw-write-XXXXXX"));
        if (!temp.open() || temp.write(data) != data.size() || !temp.flush())
            return io("write");
        if (observer)
            observer(AtomicPoint::Written);
#ifndef Q_OS_WIN
        if (!durable(temp.handle()))
            return io("flush");
#endif
        cleanup.path = temp.fileName();
        temp.setAutoRemove(false);
        // QTemporaryFile 在 Windows 的 close 之后仍可能保留原句柄。
    }
    const auto &source = cleanup.path;
#ifdef Q_OS_WIN
    const auto *nativeSource = reinterpret_cast<LPCWSTR>(source.utf16());
    const HANDLE handle = CreateFileW(nativeSource,GENERIC_WRITE,FILE_SHARE_READ,
                                      nullptr,OPEN_EXISTING,FILE_ATTRIBUTE_NORMAL,nullptr);
    if (handle == INVALID_HANDLE_VALUE)
        return io("open for flush");
    const bool flushed = FlushFileBuffers(handle);
    CloseHandle(handle);
    if (!flushed)
        return io("flush");
    if (observer)
        observer(AtomicPoint::Flushed);
    if (!MoveFileExW(nativeSource,reinterpret_cast<LPCWSTR>(target.utf16()),
                     MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
        return io("replace");
#else
    if (observer)
        observer(AtomicPoint::Flushed);
    if (::rename(QFile::encodeName(source).constData(),QFile::encodeName(target).constData()) != 0)
        return io("replace");
    const int directory = ::open(QFile::encodeName(info.absolutePath()).constData(),O_RDONLY | O_DIRECTORY | O_CLOEXEC);
    const bool synced = directory >= 0 && durable(directory);
    if (directory >= 0)
        ::close(directory);
    if (!synced)
        return io("directory flush");
#endif
    if (observer)
        observer(AtomicPoint::Replaced);
    return std::monostate{};
}
}
