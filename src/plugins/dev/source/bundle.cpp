#include "platform/checked_project_file.h"
#include "bundle.h"
#include "core/json_value.h"

#include <QCoreApplication>
#include <QCryptographicHash>
#include <QDirIterator>
#include <QFile>
#include <QJsonDocument>
#include <QJsonObject>
#include <QRegularExpression>
#include <QSet>

namespace {
using namespace mw::core;
using mw::platform::checkedFile;
const Error invalid{ErrorCode::Invalid,"Invalid development source request"};
const Error denied{ErrorCode::Denied,"Development source is outside the current release grant"};
const Error changed{ErrorCode::Conflict,"Source release inventory changed"};
const QRegularExpression digest(R"(\A[0-9a-f]{64}\z)");
const QRegularExpression release(R"(\A[a-z][a-z0-9-]{0,47}\z)");
const QRegularExpression commit(R"(\A[0-9a-f]{40}\z)");
const QRegularExpression safePath(R"(\A[A-Za-z0-9_-][A-Za-z0-9_.-]*(?:/[A-Za-z0-9_-][A-Za-z0-9_.-]*)*\z)");
const QRegularExpression secretName(R"((?:^|[./_-])(?:secrets?|credentials?|passwords?|tokens?|private-key)(?:$|[./_-]))",
                                    QRegularExpression::CaseInsensitiveOption);
const QRegularExpression secretText(
    R"delimiter(-----BEGIN (?:[A-Z0-9 ]+ )?PRIVATE KEY-----|(?:sk-(?:proj-|ant-|live-)?[A-Za-z0-9_-]{24,}|gh[pousr]_[A-Za-z0-9]{30,})|(?i:api[_-]?key|api[_-]?token|access[_-]?token|secret[_-]?key)\s*[:=]\s*["'][A-Za-z0-9_./+=-]{20,}["'])delimiter");
const QSet<QString> platformSources{"src/platform/random_token.h","src/platform/linux/random_token.cpp",
                                    "src/platform/win/random_token.cpp"};
const QSet<QString> mandatory{
    "CMakeLists.txt","LICENSE","README.md","src/sdk/plugin_host.h","src/protocol/envelope.cpp",
    "src/kernel/profile.cpp","src/plugins/system/bus/bus_host.cpp","src/plugins/demo/echo/main.cpp",
    "src/app/launcher.cpp","assets/brand.qrc","assets/MiaoWu.ico","docs/contracts/directions.json",
    "docs/schemas/frame.schema.json","scripts/build.sh","scripts/build.ps1","resources/skills/skill-miaowu-extension.txt"
};
constexpr int maxFile=8*1024*1024,maxTotal=48*1024*1024,maxSlice=32768;

QString sha(QByteArray bytes)
{
    return QString::fromLatin1(QCryptographicHash::hash(bytes,QCryptographicHash::Sha256).toHex());
}

bool number(const QJsonValue &field,int min,int max)
{
    const auto value=field.toDouble(-1);
    return value>=min && value<=max && value==static_cast<int>(value);
}

std::optional<QJsonObject> json(const QByteArray &bytes)
{
    const auto parsed=JsonValue::parse(bytes);
    const auto *value=std::get_if<JsonValue>(&parsed);
    return value && value->object() ? std::optional<QJsonObject>(QJsonDocument::fromJson(bytes).object()) : std::nullopt;
}

bool relative(const QString &name)
{
    if (name.size()>240 || !safePath.match(name).hasMatch() ||
        (secretName.match(name).hasMatch() && !platformSources.contains(name)))
        return false;
    for (const auto &part : name.split('/'))
        if (part.endsWith('.') || part=="." || part==".." || part=="build" || part=="history" || part=="__pycache__")
            return false;
    return true;
}

bool entries(const QJsonObject &rows,const QString &pin,int ceiling)
{
    if (rows.isEmpty() || rows.size()>1024 || !digest.match(pin).hasMatch())
        return false;
    auto sorted=rows.keys();
    sorted.sort();
    QSet<QString> folded;
    QByteArray inventory;
    qint64 total=0;
    for (const auto &name : sorted) {
        const auto row=rows.value(name).toObject();
        const auto filePin=row["sha256"].toString(),key=name.toCaseFolded();
        if (!relative(name) || folded.contains(key) || row.size()!=2 || !number(row["bytes"],0,ceiling) ||
            !digest.match(filePin).hasMatch())
            return false;
        folded.insert(key);
        total+=row["bytes"].toInt();
        inventory+=filePin.toLatin1()+"  "+QByteArray::number(row["bytes"].toInt())+"  "+name.toLatin1()+"\n";
    }
    return total<=maxTotal && sha(inventory)==pin;
}

bool approvedPayload(const QByteArray &bytes,const QJsonObject &row,const QString &name)
{
    if (bytes.size()!=row["bytes"].toInt(-1) || sha(bytes)!=row["sha256"].toString())
        return false;
    return name.endsWith(".png") || name.endsWith(".ico") || !secretText.match(QString::fromUtf8(bytes)).hasMatch();
}

class Source {
public:
    Source(QString path,QString approved):path_(std::move(path)),approved_(std::move(approved)) {}

