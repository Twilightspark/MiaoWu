void ModelTest::responsesTransport()
{
    replayProtocol(false);
}

void ModelTest::messagesTransport()
{
    replayProtocol(true);
}

void ModelTest::replayProtocol(bool messages)
{
    const auto str = [](const QString &value) { return JsonValue(value); };
    const auto num = [](int value) { return JsonValue::fromInteger(value); };
    const auto visible = QString::fromUtf8(u8"小橘。");
    const auto question = QString::fromUtf8(u8"我家的猫叫小橘。请只回复名字。");
    const auto followup = QString::fromUtf8(u8"刚才那只猫叫什么？");
    enum Mode { Normal, MissingTerminal, Incomplete, StreamError, WrongIndex, WrongSnapshot,
                AfterCompleted, BrokenHttp, Hold, Refusal, Failed, Gap, Unauthorized, NoStopReason, NonTextBlock,
                FinalOnly, FinalBackfill, FinalPrefixMismatch, DuplicateTerminal, DuplicateStart, TerminalUsage };
    const QString protocol = messages ? "messages" : "responses";
    Mode mode = Normal;
    QList<JsonValue> histories;
    int closed = 0;
    QTcpServer server;
    QVERIFY(server.listen(QHostAddress::LocalHost));

    const auto replayMessages = [&] {
        QByteArray bytes;
        const auto event = [&](const QString &type,QJsonObject fields = {}) {
            fields.insert("type",type);
            bytes += "event: "+type.toUtf8()+"\r\ndata: "+
                QJsonDocument(fields).toJson(QJsonDocument::Compact)+"\r\n\r\n";
        };
        const auto start = [&](int index,const QString &text) {
            event("content_block_start",{{"index",index},{"content_block",QJsonObject{{"type","text"},{"text",text}}}});
        };
        const auto delta = [&](int index,const QString &text) {
            event("content_block_delta",{{"index",index},{"delta",QJsonObject{
                {"type",mode == WrongSnapshot ? "input_json_delta" : "text_delta"},{"text",text}}}});
        };
        const auto stop = [&](int index) { event("content_block_stop",{{"index",index}}); };
        const auto end = [&](const QString &reason) {
            event("message_delta",{{"delta",QJsonObject{{"stop_reason",reason},{"stop_sequence",QJsonValue::Null}}},
                                   {"usage",QJsonObject{{"output_tokens",9}}}});
        };

        event("ping");
        const QJsonObject startFields{{"message",QJsonObject{{"type","message"},{"id","07700000000000000000000000000abc"},
            {"role","assistant"},{"stop_reason",QJsonValue::Null},{"content",QJsonArray{}},
            {"usage",QJsonObject{{"input_tokens",12}}}}}};
        event("message_start",startFields);
        if (mode == DuplicateStart) {
            event("message_start",startFields);
            return bytes;
        }
        if (mode == NonTextBlock) {
            event("content_block_start",{{"index",0},{"content_block",QJsonObject{{"type","tool_use"},{"id","tool_fixture"}}}});
            return bytes;
        }
        start(0,{});
        delta(mode == WrongIndex ? 7 : 0,visible.left(1));
        if (mode == StreamError) {
            event("error",{{"error",QJsonObject{{"type","overloaded_error"},{"message","private-upstream-error"}}}});
            return bytes;
        }
        if (mode == Gap) {
            event("message_stop");
            return bytes;
        }
        event("ping");
        stop(0);
        if (mode == Hold)
            return bytes;
        start(1,visible.mid(1,1));
        delta(1,visible.mid(2));
        stop(1);
        event("message_delta",{{"delta",QJsonObject{{"stop_reason",QJsonValue::Null}}},
                               {"usage",QJsonObject{{"output_tokens",8}}}});
        if (mode != NoStopReason)
            end(mode == Incomplete ? "max_tokens" : mode == Refusal ? "refusal" : mode == Failed ? "tool_use" : "end_turn");
        if (mode == TerminalUsage)
            event("message_delta",{{"delta",QJsonObject{{"stop_reason",QJsonValue::Null}}},
                                   {"usage",QJsonObject{{"output_tokens",10}}}});
        event("ping");
        if (mode != MissingTerminal)
            event("message_stop");
        if (mode == DuplicateTerminal)
            event("message_stop");
        if (mode == AfterCompleted)
            event("error",{{"error",QJsonObject{{"type","overloaded_error"},{"message","private late error"}}}});
        return bytes;
    };
    const auto replayResponses = [&] {
        QByteArray bytes;
        int sequence = 0;
        const auto event = [&](const QString &type, QJsonObject fields) {
            fields.insert("type",type);
            fields.insert("sequence_number",sequence++);
            bytes += "event: "+type.toUtf8()+"\r\ndata: "+
                QJsonDocument(fields).toJson(QJsonDocument::Compact)+"\r\n\r\n";
        };
        const auto response = [&](const QString &status,const QJsonArray &output) {
            return QJsonObject{{"id","resp_fixture"},{"status",status},{"output",output}};
        };
        const auto part = [](const QString &text) {
            return QJsonObject{{"type","output_text"},{"text",text}};
        };
        const auto item = [](const QString &id,const QString &status,const QJsonArray &parts) {
            return QJsonObject{{"id",id},{"type","message"},{"role","assistant"},{"status",status},{"content",parts}};
        };
        const auto coordinates = [](const QString &id,int output,int part) {
            return QJsonObject{{"item_id",id},{"output_index",output},{"content_index",part}};
        };
        const auto partEvent = [&](const QString &type,const QString &id,int output,int index,const QString &text) {
            auto fields = coordinates(id,output,index);
            fields.insert(type.startsWith("response.content_part") ? "part" :
                          type.endsWith(".delta") ? "delta" : "text",
                          type.startsWith("response.content_part") ? QJsonValue(part(text)) : QJsonValue(text));
            event(type,fields);
        };
        const auto open = [&](const QString &id,int output) {
            event("response.output_item.added",{{"output_index",output},{"item",item(id,"in_progress",{})}});
        };
        const auto finish = [&](const QString &id,int output,int index,const QString &text) {
            partEvent("response.output_text.done",id,output,index,text);
            partEvent("response.content_part.done",id,output,index,text);
        };

        event("response.created",{{"response",response("in_progress",{})}});
        if (mode == Gap)
            ++sequence;
        event("response.in_progress",{{"response",response("in_progress",{})}});
        if (mode == FinalOnly) {
            event("response.completed",{{"response",response("completed",{item("msg_only","completed",{part(visible)})})}});
            return bytes;
        }
        const QJsonObject reasoning{{"id","rs_private"},{"type","reasoning"}};
        event("response.output_item.added",{{"output_index",0},{"item",reasoning}});
        event("response.reasoning_summary_text.delta",{{"output_index",0},{"item_id","rs_private"},
                                                        {"delta","reasoning-do-not-forward"}});
        event("response.output_item.done",{{"output_index",0},{"item",reasoning}});
        open("msg_a",1);
        partEvent("response.content_part.added","msg_a",1,0,{});
        partEvent("response.output_text.delta","msg_a",1,mode == WrongIndex ? 7 : 0,visible.left(1));
        if (mode == FinalBackfill || mode == FinalPrefixMismatch) {
            const auto text = mode == FinalPrefixMismatch ? QStringLiteral("unexpected") : visible;
            event("response.completed",{{"response",response("completed",{reasoning,item("msg_a","completed",{part(text)})})}});
            return bytes;
        }
        if (mode == Hold)
            return bytes;
        if (mode == StreamError || mode == Failed || mode == Incomplete) {
            event(mode == StreamError ? "error" : mode == Failed ? "response.failed" : "response.incomplete",
                  {{"response",response(mode == Failed ? "failed" : "incomplete",{})},{"message","private-upstream-error"}});
            return bytes;
        }
        if (mode == Refusal) {
            event("response.refusal.delta",{{"output_index",1},{"item_id","msg_a"},{"content_index",0},{"delta","private refusal"}});
            return bytes;
        }
        open("msg_b",2);
        partEvent("response.content_part.added","msg_b",2,0,{});
        partEvent("response.output_text.delta","msg_b",2,0,visible.mid(2));
        partEvent("response.content_part.added","msg_a",1,1,{});
        partEvent("response.output_text.delta","msg_a",1,1,visible.mid(1,1));
        finish("msg_a",1,0,visible.left(1));
        finish("msg_a",1,1,visible.mid(1,1));
        const auto first = item("msg_a","completed",{part(visible.left(1)),part(visible.mid(1,1))});
        event("response.output_item.done",{{"output_index",1},{"item",first}});
        finish("msg_b",2,0,visible.mid(2));
        const auto second = item("msg_b","completed",{part(visible.mid(2))});
        event("response.output_item.done",{{"output_index",2},{"item",second}});
        if (mode != MissingTerminal) {
            const auto finalItem = mode == WrongSnapshot ? item("msg_b","completed",{part("wrong")}) : second;
            event("response.completed",{{"response",response("completed",{reasoning,first,finalItem})}});
            if (mode == DuplicateTerminal)
                event("response.completed",{{"response",response("completed",{reasoning,first,finalItem})}});
        }
        if (mode == AfterCompleted)
            partEvent("response.output_text.delta","msg_b",2,0,"late");
        return bytes;
    };
    connect(&server,&QTcpServer::newConnection,this,[&] {
        auto *socket = server.nextPendingConnection();
        auto raw = std::make_shared<QByteArray>();
        connect(socket,&QTcpSocket::disconnected,socket,[&,socket] { ++closed; socket->deleteLater(); });
        connect(socket,&QTcpSocket::readyRead,socket,[&,socket,raw] {
            *raw += socket->readAll();
            const auto end = raw->indexOf("\r\n\r\n");
            if (end < 0)
                return;
            const auto header = raw->left(end).toLower();
            int length = -1;
            for (const auto &line : header.split('\n'))
                if (line.startsWith("content-length:"))
                    length = line.mid(15).trimmed().toInt();
            if (length < 0 || raw->size() < end+4+length)
                return;
            socket->disconnect(SIGNAL(readyRead()),socket,nullptr);
            const auto parsed = JsonValue::parse(raw->mid(end+4,length));
            const auto *body = std::get_if<JsonValue>(&parsed);
            QVERIFY(header.startsWith("post /v1/"+protocol.toLatin1()+" "));
            QVERIFY(body && exact(*body,messages ? 4 : 5));
            const auto *store = field(*body,"store");
            if (messages) {
                QVERIFY(!store && !header.contains("\nauthorization:") &&
                        header.contains("\nx-api-key: c04a-fixture\r\n") &&
                        header.contains("\nanthropic-version: 2023-06-01\r\n") &&
                        header.contains("\naccept: text/event-stream\r\n"));
            } else {
                QVERIFY(store && store->boolean() && !*store->boolean() &&
                        header.contains("authorization: bearer c04a-fixture"));
            }
            const auto *cap = field(*body,messages ? "max_tokens" : "max_output_tokens");
            const auto *input = field(*body,messages ? "messages" : "input");
            QVERIFY(cap && cap->boundedInteger(32,32) && input && input->array());
            histories << *input;

            if (mode == Unauthorized) {
                const QByteArray payload = "private-upstream-credential-error";
                socket->write("HTTP/1.1 401 Unauthorized\r\nConnection: close\r\nContent-Length: "+
                              QByteArray::number(payload.size())+"\r\n\r\n"+payload);
                socket->disconnectFromHost();
                return;
            }
            const auto payload = messages ? replayMessages() : replayResponses();
            QByteArray response = "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n";
            if (mode == BrokenHttp)
                response += "Content-Length: "+QByteArray::number(payload.size()+100)+"\r\n";
            response += "\r\n"+payload;
            const auto split = response.indexOf(visible.left(1).toUtf8())+1;
            socket->write(response.left(split));
            const bool hold = mode == Hold;
            QTimer::singleShot(35,socket,[socket,response,split,hold] {
                socket->write(response.mid(split));
                if (!hold)
                    socket->disconnectFromHost();
            });
        });
    });

    QTemporaryDir temporary(QDir::current().filePath(protocol+"-XXXXXX"));
    QVERIFY(temporary.isValid());
    const auto config = [&](const QString &option,const JsonValue &value) -> QStringList {
        QFile file(temporary.filePath(option+".json"));
        const auto data = std::get<QByteArray>(value.toJson());
        if (!file.open(QIODevice::WriteOnly) || file.write(data) != data.size())
            return {};
        const auto sha = QCryptographicHash::hash(data,QCryptographicHash::Sha256).toHex();
        return {"--"+option+"="+file.fileName(),"--"+option+"-sha256="+QString::fromLatin1(sha)};
    };
    const auto gateway = config("profiles",object({{"approved",object({
        {"endpoint",str(QStringLiteral("http://127.0.0.1:%1/v1/%2").arg(server.serverPort()).arg(protocol))},
        {"caller",str("model")},{"scope",str("wsA")},{"revision",str("r1")},{"protocol",str(protocol)},
        {"model",str("fixture-model")},{"credentialEnv",str("")},{"fixture",JsonValue(true)},
        {"openCodeGo",JsonValue(false)},{"maxOutput",num(32)},{"timeoutMs",num(8000)},{"idleMs",num(4000)}})}}));
    const auto adapter = config("config",object({{"connection",str("approved")},{"model",str("fixture-model")},{"revision",str("r1")}}));
    QCOMPARE(gateway.size(),2);
    QCOMPARE(adapter.size(),2);

    SteadyClock clock;
    Supervisor supervisor(clock,qEnvironmentVariable("MW_TEST_GUARD"));
    BusController bus(supervisor,clock);
    BusController::Plan plan;
    plan["client"].scope="wsA";
    plan["client"].bindings.insert("chat",Binding{"model.chat@1","model",{},std::nullopt,true});
    plan["model"].scope="wsA";
    plan["model"].provide={"model.chat@1"};
    plan["model"].bindings.insert("transport",Binding{"model.sse@1","gateway",{},std::nullopt,true});
    plan["gateway"].scope="wsA";
    plan["gateway"].provide={"model.sse@1"};
    plan["client"].bindings.insert("agent",Binding{"agent.run@1","agent",{},std::nullopt,true});
    plan["client"].bindings.insert("read",Binding{"session.read@1","store",{},std::nullopt,false});
    plan["agent"].scope="wsA";
    plan["agent"].provide={"agent.run@1"};
    plan["agent"].bindings.insert("model",Binding{"model.chat@1","model",{},std::nullopt,true});
    plan["agent"].bindings.insert("read",Binding{"session.read@1","store",{},std::nullopt,false});
    plan["agent"].bindings.insert("write",Binding{"session.write@1","store",{},std::nullopt,false});
    plan["store"].scope="wsA";
    plan["store"].provide={"session.read@1","session.write@1"};
    const auto root = temporary.filePath("sessions");
    QVERIFY(QDir().mkpath(root));
    bus.setDemandProgram("agent",executable("mw_agent_default"),{"--workspace=wsA"},{"stream"});
    bus.setDemandProgram("store",executable("mw_storage_session"),{"--storage-root="+root},{});
    bus.setDemandProgram("gateway",executable("mw_sse_gateway"),gateway,{"stream"});
    Caller caller;
    PluginHost host(caller,{{},{"chat","agent","read"},{},{}},[](const JsonValue &) { return true; },[](int) {});
    connect(&bus,&BusController::connectionPrepared,this,[&](const QString &instance,const JsonValue &control) {
        if (instance == "client") QVERIFY(ok(host.acceptControl(control)));
        if (instance == "model") QVERIFY(ok(supervisor.send("model",control)));
    });
    bool modelOnline = false;
    connect(&bus,&BusController::online,this,[&](const QString &instance) {
        if (instance == "model") modelOnline = true;
    });
    QVERIFY(ok(bus.start(qEnvironmentVariable("MW_TEST_BUS"),protocol+"Test",1,{"stream"},plan,1)));
    QTRY_VERIFY_WITH_TIMEOUT(bus.active(),15000);
    const auto binary = messages ? "mw_model_anthropic_messages" : "mw_model_openai_responses";
    QVERIFY(ok(supervisor.start("model",Supervisor::Role::Plugin,executable(binary),adapter)));
    QVERIFY(ok(bus.admit("model","model",{"stream"})));
    QVERIFY(ok(bus.admit("client","client",{"stream"})));
    QTRY_VERIFY_WITH_TIMEOUT(modelOnline && host.state()==PluginHost::State::Online,15000);

    const auto message = [&](const QString &role,const QString &text) {
        return object({{"role",str(role)},{"text",str(text)}});
    };
    const auto call = [&](Outcome &out,JsonValue::Array input) {
        return caller.context->call("chat","generate",object({{"turnId",str("turn")},{"messages",JsonValue(std::move(input))}}),
            [&out](Result<JsonValue> result) { ++out.terminals; out.value = std::move(result); },9000,{},
            [&out](quint64,const JsonValue &part) { if (const auto *text = string(part,"text")) out.chunks << *text; });
    };

    const auto sendTurn = [&](Outcome &out,int round,const QString &text) {
        return caller.context->call("agent","send",object({{"sessionId",str("main")},{"turnId",str("turn"+QString::number(round))},
                                                          {"text",str(text)}}),
            [&out](Result<JsonValue> result) { ++out.terminals; out.value = std::move(result); },12000,{},
            [&out](quint64,const JsonValue &part) { if (const auto *chunk = string(part,"text")) out.chunks << *chunk; });
    };
    for (int round=1; round<=2; ++round) {
        if (round == 2)
            mode = messages ? TerminalUsage : FinalOnly;
        Outcome out;
        QElapsedTimer timer;
        timer.start();
        auto request = sendTurn(out,round,round == 1 ? question : followup);
        QVERIFY(std::holds_alternative<Request>(request));
        QTRY_VERIFY(out.value.has_value());
        QVERIFY(std::holds_alternative<JsonValue>(*out.value));
        QCOMPARE(out.terminals,1);
        QCOMPARE(out.chunks.join(""),visible);
        qInfo() << (messages ? "C04d Messages fixture round" : "C04c Responses fixture round") << round << "ms" << timer.elapsed();
    }
    QCOMPARE(histories.size(),2);
    const auto &history = *histories.back().array();
    QCOMPARE(history.size(),size_t(3));
    QCOMPARE(*string(history.at(0),"content"),question);
    QCOMPARE(*string(history.at(1),"content"),visible);
    QCOMPARE(*string(history.at(2),"content"),followup);

    mode = Incomplete;
    Outcome incomplete;
    auto interrupted = sendTurn(incomplete,3,question);
    QVERIFY(std::holds_alternative<Request>(interrupted));
    QTRY_VERIFY(incomplete.value.has_value());
    QVERIFY(std::holds_alternative<Error>(*incomplete.value));
    QCOMPARE(std::get<Error>(*incomplete.value).code,ErrorCode::Protocol);
    {
        mode = messages ? AfterCompleted : DuplicateTerminal;
        Outcome duplicate;
        auto duplicated = sendTurn(duplicate,4,question);
        QVERIFY(std::holds_alternative<Request>(duplicated));
        QTRY_VERIFY(duplicate.value.has_value());
        QVERIFY(std::holds_alternative<Error>(*duplicate.value));
        QCOMPARE(std::get<Error>(*duplicate.value).code,ErrorCode::Protocol);
        QCOMPARE(duplicate.terminals,1);
    }
    QFile journal(root+"/v1/wsA/main.jsonl");
    QVERIFY(journal.open(QIODevice::ReadOnly));
    QStringList answers;
    QStringList kinds;
    while (!journal.atEnd()) {
        const auto parsed = JsonValue::parse(journal.readLine());
        const auto *entry = std::get_if<JsonValue>(&parsed);
        QVERIFY(entry);
        const auto *kind = string(*entry,"kind");
        QVERIFY(kind);
        kinds << *kind;
        if (*kind == "assistant") {
            const auto *text = string(*entry,"text");
            QVERIFY(text);
            answers << *text;
        }
    }
    const QStringList expectedKinds{"user","assistant","user","assistant","user","failed","user","failed"};
    QCOMPARE(kinds,expectedKinds);
    QCOMPARE(answers,(QStringList{visible,visible}));
    journal.close();

    QList<Mode> negatives{MissingTerminal,Incomplete,StreamError,WrongIndex,WrongSnapshot,AfterCompleted,
                          BrokenHttp,Refusal,Failed,Gap,Unauthorized};
    if (messages)
        negatives << NoStopReason << NonTextBlock << DuplicateStart << DuplicateTerminal;
    else {
        for (const auto valid : {FinalOnly,FinalBackfill}) {
            mode = valid;
            Outcome out;
            auto request = call(out,{message("user",question)});
            QVERIFY(std::holds_alternative<Request>(request));
            QTRY_VERIFY(out.value.has_value());
            QVERIFY(std::holds_alternative<JsonValue>(*out.value));
            QCOMPARE(out.chunks.join(""),visible);
            QCOMPARE(out.terminals,1);
        }
        negatives << FinalPrefixMismatch << DuplicateTerminal;
    }
    for (const auto invalid : negatives) {
        mode = invalid;
        Outcome out;
        auto request = call(out,{message("user",question)});
        QVERIFY(std::holds_alternative<Request>(request));
        QTRY_VERIFY(out.value.has_value());
        const auto *error = std::get_if<Error>(&*out.value);
        QVERIFY2(error,qPrintable(QString("Expected failure for replay %1").arg(mode)));
        const auto code = invalid == BrokenHttp ? ErrorCode::Unavailable :
                          invalid == Unauthorized ? ErrorCode::Denied : ErrorCode::Protocol;
        QCOMPARE(error->code,code);
        QVERIFY(!error->message.contains("private"));
        QCOMPARE(out.terminals,1);
    }
    mode = Hold;
    Outcome out;
    auto request = call(out,{message("user",question)});
    QVERIFY(std::holds_alternative<Request>(request));
    QTRY_COMPARE(out.chunks.join(""),visible.left(1));
    QVERIFY(!out.value.has_value());
    std::get<Request>(request).cancel();
    QTRY_COMPARE(closed,histories.size());
    QTRY_COMPARE(out.terminals,1);
    QCOMPARE(std::get<Error>(*out.value).code,ErrorCode::Cancelled);
    QVERIFY(ok(bus.stop()));
    supervisor.stop("model");
    QTRY_VERIFY_WITH_TIMEOUT(!supervisor.contains("model") && !supervisor.contains("system.bus"),15000);
    qInfo() << (messages ? "C04d authentication, indexed text blocks, ping, terminal, unique journal and cancel verified" :
                           "C04c ordered interleaving, terminal snapshot, unique journal, negative replays and cancel verified");
}
