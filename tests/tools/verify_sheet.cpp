#include "plugins/office/sheet/book.h"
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
QJsonObject call(const QString &method,const QString &inbox,const QJsonObject &req)
{
    QProcess process;
    process.start(bin("mw_office_sheet"),{method,inbox});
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

class SheetTest : public QObject {
    Q_OBJECT
private slots:
    void csvAndDates()
    {
        const auto csv=readCsv(QByteArray(u8"季度,金额,说明\r\n一季度,120,\"含, 逗号\r\n和 \"\"引号\"\"\"\r\n二季度,,\"\"\r\n"));
        QVERIFY(std::holds_alternative<Workbook>(csv));
        const auto table=std::get<Workbook>(csv).value("CSV");
        QCOMPARE(describe(table,{2,2})["value"].toInt(),120);
        QCOMPARE(describe(table,{2,3})["text"].toString(),QString::fromUtf8(u8"含, 逗号\r\n和 \"引号\""));
        QCOMPARE(describe(table,{3,2})["kind"].toString(),QString("missing"));
        QCOMPARE(describe(table,{3,3})["kind"].toString(),QString("text"));
        QVERIFY(std::holds_alternative<Error>(readCsv("a,\"unterminated")));
        QVERIFY(std::holds_alternative<Error>(readCsv("a,\"b\"garbage")));
        const auto archive=writeXlsx({{"Dates",{{{1,1},Cell{Kind::Date,"2026-12-18",{},{}}},
            {{1,2},text(u8"季度金额")}}}});
        QVERIFY(std::holds_alternative<QByteArray>(archive));
        const auto reopened=readXlsx(std::get<QByteArray>(archive));
        QVERIFY(std::holds_alternative<Workbook>(reopened));
        QCOMPARE(describe(std::get<Workbook>(reopened).value("Dates"),{1,1})["date"].toString(),QString("2026-12-18"));
        auto package=std::get<Parts>(unpack(std::get<QByteArray>(archive)));
        package["xl/styles.xml"]="<styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">"
            "<cellXfs count=\"1\"><xf numFmtId=\"14\"/></cellXfs></styleSheet>";
        package["xl/worksheets/sheet1.xml"]="<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">"
            "<sheetData><row r=\"1\"><c r=\"A1\" s=\"0\"><v>46100</v></c></row></sheetData></worksheet>";
        const auto styled=readXlsx(std::get<QByteArray>(pack(package)));
        QVERIFY(std::holds_alternative<Workbook>(styled));
        QCOMPARE(describe(std::get<Workbook>(styled).value("Dates"),{1,1})["kind"].toString(),QString("date"));
    }

    void formulasAndArchive()
    {
        Table values{{{1,1},number(100)},{{2,1},number(120)},{{3,1},number(80)},
            {{4,1},Cell{Kind::Formula,{},"SUM(A1:A3)",300.0}}};
        QCOMPARE(calculate(values,{4,1}).value_or(-1),300.0);
        values[{4,1}].number.reset();
        QCOMPARE(calculate(values,{4,1}).value_or(-1),300.0);
        values[{4,1}].number=301;
        QVERIFY(!calculate(values,{4,1}));
        values[{4,1}].number.reset();
        values.remove({2,1});
        QVERIFY(!calculate(values,{4,1}));
        values.insert({2,1},number(120));
        auto original=writeXlsx({{"Quarter",values}});
        QVERIFY(std::holds_alternative<QByteArray>(original));
        auto payload=std::get<Parts>(unpack(std::get<QByteArray>(original)));
        auto &sheet=payload["xl/worksheets/sheet1.xml"];
        sheet.replace("<v>300</v>","");
        auto changed=readXlsx(std::get<QByteArray>(pack(payload)));
        QVERIFY(std::holds_alternative<Workbook>(changed));
        auto tab=std::get<Workbook>(changed).value("Quarter");
        QCOMPARE(describe(tab,{4,1})["value"].toInt(),300);
        QVERIFY(!describe(tab,{4,1}).contains("cached"));
        sheet.replace("SUM(A1:A3)","AVERAGE(A1:A3)");
        changed=readXlsx(std::get<QByteArray>(pack(payload)));
        QVERIFY(std::holds_alternative<Workbook>(changed));
        QCOMPARE(describe(std::get<Workbook>(changed).value("Quarter"),{4,1})["confidence"].toString(),QString("unknown"));
        payload["xl/_rels/workbook.xml.rels"].replace("worksheets/sheet1.xml", "https://example.invalid/source.xml");
        QVERIFY(std::holds_alternative<Error>(readXlsx(std::get<QByteArray>(pack(payload)))));
        auto corrupt=std::get<QByteArray>(original);
        corrupt[100]=char(static_cast<unsigned char>(corrupt.at(100))^0x40);
        QVERIFY(std::holds_alternative<Error>(readXlsx(corrupt)));
        QVERIFY(std::holds_alternative<Error>(pack({{"../outside.xml","no"}})));
    }

    void quarterlyReport()
    {
        QTemporaryDir fixture(QDir::current().filePath("sheet-XXXXXX"));
        QVERIFY(fixture.isValid());
        const auto root=fixture.path(),inbox=root+"/inbox",state=root+"/state";
        QVERIFY(QDir().mkdir(inbox));
        QVERIFY(QDir().mkdir(state));
        const QString unit=u8"万元", salesName=u8"销售",financeName=u8"财务";
        const Table sales{{{1,1},text(unit)},{{2,2},number(100)},{{3,2},number(120)},{{4,2},number(80)},
            {{5,2},Cell{Kind::Formula,{},"SUM(B2:B4)",300.0}}};
        const Table finance{{{1,1},text(unit)},{{2,2},number(300)},{{3,2},number(20)},{{4,2},number(280)}};
        const auto a=std::get<QByteArray>(writeXlsx({{salesName,sales}}));
        const auto b=std::get<QByteArray>(writeXlsx({{financeName,finance}}));
        const auto input=root+"/a.xlsx", second=root+"/b.xlsx";
        QVERIFY(save(input,a));
        QVERIFY(save(second,b));
        QJsonObject layout{{"unit",unit},{"period","2026 Q4"},{"salesUnit","A1"},{"financeUnit","A1"},
            {"salesFrom","B2"},{"salesTo","B4"},{"salesTotal","B5"},{"gross","B2"},{"returns","B3"},{"net","B4"}};
        QJsonObject request{{"sales",QJsonObject{{"file",input},{"sheet",salesName},{"format","xlsx"},{"sha256",digest(a)}}},
            {"finance",QJsonObject{{"file",second},{"sheet",financeName},{"format","xlsx"},{"sha256",digest(b)}}},
            {"layout",layout}};
        const auto compared=call("reconcile",inbox,request);
        QCOMPARE(compared["gross"].toInt(),300);
        QCOMPARE(compared["returns"].toInt(),20);
        QCOMPARE(compared["net"].toInt(),280);
        QVERIFY(compared["selectionRequired"].toBool());
        const auto references=compared["sources"].toArray();
        QCOMPARE(references.size(),7);
        QCOMPARE(references[5].toObject()["cell"].toString(),QString("B3"));
        QCOMPARE(references[5].toObject()["sha256"].toString(),digest(b));
        request["basis"]="gross";
        const auto gross=call("draft",inbox,request)["draft"].toObject();
        request["basis"]="net";
        const auto net=call("draft",inbox,request)["draft"].toObject();
        QVERIFY(!gross.isEmpty() && !net.isEmpty() && gross["sha256"]!=net["sha256"]);
        auto localRef=[&](const QJsonObject &draft){
            return QJsonObject{{"file",inbox+"/"+draft["source"].toString()},{"sheet",draft["sheet"]},
                {"format","xlsx"},{"sha256",draft["sha256"]}};
        };
        const auto reopened=call("inspect",inbox,{{"source",localRef(net)},
            {"cells",QJsonArray{"A4","B4","B5","C5"}}})["cells"].toArray();
        QCOMPARE(reopened.size(),4);
        QCOMPARE(reopened[0].toObject()["text"].toString(),QString::fromUtf8(u8"净额"));
        QCOMPARE(reopened[1].toObject()["formula"].toString(),QString("B2-B3"));
        QCOMPARE(reopened[1].toObject()["value"].toInt(),280);
        QCOMPARE(reopened[3].toObject()["value"].toInt(),280);
        QCOMPARE(call("diff",inbox,{{"before",localRef(gross)},{"after",localRef(net)}})["count"].toInt(),2);
        QCOMPARE(load(input),a);
        QCOMPARE(load(second),b);

        SteadyClock clock;
        Supervisor supervisor(clock,qEnvironmentVariable("MW_TEST_GUARD"));
        BusController bus(supervisor,clock);
        Probe probe;
        PluginHost client(probe,{{},{"artifact","sheet"},{},{}},[](const JsonValue &){return true;},[](int){});
        BusController::Plan plan;
        for (const QString slot : {"coordinator","artifact","sheet"})
            plan[slot].scope="wsA";
        plan["artifact"].provide={"artifact.write@1","artifact.index@1"};
        plan["sheet"].provide={"office.sheet@1"};
        plan["coordinator"].bindings.insert("artifact",Binding{"artifact.write@1","artifact",{},std::nullopt,true});
        plan["coordinator"].bindings.insert("sheet",Binding{"office.sheet@1","sheet",{},std::nullopt,true});
        const QString project="p-1234567890abcdef1234567890abcdef";
        bus.setDemandProgram("artifact",bin("mw_storage_artifact"),
            {"serve",state,project,inbox,"wsA","coordinator","coordinator"});
        bus.setDemandProgram("sheet",bin("mw_office_sheet"),{"serve",inbox,"wsA","coordinator"});
        connect(&bus,&BusController::connectionPrepared,&client,[&](const QString &instance,const JsonValue &message) {
            if (instance=="coordinator")
                QVERIFY(std::holds_alternative<std::monostate>(client.acceptControl(message)));
        });
        QVERIFY(std::holds_alternative<std::monostate>(bus.start(bin("mw_system_bus"),"sheets",1,{},plan,1)));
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
        auto offered=[&](const QByteArray &bytes,const QString &tab) {
            return QJsonObject{{"base64",QString::fromLatin1(bytes.toBase64())},{"sheet",tab},
                {"format","xlsx"},{"sha256",digest(bytes)}};
        };
        auto busDraft=transact("sheet","draft",{{"sales",offered(a,salesName)},{"finance",offered(b,financeName)},
            {"layout",layout},{"basis","net"}})["draft"].toObject();
        QCOMPARE(busDraft["sha256"],net["sha256"]);
        const auto registered=transact("artifact","register",{{"projectId",project},{"artifactId",""},
            {"taskId","quarterly"},{"operationId","first-sheet"},{"source",busDraft["source"]},{"name",busDraft["name"]},
            {"type","xlsx"},{"inputs",QJsonArray{QJsonObject{{"resourceId","sales-resource"},{"revision","sales-rev"},
                {"sha256",digest(a)}},QJsonObject{{"resourceId","finance-resource"},{"revision","finance-rev"},{"sha256",digest(b)}}}}});
        QCOMPARE(registered["status"].toString(),QString("staged"));
        QCOMPARE(registered["sha256"],busDraft["sha256"]);
    }
};
}

QTEST_GUILESS_MAIN(SheetTest)
#include "verify_sheet.moc"
