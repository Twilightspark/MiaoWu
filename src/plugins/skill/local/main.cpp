#include "plugins/model/stream_contract.h"
#include "sdk/plugin_host.h"

#include <QCoreApplication>
#include <QCryptographicHash>
#include <QDir>
#include <QFile>
#include <QFileInfo>
#ifdef Q_OS_WIN
#include <windows.h>
#else
#include <cerrno>
#include <fcntl.h>
#include <sys/stat.h>
#include <unistd.h>
#endif

namespace {
using namespace mw::core;
using namespace mw::model;
using namespace mw::sdk;

constexpr int limit = 16*1024;
Error unavailable() { return {ErrorCode::Unavailable,"Cannot read local skill"}; }
Error unsafe() { return {ErrorCode::Denied,"Skill path is not a regular local file"}; }
Error missing() { return {ErrorCode::NotFound,"Skill is unavailable"}; }

class Directory {
public:
    explicit Directory(QString root) : root_(std::move(root)) {}
    ~Directory()
    {
#ifndef Q_OS_WIN
        if (directory_ >= 0)
            ::close(directory_);
#endif
    }
    Directory(const Directory &)=delete;
    Directory &operator=(const Directory &)=delete;
    Result<void> open()
    {
        const QFileInfo info(root_);
        if (!QDir::isAbsolutePath(root_) || root_.startsWith("//") || root_.startsWith("\\\\") ||
            info.isSymLink() || !info.isDir())
            return unsafe();
#ifdef Q_OS_WIN
        const auto requested=QDir::toNativeSeparators(info.absoluteFilePath());
        const auto flags=GetFileAttributesW(reinterpret_cast<LPCWSTR>(requested.utf16()));
        if (flags==INVALID_FILE_ATTRIBUTES || (flags & FILE_ATTRIBUTE_REPARSE_POINT))
            return unsafe();
#endif
        root_=info.canonicalFilePath();
        if (root_.isEmpty() || root_.startsWith("//"))
            return unsafe();
#ifndef Q_OS_WIN
        const auto native=QFile::encodeName(root_);
        directory_=::open(native.constData(),O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC);
        if (directory_<0)
            return unavailable();
#endif
        return std::monostate{};
    }
    Result<QByteArray> read(const QString &name) const
    {
        QByteArray data;
        data.resize(limit+1);
#ifdef Q_OS_WIN
        const auto path=QDir(root_).filePath(name);
        const auto native=QDir::toNativeSeparators(path);
        const auto file=CreateFileW(reinterpret_cast<LPCWSTR>(native.utf16()),GENERIC_READ,FILE_SHARE_READ,
                                    nullptr,OPEN_EXISTING,FILE_FLAG_OPEN_REPARSE_POINT,nullptr);
        if (file==INVALID_HANDLE_VALUE) {
            const auto error=GetLastError();
            return error==ERROR_FILE_NOT_FOUND || error==ERROR_PATH_NOT_FOUND ? missing() : unavailable();
        }
        struct Guard { HANDLE handle; ~Guard() { CloseHandle(handle); } } close{file};
        BY_HANDLE_FILE_INFORMATION info{};
        if (!GetFileInformationByHandle(file,&info) || GetFileType(file)!=FILE_TYPE_DISK ||
            (info.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) || info.nNumberOfLinks!=1)
            return unsafe();

        // Verify the opened handle before reading, including the case of its final component.
        wchar_t resolved[32768];
        const auto count=GetFinalPathNameByHandleW(file,resolved,DWORD(sizeof(resolved)/sizeof(resolved[0])),0);
        if (!count || count>=sizeof(resolved)/sizeof(resolved[0]))
            return unsafe();
        const auto pathFromHandle=QString::fromWCharArray(resolved,int(count));
        if (!pathFromHandle.startsWith("\\\\?\\"))
            return Error{ErrorCode::Denied,"Skill handle is outside a local volume"};
        const QFileInfo opened(QDir::fromNativeSeparators(pathFromHandle.mid(4)));
        if (opened.fileName()!=name || opened.absolutePath().compare(root_,Qt::CaseInsensitive)!=0)
            return Error{ErrorCode::Denied,"Skill handle does not match its configured path"};
        DWORD bytes=0;
        if (!ReadFile(file,data.data(),DWORD(data.size()),&bytes,nullptr))
            return unavailable();
        data.resize(int(bytes));
#else
        const auto native=QFile::encodeName(name);
        const int file=::openat(directory_,native.constData(),O_RDONLY | O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC);
        if (file<0)
            return errno==ENOENT ? missing() : (errno==ELOOP ? unsafe() : unavailable());
        struct Guard { int handle; ~Guard() { ::close(handle); } } close{file};
        struct stat info{};
        if (::fstat(file,&info)!=0 || !S_ISREG(info.st_mode) || info.st_nlink!=1)
            return unsafe();
        int used=0;
        while (used<data.size()) {
            const auto count=::read(file,data.data()+used,size_t(data.size()-used));
            if (count<0 && errno==EINTR)
                continue;
            if (count<0)
                return unavailable();
            if (count==0)
                break;
            used+=int(count);
        }
        data.resize(used);
#endif
        return data;
    }

private:
    QString root_;
#ifndef Q_OS_WIN
    int directory_=-1;
#endif
};

class LocalSkill final : public Plugin {
public:
    LocalSkill(QString workspace,QString directory,QString packagedName={},QByteArray digest={})
        : workspace_(std::move(workspace)), directory_(std::move(directory)),
          packagedName_(std::move(packagedName)), digest_(std::move(digest)) {}

