#include "kernel/bus_controller.h"
#include "sdk/plugin_host.h"
#include "plugins/storage/knowledge/view.h"
#include <QDir>
#include <QJsonDocument>
#include <QJsonObject>
#include <QJsonArray>
#include <QProcess>
#include <QSaveFile>
#include <QTemporaryDir>
#include <QtTest>

namespace {
using namespace mw::kernel;
using namespace mw::core;
using namespace mw::sdk;

QString bin(const QString &name)
{
    return QCoreApplication::applicationDirPath()+"/"+name
#ifdef Q_OS_WIN
        +".exe"
#endif
        ;
}

QJsonObject process(const QString &binary,const QStringList &args,const QString &authority={},
                    const QJsonObject &input={})
{
    QProcess p;
    auto env=QProcessEnvironment::systemEnvironment();
    env.insert("MW_KNOWLEDGE_AUTHORITY",authority);
    p.setProcessEnvironment(env);
    p.start(bin(binary),args);
    if (!p.waitForStarted(3000))
        return {{"error","PROCESS"}};
    p.write(QJsonDocument(input).toJson(QJsonDocument::Compact));
    p.closeWriteChannel();
    if (!p.waitForFinished(10000) || p.exitStatus()!=QProcess::NormalExit)
        return {{"error","PROCESS"}};
    if (p.exitCode())
        return {{"error",QString::fromUtf8(p.readAllStandardError()).trimmed()}};
    return QJsonDocument::fromJson(p.readAllStandardOutput()).object();
}

bool writeFile(const QString &path,const QByteArray &data)
{
    QSaveFile f(path);
    return f.open(QIODevice::WriteOnly) && f.write(data)==data.size() && f.commit();
}

struct Fixture {
    QTemporaryDir temp{QDir::current().filePath("knowledge-XXXXXX")};
    QString state=temp.path()+"/state", authority=temp.path()+"/authority", text=temp.path()+"/selected.txt";
    QString project="p-1234567890abcdef1234567890abcdef", other="p-2234567890abcdef1234567890abcdef";
    Fixture()
    {
        QDir().mkpath(state);
        QDir().mkpath(authority);
    }
    QJsonObject source(const QString &operation,const QString &rev,const QString &scope={},const QString &kind="knowledge")
    {
        return process("mw_"+kind,QStringList{operation,state,scope.isEmpty() ? project : scope,"quarter",rev}
            +(operation=="put" ? QStringList{text} : QStringList{}),authority);
    }
    QJsonObject search(const QString &method,const QJsonObject &request,const QString &scope={},const QString &kind="knowledge")
    {
        return process("mw_knowledge_space",{method,state,authority,scope.isEmpty() ? project : scope,kind},{},request);
    }
    QJsonObject find(const QString &term,const QString &scope={},const QString &kind="knowledge")
    {
        auto matches=search("find",{{"query",term}},scope,kind)["matches"].toArray();
        return matches.isEmpty() ? QJsonObject{} : matches[0].toObject()["ref"].toObject();
    }
};

struct Client final : Plugin {
    Context *ctx=nullptr;
    Result<void> activate(Context &context) override { ctx=&context; return std::monostate{}; }
    void deactivate(StopReason) override { ctx=nullptr; }
};

struct Model final : Plugin {
    Handle handle;
    int calls=0, delay=0;
    QByteArray input;
    QObject lifetime;
    Result<void> activate(Context &context) override
    {
        auto registration=context.provide("model.chat@1","generate",
            [this](InvokeContext &invoke,const JsonValue &request,Responder &reply){
                ++calls;
                input=std::get<QByteArray>(request.toJson());
                const auto messages=QJsonDocument::fromJson(input).object()["messages"].toArray();
                if (messages.size()!=1 || messages[0].toObject()["role"]!="user" ||
                    !messages[0].toObject()["text"].isString() || messages[0].toObject().size()!=2) {
                    reply.error(ErrorCode::Invalid,"Invalid local model message");
                    return;
                }
                QTimer::singleShot(delay,&lifetime,[invoke,reply] {
                    if (invoke.cancelled())
                        return;
                    reply.chunk(JsonValue(JsonValue::Object{{"text",JsonValue(QString("120, paragraph 2"))}}));
                    reply.result(JsonValue(JsonValue::Object{{"finish",JsonValue(QString("stop"))}}));
                });
            },true);
        if (const auto *error=std::get_if<Error>(&registration))
            return *error;
        handle=std::get<Handle>(std::move(registration));
        return std::monostate{};
    }
    void deactivate(StopReason) override { handle.reset(); }
};

struct Rig {
    SteadyClock clock;
    Client client;
    Model model;
    PluginHost viewHost{client,{{},{"knowledge"},{},{}},[](const JsonValue &){return true;},[](int){}};
    PluginHost modelHost{model,{{"model.chat@1"},{},{},{}},[](const JsonValue &){return true;},[](int){}};
    Supervisor supervisor{clock,qEnvironmentVariable("MW_TEST_GUARD")};
    BusController bus{supervisor,clock};
    void start(const Fixture &f,const QString &weights={})
    {
        BusController::Plan plan;
        for (const QString item : {"view","space","local"})
            plan[item].scope="wsA";
        plan["space"].provide={"knowledge.source@1"};
        plan["local"].provide={"model.chat@1"};
        plan["space"].bindings.insert("localModel",Binding{"model.chat@1","local",{},std::nullopt,true});
        plan["view"].bindings.insert("knowledge",Binding{"knowledge.source@1","space",{},std::nullopt,true});
        const QSet<QString> features{"stream"};
        bus.setDemandProgram("space",bin("mw_knowledge_space"),{"serve",f.state,f.authority,f.project,"knowledge","wsA","view"},features);
        if (!weights.isEmpty())
            bus.setDemandProgram("local",bin("mw_model_local"),{"--weights="+weights},features);
        QObject::connect(&bus,&BusController::connectionPrepared,&viewHost,
            [this](const QString &instance,const JsonValue &message) {
                auto *host=instance=="view" ? &viewHost : instance=="local" ? &modelHost : nullptr;
                if (host)
                    QVERIFY(std::holds_alternative<std::monostate>(host->acceptControl(message)));
            });
        QVERIFY(std::holds_alternative<std::monostate>(bus.start(bin("mw_system_bus"),"knowledge-test",1,features,plan,1)));
        QTRY_VERIFY(bus.active());
        QVERIFY(std::holds_alternative<std::monostate>(bus.admit("view","view",features)));
        if (weights.isEmpty()) {
            QVERIFY(std::holds_alternative<std::monostate>(bus.admit("local","local",features)));
            QTRY_VERIFY(modelHost.state()==PluginHost::State::Online);
        }
        QTRY_VERIFY(viewHost.state()==PluginHost::State::Online);
    }
    Result<Request> request(const QString &method,const QJsonObject &params,std::optional<Result<JsonValue>> &answer)
    {
        auto body=JsonValue::parse(QJsonDocument(params).toJson(QJsonDocument::Compact));
        return client.ctx->call("knowledge",method,std::get<JsonValue>(body),
            [&answer](Result<JsonValue> value){answer=std::move(value);},30000);
    }
};

class KnowledgeTest : public QObject {
    Q_OBJECT
private slots:
    void correctionAndRestore()
    {
        Fixture f;
        QVERIFY(writeFile(f.text,"# Quarter\n\namber17 120\n\nunselected marker\n"));
        auto rev=f.source("put","new")["revision"].toString();
        QVERIFY(!rev.isEmpty());
        auto old=f.find("amber17");
        QCOMPARE(old["paragraph"].toInt(),2);
        QCOMPARE(f.search("locate",{{"ref",old}})["quote"].toString(),QString("amber17 120"));
        QFile original(f.state+"/"+f.project+".knowledge.json");
        QVERIFY(original.open(QIODevice::ReadOnly));
        const auto backup=original.readAll();
        original.close();
        QVERIFY(writeFile(f.text,"# Quarter\n\nindigo23\n"));
        QVERIFY(f.source("put","new",f.other).contains("revision"));
        QVERIFY(f.find("indigo23").isEmpty());
        QVERIFY(!f.find("indigo23",f.other).isEmpty());
        QVERIFY(f.search("locate",{{"ref",old}},f.other).contains("error"));
        QVERIFY(writeFile(f.text,"# Quarter\n\namber18 120\n"));
        const auto changed=f.source("put",rev)["revision"].toString();
        QVERIFY(!changed.isEmpty() && changed!=rev);
        QVERIFY(f.find("amber17").isEmpty());
        auto current=f.find("amber18");
        QCOMPARE(current["revision"].toString(),changed);
        QCOMPARE(f.search("check",{{"refs",QJsonArray{old}}})["error"].toString(),QString("DENIED"));
        QVERIFY(f.source("revoke",changed).contains("revision"));
        QVERIFY(f.find("amber18").isEmpty());
        QVERIFY(writeFile(original.fileName(),backup));
        QCOMPARE(f.search("rebuild",{})["paragraphs"].toInt(),0);
        QVERIFY(f.find("amber17").isEmpty());
        QCOMPARE(f.search("locate",{{"ref",old}})["error"].toString(),QString("DENIED"));
        QVERIFY(f.source("adopt",rev).contains("error"));
    }

