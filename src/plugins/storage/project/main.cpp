#include <QCoreApplication>
#include <QDir>
#include <QFile>
#include <QFileInfo>
#include <QJsonDocument>
#include <QJsonObject>
#include <QLockFile>
#include <QRegularExpression>
#include <QSaveFile>
#include <QUuid>
#include <cstdio>

namespace {
constexpr qint64 maximumRegistryBytes=1024*1024;

int fail(const char *message)
{
    std::fprintf(stderr,"%s\n",message);
    return 3;
}

bool samePath(const QString &left,const QString &right)
{
#ifdef Q_OS_WIN
    return left.compare(right,Qt::CaseInsensitive)==0;
#else
    return left==right;
#endif
}

QString localDirectory(const QString &path)
{
    const auto clean=QDir::fromNativeSeparators(path);
    if (!QDir::isAbsolutePath(clean) || clean.startsWith("//"))
        return {};
    const QFileInfo info(clean);
    if (!info.isDir() || info.isSymLink())
        return {};
    const auto canonical=info.canonicalFilePath();
    return samePath(canonical,QDir::cleanPath(clean)) && !canonical.startsWith("//") ? canonical : QString();
}

bool projectId(const QString &id)
{
    static const QRegularExpression pattern(QStringLiteral("\\Ap-[0-9a-f]{32}\\z"));
    return pattern.match(id).hasMatch();
}

QString restoredProject(const QString &path)
{
    const auto root=localDirectory(path);
    if (root.isEmpty())
        return {};
    const QFileInfo receipt(QDir(root).filePath("restore-receipt.json"));
    QFile file(receipt.absoluteFilePath());
    if (!receipt.isFile() || receipt.isSymLink() || !file.open(QIODevice::ReadOnly))
        return {};
    const auto raw=file.read(4097);
    if (raw.size()>4096 || !file.atEnd())
        return {};
    QJsonParseError error;
    const auto doc=QJsonDocument::fromJson(raw,&error);
    const auto fields=doc.object();
    const auto id=fields.value("scope").toString();
    static const QRegularExpression digest(QStringLiteral("\\A[0-9a-f]{64}\\z"));
    if (error.error!=QJsonParseError::NoError || fields.size()!=3 || !projectId(id) ||
        fields.value("kind").toString()!="project" || !digest.match(fields.value("manifestSha256").toString()).hasMatch() ||
        localDirectory(QDir(root).filePath("v1/"+id)).isEmpty())
        return {};
    return id;
}

int output(const QJsonObject &value)
{
    const auto bytes=QJsonDocument(value).toJson(QJsonDocument::Compact);
    return std::fwrite(bytes.constData(),1,size_t(bytes.size()),stdout)==size_t(bytes.size()) ? 0 : 1;
}

bool load(const QString &path,QJsonObject &projects)
{
    const QFileInfo info(path);
    if (info.isSymLink())
        return false;
    if (!info.exists())
        return true;
    QFile file(path);
    if (!info.isFile() || !file.open(QIODevice::ReadOnly))
        return false;
    auto bytes=file.read(maximumRegistryBytes+1);
    if (bytes.size()>maximumRegistryBytes || !file.atEnd())
        return false;
    QJsonParseError error;
    const auto doc=QJsonDocument::fromJson(bytes,&error);
    if (error.error!=QJsonParseError::NoError || !doc.isObject())
        return false;
    const auto registry=doc.object();
    if (registry.size()!=2 || registry.value("format").toInt()!=1 || !registry.value("projects").isObject())
        return false;
    projects=registry.value("projects").toObject();
    for (auto it=projects.constBegin();it!=projects.constEnd();++it) {
        const auto stored=it.value().toString();
        if (!projectId(it.key()) || !QDir::isAbsolutePath(stored) || stored.startsWith("//") ||
            stored!=QDir::cleanPath(stored))
            return false;
    }
    return true;
}

bool save(const QString &path,const QJsonObject &projects)
{
    const auto bytes=QJsonDocument(QJsonObject{{"format",1},{"projects",projects}}).toJson(QJsonDocument::Compact);
    if (bytes.size()>maximumRegistryBytes)
        return false;
    QSaveFile file(path);
    file.setDirectWriteFallback(false);
    return file.open(QIODevice::WriteOnly) && file.write(bytes)==bytes.size() && file.commit();
}

int run(const QStringList &args)
{
    if (args.size()<2)
        return 2;
    const auto command=args.at(1);
    if ((command=="list" && args.size()!=3) ||
        ((command=="register" || command=="resolve") && args.size()!=4) ||
        (command=="rebind" && args.size()!=6) ||
        (command=="bind-restored" && args.size()!=5) ||
        (command!="list" && command!="register" && command!="resolve" && command!="rebind" && command!="bind-restored"))
        return 2;
    const auto root=localDirectory(args.at(2));
    if (root.isEmpty())
        return fail("Project registry requires a real local state directory");
    const auto file=QDir(root).filePath("projects.json");
    QLockFile lock(file+".lock");
    lock.setStaleLockTime(0);
    if (!lock.tryLock(0))
        return fail(lock.error()==QLockFile::LockFailedError ?
                    "Project registry is busy" : "Cannot lock the project registry");
    QJsonObject projects;
    if (!load(file,projects))
        return fail("Project registry is unavailable or invalid");
    if (command=="list")
        return output(QJsonObject{{"projects",projects}});
    if (command=="resolve") {
        const auto id=args.at(3);
        const auto path=localDirectory(projects.value(id).toString());
        if (!projectId(id) || path.isEmpty())
            return fail("Project is missing or needs rebinding");
        return output(QJsonObject{{"id",id},{"path",path}});
    }

    const auto path=localDirectory(args.last());
    if (path.isEmpty())
        return fail("Project path must identify an existing local directory");
    auto existing=projects.constEnd();
    for (auto it=projects.constBegin();it!=projects.constEnd();++it)
        if (samePath(it.value().toString(),path)) {
            existing=it;
            break;
        }
    QString id;
    if (command=="register") {
        if (existing!=projects.constEnd())
            return output(QJsonObject{{"id",existing.key()},{"path",path}});
        id="p-"+QUuid::createUuid().toString(QUuid::Id128);
    } else if (command=="bind-restored") {
        id=restoredProject(args.at(3));
        if (id.isEmpty())
            return fail("Restore receipt is missing or is not for a project");
        if ((existing!=projects.constEnd() && existing.key()!=id) ||
            (projects.contains(id) && !samePath(projects.value(id).toString(),path)))
            return fail("Restore conflicts with an existing project binding");
    } else {
        id=args.at(3);
        if (!projectId(id) || !projects.contains(id) ||
            !samePath(projects.value(id).toString(),QDir::fromNativeSeparators(args.at(4))))
            return fail("Project ID or expected old path does not match");
        if (existing!=projects.constEnd() && existing.key()!=id)
            return fail("Target directory already belongs to another project");
    }
    // 先轮换根绑定，旧授权不能因目录移回原处而复活。失败时保持拒绝。
    QSaveFile binding(QDir(root).filePath(id+".binding"));
    const auto revision=QUuid::createUuid().toByteArray(QUuid::Id128);
    if (!binding.open(QIODevice::WriteOnly) || binding.write(revision)!=revision.size() || !binding.commit())
        return fail("Cannot rotate project binding");
    projects.insert(id,path);
    if (!save(file,projects))
        return fail("Cannot save project registry");
    return output(QJsonObject{{"id",id},{"path",path}});
}
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto result=run(app.arguments());
    if (result==2)
        std::fputs("Usage: mw_project list STATE | register STATE DIRECTORY | resolve STATE ID | "
                   "rebind STATE ID OLD_DIRECTORY NEW_DIRECTORY | bind-restored STATE RESTORED DIRECTORY\n",stderr);
    return result;
}
