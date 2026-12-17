#include "plugins/model/plan_contract.h"

namespace {
QByteArray planChunk(const QByteArray &delta,const QByteArray &finish = "null")
{
    return "data: {\"choices\":[{\"index\":0,\"delta\":"+delta+",\"finish_reason\":"+finish+"}]}\r\n\r\n";
}

QByteArray planText(const QByteArray &text)
{
    auto quoted = std::get<QByteArray>(JsonValue(QString::fromUtf8(text)).toJson());
    return planChunk("{\"content\":"+quoted+"}")+planChunk("{}","\"stop\"")+"data: [DONE]\r\n\r\n";
}

QByteArray planCall(const QByteArray &name = "readSnapshot",int index = 0,
                    const QByteArray &args = "er\\\"}")
{
    const QByteArray start = "{\"index\":"+QByteArray::number(index)+
        ",\"id\":\"call-fixture\",\"type\":\"function\",\"function\":{\"name\":\""+name+
        "\",\"arguments\":\"{\\\"resourceId\\\":\\\"quart\"}}";
    return planChunk("{\"role\":\"assistant\",\"content\":null,\"tool_calls\":["+start+"]}")+
        planChunk("{}")+planChunk("{\"content\":\"\",\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\""+args+"\"}}]}")+
        planChunk("{}","\"tool_calls\"")+"data: {\"choices\":[],\"usage\":{}}\r\n\r\ndata: [DONE]\r\n\r\n";
}
}

void ModelTest::planTransport()
{
    verifyPlan(false);
}

void ModelTest::planOnline()
{
    if (qEnvironmentVariable("MW_TEST_F03_ONLINE") != "1")
        QSKIP("Live DeepSeek is opt-in with the approved model credential");
    QVERIFY(qEnvironmentVariableIsSet("MW_MODEL_SECRET_DEEPSEEK"));
    verifyPlan(true);
}

