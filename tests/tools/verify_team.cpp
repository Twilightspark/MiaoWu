#include "kernel/bus_controller.h"
#include "plugins/agent/team/conversation.h"
#include "sdk/plugin_host.h"
#include <QFile>
#include <QDir>
#include <QJsonArray>
#include <QJsonDocument>
#include <QTemporaryDir>
#include <QTimer>
#include <QtTest>

namespace {
using namespace mw::core;
using namespace mw::kernel;
using namespace mw::sdk;

const QString pin(64,'1');
const QString otherPin(64,'2');
const QJsonArray methods{"delegate","revoke","read","communicate","respond"};

QString bin(const QString &program)
{
    return QCoreApplication::applicationDirPath()+"/"+program
#ifdef Q_OS_WIN
        +".exe"
#endif
        ;
}

QByteArray encode(const QJsonObject &value) {return QJsonDocument(value).toJson(QJsonDocument::Compact);}
JsonValue json(const QJsonObject &value) {return std::get<JsonValue>(JsonValue::parse(encode(value)));}

QJsonObject grants(QJsonArray actions=methods,QJsonArray models={"direct","analysis"},
                   QJsonArray skills={"math","verify"},QJsonObject refs={{"quarter",pin},{"notes",otherPin}})
{
    return {{"models",models},{"skills",skills},{"actions",actions},{"resources",refs}};
}

struct Peer final : QObject, Plugin {
    Context *context=nullptr;
    std::optional<Handle> handler;
    QString label,lastQuestion;
    bool defer=false;
    int sends=0, cancelled=0;
    bool model() const {return !label.isEmpty();}
    Result<void> activate(Context &ctx) override
    {
        context=&ctx;
        if (!model())
            return std::monostate{};
        auto result=ctx.provide("model.chat@1","generate",[this](InvokeContext &call,const JsonValue &args,Responder &reply){
            if (!call.caller.startsWith("demand-") || call.scope!="wsA") {
                reply.error(ErrorCode::Denied,"Unexpected model caller");
                return;
            }
            const auto raw=std::get<QByteArray>(args.toJson());
            const auto prompt=QJsonDocument::fromJson(raw).object()["messages"].toArray();
            lastQuestion=prompt[0].toObject()["text"].toString();
            ++sends;
            if (defer)
                QTimer::singleShot(700,this,[this,call,reply]{finish(call,reply);});
            else
                finish(call,reply);
        },true);
        if (const auto *error=std::get_if<Error>(&result))
            return *error;
        handler=std::get<Handle>(std::move(result));
        return std::monostate{};
    }
    void deactivate(StopReason) override {handler.reset();context=nullptr;}
    void finish(const InvokeContext &call,const Responder &reply)
    {
        if (call.cancelled()) {
            ++cancelled;
            return;
        }
        if (lastQuestion.startsWith("Decide which temporary assistants")) {
            const auto answer=lastQuestion.contains("weekly") ?
                "- Check the underlying figures\n- Review the selected evidence\n- Check the underlying figures" :
                (lastQuestion.contains("quarterly") ?
                    R"({"assistants":[{"description":"Check the numbers independently","model":"analysis","skills":["verify"]}]})" :
                    R"({"assistants":[{"description":"Attempt an unauthorized route","model":"wrong","skills":[]}]})");
            reply.chunk(json({{"text",answer}}));
            reply.result(json({{"finish","stop"}}));
            return;
        }
        reply.chunk(json({{"text",label+": "}}));
        reply.chunk(json({{"text","25 percent"}}));
        reply.result(json({{"finish","stop"}}));
    }
};

struct Rig {
    QTemporaryDir temp{QDir::current().filePath("team-XXXXXX")};
    SteadyClock clock;
    Supervisor supervisor{clock,qEnvironmentVariable("MW_TEST_GUARD")};
    BusController bus{supervisor,clock};
    struct Connection {
        Peer plugin;
        PluginHost host;
        explicit Connection(bool model,QString label)
            :host(plugin,model ? Limits{{"model.chat@1"},{},{},{}} : Limits{{},{"team"},{},{}},
                [](const JsonValue &){return true;},[](int){})
        {plugin.label=std::move(label);}
    };
    QMap<QString,std::shared_ptr<Connection>> agents;
    QObject lifetime;

