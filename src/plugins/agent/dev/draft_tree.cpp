#include "draft_tree.h"
#include "core/json_value.h"
#include "platform/checked_project_file.h"
#include "plugins/storage/backup/publish_directory.h"

#include <QCryptographicHash>
#include <QDir>
#include <QFile>
#include <QFileInfo>
#include <QJsonArray>
#include <QJsonDocument>
#include <QRegularExpression>
#include <QSet>
#include <QTemporaryDir>

namespace mw::development {
using namespace core;
namespace {
const Error invalid{ErrorCode::Invalid,"Invalid development copy or proposal"};
const Error changed{ErrorCode::Conflict,"Approved source, generated diff or destination changed"};
const Error unavailable{ErrorCode::Unavailable,"Cannot publish candidate sources"};
const QRegularExpression digest(R"(\A[0-9a-f]{64}\z)");
const QRegularExpression leaf(R"(\A[a-z][a-z0-9-]{0,39}\z)");
const QSet<QString> scaffoldFiles{"CMakeLists.txt","main.cpp","README.md","guide.txt","contract.json",
    "samples/sample.mwtable","plugin.json","contributions.json","rollback.json"};

QByteArray bytes(const QJsonObject &row) {return QJsonDocument(row).toJson(QJsonDocument::Compact);}

QString sha(const QByteArray &data)
{
    return QString::fromLatin1(QCryptographicHash::hash(data,QCryptographicHash::Sha256).toHex());
}

std::optional<QJsonObject> json(const QString &directory,const QString &path)
{
    const auto file=platform::checkedFile(directory,path);
    if (!file || file->bytes.size()>65536)
        return {};
    const auto decoded=JsonValue::parse(file->bytes);
    const auto *value=std::get_if<JsonValue>(&decoded);
    return value && value->object() ? std::optional<QJsonObject>(QJsonDocument::fromJson(file->bytes).object()) : std::nullopt;
}

bool pinned(QJsonObject row,const QString &key,const QString &expected)
{
    const auto present=row.value(key).toString();
    row.remove(key);
    return digest.match(expected).hasMatch() && present==expected && sha(bytes(row))==expected;
}

bool write(const QString &path,const QByteArray &content)
{
    QFile file(path);
    return file.open(QIODevice::WriteOnly|QIODevice::NewOnly) &&
        file.write(content)==content.size() && file.flush();
}

bool samePayload(const QJsonObject &change,const QByteArray &file,const QString &before)
{
    return change.size()==4 && change["inputSha256"]==before && change["outputSha256"]==sha(file) &&
        change["outputBase64"]==QString::fromLatin1(file.toBase64());
}

QByteArray diff(const QByteArray &original,const QByteArray &header)
{
    const auto marker=original.indexOf("maxRows=20");
    const auto split=original.split('\n');
    const auto line=original.left(marker).count('\n');
    auto replacement=split.at(line);
    replacement.replace("maxRows=20","maxRows=mwtable::previewRows");
    auto result=QByteArray("--- a/main.cpp\n+++ b/main.cpp\n@@ -1,1 +1,2 @@\n+#include \"viewer_limits.h\"\n ")+
        split.first()+"\n@@ -"+QByteArray::number(line+1)+",1 +"+QByteArray::number(line+2)+",1 @@\n-"+
        split.at(line)+"\n+"+replacement+"\n";
    result+="--- /dev/null\n+++ b/viewer_limits.h\n@@ -0,0 +1,"+QByteArray::number(header.count('\n'))+" @@\n";
    auto inserted=header.split('\n');
    inserted.removeLast();
    for (const auto &row : inserted)
        result+="+"+row+"\n";
    return result;
}
}

Result<QJsonObject> publishDraft(const QString &scaffold,const QString &proposal,const QString &approved,const QString &target)
{
    const QFileInfo input(scaffold),patch(proposal),destination(target);
    if (!input.isAbsolute() || !input.isDir() || input.isSymLink() || !patch.isAbsolute() || !patch.isFile() ||
        patch.isSymLink() || !destination.isAbsolute() || !leaf.match(destination.fileName()).hasMatch() ||
        destination.exists() || destination.isSymLink() || !destination.absoluteDir().exists() ||
        target!=QDir::cleanPath(target) || !digest.match(approved).hasMatch())
        return invalid;
    const auto base=input.canonicalFilePath(),parent=destination.absoluteDir().canonicalPath();
    if (base.isEmpty() || parent.isEmpty() || parent==base || parent.startsWith(base+"/"))
        return invalid;
    const auto plan=json(base,"scaffold-receipt.json");
    const auto draft=json(patch.absoluteDir().canonicalPath(),patch.fileName());
    if (!plan || !draft || !pinned(*draft,"proposalSha256",approved) ||
        !pinned(*plan,"planSha256",draft->value("scaffoldPlanSha256").toString()) ||
        plan->value("sourceManifestSha256")!=draft->value("sourceManifestSha256") ||
        plan->value("sourceTreeSha256")!=draft->value("sourceTreeSha256") ||
        plan->value("request").toObject()["coreSha256"]!=draft->value("coreSha256") ||
        plan->value("request").toObject()["platform"]!=draft->value("platform") ||
        draft->value("buildStarted")!=false || draft->value("requiresBuildApproval")!=true)
        return changed;
    const auto manifest=plan->value("files").toObject();
    const auto names=manifest.keys();
    if (QSet<QString>(names.begin(),names.end())!=scaffoldFiles)
        return invalid;
    QMap<QString,QByteArray> working;
    for (auto entry=manifest.begin();entry!=manifest.end();++entry) {
        const auto data=platform::checkedFile(base,entry.key());
        const auto approvedFile=entry.value().toObject();
        if (!data || data->bytes.size()!=approvedFile["bytes"].toInt(-1) ||
            sha(data->bytes)!=approvedFile["sha256"].toString())
            return changed;
        working.insert(entry.key(),data->bytes);
    }
    const auto rows=draft->value("previewRows").toInt();
    const auto original=working.value("main.cpp");
    if (rows<1 || rows>20 || draft->value("previewRows")!=rows ||
        !original.startsWith("#include \"sdk/plugin_host.h\"\n") || original.count("maxRows=20")!=1)
        return invalid;
    auto revised=original;
    revised.replace("maxRows=20","maxRows=mwtable::previewRows");
    revised.insert(0,"#include \"viewer_limits.h\"\n");
    const auto header=QByteArray("#pragma once\n\nnamespace mwtable {\ninline constexpr int previewRows = ")+
        QByteArray::number(rows)+";\n}\n";
    const auto changes=draft->value("changes").toArray();
    if (changes.size()!=2 || changes.at(0).toObject()["file"]!="main.cpp" ||
        changes.at(1).toObject()["file"]!="viewer_limits.h" ||
        !samePayload(changes.at(0).toObject(),revised,sha(original)) ||
        !samePayload(changes.at(1).toObject(),header,QString{}))
        return changed;
    working.insert("main.cpp",revised);
    working.insert("viewer_limits.h",header);
    const auto review=diff(original,header);
    QTemporaryDir stage(parent+"/.mw-draft-XXXXXX");
    if (!stage.isValid())
        return unavailable;
    QJsonObject files;
    for (auto it=working.begin();it!=working.end();++it) {
        const auto path=stage.filePath(it.key());
        if (!QDir().mkpath(QFileInfo(path).absolutePath()) || !write(path,it.value()))
            return unavailable;
        files.insert(it.key(),QJsonObject{{"sha256",sha(it.value())},{"bytes",it.value().size()}});
    }
    QJsonObject outcome{{"format",1},{"proposalSha256",approved},{"coreSha256",draft->value("coreSha256")},
        {"sourceManifestSha256",draft->value("sourceManifestSha256")},{"platform",draft->value("platform")},
        {"sourceTreeSha256",draft->value("sourceTreeSha256")},{"files",files},{"diffSha256",sha(review)},
        {"buildStarted",false},{"requiresBuildApproval",true}};
    outcome.insert("candidateSha256",sha(bytes(outcome)));
    if (!write(stage.filePath("candidate.patch"),review) || !write(stage.filePath("candidate-receipt.json"),bytes(outcome)))
        return unavailable;
    const auto published=backup::publishDirectory(stage.path(),parent+"/"+destination.fileName());
    if (const auto *error=std::get_if<Error>(&published))
        return *error;
    stage.setAutoRemove(false);
    return outcome;
}
}
