#include "slides.h"
#include "sdk/plugin_host.h"
#include "sdk/entry_arguments.h"
#include <QCryptographicHash>
#include <QDir>
#include <QGuiApplication>
#include <QJsonArray>
#include <QJsonDocument>
#include <QRegularExpression>
#include <QSet>
#include <QTemporaryFile>
#include <cmath>
#include <cstdio>

namespace {
using namespace mw::core;
using namespace mw::office::slides;
using namespace mw::sdk;
const QString service="office.slides@1";
const QRegularExpression sha256(R"(\A[0-9a-f]{64}\z)");
const QRegularExpression id(R"(\A[A-Za-z][A-Za-z0-9_-]{0,95}\z)");
const Error invalid{ErrorCode::Invalid,"Invalid slide input or evidence"};
const Error unavailable{ErrorCode::Unavailable,"Slide input or draft directory unavailable"};
const Error conflict{ErrorCode::Conflict,"Slide template, report evidence or geometry changed"};
const Error denied{ErrorCode::Denied,"Slide template or caller is outside the grant"};
constexpr int limit=8*1024*1024;

QString digest(const QByteArray &data)
{
    return QString::fromLatin1(QCryptographicHash::hash(data,QCryptographicHash::Sha256).toHex());
}
QByteArray encode(const QJsonObject &object) { return QJsonDocument(object).toJson(QJsonDocument::Compact); }

Result<QByteArray> input(const QJsonObject &ref,bool local)
{
    if (ref.size()!=2 || !sha256.match(ref["sha256"].toString()).hasMatch())
        return invalid;
    QByteArray bytes;
    if (local) {
        const auto path=ref["file"].toString();
        const QFileInfo info(path);
        if (!info.isAbsolute() || !info.isFile() || info.isSymLink() || info.canonicalFilePath()!=QDir::fromNativeSeparators(path))
            return invalid;
        QFile file(path);
        if (!file.open(QIODevice::ReadOnly))
            return unavailable;
        bytes=file.read(limit+1);
        if (bytes.size()>limit || !file.atEnd())
            return invalid;
    } else {
        const auto encoded=ref["base64"].toString().toLatin1();
        if (encoded.size()>65536)
            return invalid;
        auto decoded=QByteArray::fromBase64Encoding(encoded,QByteArray::AbortOnBase64DecodingErrors);
        if (!decoded || decoded.decoded.toBase64()!=encoded)
            return invalid;
        bytes=std::move(decoded.decoded);
    }
    return digest(bytes)==ref["sha256"].toString() ? Result<QByteArray>(bytes) : conflict;
}

Result<QJsonObject> stage(const QString &inbox,const Deck &presentation)
{
    auto binary=writePptx(presentation);
    const auto *bytes=std::get_if<QByteArray>(&binary);
    if (!bytes)
        return std::get<Error>(binary);
    auto reopened=readPptx(*bytes);
    const auto *copy=std::get_if<Deck>(&reopened);
    if (!copy || copy->pages!=presentation.pages || copy->size!=presentation.size)
        return conflict;
    QTemporaryFile file(inbox+"/brief-XXXXXX.pptx");
    if (!file.open() || file.write(*bytes)!=bytes->size() || !file.flush())
        return unavailable;
    file.setAutoRemove(false);
    return QJsonObject{{"source",QFileInfo(file.fileName()).fileName()},{"sha256",digest(*bytes)},
        {"type","pptx"},{"name",QString::fromUtf8(u8"季度经营简报.pptx")}};
}

Result<QJsonObject> operate(const QString &method,const QJsonObject &args,const QString &inbox,
                            const QString &approved,bool local)
{
    if (method=="template")
        return args.isEmpty() && local ? stage(inbox,quarterTemplate()) : Result<QJsonObject>(denied);
    const bool inspect=method=="inspect";
    const auto ref=args[inspect ? "source" : "template"].toObject();
    if (args.size()!=(inspect ? 1 : 3))
        return invalid;
    if (!inspect && (approved.isEmpty() || ref["sha256"]!=approved))
        return denied;
    auto bytes=input(ref,local);
    const auto *raw=std::get_if<QByteArray>(&bytes);
    if (!raw)
        return std::get<Error>(bytes);
    auto parsed=readPptx(*raw);
    auto *deck=std::get_if<Deck>(&parsed);
    if (!deck)
        return std::get<Error>(parsed);
    if (inspect) {
        auto answer=diagnostics(*deck);
        answer["sha256"]=ref["sha256"];
        return answer;
    }
    if (deck->pages.size()!=3 || !deck->warnings.isEmpty())
        return invalid;
    const auto figures=args["reconciled"].toObject();
    const auto report=args["report"].toObject();
    const auto basis=report["basis"].toString(), unit=report["unit"].toString(), period=report["period"].toString();
    const auto gross=figures["gross"].toDouble(-1), back=figures["returns"].toDouble(-1), net=figures["net"].toDouble(-1);
    const auto old=report["prior"].toDouble(-1), amount=report["current"].toDouble(-1);
    const auto change=report["growthPercent"].toDouble(-1);
    const auto prior=report["priorCitation"].toObject();
    const auto reportSha=report["draft"].toObject()["sha256"].toString();
    const auto sources=figures["sources"].toArray();
    const auto equal=[](double a,double b){return std::isfinite(a) && std::isfinite(b) &&
        std::abs(a-b)<=1e-10*qMax(1.0,std::abs(a));};
    if ((basis!="gross" && basis!="net") || unit.isEmpty() || unit.size()>20 || period.isEmpty() || period.size()>32 ||
        unit!=figures["unit"].toString() || period!=figures["period"].toString() || old<=0 || gross<0 || back<0 || net<0 ||
        !report["growthPercent"].isDouble() || !equal(gross-back,net) || !equal(amount,basis=="gross" ? gross : net) ||
        !equal(change,(amount-old)*100.0/old) || !sha256.match(reportSha).hasMatch() ||
        !sha256.match(prior["sha256"].toString()).hasMatch() || prior["block"].toInt()<=0 ||
        sources.size()<4 || report["sheetCitations"]!=sources)
        return conflict;
    const QString titleBasis=basis=="gross" ? u8"总额" : u8"净额";
    auto amountText=[&](double value){ return QString::number(value,'g',12)+" "+unit; };
    QStringList originLines;
    originLines.append(QString::fromUtf8(u8"上期报告 · 文档块 ")+QString::number(prior["block"].toInt())+
                       "  SHA-256 "+prior["sha256"].toString().left(16));
    for (int i=sources.size()-3;i<sources.size();++i) {
        const auto evidence=sources.at(i).toObject();
        const auto shelf=evidence["sheet"].toString(),address=evidence["cell"].toString(),sha=evidence["sha256"].toString();
        if (shelf.isEmpty() || shelf.size()>31 || address.isEmpty() || address.size()>12 || !sha256.match(sha).hasMatch())
            return invalid;
        originLines.append(shelf+" "+address+"  SHA-256 "+sha.left(16));
    }
    const QVector<QStringList> content{
        {u8"季度经营结论",period+"  "+titleBasis+"\n"+amountText(amount)+"\n"+
             QString::fromUtf8(u8"较上期增长 ")+QString::number(change,'f',2)+"%",u8"金额与口径依据见第 2、3 页"},
        {u8"收入构成",QString::fromUtf8(u8"总额  ")+amountText(gross)+"\n"+QString::fromUtf8(u8"退货  ")+
             amountText(back)+"\n"+QString::fromUtf8(u8"净额  ")+amountText(net),QString::fromUtf8(u8"本次选用  ")+titleBasis},
        {u8"来源与核验",originLines.join('\n'),QString::fromUtf8(u8"完整摘要见登记引用 · 报告 ")+reportSha.left(20)}
    };
    for (int page=0;page<deck->pages.size();++page) {
        const QStringList names{"title","content","footer"};
        QSet<QString> actual;
        for (auto &box : deck->pages[page]) {
            const auto index=names.indexOf(box.name);
            if (index<0)
                return invalid;
            actual.insert(box.name);
            box.text=content.at(page).at(index);
        }
        if (actual.size()!=names.size())
            return invalid;
    }
    auto audit=diagnostics(*deck);
    if (!audit["overflow"].toArray().isEmpty()) {
        audit["status"]="layoutOverflow";
        return audit;
    }
    const auto saved=stage(inbox,*deck);
    if (const auto *error=std::get_if<Error>(&saved))
        return *error;
    audit["status"]="staged";
    audit["draft"]=std::get<QJsonObject>(saved);
    audit["templateSha256"]=approved;
    audit["reportSha256"]=reportSha;
    audit["sources"]=sources;
    audit["priorCitation"]=prior;
    return audit;
}

class Provider final : public Plugin {
public:
    Provider(QString inbox,QString approved,QString workspace,QString writer)
        :inbox_(inbox),approved_(approved),workspace_(workspace),writer_(writer) {}
    Result<void> activate(Context &ctx) override
    {
        for (const QString method : {"inspect","compose"}) {
            auto handler=ctx.provide(service,method,[this,method](InvokeContext &invoke,const JsonValue &params,Responder &out){
                if (invoke.scope!=workspace_ || invoke.caller!=writer_) {
                    out.error(denied.code,denied.message);
                    return;
                }
                if (invoke.cancelled())
                    return;
                const auto encoded=params.toJson();
                const auto *bytes=std::get_if<QByteArray>(&encoded);
                if (!params.object() || !bytes || bytes->size()>103000) {
                    out.error(invalid.code,invalid.message);
                    return;
                }
                const auto result=operate(method,QJsonDocument::fromJson(*bytes).object(),inbox_,approved_,false);
                if (const auto *failure=std::get_if<Error>(&result)) {
                    out.error(failure->code,failure->message);
                } else {
                    const auto payload=JsonValue::parse(encode(std::get<QJsonObject>(result)));
                    if (const auto *value=std::get_if<JsonValue>(&payload))
                        out.result(*value);
                    else
                        out.error(unavailable.code,unavailable.message);
                }
            });
            if (const auto *failure=std::get_if<Error>(&handler))
                return *failure;
            handlers_.push_back(std::get<Handle>(std::move(handler)));
        }
        return std::monostate{};
    }
    void deactivate(StopReason) override { handlers_.clear(); }
private:
    QString inbox_,approved_,workspace_,writer_;
    std::vector<Handle> handlers_;
};
}

