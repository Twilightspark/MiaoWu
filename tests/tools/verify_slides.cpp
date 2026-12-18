#include "plugins/office/sheet/book.h"
#include "plugins/office/slides/slides.h"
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
using namespace mw::office::slides;
using namespace mw::sdk;
using namespace mw::kernel;

QString digest(const QByteArray &body)
{
    return QString::fromLatin1(QCryptographicHash::hash(body,QCryptographicHash::Sha256).toHex());
}
QString bin(const QString &name)
{
    const auto package=qEnvironmentVariable("MW_TEST_F20_OFFICE_PACKAGE");
    return (package.isEmpty() ? QCoreApplication::applicationDirPath() : package)+"/"+name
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
QJsonObject artifactCommand(const QStringList &args)
{
    QProcess process;
    process.start(bin("mw_storage_artifact"),args);
    if (!process.waitForFinished(12000) || process.exitStatus()!=QProcess::NormalExit)
        return {{"error","PROCESS"}};
    if (process.exitCode())
        return {{"error",QString::fromUtf8(process.readAllStandardError()).trimmed()}};
    return QJsonDocument::fromJson(process.readAllStandardOutput()).object();
}
QByteArray load(const QString &name)
{
    QFile file(name);
    return file.open(QIODevice::ReadOnly) ? file.readAll() : QByteArray{};
}
QJsonObject call(const QString &name,const QString &method,const QString &inbox,const QJsonObject &req,const QString &approved={})
{
    QProcess process;
    process.start(bin(name),QStringList{method,inbox}+(approved.isEmpty() ? QStringList{} : QStringList{approved}));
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

class SlidesTest : public QObject {
    Q_OBJECT
private slots:
    void formatsAndDiagnostics()
    {
        const auto original=writePptx(quarterTemplate());
        QVERIFY(std::holds_alternative<QByteArray>(original));
        const auto source=std::get<QByteArray>(original);
        const auto opened=readPptx(source);
        QVERIFY(std::holds_alternative<Deck>(opened));
        QCOMPARE(std::get<Deck>(opened).pages,quarterTemplate().pages);
        QCOMPARE(diagnostics(std::get<Deck>(opened))["pages"].toArray().size(),3);
        auto deck=quarterTemplate();
        deck.pages[0][1].font="MiaoWu Font Deliberately Missing 2026";
        deck.pages[0][1].area.setWidth(1000);
        const auto check=diagnostics(deck);
        QVERIFY(check["missingFonts"].toArray().contains(deck.pages[0][1].font));
        QCOMPARE(check["overflow"].toArray().size(),1);
        auto package=std::get<Parts>(unpack(source));
        package["ppt/slides/slide1.xml"].replace("</p:spTree>","<p:pic/></p:spTree>");
        const auto unknown=readPptx(std::get<QByteArray>(pack(package)));
        QVERIFY(std::holds_alternative<Deck>(unknown));
        QVERIFY(std::get<Deck>(unknown).warnings.contains("Unsupported slide object pic"));
        package["ppt/slides/_rels/slide1.xml.rels"].replace("Target=\"../","TargetMode=\"External\" Target=\"../");
        QVERIFY(std::holds_alternative<Error>(readPptx(std::get<QByteArray>(pack(package)))));
    }

    void quarterlyBrief()
    {
        QTemporaryDir fixture(QDir::current().filePath("slides-XXXXXX"));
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

        const auto report=call("mw_office_document","compose",inbox,
            {{"prior",QJsonObject{{"file",old},{"sha256",digest(priorBytes)}}},{"priorPeriod","2025 Q4"},
             {"basis","net"},{"priorLocation",at(2,2,2)},{"reconciled",reconciled}});
        QCOMPARE(report["growthPercent"].toInt(),25);
        const auto reportDraft=report["draft"].toObject();
        const auto reportDoc=readDocx(load(inbox+"/"+reportDraft["source"].toString()));
        QVERIFY(std::holds_alternative<Document>(reportDoc));
        QCOMPARE(location(std::get<Document>(reportDoc),3,2,4)["text"].toString(),QString("25.00%"));
        const auto packaged=qEnvironmentVariable("MW_TEST_F20_OFFICE_PACKAGE");
        auto templateInfo=call("mw_office_slides","template",inbox,{});
        if (!packaged.isEmpty()) {
            const auto approved=load(packaged+"/approved-quarter-template.pptx");
            QVERIFY(!approved.isEmpty());
            QVERIFY(save(inbox+"/approved-template.pptx",approved));
            templateInfo={{"source","approved-template.pptx"},{"sha256",digest(approved)}};
        }
        const auto pin=templateInfo["sha256"].toString();
        QVERIFY(!pin.isEmpty());
        const auto path=inbox+"/"+templateInfo["source"].toString();
        QJsonObject input{{"template",QJsonObject{{"file",path},{"sha256",pin}}},{"report",report},{"reconciled",reconciled}};
        QCOMPARE(call("mw_office_slides","compose",inbox,input,QString(64,'a'))["error"].toString(),QString("DENIED"));
        const auto result=call("mw_office_slides","compose",inbox,input,pin);
        QCOMPARE(result["status"].toString(),QString("staged"));
        const auto brief=result["draft"].toObject();
        const auto deck=readPptx(load(inbox+"/"+brief["source"].toString()));
        QVERIFY(std::holds_alternative<Deck>(deck));
        const auto pages=std::get<Deck>(deck).pages;
        QCOMPARE(pages.size(),3);
        QCOMPARE(pages[0][0].text,QString::fromUtf8(u8"季度经营结论"));
        QVERIFY(pages[0][1].text.contains("25.00%"));
        QCOMPARE(pages[1][0].text,QString::fromUtf8(u8"收入构成"));
        QVERIFY(pages[1][1].text.contains("300") && pages[1][1].text.contains("280") && pages[1][1].text.contains("20"));
        QCOMPARE(pages[2][0].text,QString::fromUtf8(u8"来源与核验"));
        QVERIFY(pages[2][1].text.contains("B3"));
        QVERIFY(result["overflow"].toArray().isEmpty());
        QCOMPARE(result["sources"],reconciled["sources"]);
        QCOMPARE(result["reportSha256"],reportDraft["sha256"]);
        QCOMPARE(load(old),priorBytes);
        QCOMPARE(load(pathA),a);
        QCOMPARE(load(pathB),b);

        auto tooNarrow=quarterTemplate();
        tooNarrow.pages[0][1].area.setWidth(1000);
        const auto narrow=std::get<QByteArray>(writePptx(tooNarrow));
        const auto tightPath=root+"/tight.pptx";
        QVERIFY(save(tightPath,narrow));
        auto tight=input;
        tight["template"]=QJsonObject{{"file",tightPath},{"sha256",digest(narrow)}};
        const auto overflow=call("mw_office_slides","compose",inbox,tight,digest(narrow));
        QCOMPARE(overflow["status"].toString(),QString("layoutOverflow"));
        QVERIFY(!overflow.contains("draft"));

        SteadyClock clock;
        Supervisor supervisor(clock,qEnvironmentVariable("MW_TEST_GUARD"));
        BusController bus(supervisor,clock);
        Probe probe,viewer;
        PluginHost client(probe,{{},{"artifact","index","sheet","document","slides","unapproved"},{},{}},
            [](const JsonValue &){return true;},[](int){});
        PluginHost viewClient(viewer,{{},{"index","artifact"},{},{}},[](const JsonValue &){return true;},[](int){});
        BusController::Plan plan;
        for (const QString slot : {"coordinator","viewer","artifact","sheet","document","slides","unapproved"})
            plan[slot].scope="wsA";
        plan["artifact"].provide={"artifact.write@1","artifact.index@1"};
        plan["slides"].provide={"office.slides@1"};
        plan["unapproved"].provide={"office.slides@1"};
        plan["sheet"].provide={"office.sheet@1"};
        plan["document"].provide={"office.document@1"};
        plan["coordinator"].bindings.insert("artifact",Binding{"artifact.write@1","artifact",{},std::nullopt,true});
        plan["coordinator"].bindings.insert("index",Binding{"artifact.index@1","artifact",{},std::nullopt,true});
        plan["coordinator"].bindings.insert("sheet",Binding{"office.sheet@1","sheet",{},std::nullopt,true});
        plan["coordinator"].bindings.insert("document",Binding{"office.document@1","document",{},std::nullopt,true});
        plan["coordinator"].bindings.insert("slides",Binding{"office.slides@1","slides",{},std::nullopt,true});
        plan["coordinator"].bindings.insert("unapproved",Binding{"office.slides@1","unapproved",{},std::nullopt,true});
        plan["viewer"].bindings.insert("index",Binding{"artifact.index@1","artifact",{},std::nullopt,true});
        plan["viewer"].bindings.insert("artifact",Binding{"artifact.write@1","artifact",{},std::nullopt,true});
        const QString project="p-1234567890abcdef1234567890abcdef";
        bus.setDemandProgram("artifact",bin("mw_storage_artifact"),
            {"--service=on","--state="+state,"--project="+project,"--drafts="+inbox,
             "--workspace=wsA","--writer=coordinator","--readers=coordinator,viewer"});
        const QStringList slideOptions{"--service=on","--inbox="+inbox,"--workspace=wsA","--caller=coordinator"};
        bus.setDemandProgram("slides",bin("mw_office_slides"),slideOptions+QStringList{"--template-sha256="+pin});
        bus.setDemandProgram("unapproved",bin("mw_office_slides"),slideOptions);
        bus.setDemandProgram("sheet",bin("mw_office_sheet"),slideOptions);
        bus.setDemandProgram("document",bin("mw_office_document"),slideOptions);
        connect(&bus,&BusController::connectionPrepared,&client,[&](const QString &instance,const JsonValue &message) {
            if (instance=="coordinator")
                QVERIFY(std::holds_alternative<std::monostate>(client.acceptControl(message)));
            else if (instance=="viewer")
                QVERIFY(std::holds_alternative<std::monostate>(viewClient.acceptControl(message)));
        });
        QVERIFY(std::holds_alternative<std::monostate>(bus.start(bin("mw_system_bus"),"slides",1,{},plan,1)));
        QTRY_VERIFY(bus.active());
        QVERIFY(std::holds_alternative<std::monostate>(bus.admit("coordinator","coordinator",{})));
        QVERIFY(std::holds_alternative<std::monostate>(bus.admit("viewer","viewer",{})));
        QTRY_VERIFY(client.state()==PluginHost::State::Online);
        QTRY_VERIFY(viewClient.state()==PluginHost::State::Online);
        auto transact=[&](const QString &alias,const QString &method,const QJsonObject &req,Probe *caller=nullptr) {
            std::optional<Result<JsonValue>> result;
            auto value=JsonValue::parse(QJsonDocument(req).toJson(QJsonDocument::Compact));
            auto pending=(caller ? caller : &probe)->ctx->call(alias,method,std::get<JsonValue>(value),
                [&](Result<JsonValue> body){result=std::move(body);},5000);
            QElapsedTimer clock;
            clock.start();
            while (!result && clock.elapsed()<5500)
                QTest::qWait(10);
            if (!result)
                return QJsonObject{};
            if (const auto *error=std::get_if<Error>(&*result))
                return QJsonObject{{"error",QString::fromLatin1(errorCodeName(error->code))}};
            return QJsonDocument::fromJson(std::get<QByteArray>(std::get<JsonValue>(*result).toJson())).object();
        };
        input["template"]=QJsonObject{{"base64",QString::fromLatin1(load(path).toBase64())},{"sha256",pin}};
        QCOMPARE(transact("unapproved","inspect",{{"source",input["template"]}})["sha256"].toString(),pin);
        QCOMPARE(transact("unapproved","compose",input)["error"].toString(),QString("DENIED"));
        const auto assembled=transact("slides","compose",input)["draft"].toObject();
        QCOMPARE(assembled["sha256"],brief["sha256"]);
        const auto registered=transact("artifact","register",{{"projectId",project},{"artifactId",""},
            {"taskId","presentation"},{"operationId","brief-net"},{"source",assembled["source"]},{"name",assembled["name"]},
            {"type","pptx"},{"inputs",QJsonArray{QJsonObject{{"resourceId","report-resource"},{"revision","report-rev"},
                {"sha256",reportDraft["sha256"]}}}}});
        QCOMPARE(registered["status"].toString(),QString("staged"));
        QCOMPARE(registered["sha256"],brief["sha256"]);

        const auto encoded=[](const QByteArray &bytes){
            return QJsonObject{{"base64",QString::fromLatin1(bytes.toBase64())},{"sha256",digest(bytes)}};
        };
        auto salesRef=encoded(a),financeRef=encoded(b);
        salesRef["sheet"]=salesName;
        financeRef["sheet"]=financeName;
        salesRef["format"]=QStringLiteral("xlsx");
        financeRef["format"]=QStringLiteral("xlsx");
        const QJsonObject books{{"sales",salesRef},{"finance",financeRef},{"layout",layout}};
        const auto checked=transact("sheet","reconcile",books);
        QCOMPARE(checked,reconciled);
        QVERIFY(checked["selectionRequired"].toBool());
        auto uncached=sales;
        uncached[{5,2}].number.reset();
        const auto noCacheBytes=writeXlsx({{salesName,uncached}});
        QVERIFY(std::holds_alternative<QByteArray>(noCacheBytes));
        auto withoutCache=encoded(std::get<QByteArray>(noCacheBytes));
        withoutCache["sheet"]=salesName;
        withoutCache["format"]=QStringLiteral("xlsx");
        auto uncachedRequest=books;
        uncachedRequest["sales"]=withoutCache;
        const auto recomputed=transact("sheet","reconcile",uncachedRequest);
        QCOMPARE(recomputed["gross"].toInt(),300);
        QCOMPARE(recomputed["net"].toInt(),280);
        QCOMPARE(recomputed["returns"].toInt(),20);
        const auto deliveries=root+"/delivered";
        QVERIFY(QDir().mkdir(deliveries));
        for (const QString basis : {"gross","net"}) {
            const auto percent=basis=="gross" ? 20 : 25;
            auto request=books;
            request["basis"]=basis;
            const auto sheet=transact("sheet","draft",request)["draft"].toObject();
            const auto document=transact("document","compose",{{"prior",encoded(priorBytes)},{"priorPeriod","2025 Q4"},
                {"priorLocation",at(2,basis=="gross" ? 1 : 2,2)},{"basis",basis},{"reconciled",checked}});
            QCOMPARE(document["growthPercent"].toInt(),percent);
            const auto slides=transact("slides","compose",{{"template",input["template"]},{"report",document},
                {"reconciled",checked}})["draft"].toObject();
            for (const auto &draft : {sheet,document["draft"].toObject(),slides}) {
                const auto type=draft["type"].toString(),name=basis+"."+type;
                QVERIFY2(!type.isEmpty(),qPrintable(basis));
                const QJsonObject spec{{"projectId",project},{"artifactId",""},{"taskId","quarterly"},
                    {"operationId",basis+"-"+type},{"source",draft["source"]},{"name",name},{"type",type},
                    {"inputs",QJsonArray{QJsonObject{{"resourceId","sales"},{"revision","r1"},{"sha256",digest(a)}},
                                         QJsonObject{{"resourceId","finance"},{"revision","r1"},{"sha256",digest(b)}},
                                         QJsonObject{{"resourceId","prior"},{"revision","r1"},{"sha256",digest(priorBytes)}}}}};
                QCOMPARE(transact("artifact","register",spec,&viewer)["error"].toString(),QString("DENIED"));
                const auto entry=transact("artifact","register",spec);
                QCOMPARE(entry["status"].toString(),QString("staged"));
                QCOMPARE(transact("artifact","register",spec),entry);
                const auto ref=QJsonObject{{"projectId",project},{"artifactId",entry["artifactId"]},{"version",entry["version"]}};
                QCOMPARE(transact("index","resolve",ref),entry);
                QCOMPARE(transact("index","resolve",ref,&viewer),entry);
                const QStringList destination{state,project,entry["artifactId"].toString(),entry["version"].toString(),deliveries,name};
                const auto occupied=QStringLiteral("occupied-")+name;
                const QByteArray original="Existing file must survive.\n";
                QVERIFY(save(deliveries+"/"+occupied,original));
                auto collision=destination;
                collision.last()=occupied;
                QCOMPARE(artifactCommand(QStringList{"plan"}+collision)["error"].toString(),QString("CONFLICT"));
                QCOMPARE(load(deliveries+"/"+occupied),original);
                const auto publication=artifactCommand(QStringList{"plan"}+destination);
                QVERIFY(publication.contains("proof"));
                QVERIFY(!QFileInfo::exists(deliveries+"/"+name));
                QCOMPARE(artifactCommand(QStringList{"approve"}+destination+QStringList{QString(64,'0')})["error"].toString(),QString("CONFLICT"));
                QVERIFY(!QFileInfo::exists(deliveries+"/"+name));
                QCOMPARE(artifactCommand(QStringList{"approve"}+destination+QStringList{publication["proof"].toString()})["status"].toString(),
                         QString("published"));
                const auto exported=load(deliveries+"/"+name);
                QCOMPARE(digest(exported),draft["sha256"].toString());
                QCOMPARE(artifactCommand(QStringList{"approve"}+destination+QStringList{publication["proof"].toString()})["error"].toString(),
                         QString("CONFLICT"));
                QCOMPARE(load(deliveries+"/"+name),exported);
                if (type=="xlsx") {
                    const auto workbook=readXlsx(exported);
                    QVERIFY(std::holds_alternative<Workbook>(workbook));
                    const auto table=std::get<Workbook>(workbook).value(QString::fromUtf8(u8"季度校核"));
                    QCOMPARE(table.value({4,2}).formula,QString("B2-B3"));
                    QCOMPARE(calculate(table,{4,2}),std::optional<double>(280));
                    QCOMPARE(calculate(table,{5,3}),std::optional<double>(basis=="gross" ? 300 : 280));
                } else if (type=="docx") {
                    const auto doc=readDocx(exported);
                    QVERIFY(std::holds_alternative<Document>(doc));
                    QCOMPARE(location(std::get<Document>(doc),3,2,4)["text"].toString(),QString::number(percent)+".00%");
                } else {
                    const auto presentation=readPptx(exported);
                    QVERIFY(std::holds_alternative<Deck>(presentation));
                    const auto &pages=std::get<Deck>(presentation).pages;
                    QCOMPARE(pages.size(),3);
                    QVERIFY(pages[0][1].text.contains(QString::number(percent)+".00%"));
                    QVERIFY(pages[2][1].text.contains("B3"));
                }
            }
        }
        QCOMPARE(load(old),priorBytes);
        QCOMPARE(load(pathA),a);
        QCOMPARE(load(pathB),b);
        const auto evidence=qEnvironmentVariable("MW_TEST_F20_OFFICE_EVIDENCE");
        if (!evidence.isEmpty()) {
            QVERIFY(QDir().mkpath(evidence));
            for (const auto &name : QDir(deliveries).entryList(QDir::Files)) {
                if (!name.startsWith("occupied-"))
                    QVERIFY(QFile::copy(deliveries+"/"+name,evidence+"/"+name));
            }
        }
    }
};
}
QTEST_MAIN(SlidesTest)
#include "verify_slides.moc"
