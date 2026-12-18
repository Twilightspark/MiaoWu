#include "workspace.h"
#include "platform/checked_project_file.h"
#include <QCryptographicHash>
#include <QDir>
#include <QJsonArray>
#include <QJsonDocument>
#include <QLockFile>
#include <QProcess>
#include <QRegularExpression>
#include <QSaveFile>
#include <QSet>
#include <QTemporaryDir>
#include <algorithm>

namespace mw::code {
using namespace core;
namespace {
const Error invalid{ErrorCode::Invalid,"Invalid source manifest or patch"};
const Error denied{ErrorCode::Denied,"Source or project binding is not granted"};
const Error conflict{ErrorCode::Conflict,"Source baseline or patch proof changed"};
const Error unavailable{ErrorCode::Unavailable,"Source or work copy unavailable"};
const Error busy{ErrorCode::Busy,"Project registry is busy"};
const QRegularExpression hex64(R"(\A[0-9a-f]{64}\z)");
const QRegularExpression hex32(R"(\A[0-9a-f]{32}\z)");
constexpr int fileLimit=128;
constexpr int bytesLimit=16*1024*1024;

QByteArray encode(const QJsonObject &object) { return QJsonDocument(object).toJson(QJsonDocument::Compact); }
QString sha(const QByteArray &data)
{
    return QString::fromLatin1(QCryptographicHash::hash(data,QCryptographicHash::Sha256).toHex());
}
std::optional<QByteArray> stateFile(const QString &file,int limit)
{
    const QFileInfo info(file);
    QFile source(file);
    if (info.isSymLink() || !info.isFile() || !source.open(QIODevice::ReadOnly))
        return {};
    auto bytes=source.read(limit+1);
    return bytes.size()<=limit && source.atEnd() ? std::optional<QByteArray>(std::move(bytes)) : std::nullopt;
}

bool nameAllowed(const QString &path)
{
    static const QRegularExpression forbidden(R"([\\:*?"<>|\x00-\x1f])");
    static const QRegularExpression device(R"(\A(?:CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])(?:\.|$))",
                                            QRegularExpression::CaseInsensitiveOption);
    if (path.isEmpty() || path.size()>180 || path.startsWith('/') || QDir::cleanPath(path)!=path ||
        forbidden.match(path).hasMatch())
        return false;
    for (const auto &part : path.split('/')) {
        if (part.isEmpty() || part=="." || part==".." || part.compare(".git",Qt::CaseInsensitive)==0 ||
            part.compare("miaowu-copy.json",Qt::CaseInsensitive)==0 ||
            part.endsWith('.') || part.endsWith(' ') || device.match(part).hasMatch())
            return false;
    }
    return true;
}
QString newline(const QString &text)
{
    const int crlf=text.count("\r\n");
    const int lf=text.count('\n')-crlf;
    const int cr=text.count('\r')-crlf;
    const int kinds=int(crlf>0)+int(lf>0)+int(cr>0);
    if (kinds>1)
        return "mixed";
    return crlf ? "crlf" : lf ? "lf" : cr ? "cr" : "none";
}

struct TextFile {
    QString path, pin, identity, text;
    bool bom=false;
};
using Sources=QMap<QString,TextFile>;

Result<Sources> loadSources(const QString &root,const QJsonArray &rows)
{
    if (rows.isEmpty() || rows.size()>fileLimit)
        return invalid;
    Sources files;
    QSet<QString> folded;
    int total=0;
    for (const auto item : rows) {
        const auto row=item.toObject();
        const auto path=row["path"].toString(), hash=row["sha256"].toString();
        if (row.size()!=2 || !nameAllowed(path) || !hex64.match(hash).hasMatch() || folded.contains(path.toCaseFolded()))
            return invalid;
        const auto file=platform::checkedFile(root,path);
        if (!file || sha(file->bytes)!=hash)
            return conflict;
        total+=file->bytes.size();
        if (total>bytesLimit)
            return invalid;
        const bool bom=file->bytes.startsWith("\xef\xbb\xbf");
        const auto textBytes=bom ? file->bytes.mid(3) : file->bytes;
        // 保留第二个 BOM 和原始换行。
        const auto prefix=QByteArray("x")+textBytes;
        const auto decoded=QString::fromUtf8(prefix);
        if (decoded.contains(QChar::Null) || decoded.toUtf8()!=prefix)
            return invalid;
        files.insert(path,TextFile{path,hash,file->identity,decoded.mid(1),bom});
        folded.insert(path.toCaseFolded());
    }
    return files;
}

QJsonObject search(const Sources &files,const QString &keyword,bool symbol)
{
    QJsonArray matches;
    const QRegularExpression symbols(QStringLiteral(R"((?<![\p{L}\p{N}_])()")+
        QRegularExpression::escape(keyword)+QStringLiteral(R"()(?![\p{L}\p{N}_]))"));
    const QRegularExpression breaks(QStringLiteral("\r\n|\n|\r"));
    for (const auto &file : files) {
        int line=1, start=0;
        auto separators=breaks.globalMatch(file.text);
        for (;;) {
            const auto separator=separators.hasNext() ? separators.next() : QRegularExpressionMatch{};
            const auto endOfLine=separator.hasMatch() ? separator.capturedStart() : file.text.size();
            const auto raw=file.text.mid(start,endOfLine-start);
            const auto found=symbol ? symbols.match(raw).capturedStart(1) : raw.indexOf(keyword,0,Qt::CaseInsensitive);
            if (found>=0) {
                int cut=qMax(0,found-60), end=qMin(raw.size(),found+keyword.size()+90);
                if (cut>0 && raw[cut].isLowSurrogate())
                    --cut;
                if (end<raw.size() && raw[end].isLowSurrogate())
                    ++end;
                matches.append(QJsonObject{{"path",file.path},{"sha256",file.pin},{"line",line},
                    {"column",found+1},{"offset",start+found},{"excerpt",raw.mid(cut,end-cut)}});
                if (matches.size()==24)
                    return {{"matches",matches},{"limitReached",true}};
            }
            if (!separator.hasMatch())
                break;
            start=separator.capturedEnd();
            ++line;
        }
    }
    return {{"matches",matches},{"limitReached",false}};
}

QJsonObject metadata(const Sources &files)
{
    QJsonArray rows;
    for (const auto &file : files)
        rows.append(QJsonObject{{"path",file.path},{"sha256",file.pin},{"encoding",file.bom ? "utf8-bom" : "utf8"},
            {"lineEnding",newline(file.text)},{"characters",file.text.size()}});
    return {{"files",rows}};
}

Result<QJsonObject> status(const QString &git,const QString &root,const Sources &files)
{
    const QFileInfo executable(git), metadata(root+"/.git");
    if (!executable.isAbsolute() || !executable.isFile() || executable.isSymLink() ||
        !metadata.isDir() || metadata.isSymLink() || metadata.canonicalFilePath()!=root+"/.git")
        return QJsonObject{{"available",false},{"changes",QJsonArray{}}};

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
    process.setProcessEnvironment(env);
    process.setWorkingDirectory(root);
    QStringList args{"--no-optional-locks","--literal-pathspecs","-c","core.fsmonitor=false",
        "-c","core.untrackedCache=false","--git-dir="+root+"/.git","--work-tree="+root,
        "status","--porcelain=v1","-z","--untracked-files=all","--no-renames","--ignore-submodules=all","--"};
    args+=files.keys();
    process.start(git,args,QIODevice::ReadOnly);
    if (!process.waitForFinished(5000) || process.exitStatus()!=QProcess::NormalExit || process.exitCode())
        return QJsonObject{{"available",false},{"changes",QJsonArray{}}};
    const auto raw=process.readAllStandardOutput();
    if (raw.size()>32768)
        return invalid;
    QJsonArray changes;
    for (const auto &item : raw.split('\0')) {
        if (item.isEmpty())
            continue;
        const auto path=QString::fromUtf8(item.mid(3));
        if (item.size()<4 || item.at(2)!=' ' || !files.contains(path))
            return invalid;
        changes.append(QJsonObject{{"path",path},{"status",QString::fromLatin1(item.left(2))}});
    }
    return QJsonObject{{"available",true},{"changes",changes}};
}

struct Edit { int offset; QString before, after; };
struct Plan {
    QString pin;
    QJsonArray changes;
    Sources final;
};

bool validBoundary(const QString &text,int position)
{
    return position>=0 && position<=text.size() && (position==text.size() || !text[position].isLowSurrogate());
}
QByteArray serialized(const TextFile &file)
{
    return (file.bom ? QByteArray("\xef\xbb\xbf") : QByteArray{})+file.text.toUtf8();
}

Result<Plan> makePlan(const QJsonObject &request,const Sources &sources)
{
    const auto changes=request["changes"].toArray();
    if (changes.isEmpty() || changes.size()>fileLimit || !request["changes"].isArray())
        return invalid;
    Plan result;
    result.final=sources;
    QSet<QString> affected;
    QJsonObject fingerprints;
    for (auto change : changes) {
        const auto item=change.toObject();
        const auto path=item["path"].toString();
        const auto from=sources.constFind(path);
        const auto operations=item["edits"].toArray();
        if (item.size()!=3 || from==sources.constEnd() || affected.contains(path) ||
            !item["edits"].isArray() || operations.isEmpty() || operations.size()>64)
            return invalid;
        if (item["sha256"]!=from->pin)
            return conflict;
        affected.insert(path);
        QVector<Edit> edits;
        for (const auto operation : operations) {
            const auto fields=operation.toObject();
            const auto start=fields["offset"].toInt(-1);
            const auto old=fields["before"].toString(), newer=fields["after"].toString();
            if (fields.size()!=3 || !fields["before"].isString() || !fields["after"].isString() ||
                old.size()>4096 || newer.size()>4096 || old==newer || newer.contains(QChar::Null) ||
                !validBoundary(from->text,start) || old.size()>from->text.size()-start ||
                !validBoundary(from->text,start+old.size()))
                return invalid;
            if (from->text.mid(start,old.size())!=old)
                return conflict;
            edits.append({start,old,newer});
        }
        std::sort(edits.begin(),edits.end(),[](const Edit &a,const Edit &b){return a.offset<b.offset;});
        for (int index=1;index<edits.size();++index) {
            const auto &old=edits.at(index-1),&next=edits.at(index);
            if (old.offset==next.offset || old.offset+old.before.size()>next.offset)
                return invalid;
        }
        auto &output=result.final[path];
        for (auto edit=edits.crbegin();edit!=edits.crend();++edit)
            output.text.replace(edit->offset,edit->before.size(),edit->after);
        const auto bytes=serialized(output);
        if (bytes.size()>8*1024*1024)
            return invalid;
        output.pin=sha(bytes);
        result.changes.append(QJsonObject{{"path",path},{"beforeSha256",from->pin},{"afterSha256",output.pin},
            {"encoding",from->bom ? "utf8-bom" : "utf8"},{"lineEnding",newline(output.text)},{"edits",operations}});
    }
    int size=0;
    for (const auto &file : result.final) {
        size+=serialized(file).size();
        if (size>bytesLimit)
            return invalid;
    }
    for (const auto &source : sources)
        fingerprints.insert(source.path,source.identity);
    auto sealed=request;
    sealed.remove("proof");
    sealed.insert("identities",fingerprints);
    result.pin=sha(encode(sealed));
    return result;
}

bool save(const QString &path,const QByteArray &data)
{
    QSaveFile file(path);
    file.setDirectWriteFallback(false);
    return file.open(QIODevice::WriteOnly) && file.write(data)==data.size() && file.commit();
}

bool below(const QString &path,const QString &directory)
{
#ifdef Q_OS_WIN
    return path.compare(directory,Qt::CaseInsensitive)==0 || path.startsWith(directory+"/",Qt::CaseInsensitive);
#else
    return path==directory || path.startsWith(directory+"/");
#endif
}
}