int main(int argc,char **argv)
{
    QGuiApplication app(argc,argv);
    const auto raw=app.arguments();
    const bool named=raw.contains("--service=on");
    const auto args=mw::sdk::serviceArguments(raw,{"inbox","workspace","caller"},{"template-sha256"});
    if (args.size()<3)
        return 2;
    const auto command=args[1];
    const QFileInfo directory(args[2]);
    if (!directory.isDir() || directory.isSymLink() || directory.canonicalFilePath()!=args[2])
        return 2;
    if (command=="serve") {
        if ((named && args.size()!=5 && args.size()!=6) || (!named && args.size()!=6))
            return 2;
        const auto workspace=args[named ? 3 : 4], caller=args[named ? 4 : 5];
        const auto approved=named ? args.value(5) : args[3];
        if (!id.match(workspace).hasMatch() || !id.match(caller).hasMatch() ||
            ((!named || args.size()==6) && !sha256.match(approved).hasMatch()))
            return 2;
        Provider slides(args[2],approved,workspace,caller);
        return runPlugin(slides,{{service},{},{},{}});
    }
    const auto approved=command=="compose" && args.size()==4 ? args[3] : QString{};
    if ((command=="compose" && !sha256.match(approved).hasMatch()) ||
        (command!="compose" && (args.size()!=3 || !QStringList{"inspect","template"}.contains(command))))
        return 2;
    QFile file;
    if (!file.open(stdin,QIODevice::ReadOnly))
        return 2;
    const auto data=file.read(8193);
    const auto request=QJsonDocument::fromJson(data);
    if (data.size()>8192 || !request.isObject())
        return 2;
    const auto result=operate(command,request.object(),args[2],approved,true);
    if (const auto *failure=std::get_if<Error>(&result)) {
        std::fprintf(stderr,"%s\n",errorCodeName(failure->code));
        return 3;
    }
    const auto bytes=encode(std::get<QJsonObject>(result));
    return std::fwrite(bytes.constData(),1,size_t(bytes.size()),stdout)==size_t(bytes.size()) ? 0 : 1;
}
