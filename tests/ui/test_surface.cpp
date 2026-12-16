#include "plugins/ui/desktop/surface_host.h"
#include "sdk/context_runtime.h"
#include "kernel/bus_controller.h"

#include <QCryptographicHash>
#include <QFile>
#include <QSaveFile>
#include <QTemporaryDir>

#include <QLabel>
#include <QLineEdit>
#include <QPushButton>
#include <QtTest>

using namespace mw::ui;
using namespace mw::core;
namespace {
JsonValue json(const QByteArray &bytes) { return std::get<JsonValue>(JsonValue::parse(bytes)); }
JsonValue params(const QString &id,JsonValue tree)
{
    return JsonValue(JsonValue::Object{{"viewId",JsonValue(id)},{"tree",std::move(tree)}});
}
JsonValue unmount(const QString &id)
{
    return JsonValue(JsonValue::Object{{"viewId",JsonValue(id)}});
}
bool isError(const Result<JsonValue> &result,ErrorCode code)
{
    const auto *error = std::get_if<Error>(&result);
    return error && error->code == code;
}
bool ok(const Result<void> &result) { return std::holds_alternative<std::monostate>(result); }

QByteArray read(const QString &path)
{
    QFile file(path);
    return file.open(QIODevice::ReadOnly) ? file.readAll() : QByteArray{};
}

bool save(const QString &path,const QByteArray &bytes)
{
    QSaveFile file(path);
    return file.open(QIODevice::WriteOnly) && file.write(bytes) == bytes.size() && file.commit();
}

QString program(const QString &base)
{
#ifdef Q_OS_WIN
    return QCoreApplication::applicationDirPath()+"/"+base+".exe";
#else
    return QCoreApplication::applicationDirPath()+"/"+base;
#endif
}

const auto tree = [] {
    return json(R"({"type":"column@1","id":"root","children":[
        {"type":"label@1","id":"answer","text":"<b>喵悟</b>"},
        {"type":"input@1","id":"message","text":"初始草稿"},
        {"type":"button@1","id":"send","text":"发送 & 确认","action":"send"}]})");
};
}

class SurfaceTest : public QObject {
    Q_OBJECT
private slots:
    void rejectsInvalidTrees()
    {
        SurfaceHost host;
        auto mount = [&](const JsonValue &node) { return host.invoke("ws","page","mount",params("view",node)); };
        QVERIFY(isError(mount(json(R"({"type":"script@1","id":"root","text":"no"})")),ErrorCode::Unsupported));
        QVERIFY(isError(mount(json(R"({"type":"label@1","id":"root","text":"no","style":"red"})")),ErrorCode::Invalid));
        QVERIFY(isError(mount(json(R"({"type":"column@1","id":"root","children":[{"type":"label@1","id":"root","text":"no"}]})")),ErrorCode::Invalid));
        QVERIFY(isError(mount(json(R"({"type":"button@1","id":"btn","text":"x"})")),ErrorCode::Invalid));
        auto column = [](const QString &id,JsonValue::Array children) {
            return JsonValue(JsonValue::Object{{"type",JsonValue(QStringLiteral("column@1"))},{"id",JsonValue(id)},
                {"children",JsonValue(std::move(children))}});
        };
        auto nested = tree();
        for (int i=0;i<10;++i)
            nested = column(QStringLiteral("branch")+QString::number(i),{nested});
        QVERIFY(std::holds_alternative<Node>(parseTree(nested)));
        QVERIFY(isError(mount(column("tooDeep",{nested})),ErrorCode::Invalid));
        JsonValue::Array leaves;
        for (int i=0;i<255;++i)
            leaves.push_back(column(QStringLiteral("leaf")+QString::number(i),{}));
        QVERIFY(std::holds_alternative<Node>(parseTree(column("root",leaves))));
        leaves.push_back(column("extra",{}));
        QVERIFY(isError(mount(column("root",leaves)),ErrorCode::Invalid));
        QCOMPARE(host.findChildren<QWidget *>().size(),0);
        QVERIFY(std::holds_alternative<JsonValue>(mount(tree())));
    }