    void start(const QString &weights={},bool graphical=false,bool durable=false)
    {
        QVERIFY(temp.isValid());
        const auto config=temp.path()+"/team.json";
        QFile settings(config);
        QVERIFY(settings.open(QIODevice::WriteOnly));
        QJsonObject configuration{{"workspace","wsA"},{"coordinator","root"},{"reader","broker"},
            {"workers",QJsonArray{"workerA","workerB","workerC"}},{"grants",grants()},
            {"modelAliases",QJsonObject{{"direct","directModel"},{"analysis","analystModel"}}},
            {"skillText",QJsonObject{{"math","Apply the approved formula."},{"verify","Cite checked evidence."}}}};
        if (durable)
            configuration.insert("stateDir",temp.path());
        const auto bytes=encode(configuration);
        QCOMPARE(settings.write(bytes),qint64(bytes.size()));
        settings.close();
        BusController::Plan plan;
        plan["team"].scope="wsA";
        plan["team"].provide={"agent.team@1"};

        plan["team"].bindings.insert("directModel",Binding{"model.chat@1",weights.isEmpty() ? "directProvider" : "localProvider",{},std::nullopt,true});
        plan["team"].bindings.insert("analystModel",Binding{"model.chat@1",weights.isEmpty() ? "analysisProvider" : "localProvider",{},std::nullopt,true});
        if (!weights.isEmpty()) {
            plan["localProvider"].scope="wsA";
            plan["localProvider"].provide={"model.chat@1"};
            bus.setDemandProgram("localProvider",bin("mw_model_local"),{"--weights="+weights},{"stream"});
        }
        for (const auto *slot : {"root","workerA","workerB","workerC","broker","outsider","directProvider","analysisProvider"}) {
            const QString name=slot;
            const bool model=name.endsWith("Provider");
            agents.insert(name,std::make_shared<Connection>(model,model ? name : QString{}));
            plan[name].scope=name=="outsider" ? "wsB" : "wsA";
            if (model)
                plan[name].provide={"model.chat@1"};
            else
                plan[name].bindings.insert("team",Binding{"agent.team@1","team",{},std::nullopt,true});
        }
        bus.setDemandProgram("team",bin("mw_agent_team"),QStringList{config}+(graphical ? QStringList{"--view"} : QStringList{}),{"stream"});
        QObject::connect(&bus,&BusController::connectionPrepared,&lifetime,[this](const QString &slot,const JsonValue &value) {
            if (const auto client=agents.value(slot))
                QVERIFY(std::holds_alternative<std::monostate>(client->host.acceptControl(value)));
        });
        QVERIFY(std::holds_alternative<std::monostate>(bus.start(bin("mw_system_bus"),"accept-team",1,{"stream"},plan,1)));
        QTRY_VERIFY(bus.active());
        for (const auto &name : agents.keys()) {
            QVERIFY(std::holds_alternative<std::monostate>(bus.admit(name,name,agents.value(name)->plugin.model() ? QSet<QString>{"stream"} : QSet<QString>{})));
            QTRY_VERIFY(agents.value(name)->host.state()==PluginHost::State::Online);
        }
    }

    Result<Request> call(const QString &who,const QString &method,const QJsonObject &input,
                         const std::function<void(QJsonObject)> &completion,int timeout=5500)
    {
        const auto agent=agents.value(who);
        if (!agent || !agent->plugin.context)
            return Error{ErrorCode::Unavailable,"Fixture client not online"};
        return agent->plugin.context->call("team",method,json(input),[completion](Result<JsonValue> response){
            if (auto failure=std::get_if<Error>(&response))
                completion({{"error",errorCodeName(failure->code)}});
            else
                completion(QJsonDocument::fromJson(std::get<QByteArray>(
                    std::get<JsonValue>(response).toJson())).object());
        },timeout);
    }

    QJsonObject ask(const QString &who,const QString &method,const QJsonObject &input,int timeout=5500)
    {
        auto result=std::make_shared<std::optional<QJsonObject>>();
        auto ticket=call(who,method,input,[result](QJsonObject value){*result=std::move(value);},timeout);
        if (auto failure=std::get_if<Error>(&ticket))
            return {{"error",errorCodeName(failure->code)}};
        QElapsedTimer timer;
        timer.start();
        while (!*result && timer.elapsed()<timeout+1000)
            QTest::qWait(10);
        return result->value_or(QJsonObject{});
    }