    Result<QJsonObject> run(const QString &method,const QJsonObject &request) const
    {
        const auto entry=checkedFile(path_,"source-manifest.json");
        if (!entry || entry->bytes.size()>256*1024 || sha(entry->bytes)!=approved_)
            return changed;
        const auto document=json(entry->bytes);
        if (!document || !validManifest(*document))
            return changed;
        const auto info=*document;
        if ((method!="resolve" && method!="read") || request.size()!=(method=="read" ? 6 : 3) ||
            request["release"]!=info["release"] || request["coreSha256"]!=info["coreSha256"] ||
            request["platform"]!=info["platform"])
            return denied;
        const auto files=info["files"].toObject();
        if (method=="resolve") {
            if (!intact(files))
                return changed;
            auto resolved=info;
            resolved.remove("files");
            resolved.insert("fileCount",files.size());
            resolved.insert("sourceManifestSha256",approved_);
            return resolved;
        }
        const auto name=request["file"].toString();
        if (!relative(name) || !files.contains(name) || !number(request["offset"],0,maxFile) ||
            !number(request["limit"],1,maxSlice))
            return invalid;
        const auto content=checkedFile(path_,"source/"+name);
        const auto row=files.value(name).toObject();
        if (!content || !approvedPayload(content->bytes,row,name))
            return changed;
        const auto offset=request["offset"].toInt();
        if (offset>content->bytes.size())
            return invalid;
        const auto selected=content->bytes.mid(offset,request["limit"].toInt());
        return QJsonObject{{"file",name},{"sha256",row["sha256"]},{"offset",offset},{"bytes",selected.size()},
            {"eof",offset+selected.size()==content->bytes.size()},{"base64",QString::fromLatin1(selected.toBase64())}};
    }

private:
    QString path_,approved_;

    bool validManifest(const QJsonObject &manifest) const
    {
        const auto target=manifest["platform"].toString(),wire=manifest["wire"].toString();
        const auto files=manifest["files"].toObject(),core=manifest["core"].toObject();
        if (manifest.size()!=12 || manifest["format"]!=1 || wire!="MW/2" ||
            (target!="windows" && target!="linux") || !release.match(manifest["release"].toString()).hasMatch() ||
            !commit.match(manifest["sourceRevision"].toString()).hasMatch() ||
            !digest.match(manifest["runtimeCatalogSha256"].toString()).hasMatch() ||
            !entries(files,manifest["treeSha256"].toString(),maxFile) ||
            !entries(core,manifest["coreSha256"].toString(),maxFile) || core.size()!=4)
            return false;
        const auto ending=target=="windows" ? QStringLiteral(".exe") : QString{};
        for (const QString key : {"MiaoWu","mw_kernel","mw_system_bus","mw_process_guard"})
            if (!core.contains(key+ending))
                return false;
        for (const auto &name : mandatory)
            if (!files.contains(name))
                return false;
        for (const auto &name : platformSources)
            if (!files.contains(name))
                return false;
        const auto libraries=manifest["dependencies"].toObject(),settings=manifest["options"].toObject();
        return libraries.size()==8 && libraries["license"]=="Apache-2.0" && libraries["language"]=="C++17" &&
            libraries["generator"]=="Ninja" && libraries["cmake"]=="3.24" && libraries["zlib"]=="system-development" &&
            libraries["llama"]=="optional-external-b4514" &&
            libraries["qt"]==(target=="windows" ? "5.15.2" : "5.15.15") &&
            libraries["compiler"]==(target=="windows" ? "MinGW-8.1" : "GCC-14") &&
            settings.size()==3 && settings["MW_LLAMA_SOURCE"]==QString{} &&
            settings["BUILD_TESTING"]=="OFF" && settings["CMAKE_BUILD_TYPE"]=="Release";
    }

    bool intact(const QJsonObject &files) const
    {
        const QDir root(path_);
        const auto entries=root.entryList(QDir::AllEntries|QDir::Hidden|QDir::System|QDir::NoDotAndDotDot);
        if (QSet<QString>(entries.begin(),entries.end())!=
            QSet<QString>{"README.txt","source","source-manifest.json"})
            return false;
        QDirIterator iterator(path_+"/source",QDir::AllEntries|QDir::Hidden|QDir::System|QDir::NoDotAndDotDot,
                              QDirIterator::Subdirectories);
        int seen=0, scanned=0;
        while (iterator.hasNext()) {
            const auto path=iterator.next();
            const auto info=iterator.fileInfo();
            const auto name=path.mid(path_.size()+8);
            if (++scanned>2048 || !relative(name) || info.isSymLink())
                return false;
            if (info.isDir())
                continue;
            const auto row=files.value(name).toObject();
            const auto data=checkedFile(path_,"source/"+name);
            if (row.isEmpty() || !data || !approvedPayload(data->bytes,row,name))
                return false;
            ++seen;
        }
        return seen==files.size();
    }
};

}

namespace mw::development {
core::Result<QJsonObject> sourceRelease(const QString &directory,const QString &approval,
                                       const QString &method,const QJsonObject &request)
{
    return Source(directory,approval).run(method,request);
}
}