    void twoLevels()
    {
        Fixture f;
        QVERIFY(writeFile(f.text,"daily preference"));
        const auto personal=f.source("put","new","personal","memory")["revision"].toString();
        QVERIFY(!personal.isEmpty());
        const auto project=f.source("put","new",f.project,"memory")["revision"].toString();
        QVERIFY(!project.isEmpty());
        QVERIFY(f.source("revoke",personal,"personal","memory").contains("revision"));
        QVERIFY(f.find("preference","personal","memory").isEmpty());
        QCOMPARE(f.find("preference",f.project,"memory")["revision"].toString(),project);
    }

    void viewRefresh()
    {
        Fixture f;
        QVERIFY(writeFile(f.text,"# Quarter\n\namber17 120\n"));
        const auto version=f.source("put","new")["revision"].toString();
        QVERIFY(!version.isEmpty());
        View page(f.state,f.authority,f.project);
        page.show();
        auto search=page.findChild<QLineEdit *>("sourceQuery");
        auto quote=page.findChild<QPlainTextEdit *>("sourceQuote");
        auto results=page.findChild<QTreeWidget *>();
        QVERIFY(search && quote && results);
        search->setText("amber17");
        QTest::keyClick(search,Qt::Key_Return);
        QTRY_COMPARE(results->topLevelItemCount(),1);
        QCOMPARE(quote->toPlainText(),QString("amber17 120\n"));
        QVERIFY(f.source("revoke",version).contains("revision"));
        QTRY_COMPARE(results->topLevelItemCount(),0);
        QVERIFY(quote->toPlainText().isEmpty());
    }

