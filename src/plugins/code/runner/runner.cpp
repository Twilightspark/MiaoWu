#include "runner.h"
#include "platform/checked_project_file.h"
#include <QCoreApplication>
#include <QCryptographicHash>
#include <QDeadlineTimer>
#include <QDirIterator>
#include <QFile>
#include <QJsonArray>
#include <QJsonDocument>
#include <QProcess>
#include <QRegularExpression>
#include <QSaveFile>
#include <QSet>
#include <QTemporaryDir>
#include <optional>
#ifdef Q_OS_LINUX
#include <sys/resource.h>
#include <unistd.h>
#endif

namespace mw::code::runner {
using namespace core;
namespace {
const Error disabled{ErrorCode::Disabled,"No qualified build isolation backend"};
const Error invalid{ErrorCode::Invalid,"Invalid isolated build request"};
const Error unavailable{ErrorCode::Unavailable,"Isolated build staging unavailable"};
const Error conflict{ErrorCode::Conflict,"Source or toolchain digest changed"};
constexpr int outputLimit=32*1024;
constexpr int sourceLimit=16*1024*1024;
const QRegularExpression shaPattern(R"(\A[0-9a-f]{64}\z)");
const QRegularExpression copyPattern(R"(\A[A-Za-z0-9][A-Za-z0-9_-]{0,95}\z)");

#ifdef Q_OS_LINUX
QByteArray encode(const QJsonObject &value) { return QJsonDocument(value).toJson(QJsonDocument::Compact); }
QString sha(const QByteArray &data) {return QString::fromLatin1(QCryptographicHash::hash(data,QCryptographicHash::Sha256).toHex());}

bool localDir(const QString &path)
{
    const QFileInfo info(path);
    return info.isAbsolute() && info.isDir() && !info.isSymLink() && info.canonicalFilePath()==path;
}

std::optional<QByteArray> bounded(const QString &path,int max)
{
    const QFileInfo info(path);
    QFile file(path);
    if (!info.isFile() || info.isSymLink() || !file.open(QIODevice::ReadOnly))
        return {};
    auto data=file.read(max+1);
    return file.atEnd() && data.size()<=max ? std::optional<QByteArray>(data) : std::nullopt;
}

bool save(const QString &path,const QByteArray &data)
{
    QSaveFile file(path);
    file.setDirectWriteFallback(false);
    return file.open(QIODevice::WriteOnly) && file.write(data)==data.size() && file.commit();
}

struct Backend {
    QString executable;
    QString config;
    QJsonObject toolchain;
};

std::optional<Backend> backend(const Settings &settings)
{
    const auto raw=bounded(settings.backendConfig,8192);
    if (!raw || !shaPattern.match(settings.approvedConfig).hasMatch() || sha(*raw)!=settings.approvedConfig)
        return {};
    const auto parsed=QJsonDocument::fromJson(*raw).object();
    const auto tools=parsed["tools"].toObject();
    if (parsed.size()!=3 || parsed["format"].toInt()!=1 || tools.size()!=4 || !parsed["backend"].isObject())
        return {};
    const auto pin=parsed["backend"].toObject();
    const auto path=pin["path"].toString();
    const auto binary=[](const QString &path,const QString &hash) {
        const QFileInfo info(path);
        if (!info.isAbsolute() || !info.isFile() || !info.isExecutable() || !shaPattern.match(hash).hasMatch())
            return false;
        const auto bytes=bounded(info.canonicalFilePath(),64*1024*1024);
        return bytes && sha(*bytes)==hash;
    };
    if (pin.size()!=2 || !binary(path,pin["sha256"].toString()))
        return {};
    for (const QString tool : {"cmake","g++","ninja","ctest"})
        if (!binary("/usr/bin/"+tool,tools[tool].toString()))
            return {};
    return Backend{path,settings.approvedConfig,tools};
}

QString hostNamespace(const char *type)
{
    char buffer[128];
    const auto path=QByteArray("/proc/self/ns/")+type;
    const auto count=::readlink(path.constData(),buffer,sizeof(buffer));
    return count>0 && count<int(sizeof(buffer)) ? QString::fromLatin1(buffer,int(count)) : QString{};
}

QStringList arguments(const QString &source,const QString &out,const QStringList &command)
{
    return QStringList{"--unshare-all","--unshare-user","--disable-userns","--die-with-parent","--new-session",
        "--cap-drop","ALL","--clearenv","--setenv","PATH","/usr/bin:/bin","--setenv","HOME","/tmp",
        "--setenv","LC_ALL","C.UTF-8","--ro-bind","/usr","/usr","--symlink","usr/bin","/bin",
        "--symlink","usr/lib","/lib","--symlink","usr/lib64","/lib64","--symlink","usr/sbin","/sbin",
        "--proc","/proc","--dev","/dev","--size","67108864","--tmpfs","/tmp","--ro-bind",source,"/src",
        "--bind",out,"/out","--chdir","/out","--"}+command;
}

bool withinBudget(const QString &path)
{
    QDirIterator entries(path,QDir::Files | QDir::Dirs | QDir::NoDotAndDotDot | QDir::Hidden | QDir::System,
        QDirIterator::Subdirectories);
    int count=0;
    qint64 bytes=0;
    while (entries.hasNext()) {
        entries.next();
        const auto info=entries.fileInfo();
        if (++count>2000)
            return false;
        if (info.isFile() && !info.isSymLink())
            bytes+=info.size();
        if (bytes>64*1024*1024)
            return false;
    }
    return true;
}

struct Outcome {
    QString state;
    int exit=-1;
    QByteArray out,err;
};

class BoundedProcess final : public QProcess {
protected:
    void setupChildProcess() override
    {
        constrain(RLIMIT_NPROC,96);
        constrain(RLIMIT_NOFILE,128);
        constrain(RLIMIT_FSIZE,64*1024*1024);
        constrain(RLIMIT_AS,2ULL*1024*1024*1024);
        constrain(RLIMIT_CPU,50);
        constrain(RLIMIT_CORE,0);
    }

private:
    static void constrain(int resource,rlim_t budget)
    {
        struct rlimit current{};
        if (getrlimit(resource,&current))
            _exit(126);
        const auto cap=qMin(current.rlim_max,budget);
        struct rlimit next{qMin(current.rlim_cur,cap),cap};
        if (setrlimit(resource,&next))
            _exit(126);
    }
};

Outcome execute(const Backend &backend,const QString &source,const QString &target,
               const QStringList &command,const QDeadlineTimer &deadline,const Cancellation &cancelled)
{
    Outcome answer;
    BoundedProcess process;
    QProcessEnvironment env;
    env.insert("PATH","/usr/bin:/bin");
    process.setProcessEnvironment(env);
    process.setStandardInputFile(QProcess::nullDevice());
    const auto maxStart=int(qMin(qint64(3000),deadline.remainingTime()));
    if (cancelled() || maxStart<=0) {
        answer.state=cancelled() ? "cancelled" : "timeout";
        return answer;
    }
    process.start(backend.executable,arguments(source,target,command),QIODevice::ReadOnly);
    if (!process.waitForStarted(maxStart)) {
        answer.state="unavailable";
        return answer;
    }
    auto drain=[&]() {
        for (auto channel : {QProcess::StandardOutput,QProcess::StandardError}) {
            auto &bytes=channel==QProcess::StandardOutput ? answer.out : answer.err;
            const auto data=channel==QProcess::StandardOutput ? process.readAllStandardOutput() : process.readAllStandardError();
            if (bytes.size()+data.size()>outputLimit && answer.state.isEmpty())
                answer.state="outputLimit";
            bytes+=data.left(qMax(0,outputLimit-bytes.size()));
        }
    };
    auto limits=[&]() {
        if (!answer.state.isEmpty())
            return;
        if (cancelled()) answer.state="cancelled";
        else if (deadline.hasExpired()) answer.state="timeout";
        else if (!withinBudget(target)) answer.state="outputLimit";
    };
    while (process.state()!=QProcess::NotRunning) {
        process.waitForReadyRead(25);
        drain();
        QCoreApplication::processEvents(QEventLoop::AllEvents,5);
        limits();
        if (!answer.state.isEmpty()) {
            process.kill();
            process.waitForFinished(3000);
            break;
        }
    }
    drain();
    limits();
    if (process.exitStatus()==QProcess::NormalExit)
        answer.exit=process.exitCode();
    if (answer.state.isEmpty())
        answer.state=answer.exit==0 ? "passed" : "failed";
    return answer;
}

QJsonObject probe(const Backend &backend,const QString &root)
{
    QTemporaryDir trial(root+"/probe-XXXXXX");
    if (!trial.isValid())
        return {{"qualified",false},{"reason","probeDirectory"}};
    const auto source=trial.path()+"/src", out=trial.path()+"/out", privateFile=trial.path()+"/private.txt";
    if (!QDir().mkdir(source) || !QDir().mkdir(out) || !save(source+"/visible.txt","visible") ||
        !save(privateFile,"private"))
        return {{"qualified",false},{"reason","probePreparation"}};
    const auto parentNet=hostNamespace("net"),parentPid=hostNamespace("pid"),parentMount=hostNamespace("mnt");
    const QString script=QStringLiteral(
        "set -eu\n"
        "test -r /src/visible.txt\n"
        "test ! -e \"$1\"\n"
        "test ! -e /home/mw\n"
        "test ! -e /etc/passwd\n"
        "test -z \"$(printenv MW_RUNNER_PRIVATE_MARKER || true)\"\n"
        "if (printf probe > /src/forbidden.txt) 2>/dev/null; then exit 9; fi\n"
        "printf 'writable' > /out/ready.txt\n"
        "/usr/bin/readlink /proc/self/ns/net\n"
        "/usr/bin/readlink /proc/self/ns/pid\n"
        "/usr/bin/readlink /proc/self/ns/mnt\n");
    const auto outcome=execute(backend,source,out,{"/usr/bin/sh","-c",script,"probe",privateFile},
        QDeadlineTimer(5000),[]{return false;});
    const auto lines=QString::fromUtf8(outcome.out).trimmed().split('\n');
    const auto marker=bounded(out+"/ready.txt",16);
    const bool passed=outcome.state=="passed" && lines.size()==3 && marker && *marker=="writable" &&
        !parentNet.isEmpty() && !parentPid.isEmpty() && !parentMount.isEmpty() &&
        lines[0].startsWith("net:[") && lines[0]!=parentNet && lines[1].startsWith("pid:[") && lines[1]!=parentPid &&
        lines[2].startsWith("mnt:[") && lines[2]!=parentMount && !QFileInfo::exists(source+"/forbidden.txt");
    return {{"qualified",passed},{"backend","bubblewrap"},{"reason",passed ? "probePassed" : "probeRejected"},
        {"configSha256",backend.config},{"tools",backend.toolchain},{"probeExit",outcome.exit},
        {"probeError",QString::fromUtf8(outcome.err).left(1024)}};
}

bool allowed(const QString &file)
{
    static const QRegularExpression unsafe(R"([\\:*?"<>|\x00-\x1f])");
    if (file.isEmpty() || file.size()>180 || file.startsWith('/') || file!=QDir::cleanPath(file) ||
        unsafe.match(file).hasMatch())
        return false;
    for (const auto &piece : file.split('/'))
        if (piece.isEmpty() || piece=="." || piece==".." || piece.compare(".git",Qt::CaseInsensitive)==0)
            return false;
    return true;
}

Result<QJsonArray> snapshot(const QString &source,const QString &staged,const QJsonArray &manifest)
{
    if (!localDir(source) || manifest.isEmpty() || manifest.size()>128)
        return invalid;
    bool configured=false;
    QJsonArray files;
    QSet<QString> seen;
    int total=0;
    for (const auto item : manifest) {
        const auto row=item.toObject();
        const auto path=row["path"].toString(), hash=row["sha256"].toString();
        if (row.size()!=2 || !allowed(path) || !shaPattern.match(hash).hasMatch() || seen.contains(path.toCaseFolded()))
            return invalid;
        seen.insert(path.toCaseFolded());
        const auto file=platform::checkedFile(source,path);
        if (!file || sha(file->bytes)!=hash)
            return conflict;
        total+=file->bytes.size();
        if (total>sourceLimit)
            return invalid;
        const auto dest=staged+"/"+path;
        if (!QDir().mkpath(QFileInfo(dest).absolutePath()) || !save(dest,file->bytes))
            return unavailable;
        files.append(QJsonObject{{"path",path},{"sha256",hash}});
        configured|=path=="CMakeLists.txt";
    }
    return configured ? Result<QJsonArray>(files) : invalid;
}

QJsonObject phaseRecord(const QString &phase,const QStringList &command,const Outcome &result)
{
    return {{"phase",phase},{"command",QJsonArray::fromStringList(command)},{"status",result.state},
        {"exit",result.exit},{"stdout",QString::fromUtf8(result.out)},{"stderr",QString::fromUtf8(result.err)},
        {"stdoutSha256",sha(result.out)},{"stderrSha256",sha(result.err)}};
}
#endif
}

