#include "snapshot_file.h"

#include <QDir>
#include <QFile>
#include <QStringList>
#ifdef Q_OS_WIN
#include <windows.h>
#include <vector>
#else
#include <cerrno>
#include <fcntl.h>
#include <sys/stat.h>
#include <unistd.h>
#endif

namespace mw::snapshot {
using namespace core;
namespace {
Error denied() { return {ErrorCode::Denied, "Snapshot is not a regular local file"}; }
Error missing() { return {ErrorCode::NotFound, "Snapshot file is missing"}; }
Error unavailable() { return {ErrorCode::Unavailable, "Cannot read snapshot file"}; }

#ifdef Q_OS_WIN
Error openError(DWORD code)
{
    if (code == ERROR_FILE_NOT_FOUND || code == ERROR_PATH_NOT_FOUND)
        return missing();
    return unavailable();
}

struct Handles {
    std::vector<HANDLE> values;
    ~Handles()
    {
        for (auto it = values.rbegin(); it != values.rend(); ++it)
            CloseHandle(*it);
    }
};
#else
Error openError(int code)
{
    if (code == ENOENT)
        return missing();
    if (code == ELOOP || code == ENOTDIR)
        return denied();
    return unavailable();
}

struct Descriptor {
    int value;
    ~Descriptor() { if (value >= 0) ::close(value); }
};
#endif
}

bool validPath(const QString &path)
{
    if (path != QDir::cleanPath(path) || path.startsWith("//") || path.contains('\\') ||
        !path.endsWith("/snapshot.txt"))
        return false;
#ifdef Q_OS_WIN
    if (path.size() < 3 || !QStringLiteral("ABCDEFGHIJKLMNOPQRSTUVWXYZ").contains(path.front().toUpper()) ||
        path.mid(1, 2) != ":/" || path.mid(2).contains(':'))
        return false;
    for (const auto &part : path.mid(3).split('/'))
        if (part.endsWith('.') || part.endsWith(' '))
            return false;
    return true;
#else
    return path.startsWith('/');
#endif
}

Result<QByteArray> readFile(const QString &path)
{
    if (!validPath(path))
        return denied();

    QByteArray data(byteLimit + 1, '\0');
#ifdef Q_OS_WIN
    QString current = path.left(3);
    const auto drive = QDir::toNativeSeparators(current);
    const auto kind = GetDriveTypeW(reinterpret_cast<LPCWSTR>(drive.utf16()));
    if (kind != DRIVE_FIXED && kind != DRIVE_REMOVABLE && kind != DRIVE_RAMDISK)
        return denied();

    // Pin each directory without delete sharing before opening the next component.
    Handles handles;
    const auto parts = path.mid(3).split('/');
    for (int i = 0; i < parts.size(); ++i) {
        if (!current.endsWith('/'))
            current += '/';
        current += parts.at(i);
        const bool directory = i + 1 < parts.size();
        const auto native = QDir::toNativeSeparators(current);
        const auto handle = CreateFileW(reinterpret_cast<LPCWSTR>(native.utf16()),
            directory ? FILE_READ_ATTRIBUTES : GENERIC_READ,
            directory ? FILE_SHARE_READ | FILE_SHARE_WRITE : FILE_SHARE_READ, nullptr, OPEN_EXISTING,
            FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS, nullptr);
        if (handle == INVALID_HANDLE_VALUE)
            return openError(GetLastError());
        handles.values.push_back(handle);
        BY_HANDLE_FILE_INFORMATION info{};
        if (GetFileType(handle) != FILE_TYPE_DISK || !GetFileInformationByHandle(handle, &info) ||
            (info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) ||
            bool(info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != directory ||
            (!directory && info.nNumberOfLinks != 1))
            return denied();
    }
    wchar_t resolved[32768];
    const DWORD length = GetFinalPathNameByHandleW(handles.values.back(), resolved, DWORD(std::size(resolved)), 0);
    if (!length || length >= std::size(resolved) ||
        QString::fromWCharArray(resolved, int(length)).compare(
            QStringLiteral("\\\\?\\") + QDir::toNativeSeparators(path), Qt::CaseInsensitive) != 0)
        return denied();
    DWORD count = 0;
    if (!ReadFile(handles.values.back(), data.data(), DWORD(data.size()), &count, nullptr))
        return unavailable();
    data.resize(int(count));
#else
    Descriptor directory{::open("/", O_RDONLY | O_DIRECTORY | O_CLOEXEC)};
    if (directory.value < 0)
        return unavailable();
    for (const auto &part : path.mid(1).split('/').mid(0, path.count('/') - 1)) {
        const auto name = QFile::encodeName(part);
        const auto next = ::openat(directory.value, name.constData(), O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC);
        if (next < 0)
            return openError(errno);
        ::close(directory.value);
        directory.value = next;
    }
    const Descriptor identity{::openat(directory.value, "snapshot.txt", O_PATH | O_NOFOLLOW | O_CLOEXEC)};
    if (identity.value < 0)
        return openError(errno);
    struct stat info{};
    if (::fstat(identity.value, &info) != 0)
        return unavailable();
    if (!S_ISREG(info.st_mode) || info.st_nlink != 1)
        return denied();
    // Reopen the validated inode by descriptor, even if its directory entry has changed.
    const auto descriptorPath = QByteArray("/proc/self/fd/") + QByteArray::number(identity.value);
    const Descriptor file{::open(descriptorPath.constData(), O_RDONLY | O_NONBLOCK | O_CLOEXEC)};
    if (file.value < 0)
        return unavailable();
    int used = 0;
    while (used < data.size()) {
        const auto count = ::read(file.value, data.data() + used, size_t(data.size() - used));
        if (count == 0)
            break;
        if (count < 0) {
            if (errno == EINTR)
                continue;
            return unavailable();
        }
        used += int(count);
    }
    data.resize(used);
#endif
    return data;
}
}
