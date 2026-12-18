#include "platform/checked_project_file.h"
#include <QDir>
#include <QFile>
#include <QRegularExpression>
#include <QCryptographicHash>
#ifdef Q_OS_WIN
#include <windows.h>
#include <vector>
#else
#include <fcntl.h>
#include <sys/stat.h>
#include <linux/openat2.h>
#include <sys/syscall.h>
#include <unistd.h>
#endif

namespace mw::platform {
namespace {
constexpr int maximum = 8 * 1024 * 1024;

#ifdef Q_OS_WIN
struct Handles {
    std::vector<HANDLE> items;
    ~Handles() { for (auto h : items) CloseHandle(h); }
};
#else
struct Descriptor {
    int fd;
    ~Descriptor() { if (fd >= 0) ::close(fd); }
};
#endif

std::optional<File> load(const QString &root, const QString &relative)
{
    const QString path = root + "/" + relative;
    if (relative.isEmpty() || relative.startsWith('/') || path.contains('\\') ||
        path.contains(QChar(0)) || path.size() > 2048 || path != QDir::cleanPath(path) ||
        !QDir::isAbsolutePath(root) || root.startsWith("//"))
        return {};
    QByteArray key, bytes;
#ifdef Q_OS_WIN
    static const QRegularExpression drive(R"(\A[A-Za-z]:/)");
    static const QRegularExpression device(R"(\A(?:CON|AUX|NUL|PRN|COM[0-9¹²³]|LPT[0-9¹²³])(?:\.|$))",
                                            QRegularExpression::CaseInsensitiveOption);
    if (!drive.match(path).hasMatch() || path.mid(2).contains(':') ||
        GetDriveTypeW(reinterpret_cast<LPCWSTR>(QDir::toNativeSeparators(path.left(3)).utf16())) != DRIVE_FIXED)
        return {};
    Handles handles;
    auto prefix = QStringLiteral("\\\\?\\") + path.left(2);
    const auto parts = path.mid(3).split('/');
    for (int i = 0; i < parts.size(); ++i) {
        const auto &part = parts[i];
        if (part.isEmpty() || part.endsWith('.') || part.endsWith(' ') || device.match(part).hasMatch())
            return {};
        prefix += "\\" + part;
        const bool dir = i + 1 < parts.size();
        HANDLE h = CreateFileW(reinterpret_cast<LPCWSTR>(prefix.utf16()), dir ? FILE_READ_ATTRIBUTES : GENERIC_READ,
            dir ? FILE_SHARE_READ | FILE_SHARE_WRITE : FILE_SHARE_READ, nullptr, OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
        if (h == INVALID_HANDLE_VALUE)
            return {};
        handles.items.push_back(h);
        BY_HANDLE_FILE_INFORMATION info{};
        if (GetFileType(h) != FILE_TYPE_DISK || !GetFileInformationByHandle(h,&info) ||
            (info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) ||
            bool(info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != dir)
            return {};
        key += QByteArray::number(uint(info.dwVolumeSerialNumber)) + ":" + QByteArray::number(uint(info.nFileIndexHigh))
             + ":" + QByteArray::number(uint(info.nFileIndexLow)) + ";";
        if (!dir) {
            wchar_t resolved[4096];
            const auto n = GetFinalPathNameByHandleW(h,resolved,4096,0);
            if (!n || n >= 4096 || QString::fromWCharArray(resolved,int(n)).compare(prefix,Qt::CaseInsensitive) ||
                info.nNumberOfLinks != 1 || info.nFileSizeHigh || info.nFileSizeLow > maximum)
                return {};
            key += QByteArray::number(uint(info.ftLastWriteTime.dwHighDateTime)) + ":" +
                   QByteArray::number(uint(info.ftLastWriteTime.dwLowDateTime));
            bytes.resize(int(info.nFileSizeLow));
            DWORD count = 0;
            if (!ReadFile(h,bytes.data(),DWORD(bytes.size()),&count,nullptr) || count != DWORD(bytes.size()))
                return {};
        }
    }
#else
    const auto openPath = [](int parent, const QString &name, bool directory) {
        struct open_how how{};
        how.flags = O_PATH | O_CLOEXEC | (directory ? O_DIRECTORY : 0);
        how.resolve = RESOLVE_NO_SYMLINKS | (directory ? 0 : RESOLVE_BENEATH | RESOLVE_NO_XDEV);
        const auto encoded = QFile::encodeName(name);
        if (QFile::decodeName(encoded) != name)
            return -1;
        return int(syscall(SYS_openat2,parent,encoded.constData(),&how,sizeof(how)));
    };
    Descriptor base{openPath(AT_FDCWD,root,true)};
    if (base.fd < 0)
        return {};
    Descriptor item{openPath(base.fd,relative,false)};
    struct stat parent{}, before{}, after{};
    if (item.fd < 0 || fstat(base.fd,&parent) || fstat(item.fd,&before) ||
        !S_ISREG(before.st_mode) || before.st_nlink != 1 || before.st_size < 0 || before.st_size > maximum)
        return {};
    const auto proc = QByteArray("/proc/self/fd/") + QByteArray::number(item.fd);
    Descriptor reader{::open(proc.constData(),O_RDONLY | O_NONBLOCK | O_CLOEXEC)};
    QFile file;
    if (reader.fd < 0 || !file.open(reader.fd,QIODevice::ReadOnly))
        return {};
    bytes = file.read(maximum+1);
    if (bytes.size() != before.st_size || file.error() != QFile::NoError || fstat(reader.fd,&after) ||
        after.st_ino != before.st_ino || after.st_dev != before.st_dev || after.st_nlink != 1 ||
        after.st_ctim.tv_sec != before.st_ctim.tv_sec || after.st_ctim.tv_nsec != before.st_ctim.tv_nsec)
        return {};
    key = QByteArray::number(qulonglong(parent.st_dev)) + ":" + QByteArray::number(qulonglong(parent.st_ino))
        + ":" + QByteArray::number(qulonglong(before.st_ino)) + ":" + QByteArray::number(qlonglong(before.st_ctim.tv_sec))
        + ":" + QByteArray::number(qlonglong(before.st_ctim.tv_nsec));
#endif
    return File{bytes,QString::fromLatin1(QCryptographicHash::hash(key,QCryptographicHash::Sha256).toHex())};
}
}

std::optional<File> checkedFile(const QString &root, const QString &relative)
{
    auto first = load(root,relative);
    if (!first)
        return {};
    // 从根重新解析，拒绝读取期间发生的目录项替换。
    const auto second = load(root,relative);
    if (!second || first->identity != second->identity || first->bytes != second->bytes)
        return {};
    return first;
}
}