    Result<void> activate(Context &context) override
    {
        auto opened=directory_.open();
        if (auto *error=std::get_if<Error>(&opened))
            return *error;
        auto registered=context.provide("skill.read@1","get",
            [this](InvokeContext &invoke,const JsonValue &params,Responder &reply) {
                if (invoke.scope!=workspace_) {
                    reply.error(ErrorCode::Denied,"Skill belongs to another workspace");
                    return;
                }
                const auto *skill=string(params,"skillId");
                if (!exact(params,1) || !skill || !id(*skill)) {
                    reply.error(ErrorCode::Invalid,"Invalid skill identifier");
                    return;
                }
                const auto name="skill-"+*skill+".txt";
                if (!packagedName_.isEmpty() && name!=packagedName_) {
                    reply.error(ErrorCode::NotFound,"Skill is not part of the installed package");
                    return;
                }
                auto read=directory_.read(name);
                if (auto *error=std::get_if<Error>(&read)) {
                    reply.error(error->code,error->message);
                    return;
                }
                auto data=std::get<QByteArray>(std::move(read));
                if (data.size()>limit) {
                    reply.error(ErrorCode::Invalid,"Skill exceeds the size limit");
                    return;
                }
                if (!digest_.isEmpty() && QCryptographicHash::hash(data,QCryptographicHash::Sha256).toHex()!=digest_) {
                    reply.error(ErrorCode::Denied,"Installed skill digest differs from its approved package");
                    return;
                }
                if (data.startsWith("\xef\xbb\xbf"))
                    data.remove(0,3);
                const auto decoded=QString::fromUtf8(data.constData(),data.size());
                if (decoded.toUtf8()!=data || decoded.contains(QChar(0))) {
                    reply.error(ErrorCode::Invalid,"Skill must be bounded UTF-8 text");
                    return;
                }
                reply.result(JsonValue(JsonValue::Object{{"text",JsonValue(decoded)}}));
            });
        if (auto *error=std::get_if<Error>(&registered))
            return *error;
        handle_=std::get<Handle>(std::move(registered));
        return std::monostate{};
    }
    void deactivate(StopReason) override { handle_.reset(); }
private:
    QString workspace_;
    Directory directory_;
    QString packagedName_;
    QByteArray digest_;
    Handle handle_;
};
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args=app.arguments();
    if (args.size()==4 && args.at(1).startsWith("--skill-file=") &&
        args.at(2).startsWith("--skill-sha256=") && args.at(3).startsWith("--workspace=")) {
        const QFileInfo file(args.at(1).mid(13));
        const auto name=file.fileName();
        const auto digest=args.at(2).mid(15).toLatin1();
        const auto workspace=args.at(3).mid(12);
        if (!file.isAbsolute() || !name.startsWith("skill-") || !name.endsWith(".txt") ||
            !id(name.mid(6,name.size()-10)) || !id(workspace) || digest.size()!=64 ||
            QByteArray::fromHex(digest).toHex()!=digest)
            return 2;
        LocalSkill plugin(workspace,file.absolutePath(),name,digest);
        return runPlugin(plugin,{{"skill.read@1"},{},{},{}});
    }
    if (args.size()!=3 || !args.at(1).startsWith("--workspace=") || !id(args.at(1).mid(12)) ||
        !args.at(2).startsWith("--skill-root=") || args.at(2).mid(13).isEmpty())
        return 2;
    LocalSkill plugin(args.at(1).mid(12),args.at(2).mid(13));
    return runPlugin(plugin,{{"skill.read@1"},{},{},{}});
}