    void actualModel()
    {
        const auto weights=qEnvironmentVariable("MW_F09_LOCAL_WEIGHTS");
        QVERIFY(!weights.isEmpty());
        Fixture f;
        QVERIFY(writeFile(f.text,"Quarter summary.\n\nRevenue = 120.\n\nNever selected."));
        QVERIFY(f.source("put","new").contains("revision"));
        auto ref=f.find("Revenue");
        QCOMPARE(ref["paragraph"].toInt(),2);
        Rig rig;
        rig.start(f,weights);
        QJsonObject params{{"ref",ref},{"question","What is the revenue? Answer with the number only."}};
        const auto approval=f.search("grant",params);
        QVERIFY(approval.contains("ticket"));
        params["ticket"]=approval["ticket"];
        std::optional<Result<JsonValue>> answer;
        auto pending=rig.request("ask",params,answer);
        QVERIFY(std::holds_alternative<Request>(pending));
        QTRY_VERIFY_WITH_TIMEOUT(answer.has_value(),30000);
        if (const auto error=std::get_if<Error>(&*answer))
            QFAIL(qPrintable(QString(errorCodeName(error->code))+": "+error->message));
        const auto result=QJsonDocument::fromJson(std::get<QByteArray>(std::get<JsonValue>(*answer).toJson())).object();
        QCOMPARE(result["ref"].toObject(),ref);
        QVERIFY(result["answer"].toString().contains("120"));
        qInfo() << "Approved local inference returned the revenue and source paragraph" << ref["paragraph"].toInt();
    }

