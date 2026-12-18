#include "document.h"
#include "sdk/plugin_host.h"
#include "sdk/entry_arguments.h"
#include <QCoreApplication>
#include <QCryptographicHash>
#include <QDir>
#include <QJsonArray>
#include <QJsonDocument>
#include <QRegularExpression>
#include <QTemporaryFile>
#include <cmath>
#include <cstdio>

namespace {
using namespace mw::core;
using namespace mw::office::document;
using namespace mw::sdk;
const QString service="office.document@1";
const Error invalid{ErrorCode::Invalid,"Invalid document request or source quotation"};
const Error unavailable{ErrorCode::Unavailable,"Document source or staging directory unavailable"};
const Error conflict{ErrorCode::Conflict,"Document source has changed or comparisons do not agree"};
const QRegularExpression identifier(R"(\A[A-Za-z][A-Za-z0-9_-]{0,95}\z)");
const QRegularExpression sha256(R"(\A[0-9a-f]{64}\z)");
constexpr int sizeLimit=8*1024*1024;

struct Source { QString sha; Document document; };

QString hash(const QByteArray &bytes)
{
    return QString::fromLatin1(QCryptographicHash::hash(bytes,QCryptographicHash::Sha256).toHex());
}
QByteArray encode(const QJsonObject &object) {return QJsonDocument(object).toJson(QJsonDocument::Compact);}

Result<Source> source(const QJsonObject &input,bool local)
{
    if (input.size()!=2 || !sha256.match(input["sha256"].toString()).hasMatch())
        return invalid;
    QByteArray bytes;
    if (local) {
        const auto path=input["file"].toString();
        const QFileInfo info(path);
        if (!info.isAbsolute() || !info.isFile() || info.isSymLink() || info.canonicalFilePath()!=QDir::fromNativeSeparators(path))
            return invalid;
        QFile file(path);
        if (!file.open(QIODevice::ReadOnly))
            return unavailable;
        bytes=file.read(sizeLimit+1);
        if (bytes.size()>sizeLimit || !file.atEnd())
            return invalid;
    } else {
        const auto token=input["base64"].toString().toLatin1();
        if (token.size()>49152)
            return invalid;
        auto decoded=QByteArray::fromBase64Encoding(token,QByteArray::AbortOnBase64DecodingErrors);
        if (!decoded || decoded.decoded.toBase64()!=token)
            return invalid;
        bytes=std::move(decoded.decoded);
    }
    const auto sha=hash(bytes);
    if (sha!=input["sha256"].toString())
        return conflict;
    auto decoded=readDocx(bytes);
    if (const auto *error=std::get_if<Error>(&decoded))
        return *error;
    return Source{sha,std::get<Document>(std::move(decoded))};
}

QJsonObject cite(const Source &source,const QJsonObject &where)
{
    if (where.size()!=3 || !where["block"].isDouble() || !where["row"].isDouble() || !where["column"].isDouble())
        return {};
    auto located=location(source.document,where["block"].toInt(-1),where["row"].toInt(-1),where["column"].toInt(-1));
    if (!located.isEmpty())
        located["sha256"]=source.sha;
    return located;
}

std::optional<double> baseline(const QJsonObject &row,const QString &label,const QString &unit)
{
    const auto phrase=row["text"].toString();
    const QRegularExpression pattern(QRegularExpression::escape(label)+
        QStringLiteral(R"(\s*[:：]?\s*([0-9]+(?:\.[0-9]+)?)\s*)")+QRegularExpression::escape(unit));
    auto matches=pattern.globalMatch(phrase);
    if (!matches.hasNext())
        return {};
    bool ok=false;
    const auto value=matches.next().captured(1).toDouble(&ok);
    return ok && value>0 && std::isfinite(value) && !matches.hasNext() ? std::optional<double>(value) : std::nullopt;
}

QJsonObject warn(const Source &source)
{
    return {{"sha256",source.sha},{"warnings",QJsonArray::fromStringList(source.document.warnings)}};
}

Result<QJsonObject> operate(const QString &method,const QJsonObject &request,const QString &inbox,bool local)
{
    if (method=="inspect") {
        if (request.size()!=2 || request["locations"].toArray().size()>16 || !request["locations"].isArray())
            return invalid;
        auto opened=source(request["source"].toObject(),local);
        const auto *document=std::get_if<Source>(&opened);
        if (!document)
            return std::get<Error>(opened);
        auto response=warn(*document);
        QJsonArray matches;
        for (const auto at : request["locations"].toArray()) {
            const auto value=cite(*document,at.toObject());
            if (value.isEmpty())
                return invalid;
            matches.append(value);
        }
        response["locations"]=matches;
        response["blocks"]=document->document.blocks.size();
        return response;
    }
    if (method=="diff") {
        if (request.size()!=2)
            return invalid;
        auto before=source(request["before"].toObject(),local), after=source(request["after"].toObject(),local);
        const auto *a=std::get_if<Source>(&before),*b=std::get_if<Source>(&after);
        if (!a)
            return std::get<Error>(before);
        if (!b)
            return std::get<Error>(after);
        const auto delta=changes(a->document,b->document);
        return QJsonObject{{"changedBlocks",QJsonArray::fromStringList(delta.mid(0,32))},{"count",delta.size()},
            {"before",warn(*a)},{"after",warn(*b)}};
    }

    const auto priorPeriod=request["priorPeriod"].toString().trimmed();
    const auto basis=request["basis"].toString();
    const bool gross=basis=="gross";
    if (request.size()!=5 || priorPeriod.isEmpty() || priorPeriod.size()>64 || (!gross && basis!="net"))
        return invalid;
    auto opened=source(request["prior"].toObject(),local);
    const auto old=std::get_if<Source>(&opened);
    if (!old)
        return std::get<Error>(opened);
    const auto verified=request["reconciled"].toObject();
    const auto period=verified["period"].toString(),unit=verified["unit"].toString();
    const auto total=verified["gross"].toDouble(-1),returns=verified["returns"].toDouble(-1),
        net=verified["net"].toDouble(-1);
    const auto cells=verified["sources"].toArray();
    if (period.isEmpty() || period.size()>64 || period==priorPeriod || unit.isEmpty() || unit.size()>40 ||
        !std::isfinite(total) || !std::isfinite(returns) || !std::isfinite(net) || total<0 || returns<0 ||
        net<0 || std::abs(total-returns-net)>1e-10*qMax(1.0,total) ||
        cells.size()<4 || cells.size()>128)
        return invalid;
    for (const auto cell : cells) {
        static const QRegularExpression address(R"(\A[A-Z]{1,3}[1-9][0-9]{0,6}\z)");
        auto item=cell.toObject();
        if (item.size()!=3 || !sha256.match(item["sha256"].toString()).hasMatch() ||
            item["sheet"].toString().isEmpty() || item["sheet"].toString().size()>31 || !address.match(item["cell"].toString()).hasMatch())
            return invalid;
    }
    const auto selection=cite(*old,request["priorLocation"].toObject());
    const QString caption=gross ? u8"总额" : u8"净额";
    const auto last=baseline(selection,caption,unit);
    if (!last)
        return conflict;
    const auto current=gross ? total : net;
    const auto growth=(current-*last)*100.0/(*last);
    if (!std::isfinite(growth))
        return conflict;
    const auto percent=QString::number(growth,'f',2)+"%";
    const auto oldValue=QString::number(*last,'g',15),newValue=QString::number(current,'g',15);
    Document document;
    document.blocks.append({Block::Kind::Heading,QString::fromUtf8(u8"季度经营报告 · ")+period,"Title",{},{},{}});
    document.blocks.append({Block::Kind::Paragraph,QString::fromUtf8(u8"选用口径  ")+caption+QString::fromUtf8(u8"（")+unit+
        QString::fromUtf8(u8"）"),{},{},{},{}});
    document.blocks.append({Block::Kind::Table,{},{},{
        QStringList{u8"口径",priorPeriod,period,u8"增长率"},
        QStringList{caption,oldValue,newValue,percent}},{},{}});
    document.blocks.append({Block::Kind::Paragraph,QString::fromUtf8(u8"本期")+caption+newValue+" "+unit+
         QString::fromUtf8(u8"，增长 ")+percent+QString::fromUtf8(u8"。查看上期原文"),{},{},"","prior_source"});
    document.blocks.append({Block::Kind::Paragraph,QString::fromUtf8(u8"查看本期表格来源"),{},{},"","sheet_sources"});
    document.blocks.append({Block::Kind::Heading,u8"上期原文","Heading1",{},"prior_source",{}});
    document.blocks.append({Block::Kind::Paragraph,selection["text"].toString(),{},{},{},{}});
    auto locator=QString::fromUtf8(u8"文档块 ")+QString::number(selection["block"].toInt());
    if (selection.contains("row"))
        locator+=QString::fromUtf8(u8" 行 ")+QString::number(selection["row"].toInt())+
                 QString::fromUtf8(u8" 列 ")+QString::number(selection["column"].toInt());
    document.blocks.append({Block::Kind::Paragraph,locator+"  SHA-256 "+old->sha,{},{},{},{}});
    document.blocks.append({Block::Kind::Heading,u8"本期表格来源","Heading1",{},"sheet_sources",{}});
    QVector<QStringList> grid{{u8"工作表",u8"单元格","SHA-256"}};
    for (const auto cell : cells) {
        const auto item=cell.toObject();
        grid.append({item["sheet"].toString(),item["cell"].toString(),item["sha256"].toString()});
    }
    document.blocks.append({Block::Kind::Table,{},{},grid,{},{}});
    auto output=writeDocx(document);
    const auto bytes=std::get_if<QByteArray>(&output);
    if (!bytes)
        return std::get<Error>(output);
    const auto reopened=readDocx(*bytes);
    const auto again=std::get_if<Document>(&reopened);
    if (!again || !changes(document,*again).isEmpty())
        return conflict;
    QTemporaryFile draft(inbox+"/report-XXXXXX.docx");
    if (!draft.open() || draft.write(*bytes)!=bytes->size() || !draft.flush())
        return unavailable;
    draft.setAutoRemove(false);
    return QJsonObject{{"draft",QJsonObject{{"source",QFileInfo(draft.fileName()).fileName()},
        {"name",QString::fromUtf8(u8"季度报告-")+caption+".docx"},{"type","docx"},{"sha256",hash(*bytes)}}},
        {"period",period},{"priorPeriod",priorPeriod},{"basis",basis},{"unit",unit},
        {"prior",*last},{"current",current},{"growthPercent",growth},{"priorCitation",selection},
        {"sheetCitations",cells},{"warnings",QJsonArray::fromStringList(old->document.warnings)}};
}

class Provider final : public Plugin {
public:
    Provider(QString inbox,QString scope,QString coordinator):inbox_(inbox),scope_(scope),coordinator_(coordinator) {}
    Result<void> activate(Context &ctx) override
    {
        for (const QString method : {"inspect","diff","compose"}) {
            auto handler=ctx.provide(service,method,[this,method](InvokeContext &invoke,const JsonValue &args,Responder &out) {
                if (invoke.scope!=scope_ || invoke.caller!=coordinator_) {
                    out.error(ErrorCode::Denied,"Document coordinator is outside the grant");
                    return;
                }
                if (invoke.cancelled())
                    return;
                const auto body=args.toJson();
                const auto *bytes=std::get_if<QByteArray>(&body);
                if (!args.object() || !bytes || bytes->size()>103000) {
                    out.error(invalid.code,invalid.message);
                    return;
                }
                const auto resolved=operate(method,QJsonDocument::fromJson(*bytes).object(),inbox_,false);
                if (const auto *error=std::get_if<Error>(&resolved)) {
                    out.error(error->code,error->message);
                } else {
                    const auto converted=JsonValue::parse(encode(std::get<QJsonObject>(resolved)));
                    if (const auto *value=std::get_if<JsonValue>(&converted))
                        out.result(*value);
                    else
                        out.error(unavailable.code,unavailable.message);
                }
            });
            if (const auto *error=std::get_if<Error>(&handler))
                return *error;
            handlers_.push_back(std::get<Handle>(std::move(handler)));
        }
        return std::monostate{};
    }
    void deactivate(StopReason) override { handlers_.clear(); }
private:
    QString inbox_,scope_,coordinator_;
    std::vector<Handle> handlers_;
};
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args=mw::sdk::serviceArguments(app.arguments(),{"inbox","workspace","caller"});
    if (args.size()<3)
        return 2;
    const QFileInfo directory(args[2]);
    if (!directory.isDir() || directory.isSymLink() || directory.canonicalFilePath()!=args[2])
        return 2;
    if (args[1]=="serve" && args.size()==5 && identifier.match(args[3]).hasMatch() && identifier.match(args[4]).hasMatch()) {
        Provider provider(args[2],args[3],args[4]);
        return runPlugin(provider,{{service},{},{},{}});
    }
    if (args.size()!=3 || !QStringList{"inspect","diff","compose"}.contains(args[1]))
        return 2;
    QFile input;
    if (!input.open(stdin,QIODevice::ReadOnly))
        return 2;
    const auto bytes=input.read(8193);
    if (bytes.size()>8192)
        return 2;
    const auto document=QJsonDocument::fromJson(bytes);
    if (!document.isObject())
        return 2;
    auto reply=operate(args[1],document.object(),args[2],true);
    if (const auto *error=std::get_if<Error>(&reply)) {
        std::fprintf(stderr,"%s\n",errorCodeName(error->code));
        return 3;
    }
    const auto response=encode(std::get<QJsonObject>(reply));
    return std::fwrite(response.constData(),1,size_t(response.size()),stdout)==size_t(response.size()) ? 0 : 1;
}
