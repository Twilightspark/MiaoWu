#include "publication.h"
#include <QDir>
#include <QFile>
#include <QRegularExpression>
#include <QUuid>
#ifdef Q_OS_WIN
#include <windows.h>
#include <vector>
#include <cstring>
#else
#include <cerrno>
#include <fcntl.h>
#include <linux/openat2.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <unistd.h>
#endif

namespace mw::artifact {
using namespace core;
namespace {
const Error unavailable{ErrorCode::Unavailable,"Export storage unavailable"};
const Error conflict{ErrorCode::Conflict,"Destination already exists or has changed"};
const Error uncertain{ErrorCode::UnknownOutcome,"Export requires reconciliation"};
const Error missing{ErrorCode::NotFound,"Export is missing"};
constexpr int maximumLimit=24*1024*1024;

#ifdef Q_OS_WIN
struct Handle {
    HANDLE value=INVALID_HANDLE_VALUE;
    ~Handle() { if (value!=INVALID_HANDLE_VALUE) CloseHandle(value); }
};
LPCWSTR native(const QString &value) { return reinterpret_cast<LPCWSTR>(value.utf16()); }
QString identity(const BY_HANDLE_FILE_INFORMATION &info)
{
    return QString("%1:%2:%3:%4:%5").arg(uint(info.dwVolumeSerialNumber)).arg(uint(info.nFileIndexHigh))
        .arg(uint(info.nFileIndexLow)).arg(uint(info.ftCreationTime.dwHighDateTime))
        .arg(uint(info.ftCreationTime.dwLowDateTime));
}
struct Directory {
    std::vector<HANDLE> held;
    QString prefix, id;
    ~Directory() { for (auto h : held) CloseHandle(h); }
    explicit Directory(const QString &path)
    {
        static const QRegularExpression drive(R"(\A[A-Za-z]:/)");
        if (!drive.match(path).hasMatch() || path!=QDir::cleanPath(path) ||
            GetDriveTypeW(native(QDir::toNativeSeparators(path.left(3))))!=DRIVE_FIXED)
            return;
        prefix=QStringLiteral("\\\\?\\")+path.left(2);
        const auto parts=path.mid(3).split('/');
        for (const auto &part : parts) {
            if (!validName(part))
                return;
            prefix+="\\"+part;
            auto h=CreateFileW(native(prefix),FILE_READ_ATTRIBUTES,FILE_SHARE_READ | FILE_SHARE_WRITE,
                nullptr,OPEN_EXISTING,FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,nullptr);
            if (h==INVALID_HANDLE_VALUE)
                return;
            held.push_back(h);
            BY_HANDLE_FILE_INFORMATION info{};
            if (!GetFileInformationByHandle(h,&info) || GetFileType(h)!=FILE_TYPE_DISK ||
                !(info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) ||
                (info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT))
                return;
            id=identity(info);
        }
        valid=true;
    }
    bool valid=false;
    QString path(const QString &name) const { return prefix+"\\"+name; }
};
#else
struct Handle {
    int value=-1;
    ~Handle() { if (value>=0) ::close(value); }
};
QString identity(const struct stat &info)
{
    return QString("%1:%2").arg(qulonglong(info.st_dev)).arg(qulonglong(info.st_ino));
}
struct Directory {
    Handle handle;
    QString id;
    explicit Directory(const QString &path)
    {
        if (!path.startsWith('/') || path.startsWith("//") || path!=QDir::cleanPath(path))
            return;
        auto encoded=QFile::encodeName(path);
        if (QFile::decodeName(encoded)!=path)
            return;
        struct open_how how{};
        how.flags=O_RDONLY | O_DIRECTORY | O_CLOEXEC;
        how.resolve=RESOLVE_NO_SYMLINKS;
        handle.value=int(syscall(SYS_openat2,AT_FDCWD,encoded.constData(),&how,sizeof(how)));
        struct stat info{};
        if (handle.value>=0 && fstat(handle.value,&info)==0)
            id=identity(info);
    }
};
#endif

QString checkedDirectory(const Directory &directory)
{
#ifdef Q_OS_WIN
    return directory.valid ? directory.id : QString{};
#else
    return directory.id;
#endif
}
}

bool validName(const QString &name)
{
    static const QRegularExpression invalid(R"([\\/:*?"<>|\x00-\x1f])");
    static const QRegularExpression device(R"(\A(?:CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])(?:\.|$))",
                                            QRegularExpression::CaseInsensitiveOption);
#ifndef Q_OS_WIN
    if (QFile::decodeName(QFile::encodeName(name))!=name)
        return false;
#endif
    return !name.isEmpty() && name.size()<=180 && !name.endsWith('.') && !name.endsWith(' ') &&
        !invalid.match(name).hasMatch() && !device.match(name).hasMatch();
}

QString directoryIdentity(const QString &directory)
{
    return checkedDirectory(Directory(directory));
}

Result<ObservedFile> inspect(const QString &directory,const QString &name,int maximum)
{
    Directory parent(directory);
    if (!validName(name) || maximum<1 || maximum>maximumLimit || checkedDirectory(parent).isEmpty())
        return unavailable;
#ifdef Q_OS_WIN
    Handle file{CreateFileW(native(parent.path(name)),GENERIC_READ,FILE_SHARE_READ,nullptr,OPEN_EXISTING,
        FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS,nullptr)};
    if (file.value==INVALID_HANDLE_VALUE)
        return GetLastError()==ERROR_FILE_NOT_FOUND ? missing : unavailable;
    BY_HANDLE_FILE_INFORMATION info{};
    if (!GetFileInformationByHandle(file.value,&info) || GetFileType(file.value)!=FILE_TYPE_DISK ||
        (info.dwFileAttributes & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DIRECTORY)) ||
        info.nNumberOfLinks!=1 || info.nFileSizeHigh || info.nFileSizeLow>maximum)
        return conflict;
    QByteArray bytes(int(info.nFileSizeLow),Qt::Uninitialized);
    DWORD count=0;
    if (!ReadFile(file.value,bytes.data(),DWORD(bytes.size()),&count,nullptr) || count!=DWORD(bytes.size()))
        return unavailable;
