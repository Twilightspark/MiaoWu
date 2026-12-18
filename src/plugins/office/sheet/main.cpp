#include "book.h"
#include "sdk/plugin_host.h"
#include "sdk/entry_arguments.h"
#include <QCoreApplication>
#include <QCryptographicHash>
#include <QDir>
#include <QFile>
#include <QJsonArray>
#include <QJsonDocument>
#include <QRegularExpression>
#include <QTemporaryFile>
#include <cmath>
#include <cstdio>

namespace {
using namespace mw::core;
using namespace mw::sdk;
using namespace mw::office::sheet;

const QString service="office.sheet@1";
const Error invalid{ErrorCode::Invalid,"Invalid sheet request or conflicting unit"};
const Error unavailable{ErrorCode::Unavailable,"Sheet input or draft unavailable"};
const Error unknown{ErrorCode::Conflict,"A required value is missing, inconsistent or unknown"};
const Error denied{ErrorCode::Denied,"Office sheet caller or scope is outside its grant"};
const QRegularExpression id(R"(\A[A-Za-z][A-Za-z0-9_-]{0,95}\z)");
constexpr int inputLimit=8*1024*1024;

QByteArray encode(const QJsonObject &value) { return QJsonDocument(value).toJson(QJsonDocument::Compact); }
QString digest(const QByteArray &content)
{
    return QString::fromLatin1(QCryptographicHash::hash(content,QCryptographicHash::Sha256).toHex());
}

struct Source {
    QByteArray content;
    QString format, sha, tab;
    Table table;
};

Result<Source> readSource(const QJsonObject &record,bool local)
{
    const auto format=record["format"].toString(), expected=record["sha256"].toString();
    const auto tab=record["sheet"].toString();
    if (record.size()!=4 || (format!="csv" && format!="xlsx") || tab.isEmpty())
        return invalid;
    QByteArray bytes;
    if (local) {
        const auto path=record["file"].toString();
        const QFileInfo info(path);
        if (!info.isAbsolute() || !info.isFile() || info.isSymLink() || QDir::fromNativeSeparators(path)!=info.canonicalFilePath())
            return invalid;
        QFile file(path);
        if (!file.open(QIODevice::ReadOnly))
            return unavailable;
        bytes=file.read(inputLimit+1);
        if (!file.atEnd() || bytes.size()>inputLimit)
            return invalid;
    } else {
        const auto base64=record["base64"].toString().toLatin1();
        if (base64.size()>49152)
            return invalid;
        auto decoded=QByteArray::fromBase64Encoding(base64,QByteArray::AbortOnBase64DecodingErrors);
        if (!decoded || decoded.decoded.toBase64()!=base64)
            return invalid;
        bytes=std::move(decoded.decoded);
    }
    const auto sha=digest(bytes);
    if (sha!=expected)
        return Error{ErrorCode::Conflict,"Sheet input digest changed"};
    const auto parsed=format=="csv" ? readCsv(bytes) : readXlsx(bytes);
    const auto book=std::get_if<Workbook>(&parsed);
    if (!book)
        return std::get<Error>(parsed);
    const auto found=book->constFind(tab);
    if (found==book->constEnd())
        return Error{ErrorCode::NotFound,"Named sheet is absent"};
    return Source{bytes,format,sha,tab,found.value()};
}

QJsonObject ref(const Source &from,Address where)
{
    return {{"sha256",from.sha},{"sheet",from.tab},{"cell",label(where)}};
}

QJsonObject observed(const Source &source,Address where)
{
    auto response=describe(source.table,where);
    response["ref"]=ref(source,where);
    return response;
}

struct Reconciled {
    double gross, returned, net;
    QString unit;
    QJsonArray sources;
};

Result<Reconciled> reconcile(const Source &sales,const Source &finance,const QJsonObject &layout)
{
    const auto requestedUnit=layout["unit"].toString();
    if (layout.size()!=10 || requestedUnit.trimmed().isEmpty() || requestedUnit.size()>40)
        return invalid;
    const auto saleUnit=address(layout["salesUnit"].toString()), financeUnit=address(layout["financeUnit"].toString());
    const auto first=address(layout["salesFrom"].toString()),last=address(layout["salesTo"].toString());
    const auto total=address(layout["salesTotal"].toString()),gross=address(layout["gross"].toString());
    const auto returns=address(layout["returns"].toString()),net=address(layout["net"].toString());
    if (!saleUnit || !financeUnit || !first || !last || !total || !gross || !returns || !net ||
        !layout["period"].isString() || first->second!=last->second || first->first>last->first ||
        last->first-first->first>100 || (*total>=*first && *total<=*last) ||
        *gross==*returns || *gross==*net || *returns==*net)
        return invalid;
    if (sales.table.value(*saleUnit).text!=requestedUnit || finance.table.value(*financeUnit).text!=requestedUnit)
        return invalid;
    QJsonArray references;
    double sum=0;
    for (int row=first->first;row<=last->first;++row) {
        const Address at{row,first->second};
        const auto known=calculate(sales.table,at);
        if (!known)
            return unknown;
        sum+=*known;
        references.append(ref(sales,at));
    }
    const auto verified=calculate(sales.table,*total);
    const auto financeGross=calculate(finance.table,*gross);
    const auto financeReturns=calculate(finance.table,*returns);
    const auto financeNet=calculate(finance.table,*net);
    const auto equal=[](double a,double b){return std::abs(a-b)<=1e-10*qMax(1.0,std::abs(a));};
    if (!std::isfinite(sum) || !verified || !financeGross || !financeReturns || !financeNet ||
        *financeReturns<0 || !equal(sum,*verified) || !equal(sum,*financeGross) ||
        !equal(sum-*financeReturns,*financeNet))
        return unknown;
    references.append(ref(sales,*total));
    references.append(ref(finance,*gross));
    references.append(ref(finance,*returns));
    references.append(ref(finance,*net));
    return Reconciled{sum,*financeReturns,*financeNet,requestedUnit,references};
}

Result<QJsonObject> operate(const QString &method,const QJsonObject &req,bool local,const QString &inbox)
{
    if (method=="inspect") {
        if (req.size()!=2 || !req["cells"].isArray() || req["cells"].toArray().size()>24)
            return invalid;
        auto input=readSource(req["source"].toObject(),local);
        const auto source=std::get_if<Source>(&input);
        if (!source)
            return std::get<Error>(input);
        QJsonArray cells;
        for (const auto &requested : req["cells"].toArray()) {
            const auto where=address(requested.toString());
            if (!where)
                return invalid;
            cells.append(observed(*source,*where));
        }
        return QJsonObject{{"cells",cells},{"sha256",source->sha},{"sheet",source->tab}};
    }
    const bool difference=method=="diff";
    const bool draft=method=="draft";
    if (req.size()!=(difference ? 2 : draft ? 4 : 3))
        return invalid;
    auto left=readSource(req[difference ? "before" : "sales"].toObject(),local);
    auto right=readSource(req[difference ? "after" : "finance"].toObject(),local);
    if (auto error=std::get_if<Error>(&left))
        return *error;
    if (auto error=std::get_if<Error>(&right))
        return *error;
    const auto &a=std::get<Source>(left), &b=std::get<Source>(right);
    if (difference)
        return diff(a.table,b.table);

    const auto layout=req["layout"].toObject();
    const auto result=reconcile(a,b,layout);
    const auto figures=std::get_if<Reconciled>(&result);
    if (!figures)
        return std::get<Error>(result);
    const auto period=layout["period"].toString();
    if (period.trimmed().isEmpty() || period.size()>64)
        return invalid;
    QJsonObject summary{{"period",period},{"unit",figures->unit},{"gross",figures->gross},{"returns",figures->returned},
        {"net",figures->net},{"selectionRequired",true},{"sources",figures->sources}};
    if (!draft)
        return summary;

    const auto choice=req["basis"].toString();
    if (choice!="gross" && choice!="net")
        return invalid;
    const auto report=QString::fromUtf8(u8"季度校核");
    auto text=[](const QString &value){return Cell{Kind::Text,value,{},{}};};
    auto number=[](double value){return Cell{Kind::Number,{},{},value};};
    Table sheet{{{1,1},text(period)},{{1,2},text(figures->unit)},{{2,1},text(u8"总额")},{{2,2},number(figures->gross)},
        {{3,1},text(u8"退货")},{{3,2},number(figures->returned)},{{4,1},text(u8"净额")},
        {{4,2},Cell{Kind::Formula,{},"B2-B3",figures->net}},{{5,1},text(u8"选用口径")},
        {{5,2},text(choice=="gross" ? u8"总额" : u8"净额")},{{5,3},number(choice=="gross" ? figures->gross : figures->net)}};
    int row=7;
    for (const auto source : figures->sources) {
        const auto entry=source.toObject();
        sheet.insert({row,1},text(entry["sheet"].toString()));
        sheet.insert({row,2},text(entry["cell"].toString()));
        sheet.insert({row++,3},text(entry["sha256"].toString()));
    }
    auto contents=writeXlsx({{report,sheet}});
    const auto bytes=std::get_if<QByteArray>(&contents);
    if (!bytes)
        return std::get<Error>(contents);
    const auto reopened=readXlsx(*bytes);
    const auto book=std::get_if<Workbook>(&reopened);
    if (!book || !diff(sheet,book->value(report))["count"].isDouble() ||
        diff(sheet,book->value(report))["count"].toInt()!=0)
        return unknown;
    QTemporaryFile file(inbox+"/quarter-XXXXXX.xlsx");
    if (!file.open() || file.write(*bytes)!=bytes->size() || !file.flush())
        return unavailable;
    file.setAutoRemove(false);
    summary["basis"]=choice;
    summary["selectionRequired"]=false;
    summary["draft"]=QJsonObject{{"source",QFileInfo(file.fileName()).fileName()},{"name",report+".xlsx"},
        {"type","xlsx"},{"sha256",digest(*bytes)},{"sheet",report}};
    return summary;
}

class Provider final : public Plugin {
public:
    Provider(QString dir,QString scope,QString caller):inbox_(dir),scope_(scope),caller_(caller) {}
    Result<void> activate(Context &ctx) override
    {
        for (const QString method : {"inspect","reconcile","draft","diff"}) {
            auto handle=ctx.provide(service,method,[this,method](InvokeContext &invoke,const JsonValue &args,Responder &reply){
                if (invoke.scope!=scope_ || invoke.caller!=caller_) {
                    reply.error(denied.code,denied.message);
                    return;
                }
                if (invoke.cancelled())
                    return;
                const auto data=args.toJson();
                const auto *bytes=std::get_if<QByteArray>(&data);
                if (!args.object() || !bytes || bytes->size()>103000) {
                    reply.error(invalid.code,invalid.message);
                    return;
                }
                const auto result=operate(method,QJsonDocument::fromJson(*bytes).object(),false,inbox_);
                if (auto err=std::get_if<Error>(&result))
                    reply.error(err->code,err->message);
                else {
                    auto parsed=JsonValue::parse(encode(std::get<QJsonObject>(result)));
                    if (auto value=std::get_if<JsonValue>(&parsed))
                        reply.result(*value);
                    else
                        reply.error(unavailable.code,unavailable.message);
                }
            });
            if (auto error=std::get_if<Error>(&handle))
                return *error;
            handles_.push_back(std::get<Handle>(std::move(handle)));
        }
        return std::monostate{};
    }
    void deactivate(StopReason) override { handles_.clear(); }
private:
    QString inbox_,scope_,caller_;
    std::vector<Handle> handles_;
};
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    const auto args=mw::sdk::serviceArguments(app.arguments(),{"inbox","workspace","caller"});
    if (args.size()<3)
        return 2;
    const QFileInfo dir(args[2]);
    if (!dir.isAbsolute() || dir.isSymLink() || !dir.isDir() || dir.canonicalFilePath()!=args[2])
        return 2;
    const auto method=args[1];
    if (method=="serve" && args.size()==5 && id.match(args[3]).hasMatch() && id.match(args[4]).hasMatch()) {
        Provider sheet(args[2],args[3],args[4]);
        return runPlugin(sheet,{{service},{},{},{}});
    }
    if (args.size()!=3 || !QStringList{"inspect","reconcile","draft","diff"}.contains(method))
        return 2;
    QFile stdinFile;
    if (!stdinFile.open(stdin,QIODevice::ReadOnly))
        return 2;
    const auto body=stdinFile.read(8193);
    if (body.size()>8192)
        return 2;
    const auto fields=QJsonDocument::fromJson(body);
    if (!fields.isObject())
        return 2;
    auto result=operate(method,fields.object(),true,args[2]);
    if (auto failure=std::get_if<Error>(&result)) {
        std::fprintf(stderr,"%s\n",errorCodeName(failure->code));
        return 3;
    }
    const auto bytes=encode(std::get<QJsonObject>(result));
    return std::fwrite(bytes.constData(),1,size_t(bytes.size()),stdout)==size_t(bytes.size()) ? 0 : 1;
}
