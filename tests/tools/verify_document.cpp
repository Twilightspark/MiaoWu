#include "plugins/office/sheet/book.h"
#include "plugins/office/document/document.h"
#include "kernel/bus_controller.h"
#include "sdk/plugin_host.h"
#include <QCryptographicHash>
#include <QDir>
#include <QJsonArray>
#include <QJsonDocument>
#include <QProcess>
#include <QSaveFile>
#include <QTemporaryDir>
#include <QtTest>

namespace {
using namespace mw::core;
using namespace mw::office;
using namespace mw::office::sheet;
using namespace mw::office::document;
using namespace mw::sdk;
using namespace mw::kernel;

QString digest(const QByteArray &body)
{
    return QString::fromLatin1(QCryptographicHash::hash(body,QCryptographicHash::Sha256).toHex());
}
QString bin(const QString &name)
{
    return QCoreApplication::applicationDirPath()+"/"+name
#ifdef Q_OS_WIN
        +".exe"
#endif
        ;
}
bool save(const QString &name,const QByteArray &data)
{
    QSaveFile file(name);
    return file.open(QIODevice::WriteOnly) && file.write(data)==data.size() && file.commit();
}
QByteArray load(const QString &name)
{
    QFile file(name);
    return file.open(QIODevice::ReadOnly) ? file.readAll() : QByteArray{};
}
QJsonObject call(const QString &name,const QString &method,const QString &inbox,const QJsonObject &req)
{
    QProcess process;
    process.start(bin(name),{method,inbox});
    if (!process.waitForStarted(5000)) return {{"error","START"}};
    process.write(QJsonDocument(req).toJson(QJsonDocument::Compact));
    process.closeWriteChannel();
    if (!process.waitForFinished(12000) || process.exitStatus()!=QProcess::NormalExit)
        return {{"error","PROCESS"}};
    if (process.exitCode())
        return {{"error",QString::fromUtf8(process.readAllStandardError()).trimmed()}};
    return QJsonDocument::fromJson(process.readAllStandardOutput()).object();
}
Cell text(const QString &value) { return {Kind::Text,value,{},{}}; }
Cell number(double value) { return {Kind::Number,{},{},value}; }

class Probe final : public Plugin {
public:
    Context *ctx=nullptr;
    Result<void> activate(Context &context) override { ctx=&context; return std::monostate{}; }
    void deactivate(StopReason) override { ctx=nullptr; }
};

QJsonObject at(int block,int row=0,int column=0)
{
    return {{"block",block},{"row",row},{"column",column}};
}

class DocumentTest : public QObject {
    Q_OBJECT
private slots:
    void parseAndReject()
    {
        Document before;
        before.blocks={
            {Block::Kind::Heading,u8"上期报告","Heading1",{},"prior",{}},
            {Block::Kind::Paragraph,u8"上期口径见下表。\n数据单位为万元。",{},{},{},"prior"},
            {Block::Kind::Table,{},{},{{u8"项目",u8"数值"},{u8"总额",u8"总额 250 万元"},{u8"净额",u8"净额 224 万元"}},{},{}}
        };
        const auto original=writeDocx(before);
        QVERIFY(std::holds_alternative<QByteArray>(original));
        const auto archive=std::get<QByteArray>(original);
        const auto opened=readDocx(archive);
        QVERIFY(std::holds_alternative<Document>(opened));
        QCOMPARE(changes(before,std::get<Document>(opened)).size(),0);
        QCOMPARE(location(std::get<Document>(opened),3,3,2)["text"].toString(),QString::fromUtf8(u8"净额 224 万元"));
        QVERIFY(location(std::get<Document>(opened),3,4,1).isEmpty());

        auto entries=std::get<Parts>(unpack(archive));
        entries["word/document.xml"].replace("Heading1","LegacyTitle");
        const auto fallback=readDocx(std::get<QByteArray>(pack(entries)));
        QVERIFY(std::holds_alternative<Document>(fallback));
        QVERIFY(std::get<Document>(fallback).warnings.contains("Paragraph style LegacyTitle"));

        auto macro=entries;
        macro["word/vbaProject.bin"]="disabled binary marker";
        QVERIFY(std::holds_alternative<Error>(readDocx(std::get<QByteArray>(pack(macro)))));
        auto external=entries;
        external["word/_rels/document.xml.rels"].replace("Target=\"styles.xml\"","TargetMode=\"External\" Target=\"/external\"");
        QVERIFY(std::holds_alternative<Error>(readDocx(std::get<QByteArray>(pack(external)))));
        auto dtd=entries;
        auto &body=dtd["word/document.xml"];
        body.insert(body.indexOf("?>")+2,"<!DOCTYPE w:document [<!ENTITY local 'marker'>]>");
        QVERIFY(std::holds_alternative<Error>(readDocx(std::get<QByteArray>(pack(dtd)))));
        QVERIFY(std::holds_alternative<Error>(readDocx(archive.left(64))));
    }

