#include "publish_directory.h"

#include <QDir>
#include <QFile>
#include <QFileInfo>
#ifdef Q_OS_WIN
#include <windows.h>
#else
#include <cerrno>
#include <fcntl.h>
#include <linux/fs.h>
#include <sys/syscall.h>
#include <unistd.h>
#endif

namespace mw::backup {
using namespace core;

Result<void> publishDirectory(const QString &source,const QString &target)
{
#ifdef Q_OS_WIN
    const auto prefix=QStringLiteral(R"(\\?\)");
    const auto from=prefix+QDir::toNativeSeparators(source),to=prefix+QDir::toNativeSeparators(target);
    if (MoveFileExW(reinterpret_cast<LPCWSTR>(from.utf16()),reinterpret_cast<LPCWSTR>(to.utf16()),MOVEFILE_WRITE_THROUGH))
        return std::monostate{};
    const auto code=GetLastError();
    if (code==ERROR_ALREADY_EXISTS || code==ERROR_FILE_EXISTS)
        return Error{ErrorCode::Conflict,"Restore destination already exists"};
#else
    if (syscall(SYS_renameat2,AT_FDCWD,QFile::encodeName(source).constData(),AT_FDCWD,
                QFile::encodeName(target).constData(),RENAME_NOREPLACE)==0) {
        const auto parent=QFile::encodeName(QFileInfo(target).absolutePath());
        const auto fd=::open(parent.constData(),O_RDONLY|O_DIRECTORY|O_CLOEXEC);
        if (fd<0)
            return Error{ErrorCode::UnknownOutcome,"Restore was moved but parent sync could not be opened"};
        const auto synced=::fsync(fd);
        ::close(fd);
        return !synced ? Result<void>(std::monostate{}) :
            Error{ErrorCode::UnknownOutcome,"Restore was moved but parent sync could not be verified"};
    }
    if (errno==EEXIST || errno==ENOTEMPTY)
        return Error{ErrorCode::Conflict,"Restore destination already exists"};
#endif
    return Error{ErrorCode::Unavailable,"Could not publish the staged restore directory"};
}
}