Result<QJsonObject> inspect(const Settings &settings)
{
#ifdef Q_OS_LINUX
    if (!localDir(settings.outputRoot))
        return invalid;
    if (const auto config=backend(settings))
        return probe(*config,settings.outputRoot);
    return QJsonObject{{"qualified",false},{"reason","unapprovedOrMissingBackend"}};
#else
    Q_UNUSED(settings);
    return QJsonObject{{"qualified",false},{"reason","noPlatformBackend"}};
#endif
}

Result<QJsonObject> run(const Settings &settings,const QJsonObject &request,int timeout,
                        const Cancellation &cancelled)
{
#ifdef Q_OS_LINUX
    if (!localDir(settings.sourceRoot) || !localDir(settings.outputRoot) ||
        settings.sourceRoot==settings.outputRoot || settings.outputRoot.startsWith(settings.sourceRoot+"/") ||
        settings.sourceRoot.startsWith(settings.outputRoot+"/"))
        return invalid;
    const auto copy=request["copyId"].toString();
    if (!copyPattern.match(copy).hasMatch() || request.size()!=2 || !request["files"].isArray() || timeout<100)
        return invalid;
    const auto config=backend(settings);
    if (!config || !probe(*config,settings.outputRoot)["qualified"].toBool())
        return disabled;
    QDeadlineTimer deadline(qMin(timeout,120000));
    if (cancelled())
        return Error{ErrorCode::Cancelled,"Build was cancelled before staging"};
    QTemporaryDir isolated(settings.outputRoot+"/job-XXXXXX");
    if (!isolated.isValid())
        return unavailable;
    const auto source=isolated.path()+"/src", target=isolated.path()+"/out";
    if (!QDir().mkdir(source) || !QDir().mkdir(target))
        return unavailable;
    const auto files=snapshot(settings.sourceRoot+"/"+copy,source,request["files"].toArray());
    const auto manifest=std::get_if<QJsonArray>(&files);
    if (!manifest)
        return std::get<Error>(files);
    const QVector<QPair<QString,QStringList>> commands{
        {"configure",{"/usr/bin/cmake","-S","/src","-B","/out/build","-G","Ninja",
            "-DCMAKE_MAKE_PROGRAM=/usr/bin/ninja","-DCMAKE_CXX_COMPILER=/usr/bin/g++","-DCMAKE_BUILD_TYPE=Release"}},
        {"build",{"/usr/bin/cmake","--build","/out/build","--parallel","2"}},
        {"test",{"/usr/bin/ctest","--test-dir","/out/build","--output-on-failure","--timeout","20","--no-tests=error"}}
    };
    QJsonArray receipts;
    QString status="passed", buildState="test";
    for (const auto &phase : commands) {
        const auto result=execute(*config,source,target,phase.second,deadline,cancelled);
        receipts.append(phaseRecord(phase.first,phase.second,result));
        status=result.state;
        buildState=phase.first;
        if (status!="passed")
            break;
    }
    QJsonObject report{{"status",status},{"endedAtPhase",buildState},{"jobId",QFileInfo(isolated.path()).fileName()},
        {"copyId",copy},{"files",*manifest},{"toolchainSha256",config->config},
        {"tools",config->toolchain},{"phases",receipts}};
    const auto bytes=encode(report);
    if (!save(isolated.path()+"/runner-report.json",bytes))
        return unavailable;
    isolated.setAutoRemove(false);
    report.insert("reportSha256",sha(bytes));
    return report;
#else
    Q_UNUSED(settings);
    Q_UNUSED(request);
    Q_UNUSED(timeout);
    Q_UNUSED(cancelled);
    return disabled;
#endif
}
}