    QJsonObject open(const QString &task)
    {
        return ask("root","open",{{"taskId",task},{"question","What was quarterly growth?"},
            {"model","direct"},{"grants",grants()}});
    }
    QJsonObject add(const QString &caller,const QJsonObject &identity,const QString &worker,const QJsonObject &grant=grants())
    {
        return ask(caller,"delegate",{{"identity",identity},{"actor",worker},{"model","analysis"},
            {"description","Check both years and cite evidence."},{"grants",grant}});
    }
    QJsonObject queue(const QString &caller,const QJsonObject &identity,const QString &ref="quarter",
                      const QString &version=pin)
    {
        return ask(caller,"queueRead",{{"identity",identity},{"resourceId",ref},{"resourceRevision",version}});
    }
};

class TeamTest : public QObject {
    Q_OBJECT
private slots:
    void routesAndDelegation()
    {
        Rig r;
        r.start();
        const auto root=r.open("task-growth");
        QVERIFY2(root.contains("lease"),encode(root).constData());
        const auto model=r.ask("root","respond",{{"identity",root},{"skills",QJsonArray{"math"}}});
        QVERIFY2(model["text"]=="directProvider: 25 percent",encode(model).constData());
        QCOMPARE(r.agents["directProvider"]->plugin.lastQuestion.section('\n',0,0),QString("What was quarterly growth?"));
        auto worker=r.add("root",root,"workerA");
        QVERIFY(worker.contains("lease"));
        const auto subset=grants({"read","respond","communicate"},{"analysis"},{"verify"},{{"quarter",pin}});
        auto nested=r.add("workerA",worker,"workerC",subset);
        QVERIFY2(nested.contains("lease"),encode(nested).constData());
        auto auditor=r.add("root",root,"workerB",subset);
        QVERIFY(auditor.contains("lease"));
        QCOMPARE(r.add("root",root,"workerB")["error"].toString(),QString("BUSY"));
        QCOMPARE(r.add("workerC",nested,"workerA")["error"].toString(),QString("DENIED"));
        QCOMPARE(r.ask("workerC","respond",{{"identity",nested},{"skills",QJsonArray{"math"}}})["error"].toString(),
                 QString("DENIED"));
        const auto analysis=r.ask("workerC","respond",{{"identity",nested},{"skills",QJsonArray{"verify"}}});
        QCOMPARE(analysis["text"].toString(),QString("analysisProvider: 25 percent"));
        const auto text=r.agents["analysisProvider"]->plugin.lastQuestion;
        QCOMPARE(text.section('\n',0,0),QString("What was quarterly growth?"));
        QVERIFY(text.contains("Check both years") && text.contains("Cite checked evidence."));
        QVERIFY(!text.contains("approved formula"));
        QVERIFY(r.ask("workerC","link",{{"identity",nested},{"target",auditor["roleId"]}}).contains("from"));
        QVERIFY(r.ask("workerB","link",{{"identity",auditor},{"target",nested["roleId"]}}).contains("from"));
        QCOMPARE(r.queue("workerC",nested,"notes",otherPin)["error"].toString(),QString("DENIED"));
        QCOMPARE(r.queue("workerB",nested)["error"].toString(),QString("DENIED"));
        const auto other=r.open("task-other");
        QVERIFY(other.contains("lease"));
        auto cross=nested;
        cross["taskId"]=other["taskId"];
        QCOMPARE(r.queue("workerC",cross)["error"].toString(),QString("DENIED"));
        QVERIFY(!r.queue("outsider",root).contains("permit"));
        const auto graph=r.ask("root","graph",{{"identity",root}});
        QCOMPARE(graph["roles"].toArray().size(),4);
        QCOMPARE(graph["links"].toArray().size(),2);
        QCOMPARE(graph["remainingCalls"].toInt(),22);
        QVERIFY(!encode(graph).contains("lease-"));
        qInfo("Direct and delegated model replies used distinct routes, approved skills and a common question");
    }