void ModelTest::verifyPlan(bool online)
{
    const auto str = [](const QString &value) { return JsonValue(value); };
    const auto number = [](int value) { return JsonValue::fromInteger(value); };
    QTcpServer server;
    QVERIFY(server.listen(QHostAddress::LocalHost,0));
    QVector<JsonValue> upstream;
    QByteArray response = planCall();
    const QByteArray reference = "F03-ORANGE-42";
    const QByteArray chinese = QString::fromUtf8(u8"提案已完成，参考号 ").toUtf8();
    const QByteArray prose = "{\"name\":\"readSnapshot\",\"arguments\":{\"resourceId\":\"quarter\"}}";
    int splitWrites = 0, open = 0;
    connect(&server,&QTcpServer::newConnection,&server,[&] {
        while (auto *socket = server.nextPendingConnection()) {
            ++open;
            connect(socket,&QTcpSocket::disconnected,socket,[&,socket] { --open; socket->deleteLater(); });
            auto buffer = std::make_shared<QByteArray>();
            connect(socket,&QTcpSocket::readyRead,socket,[&,socket,buffer] {
                *buffer += socket->readAll();
                const int end = buffer->indexOf("\r\n\r\n");
                if (end < 0)
                    return;
                int size = -1;
                for (const auto &line : buffer->left(end).split('\n'))
                    if (line.toLower().startsWith("content-length:"))
                        size = line.mid(15).trimmed().toInt();
                if (size < 0 || buffer->size() < end+4+size)
                    return;
                socket->disconnect(SIGNAL(readyRead()),socket,nullptr);
                const auto parsed = JsonValue::parse(buffer->mid(end+4,size));
                const auto *payload = std::get_if<JsonValue>(&parsed);
                QVERIFY(payload);
                upstream.append(*payload);
                if (response.isEmpty())
                    return;
                socket->write("HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n");
                const int cut = response.indexOf(chinese.left(3));
                if (cut < 0) {
                    socket->write(response);
                    socket->disconnectFromHost();
                    return;
                }
                socket->write(response.left(cut+1));
                QTimer::singleShot(55,socket,[&,socket,tail = response.mid(cut+1)] {
                    ++splitWrites;
                    socket->write(tail);
                    socket->disconnectFromHost();
                });
            });
        }
    });

    QTemporaryDir temp(QDir::current().filePath("plan-XXXXXX"));
    QVERIFY(temp.isValid());
    const auto write = [&](const QString &option,const QString &fileName,const JsonValue &document) -> QStringList {
        QFile file(temp.filePath(fileName+".json"));
        const auto data = std::get<QByteArray>(document.toJson());
        if (!file.open(QIODevice::WriteOnly) || file.write(data) != data.size())
            return {};
        return {"--"+option+"="+file.fileName(),"--"+option+"-sha256="+
                QString::fromLatin1(QCryptographicHash::hash(data,QCryptographicHash::Sha256).toHex())};
    };
    const QString endpoint = QStringLiteral("http://127.0.0.1:%1/chat/completions").arg(server.serverPort());
    const QString model = online ? QStringLiteral("deepseek-v4-flash") : QStringLiteral("fixture-model");
    auto local = JsonValue::Object{
        {"endpoint",str(endpoint)},{"caller",str("model")},{"scope",str("wsA")},{"revision",str("r1")},
        {"protocol",str("chat-completions")},{"model",str("fixture-model")},{"credentialEnv",str("")},
        {"fixture",JsonValue(true)},{"openCodeGo",JsonValue(false)},{"maxOutput",number(256)},
        {"timeoutMs",number(15000)},{"idleMs",number(10000)}};
    auto planRoute = local;
    planRoute["plan"] = JsonValue(true);
    if (online) {
        planRoute["endpoint"] = str("https://api.deepseek.com/chat/completions");
        planRoute["credentialEnv"] = str("MW_MODEL_SECRET_DEEPSEEK");
        planRoute["fixture"] = JsonValue(false);
        planRoute["model"] = str(model);
    }
    local["caller"] = str("text");
    auto rawText = local;
    rawText["caller"] = str("client");
    auto rawPlan = rawText;
    rawPlan["plan"] = JsonValue(true);
    auto gateway = write("profiles","routes",object({{"approved",object(planRoute)},{"text",object(local)},
                         {"rawText",object(rawText)},{"rawPlan",object(rawPlan)}}));
    auto adapter = write("config","plan",object({{"connection",str("approved")},{"revision",str("r1")},{"model",str(model)}}));
    const auto textAdapter = write("config","text",object({{"connection",str("text")},{"revision",str("r1")},{"model",str("fixture-model")}}));
    QCOMPARE(gateway.size(),2);
    QCOMPARE(adapter.size(),2);
    QCOMPARE(textAdapter.size(),2);
    gateway << "--plan";
    adapter << "--plan";
    SteadyClock clock;
    Supervisor supervisor(clock,qEnvironmentVariable("MW_TEST_GUARD"));
    BusController bus(supervisor,clock);
    BusController::Plan plan;
    for (const auto *slot : {"client","other","model","text","gateway"})
        plan[slot].scope = "wsA";
    plan["client"].bindings.insert("plan",Binding{planService,"model",{},std::nullopt,true});
    plan["other"].bindings = plan["client"].bindings;
    plan["client"].bindings.insert("chat",Binding{"model.chat@1","text",{},std::nullopt,true});
    plan["client"].bindings.insert("rawText",Binding{"model.sse@1","gateway",{},std::nullopt,true});
    plan["client"].bindings.insert("rawPlan",Binding{mw::model::planTransport,"gateway",{},std::nullopt,true});
    plan["model"].provide = {planService};
    plan["model"].bindings.insert("transport",Binding{mw::model::planTransport,"gateway",{},std::nullopt,true});
    plan["text"].provide = {"model.chat@1"};
    plan["text"].bindings.insert("transport",Binding{"model.sse@1","gateway",{},std::nullopt,true});
    plan["gateway"].provide = {"model.sse@1",mw::model::planTransport};
    bus.setDemandProgram("gateway",executable("mw_sse_gateway"),gateway,{"stream"},
                         online ? QSet<QString>{"MW_MODEL_SECRET_DEEPSEEK"} : QSet<QString>{});
    Caller client, other;
    PluginHost first(client,{{},{"plan","chat","rawText","rawPlan"},{},{}},[](const JsonValue &) { return true; },[](int) {});
    PluginHost second(other,{{},{"plan"},{},{}},[](const JsonValue &) { return true; },[](int) {});
    connect(&bus,&BusController::connectionPrepared,this,[&](const QString &instance,const JsonValue &control) {
        if (instance == "client")
            QVERIFY(ok(first.acceptControl(control)));
        if (instance == "other")
            QVERIFY(ok(second.acceptControl(control)));
        if (instance == "model" || instance == "text")
            QVERIFY(ok(supervisor.send(instance,control)));
    });
    QSet<QString> onlineAdapters;
    connect(&bus,&BusController::online,this,[&](const QString &instance) { onlineAdapters.insert(instance); });
    QVERIFY(ok(bus.start(qEnvironmentVariable("MW_TEST_BUS"),"planTest",1,{"stream"},plan,1)));
    QTRY_VERIFY_WITH_TIMEOUT(bus.active(),15000);
    QVERIFY(ok(supervisor.start("model",Supervisor::Role::Plugin,executable("mw_model_openai_chat"),adapter)));
    QVERIFY(ok(supervisor.start("text",Supervisor::Role::Plugin,executable("mw_model_openai_chat"),textAdapter)));
    QVERIFY(ok(bus.admit("model","model",{"stream"})));
    QVERIFY(ok(bus.admit("text","text",{"stream"})));
    QVERIFY(ok(bus.admit("client","client",{"stream"})));
    QVERIFY(ok(bus.admit("other","other",{"stream"})));
    QTRY_VERIFY(first.state() == PluginHost::State::Online && second.state() == PluginHost::State::Online &&
                onlineAdapters.contains("model") && onlineAdapters.contains("text"));

    const JsonValue question(object({{"role",str("user")},{"text",str(
        "Call readSnapshot for the resource quarter. After the tool returns, reply with its reference code.")}}));
    const JsonValue messages(JsonValue::Array{question});
    const JsonValue tools(JsonValue::Array{object({{"name",str(snapshotTool)},
                                                     {"resourceIds",JsonValue(JsonValue::Array{str("quarter")})}})});
    const auto step = [&](const QString &turn, const QString &id = "s1") {
        return JsonValue::Object{{"turnId",str(turn)},{"stepId",str(id)},{"messages",messages},{"tools",tools}};
    };
    const auto request = [&](Context &context,const QString &alias,const QString &method,JsonValue body,Outcome &out) {
        return context.call(alias,method,std::move(body),
            [&out](Result<JsonValue> value) { ++out.terminals; out.value = std::move(value); },22000,{},
            [&out](quint64,const JsonValue &chunk) {
                out.chunks << (string(chunk,"text") ? *string(chunk,"text") : QStringLiteral("unexpected chunk"));
            });
    };
    const auto check = [&](Context &context,const QString &alias,const QString &method,const JsonValue &body,Outcome &out) {
        auto handle = request(context,alias,method,body,out);
        QVERIFY(std::holds_alternative<Request>(handle));
        QTRY_VERIFY_WITH_TIMEOUT(out.value.has_value(),23000);
        QCOMPARE(out.terminals,1);
    };
    const auto error = [&](const JsonValue &body,ErrorCode code,Context &context,
                           const QString &alias = "plan",const QString &method = "step") {
        Outcome out;
        check(context,alias,method,body,out);
        QVERIFY(out.value);
        const auto *failure = std::get_if<Error>(&*out.value);
        QVERIFY(failure);
        QCOMPARE(failure->code,code);
        QVERIFY(out.chunks.isEmpty());
    };

    Outcome proposed;
    check(*client.context,"plan","step",object(step("normal")),proposed);
    QVERIFY(proposed.value);
    const auto *proposal = std::get_if<JsonValue>(&*proposed.value);
    if (const auto *failure = std::get_if<Error>(&*proposed.value))
        qInfo() << errorCodeName(failure->code) << failure->message << "fixture requests" << upstream.size();
    QVERIFY(proposal && proposed.chunks.isEmpty());
    QCOMPARE(*string(*proposal,"kind"),QString("proposal"));
    QCOMPARE(*string(*proposal,"name"),snapshotTool);
    QCOMPARE(*string(*field(*proposal,"arguments"),"resourceId"),QString("quarter"));
    const auto callId = *string(*proposal,"callId");
    QVERIFY(vendorCallId(callId));
    auto continuation = step("normal","s2");
    continuation["previous"] = object({{"stepId",str("s1")},{"callId",str(callId)}});
    if (!online) {
        QCOMPARE(upstream.size(),1);
        const auto *declared = field(upstream.front(),"tools");
        QVERIFY(declared && declared->array() && declared->array()->size() == 1);
        const auto *function = field(declared->array()->front(),"function");
        QVERIFY(function && *string(*function,"name") == snapshotTool);
        const auto *schema = field(*function,"parameters");
        QVERIFY(schema && !*field(*schema,"additionalProperties")->boolean());
        QVERIFY(!field(*field(*schema,"properties"),"sha256"));
        auto mismatch = continuation;
        mismatch["previous"] = object({{"stepId",str("s1")},{"callId",str("call-wrong")}});
        error(object(mismatch),ErrorCode::Denied,*client.context);
        mismatch = continuation;
        mismatch["turnId"] = str("otherTurn");
        error(object(mismatch),ErrorCode::Denied,*client.context);
        error(object(continuation),ErrorCode::Denied,*other.context);
        mismatch = continuation;
        mismatch["previous"] = object({{"stepId",str("s1")},{"callId",str(callId)},{"text",str("private")}});
        error(object(mismatch),ErrorCode::Invalid,*client.context);
        mismatch = continuation;
        mismatch["messages"] = JsonValue(JsonValue::Array{object({{"role",str("user")},{"text",str("changed")}})});
        error(object(mismatch),ErrorCode::Denied,*client.context);
        QCOMPARE(upstream.size(),1);
        response = planText(chinese+reference);
    }
    Outcome answer;
    check(*client.context,"plan","step",object(continuation),answer);
    QVERIFY(answer.value);
    const auto *result = std::get_if<JsonValue>(&*answer.value);
    if (const auto *failure = std::get_if<Error>(&*answer.value))
        qInfo() << errorCodeName(failure->code) << failure->message << "fixture requests" << upstream.size();
    QVERIFY(result && answer.chunks.isEmpty());
    QCOMPARE(*string(*result,"kind"),QString("answer"));
    QVERIFY(string(*result,"text")->contains(QString::fromLatin1(reference)));
    if (!online) {
        QCOMPARE(splitWrites,1);
        QCOMPARE(upstream.size(),2);
        QVERIFY(!field(upstream.back(),"tools"));
        const auto &history = *field(upstream.back(),"messages")->array();
        QCOMPARE(history.size(),size_t(3));
        const auto &echo = field(history.at(1),"tool_calls")->array()->front();
        QCOMPARE(*string(echo,"id"),callId);
        QCOMPARE(*string(history.back(),"tool_call_id"),callId);
        QVERIFY(string(history.back(),"content")->contains(QString::fromLatin1(reference)));
        error(object(continuation),ErrorCode::Denied,*client.context);
        qInfo() << "F03 matching synthetic continuation, Chinese bytes across reads and no outbound request on mismatch";

        const auto raw = [&](const QString &connection,const JsonValue &body) {
            return object({{"connection",str(connection)},{"revision",str("r1")},{"body",body}});
        };
        const auto rawHistory = JsonValue(JsonValue::Array{object({{"role",str("user")},{"content",str("hello")}})});
        const auto wireTools = *field(upstream.front(),"tools");
        const auto textBody = object({{"model",str("fixture-model")},{"stream",JsonValue(true)},
                                      {"messages",rawHistory},{"tools",wireTools}});
        error(raw("rawText",textBody),ErrorCode::Denied,*client.context,"rawText","request");
        error(raw("rawPlan",textBody),ErrorCode::Denied,*client.context,"rawText","request");
        error(raw("rawText",textBody),ErrorCode::Denied,*client.context,"rawPlan","request");
        auto rawInjected = object({{"model",str("fixture-model")},{"messages",messages},{"tools",tools},
            {"previous",object({{"callId",str(callId)},{"resourceId",str("quarter")},{"content",str("private")}})}});
        error(raw("rawPlan",rawInjected),ErrorCode::Denied,*client.context,"rawPlan","request");
        auto duplicateTools = step("duplicateTools");
        duplicateTools["tools"] = JsonValue(JsonValue::Array{tools.array()->front(),tools.array()->front()});
        error(object(duplicateTools),ErrorCode::Invalid,*client.context);
        QCOMPARE(upstream.size(),2);

        auto missing = planCall();
        missing.chop(int(sizeof("data: [DONE]\r\n\r\n")-1));
        auto parallel = planCall("readSnapshot",1);
        auto secondMetadata = planCall();
        secondMetadata.replace("{\"index\":0,\"function\":{\"arguments\":\"er", "{\"index\":0,\"id\":\"call-fixture\",\"function\":{\"arguments\":\"er");
        const QList<QPair<QString,QByteArray>> invalid{
            {"missingTerminal",missing},{"parallel",parallel},{"duplicateCallId",secondMetadata},
            {"nameCollision",planCall("ReadSnapshot")},{"malformed",planCall("readSnapshot",0,"er")},
            {"wrongResource",planCall("readSnapshot",0,"er2\\\"}")},
            {"mixed",planChunk("{\"content\":\"prose\"}")+planCall()},
            {"trailing",planCall()+planChunk("{}")},
            {"wrongFinish",QByteArray(planCall()).replace("\"finish_reason\":\"tool_calls\"","\"finish_reason\":\"stop\"")}};
        for (const auto &fixture : invalid) {
            response = fixture.second;
            error(object(step(fixture.first)),ErrorCode::Protocol,*client.context);
            qInfo() << "F03 rejected" << fixture.first;
        }

        response = planCall();
        error(object({{"turnId",str("textTurn")},{"messages",messages}}),ErrorCode::Protocol,*client.context,"chat","generate");
        response = planText(prose);
        Outcome text;
        check(*client.context,"chat","generate",object({{"turnId",str("textTurn")},{"messages",messages}}),text);
        QVERIFY(text.value && std::holds_alternative<JsonValue>(*text.value));
        QCOMPARE(text.chunks.join(""),QString::fromUtf8(prose));
        Outcome textPlan;
        check(*client.context,"plan","step",object(step("prose")),textPlan);
        QVERIFY(textPlan.value && std::holds_alternative<JsonValue>(*textPlan.value) && textPlan.chunks.isEmpty());
        QCOMPARE(*string(std::get<JsonValue>(*textPlan.value),"kind"),QString("answer"));
        QCOMPARE(*string(std::get<JsonValue>(*textPlan.value),"text"),QString::fromUtf8(prose));
        qInfo() << "F03 tool-looking prose is text; dispatch=0 (no dispatch binding)";

        response.clear();
        Outcome cancelled;
        auto handle = request(*client.context,"plan","step",object(step("cancelled")),cancelled);
        QVERIFY(std::holds_alternative<Request>(handle));
        QTRY_COMPARE(open,1);
        std::get<Request>(handle).cancel();
        QTRY_COMPARE(open,0);
        QCOMPARE(cancelled.terminals,1);
        QVERIFY(cancelled.value && std::holds_alternative<Error>(*cancelled.value));
        QCOMPARE(std::get<Error>(*cancelled.value).code,ErrorCode::Cancelled);
        QVERIFY(cancelled.chunks.isEmpty());
    } else {
        QCOMPARE(upstream.size(),0);
        qInfo() << "F03 live DeepSeek proposal and synthetic continuation verified";
    }
    QVERIFY(ok(bus.stop()));
    supervisor.stop("model");
    supervisor.stop("text");
    QTRY_VERIFY_WITH_TIMEOUT(!supervisor.contains("system.bus") && !supervisor.contains("gateway") &&
                             !supervisor.contains("model") && !supervisor.contains("text"),15000);
}