    void quarterlyBranches()
    {
        QTemporaryDir fixture(QDir::current().filePath("document-XXXXXX"));
        QVERIFY(fixture.isValid());
        const auto root=fixture.path(),inbox=root+"/inbox",state=root+"/state";
        QVERIFY(QDir().mkdir(inbox));
        QVERIFY(QDir().mkdir(state));
        const QString unit=u8"万元",salesName=u8"销售",financeName=u8"财务";
        const Table sales{{{1,1},text(unit)},{{2,2},number(100)},{{3,2},number(120)},{{4,2},number(80)},
            {{5,2},Cell{Kind::Formula,{},"SUM(B2:B4)",300.0}}};
        const Table finance{{{1,1},text(unit)},{{2,2},number(300)},{{3,2},number(20)},{{4,2},number(280)}};
        const auto a=std::get<QByteArray>(writeXlsx({{salesName,sales}})), b=std::get<QByteArray>(writeXlsx({{financeName,finance}}));
        const auto pathA=root+"/sales.xlsx", pathB=root+"/finance.xlsx", old=root+"/prior.docx";
        QVERIFY(save(pathA,a));
        QVERIFY(save(pathB,b));
        const Document prior{{{Block::Kind::Heading,u8"上期经营报告","Title",{},{},{}},
            {Block::Kind::Table,{},{},{{u8"上期总额",u8"总额 250 万元"},{u8"上期净额",u8"净额 224 万元"}},{},{}}},{}};
        const auto priorBytes=std::get<QByteArray>(writeDocx(prior));
        QVERIFY(save(old,priorBytes));
        QJsonObject layout{{"unit",unit},{"period","2026 Q4"},{"salesUnit","A1"},{"financeUnit","A1"},
            {"salesFrom","B2"},{"salesTo","B4"},{"salesTotal","B5"},{"gross","B2"},{"returns","B3"},{"net","B4"}};
        const auto reconciled=call("mw_office_sheet","reconcile",inbox,
            {{"sales",QJsonObject{{"file",pathA},{"sheet",salesName},{"format","xlsx"},{"sha256",digest(a)}}},
             {"finance",QJsonObject{{"file",pathB},{"sheet",financeName},{"format","xlsx"},{"sha256",digest(b)}}},
             {"layout",layout}});
        QCOMPARE(reconciled["gross"].toInt(),300);
        QCOMPARE(reconciled["net"].toInt(),280);
        auto lookup=[&](const QJsonObject &body){return call("mw_office_document","compose",inbox,body);};
        QJsonObject params{{"prior",QJsonObject{{"file",old},{"sha256",digest(priorBytes)}}},
            {"priorPeriod","2025 Q4"},{"basis","gross"},{"priorLocation",at(2,1,2)},{"reconciled",reconciled}};
        const auto gross=lookup(params);
        QCOMPARE(gross["prior"].toInt(),250);
        QCOMPARE(gross["current"].toInt(),300);
        QCOMPARE(gross["growthPercent"].toInt(),20);
        QCOMPARE(gross["priorCitation"].toObject()["row"].toInt(),1);
        params["basis"]="net";
        QCOMPARE(lookup(params)["error"].toString(),QString("CONFLICT"));
        params["priorLocation"]=at(2,2,2);
        const auto net=lookup(params);
        QCOMPARE(net["prior"].toInt(),224);
        QCOMPARE(net["current"].toInt(),280);
        QCOMPARE(net["growthPercent"].toInt(),25);
        QCOMPARE(net["priorCitation"].toObject()["row"].toInt(),2);
        QCOMPARE(net["sheetCitations"],reconciled["sources"]);
        const auto netDraft=net["draft"].toObject(), grossDraft=gross["draft"].toObject();
        const auto ref=[&](const QJsonObject &draft){
            return QJsonObject{{"file",inbox+"/"+draft["source"].toString()},{"sha256",draft["sha256"]}};
        };
        const auto delta=call("mw_office_document","diff",inbox,{{"after",ref(netDraft)},{"before",ref(grossDraft)}});
        QVERIFY(delta["count"].toInt()>=3);
        const auto positions=call("mw_office_document","inspect",inbox,{{"source",ref(netDraft)},
            {"locations",QJsonArray{at(3,2,4),at(4),at(6)}}})["locations"].toArray();
        QCOMPARE(positions.size(),3);
        QCOMPARE(positions[0].toObject()["text"].toString(),QString("25.00%"));
        QCOMPARE(positions[1].toObject()["link"].toString(),QString("prior_source"));
        QCOMPARE(positions[2].toObject()["anchor"].toString(),QString("prior_source"));
        QCOMPARE(load(old),priorBytes);
        QCOMPARE(load(pathA),a);
        QCOMPARE(load(pathB),b);

        SteadyClock clock;
        Supervisor supervisor(clock,qEnvironmentVariable("MW_TEST_GUARD"));
        BusController bus(supervisor,clock);
        Probe probe;
        PluginHost client(probe,{{},{"artifact","document"},{},{}},[](const JsonValue &){return true;},[](int){});
        BusController::Plan plan;
        for (const QString slot : {"coordinator","artifact","document"})
            plan[slot].scope="wsA";
        plan["artifact"].provide={"artifact.write@1","artifact.index@1"};
        plan["document"].provide={"office.document@1"};
        plan["coordinator"].bindings.insert("artifact",Binding{"artifact.write@1","artifact",{},std::nullopt,true});
        plan["coordinator"].bindings.insert("document",Binding{"office.document@1","document",{},std::nullopt,true});
        const QString project="p-1234567890abcdef1234567890abcdef";
        bus.setDemandProgram("artifact",bin("mw_storage_artifact"),
            {"serve",state,project,inbox,"wsA","coordinator","coordinator"});
        bus.setDemandProgram("document",bin("mw_office_document"),{"serve",inbox,"wsA","coordinator"});
        connect(&bus,&BusController::connectionPrepared,&client,[&](const QString &instance,const JsonValue &message) {
            if (instance=="coordinator")
                QVERIFY(std::holds_alternative<std::monostate>(client.acceptControl(message)));
        });
        QVERIFY(std::holds_alternative<std::monostate>(bus.start(bin("mw_system_bus"),"documents",1,{},plan,1)));
        QTRY_VERIFY(bus.active());
        QVERIFY(std::holds_alternative<std::monostate>(bus.admit("coordinator","coordinator",{})));
        QTRY_VERIFY(client.state()==PluginHost::State::Online);
        auto transact=[&](const QString &alias,const QString &method,const QJsonObject &req) {
            std::optional<Result<JsonValue>> result;
            auto value=JsonValue::parse(QJsonDocument(req).toJson(QJsonDocument::Compact));
            auto pending=probe.ctx->call(alias,method,std::get<JsonValue>(value),
                [&](Result<JsonValue> body){result=std::move(body);},5000);
            QElapsedTimer clock;
            clock.start();
            while (!result && clock.elapsed()<5500)
                QTest::qWait(10);
            if (!result || !std::holds_alternative<JsonValue>(*result))
                return QJsonObject{};
            return QJsonDocument::fromJson(std::get<QByteArray>(std::get<JsonValue>(*result).toJson())).object();
        };
        params["prior"]=QJsonObject{{"base64",QString::fromLatin1(priorBytes.toBase64())},{"sha256",digest(priorBytes)}};
        const auto assembled=transact("document","compose",params)["draft"].toObject();
        QCOMPARE(assembled["sha256"],netDraft["sha256"]);
        const auto registered=transact("artifact","register",{{"projectId",project},{"artifactId",""},
            {"taskId","report"},{"operationId","document-net"},{"source",assembled["source"]},{"name",assembled["name"]},
            {"type","docx"},{"inputs",QJsonArray{QJsonObject{{"resourceId","prior-resource"},{"revision","prior-rev"},
                {"sha256",digest(priorBytes)}},QJsonObject{{"resourceId","finance-resource"},{"revision","finance-rev"},
                {"sha256",digest(b)}}}}});
        QCOMPARE(registered["status"].toString(),QString("staged"));
        QCOMPARE(registered["sha256"],netDraft["sha256"]);
    }
};
}
QTEST_GUILESS_MAIN(DocumentTest)
#include "verify_document.moc"