    void ownershipAndAtomicPatch()
    {
        SurfaceHost host;
        auto initial = host.invoke("ws","page","mount",params("view",tree()));
        QVERIFY(std::holds_alternative<JsonValue>(initial));
        auto *label = host.findChild<QLabel *>("answer");
        QVERIFY(label);
        QCOMPARE(label->text(),QString::fromUtf8(u8"<b>喵悟</b>"));
        QCOMPARE(label->textFormat(),Qt::PlainText);
        const auto patch = json(R"({"viewId":"view","base":"1","changes":[{"id":"answer","text":"changed"}]})");
        QVERIFY(isError(host.invoke("ws","other","patch",patch),ErrorCode::Denied));
        QVERIFY(isError(host.invoke("other","page","patch",patch),ErrorCode::Conflict));
        QVERIFY(isError(host.invoke("ws","other","unmount",unmount("view")),ErrorCode::Denied));
        const auto bad = json(R"({"viewId":"view","base":"1","changes":[{"id":"answer","text":"changed"},{"id":"message","text":"invalid"}]})");
        QVERIFY(isError(host.invoke("ws","page","patch",bad),ErrorCode::Invalid));
        QCOMPARE(label->text(),QString::fromUtf8(u8"<b>喵悟</b>"));
        const auto valid = host.invoke("ws","page","patch",patch);
        QVERIFY(std::holds_alternative<JsonValue>(valid));
        QCOMPARE(*field(std::get<JsonValue>(valid),"revision")->string(),QString("2"));
        QCOMPARE(label->text(),QString("changed"));
        QVERIFY(isError(host.invoke("ws","page","patch",patch),ErrorCode::Conflict));
    }