    void modelConsent()
    {
        Fixture f;
        QVERIFY(writeFile(f.text,"# Quarter\n\namber17 120\n\nnever-sent"));
        auto rev=f.source("put","new")["revision"].toString();
        const auto ref=f.find("amber17");
        QVERIFY(!ref.isEmpty());
        Rig rig;
        rig.start(f);
        QJsonObject params{{"ref",ref},{"question","What is the amount?"}};
        auto checkDenied=[&](const QJsonObject &request) {
            std::optional<Result<JsonValue>> denied;
            auto pending=rig.request("ask",request,denied);
            QVERIFY(std::holds_alternative<Request>(pending));
            QTRY_VERIFY(denied.has_value());
            QVERIFY(std::holds_alternative<Error>(*denied));
        };
        checkDenied(params);
        QCOMPARE(rig.model.calls,0);
        auto grant=[&](QString &ticket) {
            std::optional<Result<JsonValue>> granted;
            auto pending=rig.request("grant",params,granted);
            QVERIFY(std::holds_alternative<Request>(pending));
            QTRY_VERIFY(granted.has_value() && std::holds_alternative<JsonValue>(*granted));
            const auto bytes=std::get<QByteArray>(std::get<JsonValue>(*granted).toJson());
            const auto reply=QJsonDocument::fromJson(bytes).object();
            QCOMPARE(reply.value("ref").toObject(),ref);
            ticket=reply.value("ticket").toString();
            QVERIFY(!ticket.isEmpty());
        };
        QString ticket;
        grant(ticket);
        QVERIFY(!ticket.isEmpty());
        auto permitted=params;
        permitted["ticket"]=ticket;
        auto changed=permitted;
        changed["question"]="Different question";
        checkDenied(changed);
        QCOMPARE(rig.model.calls,0);
        std::optional<Result<JsonValue>> answer;
        {
            auto pending=rig.request("ask",permitted,answer);
            QVERIFY(std::holds_alternative<Request>(pending));
            QTRY_VERIFY(answer.has_value());
            if (const auto error=std::get_if<Error>(&*answer))
                QFAIL(qPrintable(QString(errorCodeName(error->code))+": "+error->message+" calls="+QString::number(rig.model.calls)));
            QVERIFY(std::holds_alternative<JsonValue>(*answer));
            const auto result=QJsonDocument::fromJson(std::get<QByteArray>(std::get<JsonValue>(*answer).toJson())).object();
            QCOMPARE(result["ref"].toObject(),ref);
            QCOMPARE(result["answer"].toString(),QString("120, paragraph 2"));
        }
        QCOMPARE(rig.model.calls,1);
        QVERIFY(rig.model.input.contains("amber17 120"));
        QVERIFY(!rig.model.input.contains("never-sent"));
        checkDenied(permitted);
        QCOMPARE(rig.model.calls,1);

        ticket.clear();
        grant(ticket);
        QVERIFY(!ticket.isEmpty());
        permitted["ticket"]=ticket;
        rig.model.delay=1600;
        answer.reset();
        auto pending=rig.request("ask",permitted,answer);
        QVERIFY(std::holds_alternative<Request>(pending));
        QTRY_COMPARE(rig.model.calls,2);
        QVERIFY(f.source("revoke",rev).contains("revision"));
        QTRY_VERIFY(answer.has_value());
        QVERIFY(std::holds_alternative<Error>(*answer));
        checkDenied(permitted);
        QCOMPARE(rig.model.calls,2);
    }
};
}
QTEST_MAIN(KnowledgeTest)
#include "verify_knowledge.moc"