    void workflow()
    {
        Rig r;
        r.start({},true,true);
        const auto root=r.open("task-workflow");
        QVERIFY2(root.contains("lease"),encode(root).constData());
        const auto author=r.add("root",root,"workerA");
        const auto reviewer=r.add("root",root,"workerB");
        QVERIFY(author.contains("lease") && reviewer.contains("lease"));
        const auto link=r.ask("workerB","link",{{"identity",reviewer},{"target",author["roleId"]}});
        QVERIFY(link.contains("to"));
        QVERIFY(r.ask("workerA","link",{{"identity",author},{"target",reviewer["roleId"]}}).contains("to"));
        const QJsonArray refs{QJsonObject{{"resourceId","quarter"},{"resourceRevision",pin}}};
        const QJsonObject sent{{"identity",author},{"to",reviewer["roleId"]},{"messageId","msg-source"},
            {"text","Source and draft ready"},{"refs",refs}};
        QCOMPARE(r.ask("workerA","send",sent),r.ask("workerA","send",sent));
        const auto first=r.ask("workerA","saveDraft",{{"identity",author},{"draftId","growth"},
            {"expected",0},{"text","The stale test says 20 percent."},{"refs",refs}});
        QCOMPARE(first["version"].toInt(),1);
        const auto firstReview=r.ask("workerB","reviewDraft",{{"identity",reviewer},{"draftId","growth"},{"version",1},
            {"reviewId","review-formula"},{"finding","wrongMetric"},{"text","Use the two approved quarters."},{"refs",refs}});
        QCOMPARE(firstReview["finding"].toString(),QString("wrongMetric"));
        const auto stale=r.ask("workerB","reviewDraft",{{"identity",reviewer},{"draftId","growth"},{"version",1},
            {"reviewId","review-stale"},{"finding","staleTest"},{"text","The retained test belongs to an older baseline."},{"refs",refs}});
        QCOMPARE(stale["finding"].toString(),QString("staleTest"));
        const auto second=r.ask("workerA","saveDraft",{{"identity",author},{"draftId","growth"},{"expected",1},
            {"text","The checked source says 25 percent."},{"refs",refs}});
        QCOMPARE(second["version"].toInt(),2);
        const auto alternative=r.ask("workerB","saveDraft",{{"identity",reviewer},{"draftId","growth"},{"expected",1},
            {"text","Concurrent draft with a disputed denominator."},{"refs",refs}});
        QCOMPARE(alternative["status"].toString(),QString("conflict"));
        const auto branching=r.ask("workerB","saveDraft",{{"identity",reviewer},{"draftId","reviewed"},
            {"expected",0},{"fromDraft","growth"},{"fromVersion",2},{"text","Validated growth is 25 percent."},{"refs",refs}});
        QCOMPARE(branching["version"].toInt(),1);
        const auto parentId=author["roleId"];
        r.agents["workerA"]->host.controlEof();
        const auto replacement=r.ask("root","replace",{{"identity",root},{"target",parentId},
            {"actor","workerC"},{"description","Recover the draft after the author left."},{"model","analysis"},{"grants",grants()}});
        QVERIFY2(replacement.contains("lease"),encode(replacement).constData());
        const auto retained=r.ask("workerC","saveDraft",{{"identity",replacement},{"draftId","recovered"},
            {"expected",0},{"fromDraft","growth"},{"fromVersion",2},{"text","Recovered original sources."},{"refs",refs}});
        QCOMPARE(retained["version"].toInt(),1);
        const auto projection=r.ask("root","conversation",{{"identity",root}});
        QCOMPARE(projection["drafts"].toArray().size(),5);
        QCOMPARE(projection["reviews"].toArray().size(),2);
        QCOMPARE(projection["messages"].toArray().size(),1);
        QVERIFY(r.ask("root","show",{{"identity",root}})["visible"].toBool());
        QVERIFY(r.ask("root","selectAnswerer",{{"identity",root},{"roleId",reviewer["roleId"]}}).contains("roleId"));
        QJsonObject completion{{"identity",reviewer},{"operationId","final-once"},{"draftId","reviewed"},{"version",1}};
        QCOMPARE(r.ask("workerB","finalize",completion)["error"].toString(),QString("DENIED"));
        completion["identity"]=root;
        const auto final=r.ask("root","finalize",completion);
        QCOMPARE(final["text"].toString(),QString("Validated growth is 25 percent."));
        QCOMPARE(final["findings"].toArray().size(),2);
        QCOMPARE(r.ask("root","finalize",completion),final);
        auto other=completion;
        other["operationId"]="another-final";
        QCOMPARE(r.ask("root","finalize",other)["error"].toString(),QString("CONFLICT"));
        QCOMPARE(r.ask("workerB","send",{{"identity",reviewer},{"to",root["roleId"]},{"messageId","late"},
            {"text","Late note after completion"},{"refs",refs}})["error"].toString(),QString("DENIED"));
        qInfo("Native view, source citations, stale review, preserved conflict, working replacement and one final answer");
    }