    void panelNegotiation()
    {
        SurfaceHost base;
        SurfaceHost extended({},SurfaceComponents::Panels);
        const auto advertisesPanel = [](SurfaceHost &host) {
            const auto advertised = host.invoke("ws","page","capabilities",json("{}"));
            for (const auto &item : *field(std::get<JsonValue>(advertised),"components")->array())
                if (*item.string() == "panel@1")
                    return true;
            return false;
        };
        QVERIFY(!advertisesPanel(base));
        QVERIFY(advertisesPanel(extended));
        const auto panel = json(R"({"type":"panel@1","id":"root","children":[
            {"type":"label@1","id":"answer","text":"<b>plain</b>"}]})");
        const auto unsafe = json(R"({"type":"panel@1","id":"root","children":[],"style":"background:red"})");
        const auto unknown = json(R"({"type":"panel@2","id":"root","children":[]})");
        QVERIFY(isError(base.invoke("ws","page","mount",params("view",panel)),ErrorCode::Unsupported));
        QVERIFY(isError(extended.invoke("ws","page","mount",params("view",unsafe)),ErrorCode::Invalid));
        QVERIFY(isError(extended.invoke("ws","page","mount",params("view",unknown)),ErrorCode::Unsupported));
        QVERIFY(extended.findChildren<QWidget *>().isEmpty());
        QVERIFY(std::holds_alternative<JsonValue>(extended.invoke("ws","page","mount",params("view",panel))));
        auto *frame = extended.findChild<QFrame *>("root");
        auto *answer = extended.findChild<QLabel *>("answer");
        QVERIFY(frame && answer && frame->isAncestorOf(answer));
        QCOMPARE(answer->textFormat(),Qt::PlainText);
        QVERIFY(std::holds_alternative<JsonValue>(base.invoke("ws","page","mount",params("view",tree()))));
        QVERIFY(std::holds_alternative<JsonValue>(extended.invoke("other","page","mount",params("legacy",tree()))));
        qInfo("B09 compatible panel, base tree, strict fields and unknown version");
    }

    void hostProcessRebuild()
    {
        using namespace mw::kernel;
        const QStringList binaries{program("mw_system_bus"),program("mw_desktop"),program("mw_demo_page"),
                                   program("mw_demo_echo"),QCoreApplication::applicationFilePath()};
        for (const auto &path : binaries) {
            QFile file(path);
            QVERIFY2(file.open(QIODevice::ReadOnly),qPrintable(path));
            QCryptographicHash digest(QCryptographicHash::Sha256);
            QVERIFY(digest.addData(&file));
            qInfo().noquote() << "B09_SHA256" << digest.result().toHex() << QFileInfo(path).fileName();
        }
        QTemporaryDir scratch(QDir::current().filePath("host-rebuild-XXXXXX"));
        QVERIFY(scratch.isValid());
        const auto evidence = [&](const QString &name) { return scratch.filePath("ws."+name); };
        const auto first = QString::fromUtf8(u8"<b>原样应答</b>").toUtf8();
        const auto unsent = QString::fromUtf8(u8"仅保存草稿").toUtf8();
        const auto next = QString::fromUtf8(u8"继续应答").toUtf8();
        SteadyClock clock;
        Supervisor supervisor(clock,qEnvironmentVariable("MW_TEST_GUARD"));
        BusController bus(supervisor,clock);
        QSignalSpy revoked(&bus,&BusController::revoked);
        QSignalSpy failed(&bus,&BusController::failed);
        bool pageExited = false;
        connect(&supervisor,&Supervisor::stopped,this,[&](const QString &slot) {
            pageExited |= slot == "page";
        });
        connect(&bus,&BusController::connectionPrepared,this,[&](const QString &instance,const JsonValue &msg) {
            if (instance.startsWith("host"))
                QVERIFY(ok(supervisor.send("desktop",msg)));
        });
        BusController::Plan plan;
        for (const auto *slot : {"desktop","page","echo"})
            plan[slot].scope = "ws";
        plan["desktop"].provide.insert("ui.surface@1");
        plan["desktop"].bindings.insert("page",{"ui.view.demo@1","page",{},{},false});
        plan["desktop"].subscribe.insert("system.offline");
        plan["page"].provide.insert("ui.view.demo@1");
        plan["page"].bindings.insert("surface",{"ui.surface@1","desktop",{},{},true});
        plan["page"].bindings.insert("echo",{"demo.echo@1","echo",{},{},true});
        plan["page"].subscribe.insert("system.offline");
        plan["echo"].provide.insert("demo.echo@1");
        bus.setDemandProgram("page",binaries[2],{"--watch-host"},{"events"});
        bus.setDemandProgram("echo",binaries[3]);
        QVERIFY(ok(bus.start(binaries[0],"component-test",1,{"events"},plan,1)));
        QTRY_VERIFY(bus.active());

        auto start = [&](const QString &id,bool panel,bool restore) {
            QStringList args{"--workspace=ws","--check-dir="+scratch.path()};
            if (panel)
                args.append("--surface-panels");
            if (restore)
                args.append("--restore-page");
            return ok(supervisor.start("desktop",Supervisor::Role::Plugin,binaries[1],args)) &&
                   ok(bus.admit(id,"desktop",{"events"}));
        };
        const auto waitForMount = [&] { return QFile::exists(evidence("snapshot")); };
        const auto removeCommand = [&](const QString &name) {
            const auto path = evidence(name);
            // The desktop may be polling this file while the test removes it on Windows.
            return !QFile::exists(path) || QFile::remove(path);
        };
        QVERIFY(save(evidence("command-open"),"open"));
        QVERIFY(start("hostOne",true,false));
        QTRY_VERIFY_WITH_TIMEOUT(waitForMount(),15000);
        auto snapshot = json(read(evidence("snapshot")));
        const auto initialView = *field(snapshot,"viewId")->string();
        QVERIFY(*field(snapshot,"panel")->boolean());
        QVERIFY(!supervisor.contains("echo"));
        QVERIFY(save(evidence("command-echo1"),"echo:"+first));
        QTRY_COMPARE_WITH_TIMEOUT(read(evidence("reply1")),first,15000);
        QTRY_VERIFY(removeCommand("command-echo1"));
        QVERIFY(save(evidence("command-draft"),"draft:"+unsent));
        QTRY_COMPARE_WITH_TIMEOUT(read(evidence("draft")),unsent,15000);
        QTRY_VERIFY(removeCommand("command-draft"));
        QTRY_VERIFY(removeCommand("command-open"));
        QVERIFY(QFile::remove(evidence("snapshot")));

        supervisor.terminate("desktop");
        QTRY_VERIFY(!supervisor.contains("desktop"));
        QVERIFY(ok(bus.revoke("hostOne")));
        QTRY_COMPARE(revoked.size(),1);
        QVERIFY(supervisor.contains("page") && supervisor.contains("echo"));
        QVERIFY(start("hostTwo",false,true));
        QTRY_VERIFY_WITH_TIMEOUT(waitForMount(),15000);
        snapshot = json(read(evidence("snapshot")));
        const auto fallbackView = *field(snapshot,"viewId")->string();
        QVERIFY(fallbackView != initialView);
        QVERIFY(!*field(snapshot,"panel")->boolean());
        QCOMPARE(field(snapshot,"draft")->string()->toUtf8(),unsent);
        QCOMPARE(field(snapshot,"answer")->string()->toUtf8(),first);
        QVERIFY(save(evidence("command-echo2"),"echo:"+next));
        QTRY_COMPARE_WITH_TIMEOUT(read(evidence("reply2")),next,15000);
        QTRY_VERIFY(removeCommand("command-echo2"));
        QVERIFY(QFile::remove(evidence("snapshot")));

        supervisor.terminate("desktop");
        QTRY_VERIFY(!supervisor.contains("desktop"));
        QVERIFY(ok(bus.revoke("hostTwo")));
        QTRY_COMPARE(revoked.size(),2);
        QVERIFY(start("hostThree",true,true));
        QTRY_VERIFY_WITH_TIMEOUT(waitForMount(),15000);
        snapshot = json(read(evidence("snapshot")));
        const auto finalView = *field(snapshot,"viewId")->string();
        QVERIFY(finalView != fallbackView && finalView != initialView);
        QVERIFY(*field(snapshot,"panel")->boolean());
        QCOMPARE(field(snapshot,"draft")->string()->toUtf8(),next);
        QCOMPARE(field(snapshot,"answer")->string()->toUtf8(),next);
        QVERIFY(!pageExited && supervisor.contains("page"));
        QCOMPARE(failed.size(),0);
        qInfo().noquote() << "B09 panel to base to panel, fresh views, retained page draft and answer;"
                          << "platform=" << QApplication::platformName();
        QSignalSpy stopped(&bus,&BusController::stopped);
        QVERIFY(ok(bus.stop()));
        QTRY_COMPARE(stopped.size(),1);
    }

    void cleanupAndRebuild()
    {
        QStringList actions;
        SurfaceHost host([&](const QString &scope,const QString &caller,const QString &view,
                             const QString &action,JsonValue values) {
            actions.append(scope+"/"+caller+"/"+view+"/"+action+"/"+*field(values,"message")->string());
        });
        host.show();
        const auto mount = [&](QString id) { return host.invoke("ws","page","mount",params(id,tree())); };
        QVERIFY(std::holds_alternative<JsonValue>(mount("view")));
        auto *button = host.findChild<QPushButton *>("send");
        auto *input = host.findChild<QLineEdit *>("message");
        QVERIFY(button && input);
        input->setText(QString::fromUtf8(u8"保留草稿"));
        button->click();
        QCOMPARE(actions,QStringList{QString::fromUtf8(u8"ws/page/view/send/保留草稿")});
        host.offline("other");
        QVERIFY(button->isVisible());

        const auto runtime = std::make_shared<mw::sdk::detail::ContextRuntime>();
        auto context = runtime->root({});
        auto cleanup = context->onDisconnect([&]{host.resetViews();});
        QVERIFY(std::holds_alternative<mw::sdk::Handle>(cleanup));
        runtime->sendRpc = [](const JsonValue &) { return true; };
        runtime->disconnect();
        QVERIFY(!button->isVisible());
        button->click();
        QCOMPARE(actions.size(),1);
        QVERIFY(isError(mount("view"),ErrorCode::Conflict));
        QCoreApplication::sendPostedEvents(nullptr,QEvent::DeferredDelete);
        QVERIFY(!host.findChild<QPushButton *>("send"));
        QVERIFY(std::holds_alternative<JsonValue>(mount("newView")));
        auto *rebuilt = host.findChild<QPushButton *>("send");
        QVERIFY(rebuilt && rebuilt->isVisible());
        host.offline("page");
        QVERIFY(!rebuilt->isVisible());
        QVERIFY(std::holds_alternative<JsonValue>(host.invoke("ws","page","unmount",unmount("newView"))));
    }
};

QTEST_MAIN(SurfaceTest)
#include "test_surface.moc"