#else
    auto leaf=QFile::encodeName(name);
    Handle file{openat(parent.handle.value,leaf.constData(),O_PATH | O_NOFOLLOW | O_CLOEXEC)};
    if (file.value<0)
        return errno==ENOENT ? missing : unavailable;
    struct stat info{},after{};
    if (fstat(file.value,&info) || !S_ISREG(info.st_mode) || info.st_nlink!=1 ||
        info.st_size<0 || info.st_size>maximum)
        return conflict;
    const auto fdPath=QByteArray("/proc/self/fd/")+QByteArray::number(file.value);
    Handle read{::open(fdPath.constData(),O_RDONLY | O_NONBLOCK | O_CLOEXEC)};
    QFile input;
    if (read.value<0 || !input.open(read.value,QIODevice::ReadOnly))
        return unavailable;
    auto bytes=input.read(maximum+1);
    if (bytes.size()!=info.st_size || fstat(read.value,&after) || after.st_nlink!=1 ||
        after.st_ctim.tv_sec!=info.st_ctim.tv_sec || after.st_ctim.tv_nsec!=info.st_ctim.tv_nsec)
        return conflict;
#endif
    return ObservedFile{identity(info),bytes};
}

Result<void> publish(const QString &directory,const QString &expectedParent,const QString &name,
                     const QByteArray &bytes,const std::function<bool(const QString &)> &intent,int maximum)
{
    Directory parent(directory);
    if (!validName(name) || maximum<1 || maximum>maximumLimit || bytes.size()>maximum || expectedParent.isEmpty() || checkedDirectory(parent)!=expectedParent)
        return conflict;
#ifdef Q_OS_WIN
    const auto temporary=".mw-export-"+QUuid::createUuid().toString(QUuid::Id128);
    const auto file=parent.path(temporary), target=parent.path(name);
    Handle h{CreateFileW(native(file),GENERIC_WRITE | DELETE,0,nullptr,CREATE_NEW,
        FILE_ATTRIBUTE_NORMAL | FILE_FLAG_WRITE_THROUGH,nullptr)};
    if (h.value==INVALID_HANDLE_VALUE)
        return unavailable;
    struct Cleanup {
        HANDLE handle;
        bool pending=true;
        ~Cleanup() {
            FILE_DISPOSITION_INFO info{TRUE};
            if (pending) SetFileInformationByHandle(handle,FileDispositionInfo,&info,sizeof(info));
        }
    } cleanup{h.value};
    DWORD count=0;
    BY_HANDLE_FILE_INFORMATION info{};
    if (!WriteFile(h.value,bytes.constData(),DWORD(bytes.size()),&count,nullptr) ||
        count!=DWORD(bytes.size()) || !FlushFileBuffers(h.value) || !GetFileInformationByHandle(h.value,&info) ||
        !intent(identity(info)))
        return unavailable;
    const auto length=target.size()*int(sizeof(wchar_t));
    std::vector<quint64> buffer((offsetof(FILE_RENAME_INFO,FileName)+length+sizeof(wchar_t)+7)/8);
    auto rename=reinterpret_cast<FILE_RENAME_INFO *>(buffer.data());
    rename->ReplaceIfExists=FALSE;
    rename->RootDirectory=nullptr;
    rename->FileNameLength=DWORD(length);
    std::memcpy(rename->FileName,target.utf16(),size_t(length));
    if (!SetFileInformationByHandle(h.value,FileRenameInfo,rename,DWORD(buffer.size()*8))) {
        const auto code=GetLastError();
        return code==ERROR_ALREADY_EXISTS || code==ERROR_FILE_EXISTS ? conflict : uncertain;
    }
    cleanup.pending=false;
    wchar_t finalPath[4096];
    const auto countPath=GetFinalPathNameByHandleW(h.value,finalPath,4096,0);
    if (!countPath || countPath>=4096 || QString::fromWCharArray(finalPath,int(countPath)).compare(target,Qt::CaseInsensitive) ||
        !FlushFileBuffers(h.value))
        return uncertain;
#else
    const auto target=QFile::encodeName(name);
    const auto fd=parent.handle.value;
    Handle h{openat(fd,".",O_WRONLY | O_TMPFILE | O_CLOEXEC,0600)};
    if (h.value<0)
        return unavailable;
    int offset=0;
    while (offset<bytes.size()) {
        const auto size=::write(h.value,bytes.constData()+offset,size_t(bytes.size()-offset));
        if (size<0 && errno==EINTR)
            continue;
        if (size<=0)
            return unavailable;
        offset+=int(size);
    }
    struct stat info{};
    if (fsync(h.value) || fstat(h.value,&info) || !intent(identity(info)))
        return unavailable;
    if (directoryIdentity(directory)!=expectedParent)
        return uncertain;
    // 从同一个句柄建立目标目录项，目标存在时内核拒绝。
    const auto source=QByteArray("/proc/self/fd/")+QByteArray::number(h.value);
    if (linkat(AT_FDCWD,source.constData(),fd,target.constData(),AT_SYMLINK_FOLLOW))
        return errno==EEXIST ? conflict : uncertain;
    if (fsync(fd) || directoryIdentity(directory)!=expectedParent)
        return uncertain;
#endif
    return std::monostate{};
}
}