    void durableWorkflow()
    {
        using namespace mw::team;
        QTemporaryDir temp(QDir::current().filePath("team-journal-XXXXXX"));
        QVERIFY(temp.isValid());
        const ConversationAccess root{"root-role",true,{{"quarter",pin}},{},{}};
        const QJsonArray refs{QJsonObject{{"resourceId","quarter"},{"resourceRevision",pin}}};
        const QJsonObject proposal{{"text","Need the same test again."},{"refs",refs}};
        auto requireObject=[](const Result<QJsonObject> &result) {
            const auto *value=std::get_if<QJsonObject>(&result);
            return value ? *value : QJsonObject{};
        };
        {
            Conversation original(temp.path());
            const auto opened=original.open("task-durable","Same question",{{"modelCalls",2},{"durationMs",120000}});
            QVERIFY(std::holds_alternative<QJsonObject>(opened));
            QVERIFY(std::holds_alternative<int>(original.modelUse()));
            const auto draft=original.run("saveDraft",root,{{"draftId","first"},{"expected",0},
                {"text","A draft citing the source."},{"refs",refs}});
            QVERIFY(std::holds_alternative<QJsonObject>(draft));
            QCOMPARE(requireObject(original.run("propose",root,proposal))["repeat"].toInt(),1);
            QCOMPARE(requireObject(original.run("propose",root,proposal))["repeat"].toInt(),2);
            QCOMPARE(requireObject(original.run("propose",root,proposal))["phase"].toString(),QString("paused"));
            QCOMPARE(std::get<Error>(original.modelUse()).code,ErrorCode::Denied);
        }
        Conversation reopened(temp.path());
        const auto reopenedState=reopened.open("task-durable","Same question",{});
        QVERIFY2(std::holds_alternative<QJsonObject>(reopenedState),
            std::holds_alternative<Error>(reopenedState) ? qPrintable(std::get<Error>(reopenedState).message) : "");
        const auto restored=requireObject(reopenedState);
        QVERIFY(restored["restored"].toBool());
        QCOMPARE(restored["phase"].toString(),QString("paused"));
        QCOMPARE(reopened.modelRemaining(),1);
        const ConversationAccess revised{"new-root",true,{{"quarter",otherPin}},{},{}};
        const auto visible=requireObject(reopened.run("conversation",revised,{}))["drafts"].toArray();
        QCOMPARE(visible.size(),1);
        const auto row=visible[0].toObject();
        QCOMPARE(row["evidenceState"].toString(),QString("stale"));
        QVERIFY(!row.contains("text") && !row.contains("refs"));
        QCOMPARE(requireObject(reopened.run("resume",revised,{}))["phase"].toString(),QString("active"));
        QCOMPARE(std::get<int>(reopened.modelUse()),0);
        QCOMPARE(std::get<Error>(reopened.modelUse()).code,ErrorCode::Busy);
        QCOMPARE(requireObject(reopened.run("stop",revised,{}))["phase"].toString(),QString("stopped"));
        QVERIFY(std::holds_alternative<Error>(reopened.run("propose",revised,proposal)));
        qInfo("Persisted pause, checked source revision redaction, shared model budget and stop across restart");
    }

