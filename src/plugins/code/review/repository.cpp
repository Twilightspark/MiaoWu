#include "repository.h"

#include <QDir>
#include <QFileInfo>
#include <QProcess>
#include <QRegularExpression>

namespace mw::code {
namespace {
const QRegularExpression objectId(R"(\A[0-9a-f]{40}(?:[0-9a-f]{24})?\z)");
}

bool Repository::available() const
{
    const QFileInfo exe(git), metadata(root+"/.git");
    return !root.isEmpty() && exe.isAbsolute() && exe.isFile() && !exe.isSymLink() &&
        metadata.isDir() && !metadata.isSymLink() && metadata.canonicalFilePath()==root+"/.git";
}

std::optional<QByteArray> Repository::run(const QStringList &args,const QByteArray &input) const
{
    QProcess process;
    auto env=QProcessEnvironment::systemEnvironment();
    for (const auto &key : env.keys())
        if (key.startsWith("GIT_",Qt::CaseInsensitive))
            env.remove(key);
    env.insert("GIT_CONFIG_NOSYSTEM","1");
#ifdef Q_OS_WIN
    env.insert("GIT_CONFIG_GLOBAL","NUL");
#else
    env.insert("GIT_CONFIG_GLOBAL","/dev/null");
#endif
    env.insert("GIT_OPTIONAL_LOCKS","0");
    env.insert("GIT_TERMINAL_PROMPT","0");
    env.insert("GIT_NO_LAZY_FETCH","1");
    env.insert("GIT_NO_REPLACE_OBJECTS","1");
    env.insert("GIT_AUTHOR_NAME","MiaoWu");
    env.insert("GIT_AUTHOR_EMAIL","review@miaowu.invalid");
    env.insert("GIT_COMMITTER_NAME","MiaoWu");
    env.insert("GIT_COMMITTER_EMAIL","review@miaowu.invalid");
    if (!scratch.isEmpty())
        env.insert("GIT_INDEX_FILE",scratch+"/index");
    process.setProcessEnvironment(env);
    process.setWorkingDirectory(root);
    process.start(git,QStringList{"--no-optional-locks","--literal-pathspecs",
        "-c","core.fsmonitor=false","-c","core.untrackedCache=false","-c","commit.gpgSign=false",
        "-c","protocol.allow=never","-c","core.hooksPath="+(scratch.isEmpty() ? QString{} : scratch+"/hooks"),"--git-dir="+root+"/.git","--work-tree="+root}+args);
    if (!process.waitForStarted(4000))
        return {};
    if (!input.isEmpty() && process.write(input)!=input.size())
        return {};
    process.closeWriteChannel();
    if (!process.waitForFinished(8000) || process.exitStatus()!=QProcess::NormalExit || process.exitCode())
        return {};
    const auto result=process.readAllStandardOutput();
    return result.size()<=8*1024*1024+4096 ? std::optional<QByteArray>(result) : std::nullopt;
}

bool Repository::writable() const
{
    if (!available() || QFileInfo::exists(root+"/.git/worktrees"))
        return false;
    const auto branch=run({"symbolic-ref","-q","HEAD"});
    return branch && QString::fromLatin1(branch->trimmed())!=ref && !run({"symbolic-ref","-q",ref});
}

QString Repository::head() const
{
    if (!available())
        return {};
    const auto result=run({"rev-parse","--verify",ref+"^{commit}"});
    const auto value=result ? QString::fromLatin1(result->trimmed()) : QString{};
    return objectId.match(value).hasMatch() ? value : QString{};
}
}
