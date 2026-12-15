#include "plugins/ui/desktop/surface_host.h"
#include "sdk/context_runtime.h"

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