    void modelPlanning()
    {
        Rig r;
        r.start();
        const auto root=r.open("task-model-plan");
        const auto planned=r.ask("root","autoPlan",{{"identity",root},{"skills",QJsonArray{}}});
        QCOMPARE(planned["mode"].toString(),QString("team"));
        const auto roles=planned["roles"].toArray();
        QCOMPARE(roles.size(),1);
        auto workflow=r.ask("root","graph",{{"identity",root}});
        QCOMPARE(workflow["roles"].toArray().size(),2);
        QVERIFY(r.agents["directProvider"]->plugin.lastQuestion.contains("What was quarterly growth?"));
        const auto chosen=roles[0].toObject();
        QCOMPARE(r.ask("workerA","respond",{{"identity",chosen},{"skills",QJsonArray{"verify"}}})["text"].toString(),
            QString("analysisProvider: 25 percent"));
        auto rejected=r.ask("root","open",{{"taskId","task-invalid-plan"},{"question","an invalid fixture route"},
            {"model","direct"},{"grants",grants()}});
        QCOMPARE(r.ask("root","autoPlan",{{"identity",rejected},{"skills",QJsonArray{}}})["error"].toString(),
            QString("INVALID"));
        QCOMPARE(r.ask("root","graph",{{"identity",rejected}})["roles"].toArray().size(),1);
        const auto list=r.ask("root","open",{{"taskId","task-list-plan"},{"question","reconcile weekly figures"},
            {"model","direct"},{"grants",grants()}});
        const auto members=r.ask("root","autoPlan",{{"identity",list},{"skills",QJsonArray{}}});
        QCOMPARE(members["roles"].toArray().size(),2);
        const auto assigned=members["roles"].toArray().first().toObject();
        QCOMPARE(r.queue("workerA",assigned)["error"].toString(),QString("DENIED"));
        auto &provider=r.agents["directProvider"]->plugin;
        provider.defer=true;
        const auto count=provider.sends;
        std::optional<QJsonObject> left,right;
        auto callA=r.call("workerA","respond",{{"identity",assigned},{"skills",QJsonArray{}}},
            [&](QJsonObject value){left=std::move(value);});
        auto callB=r.call("workerB","respond",{{"identity",members["roles"].toArray().last()},{"skills",QJsonArray{}}},
            [&](QJsonObject value){right=std::move(value);});
        QVERIFY(std::holds_alternative<Request>(callA) && std::holds_alternative<Request>(callB));
        QTRY_COMPARE(provider.sends,count+2);
        QVERIFY(!left && !right);
        QCOMPARE(r.ask("root","stop",{{"identity",list}})["phase"].toString(),QString("stopped"));
        QTRY_VERIFY(left && right);
        QCOMPARE(left->value("error").toString(),QString("CANCELLED"));
        QCOMPARE(right->value("error").toString(),QString("CANCELLED"));
        QTRY_COMPARE(provider.cancelled,2);
        qInfo("Bounded model plans created only distinct helpers. Stop cancelled two parallel calls.");
    }