bool validDirectory(const QString &path)
{
    const QFileInfo info(path);
#ifdef Q_OS_WIN
    const auto mode=Qt::CaseInsensitive;
#else
    const auto mode=Qt::CaseSensitive;
#endif
    return info.isAbsolute() && info.isDir() && !info.isSymLink() && !path.startsWith("//") &&
        !path.contains('\\') && info.canonicalFilePath().compare(path,mode)==0;
}

Result<QJsonObject> Workspace::run(const QString &method,const QJsonObject &request) const
{
    if (request["projectId"]!=project || !hex32.match(request["binding"].toString()).hasMatch())
        return denied;
    const auto registry=state+"/projects.json";
    QLockFile lease(registry+".lock");
    lease.setStaleLockTime(0);
    if (!lease.tryLock(0))
        return busy;
    const auto raw=stateFile(registry,1024*1024), binding=stateFile(state+"/"+project+".binding",32);
    if (!raw || !binding || QString::fromLatin1(*binding)!=request["binding"].toString())
        return denied;
    const auto directory=QJsonDocument::fromJson(*raw).object();
    const auto root=directory["projects"].toObject()[project].toString();
    if (directory["format"].toInt()!=1 || !validDirectory(root) || below(output,root) || below(root,output))
        return denied;
    const auto manifest=request["files"].toArray();
    auto loaded=loadSources(root,manifest);
    const auto sources=std::get_if<Sources>(&loaded);
    if (!sources)
        return std::get<Error>(loaded);
    if (method=="search") {
        const auto query=request["query"].toString().trimmed(),kind=request["kind"].toString();
        return request.size()==5 && !query.isEmpty() && query.size()<=96 && (kind=="symbol" || kind=="text")
            ? Result<QJsonObject>(search(*sources,query,kind=="symbol")) : invalid;
    }
    if (method=="status")
        return request.size()==3 ? status(git,root,*sources) : invalid;
    if (method=="describe")
        return request.size()==3 ? Result<QJsonObject>(metadata(*sources)) : invalid;
    const bool copy=method=="copy";
    if (request.size()!=(copy ? 5 : 4))
        return invalid;
    auto planned=makePlan(request,*sources);
    const auto patch=std::get_if<Plan>(&planned);
    if (!patch)
        return std::get<Error>(planned);
    QJsonObject preview{{"projectId",project},{"binding",request["binding"]},{"proof",patch->pin},{"changes",patch->changes}};
    if (!copy)
        return preview;
    if (request["proof"]!=patch->pin)
        return conflict;

    QTemporaryDir scratch(output+"/copy-XXXXXX");
    if (!scratch.isValid())
        return unavailable;
    QJsonArray inventory;
    for (const auto &file : patch->final) {
        const auto target=scratch.path()+"/"+file.path;
        if (!QDir().mkpath(QFileInfo(target).absolutePath()) || !save(target,serialized(file)))
            return unavailable;
        const auto checked=platform::checkedFile(scratch.path(),file.path);
        if (!checked || sha(checked->bytes)!=file.pin)
            return conflict;
        inventory.append(QJsonObject{{"path",file.path},{"sha256",file.pin},
            {"beforeSha256",sources->value(file.path).pin},{"lineEnding",newline(file.text)},
            {"encoding",file.bom ? "utf8-bom" : "utf8"}});
    }
    auto fresh=loadSources(root,manifest);
    const auto current=std::get_if<Sources>(&fresh);
    if (!current || current->size()!=sources->size())
        return conflict;
    for (const auto &item : *current)
        if (item.identity!=sources->value(item.path).identity)
            return conflict;
    preview.insert("copyId",QFileInfo(scratch.path()).fileName());
    preview.insert("files",inventory);
    if (!save(scratch.path()+"/miaowu-copy.json",encode(preview)))
        return unavailable;
    scratch.setAutoRemove(false);
    return preview;
}
}
