#include "mailbox.h"
#include "platform/atomic_file.h"
#include "core/json_value.h"

#include <QCryptographicHash>
#include <QFile>
#include <QFileInfo>
#include <QJsonDocument>
#include <QLockFile>
#include <QMessageAuthenticationCode>
#include <QRandomGenerator>
#include <QRegularExpression>
#include <QSaveFile>
#include <utility>

namespace mw::headless {
namespace {
const QRegularExpression req(R"(\Areq-[a-f0-9]{32}\z)");
const QRegularExpression workspace(R"(\Ap-[a-f0-9]{32}\z)");

bool samePath(const QString &a,const QString &b)
{
#ifdef Q_OS_WIN
    return a.compare(b,Qt::CaseInsensitive)==0;
#else
    return a==b;
#endif
}

QByteArray verifiedFile(const QDir &directory,const QString &name,int limit)
{
    const QFileInfo info(directory.filePath(name));
    if (!info.isFile() || info.isSymLink() || !samePath(info.canonicalFilePath(),info.absoluteFilePath()))
        return {};
    QFile input(info.absoluteFilePath());
    if (!input.open(QIODevice::ReadOnly) || input.size()>limit)
        return {};
    const auto content=input.read(limit+1);
    return content.size()<=limit && input.atEnd() ? content : QByteArray{};
}

QByteArray encode(const QJsonObject &object)
{
    return QJsonDocument(object).toJson(QJsonDocument::Compact);
}

QJsonObject decode(const QByteArray &content)
{
    if (!std::holds_alternative<mw::core::JsonValue>(mw::core::JsonValue::parse(content)))
        return {};
    return QJsonDocument::fromJson(content).object();
}

QByteArray signature(const QJsonObject &object,const QByteArray &key)
{
    return QMessageAuthenticationCode::hash(encode(object),key,QCryptographicHash::Sha256).toHex();
}

QString requestPath(const QString &id) {return id+".request.json";}
QString receiptPath(const QString &id,int revision) {return id+".receipt."+QString::number(revision)+".json";}
}

bool requestId(const QString &value) {return req.match(value).hasMatch();}
bool workspaceId(const QString &value) {return workspace.match(value).hasMatch();}

static bool validRequest(const QJsonObject &input,const QString &id)
{
    if (input.size()!=6 || input["format"].toInt()!=1 || input["requestId"]!=id ||
        !workspaceId(input["workspace"].toString()) || !input["target"].isObject() ||
        !input["expectedRevision"].isString())
        return false;
    const auto verb=input["action"].toString();
    return verb=="start" || verb=="status" || verb=="cancel" || verb=="resume" || verb=="export" ||
           verb=="pause" || verb=="unpause" || verb=="shutdown";
}

int exitCode(const QString &phase)
{
    if (phase=="completed") return 0;
    if (phase=="denied") return 3;
    if (phase=="waitingInput" || phase=="queued" || phase=="running" || phase=="waitingApproval") return 4;
    if (phase=="failed") return 5;
    if (phase=="needsReview") return 6;
    if (phase=="busy") return 7;
    if (phase=="cancelled") return 8;
    return 2;
}

Mailbox::Mailbox(QString directory):directory_(std::move(directory)) {}

bool Mailbox::valid() const
{
    const QFileInfo root(directory_.absolutePath());
    return directory_.isAbsolute() && root.isDir() && !root.isSymLink() &&
           samePath(root.absoluteFilePath(),root.canonicalFilePath()) && !root.absoluteFilePath().startsWith("//");
}

QByteArray Mailbox::key() const
{
    const QFileInfo keyInfo(directory_.filePath("mailbox.key"));
#ifndef Q_OS_WIN
    const auto unusual=QFileDevice::ReadGroup|QFileDevice::WriteGroup|QFileDevice::ExeGroup|
                       QFileDevice::ReadOther|QFileDevice::WriteOther|QFileDevice::ExeOther;
    if (keyInfo.permissions()&unusual)
        return {};
#endif
    auto bytes=valid() ? verifiedFile(directory_,"mailbox.key",32) : QByteArray{};
    return bytes.size()==32 ? bytes : QByteArray{};
}

bool Mailbox::initialize()
{
    if (!valid())
        return false;
    const auto path=directory_.filePath("mailbox.key");
    const QFileInfo previous(path);
    if (previous.exists() || previous.isSymLink())
        return !key().isEmpty();
    if (!directory_.entryList({"*.receipt.*.json"},QDir::Files).isEmpty())
        return false;
    QByteArray seed;
    for (int i=0;i<8;++i) {
        const auto block=QRandomGenerator::system()->generate();
        seed.append(reinterpret_cast<const char *>(&block),sizeof(block));
    }
    QSaveFile created(path);
    created.setDirectWriteFallback(false);
    return created.open(QIODevice::WriteOnly) &&
           created.setPermissions(QFileDevice::ReadOwner|QFileDevice::WriteOwner) &&
           created.write(seed)==seed.size() && created.commit() && !key().isEmpty();
}

QStringList Mailbox::pending() const
{
    QStringList output;
    if (!valid()) return output;
    for (const auto &name : directory_.entryList({"req-*.request.json"},QDir::Files,QDir::Name)) {
        const auto id=name.left(name.size()-13);
        if (requestId(id)) output.append(id);
    }
    return output;
}

std::optional<QJsonObject> Mailbox::request(const QString &id) const
{
    if (!requestId(id) || !valid())
        return {};
    const auto input=decode(verifiedFile(directory_,requestPath(id),8192));
    return validRequest(input,id) ? std::optional<QJsonObject>(input) : std::nullopt;
}

bool Mailbox::enqueue(const QJsonObject &input)
{
    const auto id=input["requestId"].toString();
    const auto content=encode(input);
    if (!valid() || !requestId(id) || !validRequest(input,id) || content.size()>8192)
        return false;
    const auto lockPath=directory_.filePath("submit.lock");
    if (QFileInfo(lockPath).isSymLink())
        return false;
    QLockFile guard(lockPath);
    guard.setStaleLockTime(0);
    if (!guard.tryLock(0))
        return false;
    const auto path=directory_.filePath(requestPath(id));
    const QFileInfo info(path);
    if (info.exists() || info.isSymLink())
        return verifiedFile(directory_,requestPath(id),8192)==content;
    const auto result=mw::platform::replaceFile(path,content);
    return std::holds_alternative<std::monostate>(result);
}

std::optional<QJsonObject> Mailbox::latest(const QString &id,bool &verified) const
{
    verified=false;
    if (!requestId(id) || !valid())
        return {};
    const auto submitted=request(id);
    const auto names=directory_.entryList({id+".receipt.*.json"},QDir::Files|QDir::System,QDir::Name);
    if (!submitted || names.size()>16)
        return {};
    if (names.isEmpty()) {
        verified=true;
        return {};
    }
    const auto secret=key();
    if (secret.isEmpty())
        return {};
    const auto digest=QString::fromLatin1(QCryptographicHash::hash(encode(*submitted),QCryptographicHash::Sha256).toHex());
    QJsonObject latest;
    for (int version=1;version<=names.size();++version) {
        auto current=decode(verifiedFile(directory_,receiptPath(id,version),12288));
        const auto seal=current["mac"].toString().toLatin1();
        current.remove("mac");
        if (current.size()!=9 || signature(current,secret)!=seal || current["format"].toInt()!=1 ||
            current["requestId"]!=id || current["revision"].toInt()!=version ||
            current["workspace"]!=(*submitted)["workspace"] || current["requestSha256"]!=digest)
            return {};
        latest=current;
    }
    verified=true;
    return latest;
}

std::optional<QJsonObject> Mailbox::append(const QString &id,const QString &task,const QString &phase,
                                         const QString &reason,const QJsonObject &details)
{
    const auto input=request(id);
    if (!input || exitCode(phase)==2)
        return {};
    bool verified=false;
    const auto earlier=latest(id,verified);
    const auto secret=key();
    if (!verified || secret.isEmpty())
        return {};
    const auto revision=earlier ? earlier->value("revision").toInt()+1 : 1;
    if (revision>16)
        return {};
    QJsonObject record{{"format",1},{"requestId",id},{"workspace",input->value("workspace")},{"taskId",task},
                       {"revision",revision},{"state",phase},{"reason",reason},{"result",details},
                       {"requestSha256",QString::fromLatin1(QCryptographicHash::hash(encode(*input),QCryptographicHash::Sha256).toHex())}};
    auto signedRecord=record;
    signedRecord.insert("mac",QString::fromLatin1(signature(record,secret)));
    const auto target=directory_.filePath(receiptPath(id,revision));
    const QFileInfo info(target);
    if (info.exists() || info.isSymLink() || encode(signedRecord).size()>12288 ||
        !std::holds_alternative<std::monostate>(mw::platform::replaceFile(target,encode(signedRecord))))
        return {};
    return record;
}

static bool controlName(const QString &name)
{
    return name=="resident.json" || (name.endsWith(".approval.json") && requestId(name.left(name.size()-14)));
}

bool Mailbox::writeControl(const QString &name,const QJsonObject &record)
{
    if (!controlName(name) || record.contains("mac")) return false;
    const auto secret=key();
    const auto path=directory_.filePath(name);
    if (secret.isEmpty() || QFileInfo(path).isSymLink()) return false;
    auto signedRecord=record;
    signedRecord.insert("mac",QString::fromLatin1(signature(record,secret)));
    const auto encoded=encode(signedRecord);
    return encoded.size()<=8192 && std::holds_alternative<std::monostate>(mw::platform::replaceFile(path,encoded));
}

QJsonObject Mailbox::readControl(const QString &name) const
{
    if (!controlName(name)) return {};
    const auto secret=key();
    if (secret.isEmpty()) return {};
    auto record=decode(verifiedFile(directory_,name,8192));
    const auto seal=record["mac"].toString().toLatin1();
    record.remove("mac");
    return signature(record,secret)==seal ? record : QJsonObject{};
}
}