    void nativePlan()
    {
        const auto weights=QDir::fromNativeSeparators(qEnvironmentVariable("MW_TEST_TEAM_WEIGHTS"));
        QVERIFY(!weights.isEmpty());
        Rig r;
        r.start(weights);
        const auto root=r.ask("root","open",{{"taskId","local-autonomous-plan"},
            {"question","The verified quarterly growth is 25%. We need a second opinion on the number and independently "
                        "reviewed evidence. Decide whether temporary assistance is useful and describe each proposed task."},
            {"model","direct"},{"grants",grants()}});
        QVERIFY2(root.contains("lease"),encode(root).constData());
        const auto team=r.ask("root","autoPlan",{{"identity",root},{"skills",QJsonArray{}}},110000);
        if (team["mode"]!="team") {
            const auto diagnostic=r.ask("root","open",{{"taskId","native-plan-diagnostic"},{"question",
                QStringLiteral(R"(Decide which temporary assistants would help answer the question.
Return a work plan of at most three brief tasks. Begin every task line with a hyphen and a space.
If the work can be done directly, return only DIRECT.
Question: The verified quarterly growth is 25%. We need a second opinion on the number and independently reviewed evidence. Decide whether temporary assistance is useful and describe each proposed task.)")},
                {"model","direct"},{"grants",grants()}});
            const auto raw=r.ask("root","respond",{{"identity",diagnostic},{"skills",QJsonArray{}}},110000);
            qInfo().noquote()<<"Raw local planning response:"<<encode(raw);
        }
        QVERIFY2(team["mode"]=="team",encode(team).constData());
        const auto roles=team["roles"].toArray();
        QVERIFY(roles.size()>0 && roles.size()<=3);
        const auto graph=r.ask("root","graph",{{"identity",root}});
        auto selected=roles.first().toObject();
        QString actor;
        for (auto role : graph["roles"].toArray())
            if (role.toObject()["id"]==selected["roleId"])
                actor=role.toObject()["actor"].toString();
        QVERIFY(!actor.isEmpty());
        const auto response=r.ask(actor,"respond",{{"identity",selected},{"skills",QJsonArray{}}},110000);
        QVERIFY2(response["text"].toString().contains("25"),encode(response).constData());
        qInfo().noquote()<<"Model-generated roles:"<<QJsonDocument(graph).toJson(QJsonDocument::Compact);
        qInfo().noquote()<<"Delegated answer:"<<response["text"].toString();
    }

    void nativeModel()
    {
        const auto weights=QDir::fromNativeSeparators(qEnvironmentVariable("MW_TEST_TEAM_WEIGHTS"));
        QVERIFY(!weights.isEmpty());
        Rig r;
        r.start(weights);
        const auto root=r.ask("root","open",{{"taskId","native-task"},{"question",
            QString::fromUtf8(u8"合成季度记录：已复核的增长率为 25%。请从原句摘出增长率，原样输出数值。")},
            {"model","direct"},{"grants",grants()}});
        QVERIFY2(root.contains("lease"),encode(root).constData());
        const auto direct=r.ask("root","respond",{{"identity",root},{"skills",QJsonArray{}}},110000);
        QVERIFY2(direct["text"].toString().contains("25"),encode(direct).constData());
        const auto worker=r.add("root",root,"workerA");
        QVERIFY2(worker.contains("lease"),encode(worker).constData());
        const auto result=r.ask("workerA","respond",{{"identity",worker},{"skills",QJsonArray{"math"}}},110000);
        QVERIFY2(result["text"].toString().contains("25"),encode(result).constData());
        qInfo().noquote()<<"Direct:"<<direct["text"].toString()<<"Delegated:"<<result["text"].toString();
    }

    void revocationAndQueue()
    {
        Rig r;
        r.start();
        auto root=r.open("task-revoke");
        auto worker=r.add("root",root,"workerA");
        auto nested=r.add("workerA",worker,"workerC");
        QVERIFY2(nested.contains("lease"),encode(nested).constData());
        const auto stagedA=r.queue("workerA",worker),stagedC=r.queue("workerC",nested);
        QVERIFY(stagedA.contains("permit") && stagedC.contains("permit"));
        QCOMPARE(r.ask("workerA","claimRead",stagedA)["error"].toString(),QString("DENIED"));
        int actualReads=0;
        auto consume=[&](const QJsonObject &pending) {
            const auto approval=r.ask("broker","claimRead",pending);
            if (approval["resourceId"]=="quarter" && approval["resourceRevision"]==pin)
                ++actualReads;
            return approval;
        };
        const auto old=r.queue("root",root);
        QVERIFY(consume(old).contains("resourceId"));
        QCOMPARE(consume(old)["error"].toString(),QString("DENIED"));

        r.agents["analysisProvider"]->plugin.defer=true;
        std::optional<QJsonObject> running;
        auto request=r.call("workerC","respond",{{"identity",nested},{"skills",QJsonArray{}}},
                            [&](QJsonObject outcome){running=std::move(outcome);});
        QVERIFY(std::holds_alternative<Request>(request));
        QTRY_COMPARE(r.agents["analysisProvider"]->plugin.sends,1);
        const auto withdrawn=r.ask("root","revoke",{{"identity",root},{"target",worker["roleId"]}});
        QCOMPARE(withdrawn["revoked"].toArray().size(),2);
        QCOMPARE(consume(stagedA)["error"].toString(),QString("DENIED"));
        QCOMPARE(consume(stagedC)["error"].toString(),QString("DENIED"));
        QCOMPARE(actualReads,1);
        QTRY_VERIFY(running.has_value());
        QCOMPARE(running->value("error").toString(),QString("CANCELLED"));
        QTRY_COMPARE(r.agents["analysisProvider"]->plugin.cancelled,1);
        auto staged=r.queue("root",root);
        QVERIFY(staged.contains("permit"));
        auto newRoot=r.ask("root","revise",{{"identity",root},{"model","direct"},{"grants",grants()}});
        QCOMPARE(newRoot["policyRevision"].toInt(),2);
        QVERIFY(newRoot["lease"]!=root["lease"]);
        QCOMPARE(consume(staged)["error"].toString(),QString("DENIED"));
        QCOMPARE(r.queue("root",root)["error"].toString(),QString("DENIED"));
        QVERIFY(r.queue("root",newRoot).contains("permit"));
        QCOMPARE(r.ask("root","close",{{"identity",newRoot}})["state"].toString(),QString("stopped"));
        QCOMPARE(r.queue("root",newRoot)["error"].toString(),QString("DENIED"));
        qInfo("Queued reads remained at zero after subtree revocation. In-flight model call was cancelled");
    }
};
}

QTEST_GUILESS_MAIN(TeamTest)
#include "verify_team.moc"
