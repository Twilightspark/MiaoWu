#include "source.h"
#include <QDateTime>
#include <QUuid>

namespace mw::storage::knowledge {
using namespace core;
namespace {
const Error invalid{ErrorCode::Invalid,"Invalid knowledge request"};
const Error blocked{ErrorCode::Denied,"Source or approval is no longer current"};
const Error unavailable{ErrorCode::Unavailable,"Cannot validate current sources"};
const Error busy{ErrorCode::Busy,"Knowledge scope is busy"};

QByteArray encode(const QJsonObject &value) { return QJsonDocument(value).toJson(QJsonDocument::Compact); }

std::optional<QByteArray> read(const QString &path)
{
    const QFileInfo info(path);
    if (info.isSymLink())
        return {};
    if (!info.exists())
        return QByteArray("{}");
    QFile file(path);
    if (!info.isFile() || !file.open(QIODevice::ReadOnly))
        return {};
    const auto data=file.read(catalogLimit+1);
    return file.atEnd() && data.size()<=catalogLimit ? std::optional<QByteArray>(data) : std::nullopt;
}

QString digest(const QJsonObject &object) { return contentDigest(encode(object)); }
const QRegularExpression grantId(R"(\A[0-9a-f]{32}\z)");
}

Corpus::Corpus(QString state,QString authority,QString scope,QString kind)
    :state_(state),authority_(authority),scope_(scope),kind_(kind)
{}

bool Corpus::refresh()
{
    const auto raw=read(state_+"/"+scope_+"."+kind_+".json");
    const auto accepted=readAuthority(authorityFile(authority_,scope_,kind_));
    if (!raw || !accepted)
        return false;
    const auto fingerprint=contentDigest(*raw)+"."+digest(*accepted);
    if (fingerprint==fingerprint_)
        return true;

    const auto parsed=JsonValue::parse(*raw);
    const auto *catalog=std::get_if<JsonValue>(&parsed);
    if (!catalog || !validCatalog(*catalog))
        return false;
    QVector<Entry> index;
    QHash<QString,QVector<int>> terms, bySource;
    for (const auto &[id,row] : *catalog->object()) {
        const auto revision=fieldText(row,"revision");
        if (accepted->value(id)!=revision || fieldText(row,"state")!="active")
            continue;

        const auto text=fieldText(row,"content");
        static const QRegularExpression boundary(R"(\r?\n[ \t]*\r?\n+)");
        auto matches=boundary.globalMatch(text);
        int start=0, paragraph=0;
        QString heading;
        auto add=[&](int end) {
            const auto content=text.mid(start,end-start);
            if (content.trimmed().isEmpty())
                return;
            ++paragraph;
            if (content.startsWith("#"))
                heading=content.section('\n',0,0).left(160);
            const auto folded=content.toCaseFolded();
            QSet<QString> seen;
            for (int i=0;i+1<folded.size();++i)
                seen.insert(folded.mid(i,2));
            for (const auto &term : seen)
                terms[term].append(index.size());
            bySource[id].append(index.size());
            index.append({id,revision,heading,content,paragraph,start});
        };
        while (matches.hasNext()) {
            const auto separator=matches.next();
            add(separator.capturedStart());
            start=separator.capturedEnd();
        }
        add(text.size());
    }
    entries_=std::move(index);
    terms_=std::move(terms);
    bySource_=std::move(bySource);
    fingerprint_=fingerprint;
    return true;
}

QJsonObject Corpus::reference(const Entry &entry) const
{
    return {{"scope",scope_},{"kind",kind_},{"id",entry.id},{"revision",entry.revision},
            {"paragraph",entry.paragraph},{"startUtf16",entry.offset},{"sha256",contentDigest(entry.quote.toUtf8())}};
}

const Corpus::Entry *Corpus::resolve(const QJsonObject &ref) const
{
    for (const auto index : bySource_.value(ref["id"].toString())) {
        const auto &entry=entries_.at(index);
        if (ref==reference(entry))
            return &entry;
    }
    return nullptr;
}

Result<QJsonObject> Corpus::call(const QString &method,const QJsonObject &request)
{
    const auto authority=authorityFile(authority_,scope_,kind_);
    QLockFile authorityLock(authority+".lock"), stateLock(state_+"/"+scope_+"."+kind_+".json.lock");
    authorityLock.setStaleLockTime(0);
    stateLock.setStaleLockTime(0);
    if (!authorityLock.tryLock(0) || !stateLock.tryLock(0))
        return busy;
    if (!refresh())
        return unavailable;
    if (method=="find") {
        const auto what=request["query"].toString().trimmed().toCaseFolded();
        if (request.size()!=1 || what.isEmpty() || what.size()>128)
            return invalid;
        QVector<int> candidates;
        if (what.size()>=2) {
            candidates=terms_.value(what.left(2));
        } else {
            candidates.reserve(entries_.size());
            for (int i=0;i<entries_.size();++i)
                candidates.append(i);
        }
        QJsonArray matches;
        for (const auto index : candidates) {
            const auto &entry=entries_.at(index);
            const auto position=entry.quote.indexOf(request["query"].toString().trimmed(),0,Qt::CaseInsensitive);
            if (position<0)
                continue;
            int begin=qMax(0,position-45),end=qMin(entry.quote.size(),position+what.size()+90);
            if (begin && entry.quote.at(begin).isLowSurrogate())
                --begin;
            if (end<entry.quote.size() && entry.quote.at(end).isLowSurrogate())
                ++end;
            matches.append(QJsonObject{{"ref",reference(entry)},{"heading",entry.heading},
                {"excerpt",entry.quote.mid(begin,end-begin)},{"matchUtf16",entry.offset+position}});
            if (matches.size()==16)
                break;
        }
        return QJsonObject{{"matches",matches}};
    }
    if (method=="rebuild") {
        fingerprint_.clear();
        return refresh() ? Result<QJsonObject>(QJsonObject{{"paragraphs",entries_.size()}}) : unavailable;
    }
    if (method=="check") {
        const auto refs=request["refs"].toArray();
        if (request.size()!=1 || !request["refs"].isArray() || refs.isEmpty() || refs.size()>16)
            return invalid;
        for (auto ref : refs)
            if (!resolve(ref.toObject()))
                return blocked;
        return QJsonObject{{"current",true}};
    }
    const auto ref=request["ref"].toObject();
    const auto *entry=resolve(ref);
    if (!entry)
        return blocked;
    if (method=="locate") {
        if (request.size()!=1)
            return invalid;
        if (entry->quote.toUtf8().size()>8192)
            return invalid;
        return QJsonObject{{"ref",ref},{"heading",entry->heading},{"quote",entry->quote}};
    }
    const auto question=request["question"].toString().trimmed();
    if (question.isEmpty() || question.size()>1024 || entry->quote.toUtf8().size()>4096)
        return invalid;
    const auto grantFile=authority_+"/"+scope_+"."+kind_+".model-grants.json";
    auto record=read(grantFile);
    if (!record)
        return unavailable;
    auto grants=QJsonDocument::fromJson(*record).object();
    const auto time=QDateTime::currentMSecsSinceEpoch();
    for (const auto &key : grants.keys())
        if (grants.value(key).toObject()["until"].toDouble()<time)
            grants.remove(key);
    const auto requestHash=digest(QJsonObject{{"ref",ref},{"question",question}});
    if (method=="grant") {
        if (request.size()!=2 || grants.size()>=64)
            return invalid;
        const auto key=QUuid::createUuid().toString(QUuid::Id128);
        grants.insert(key,QJsonObject{{"hash",requestHash},{"until",double(time+60000)}});
        if (!saveAuthority(grantFile,grants))
            return unavailable;
        return QJsonObject{{"ticket",key},{"ref",ref}};
    }
    if (method!="consume" || request.size()!=3)
        return invalid;
    const auto ticket=request["ticket"].toString();
    if (!grantId.match(ticket).hasMatch() || grants.value(ticket).toObject()["hash"]!=requestHash)
        return blocked;
    grants.remove(ticket);
    if (!saveAuthority(grantFile,grants))
        return unavailable;
    return QJsonObject{{"ref",ref},{"question",question},{"quote",entry->quote}};
}
}
