#include "test_catalog.h"

#include "kernel/resolver.h"
#include <QtTest>
#include <QCryptographicHash>
#include <QDir>
#include <QFile>
#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <algorithm>

using namespace mw::kernel;
using mw::core::Error;
using mw::core::ErrorCode;

namespace {
// 冻结的双工作区夹具。正式测试不依赖本地忽略的 docs 目录。
const QByteArray lockBytes = R"json({"format":2,"generation":"1","bus":"1.0.0","scopes":{"root":{"kind":"system","parent":null},"user":{"kind":"user","parent":"root"},"wsA":{"kind":"workspace","parent":"user"},"wsB":{"kind":"workspace","parent":"user"}},"slots":{"desktopA":{"plugin":"ui.desktop","version":"1.0.0","scope":"wsA","priority":0,"share":false,"bindings":{"page":"pageA"}},"pageA":{"plugin":"demo.page","version":"1.0.0","scope":"wsA","priority":0,"share":false,"bindings":{"surface":"desktopA","echo":"echoA"}},"echoA":{"plugin":"demo.echo","version":"1.0.0","scope":"wsA","priority":0,"share":false,"bindings":{}},"desktopB":{"plugin":"ui.desktop","version":"1.0.0","scope":"wsB","priority":0,"share":false,"bindings":{"page":"pageB"}},"pageB":{"plugin":"demo.page","version":"1.0.0","scope":"wsB","priority":0,"share":false,"bindings":{"surface":"desktopB","echo":"echoB"}},"echoB":{"plugin":"demo.echo","version":"1.0.0","scope":"wsB","priority":0,"share":false,"bindings":{}}}})json";
const QByteArray busBytes = R"json({"manifest":2,"plugin":"system.bus","version":"1.0.0","entry":"system.bus.exe","role":"bus","activation":"startup","idleMs":0,"wire":[2],"features":["events","stream"],"provides":[],"needs":{},"publish":[],"subscribe":[]})json";
const QByteArray desktopBytes = R"json({"manifest":2,"plugin":"ui.desktop","version":"1.0.0","entry":"ui.desktop.exe","role":"host","activation":"startup","idleMs":0,"wire":[2],"features":["events","stream"],"provides":["ui.surface@1"],"needs":{"page":{"service":"ui.view.demo@1","required":false,"features":[]}},"publish":[],"subscribe":["system.offline"]})json";
const QByteArray pageBytes = R"json({"manifest":2,"plugin":"demo.page","version":"1.0.0","entry":"demo.page.exe","role":"view","activation":"view","idleMs":0,"wire":[2],"features":["events","stream"],"provides":["ui.view.demo@1"],"needs":{"surface":{"service":"ui.surface@1","required":true,"features":[]},"echo":{"service":"demo.echo@1","required":true,"features":[]}},"publish":[],"subscribe":[]})json";
const QByteArray echoBytes = R"json({"manifest":2,"plugin":"demo.echo","version":"1.0.0","entry":"demo.echo.exe","role":"service","activation":"demand","idleMs":60000,"wire":[2],"features":["events","stream"],"provides":["demo.echo@1"],"needs":{},"publish":[],"subscribe":[]})json";

QJsonObject object(const QByteArray &bytes) { return QJsonDocument::fromJson(bytes).object(); }
QByteArray bytes(const QJsonObject &value) { return QJsonDocument(value).toJson(QJsonDocument::Compact); }

struct Fixture {
    QJsonObject lock = object(lockBytes);
    QList<VerifiedPackage> packages = {
        {"system.bus", "1.0.0", Platform::Windows, busBytes, {}},
        {"ui.desktop", "1.0.0", Platform::Windows, desktopBytes,
             {{"page"}, {"ui.surface@1"}, {}, {"system.offline"}}},
        {"demo.page", "1.0.0", Platform::Windows, pageBytes,
             {{"surface","echo"}, {"ui.view.demo@1"}, {}, {}}},
        {"demo.echo", "1.0.0", Platform::Windows, echoBytes,
             {{}, {"demo.echo@1"}, {}, {}}}
    };
    Policy policy;

    Fixture()
    {
        const QSet<QString> services{"ui.surface@1", "ui.view.demo@1", "demo.echo@1"};
        for (const auto &scope : {"root", "user", "wsA", "wsB"})
            policy.byScope[scope] = {services, services, {}, {"system.offline"}};
        for (const auto &suffix : {QStringLiteral("A"), QStringLiteral("B")}) {
            policy.bySlot["desktop" + suffix] = packages.at(1).ceiling;
            policy.bySlot["page" + suffix] = packages.at(2).ceiling;
            policy.bySlot["echo" + suffix] = packages.at(3).ceiling;
        }
    }

    QJsonObject slot(const QString &name) const
    {
        return lock.value("slots").toObject().value(name).toObject();
    }

    void putSlot(const QString &name, const QJsonObject &value)
    {
        auto collection = lock.value("slots").toObject();
        collection[name] = value;
        lock["slots"] = collection;
    }

    void bind(const QString &name, const QString &alias, const QString &target)
    {
        auto value = slot(name);
        auto bindings = value.value("bindings").toObject();
        if (target.isEmpty())
            bindings.remove(alias);
        else
            bindings[alias] = target;
        value["bindings"] = bindings;
        putSlot(name, value);
    }

    mw::core::Result<Catalog> load() const { return Catalog::load(bytes(lock), packages, Platform::Windows); }

    QMap<QString, ResolvedSlot> resolve() const
    {
        const auto loaded = load();
        return Resolver::resolve(std::get<Catalog>(loaded), policy);
    }
};

Binding binding(const Fixture &fixture, const QString &slot = "pageA", const QString &alias = "echo")
{
    return fixture.resolve().value(slot).bindings.value(alias);
}
} // namespace

void CatalogTest::resolvesTwoWorkspaces()
{
    Fixture fixture;
    const auto loaded = fixture.load();
    const auto *catalog = std::get_if<Catalog>(&loaded);
    QVERIFY(catalog);
    QCOMPARE(catalog->generation(), quint64(1));
    QCOMPARE(catalog->deployment().size(), 6);
    QCOMPARE(catalog->bus().plugin, QStringLiteral("system.bus"));
    auto plan = fixture.resolve();
    QCOMPARE(plan.value("pageA").bindings.value("echo").target, QStringLiteral("echoA"));
    QCOMPARE(plan.value("pageB").bindings.value("echo").target, QStringLiteral("echoB"));
    QVERIFY(plan.value("desktopA").subscribe.contains(QStringLiteral("system.offline")));
    std::reverse(fixture.packages.begin(), fixture.packages.end());
    QCOMPARE(binding(fixture).target, QStringLiteral("echoA"));
}

void CatalogTest::resolvesPriorityAndRejectsFallback()
{
    Fixture fixture;
    fixture.bind("pageA", "echo", "echoB");
    auto result = binding(fixture);
    QVERIFY(result.error == ErrorCode::Unavailable);
    QCOMPARE(result.candidates, QStringList{"echoA"});
    fixture.bind("pageA", "echo", "missing");
    QVERIFY(binding(fixture).error == ErrorCode::Unavailable);
    fixture.bind("pageA", "echo", {});
    auto candidate = fixture.slot("echoA");
    fixture.policy.bySlot["echoAlt"] = fixture.policy.bySlot.value("echoA");
    fixture.putSlot("echoAlt", candidate);
    result = binding(fixture);
    QVERIFY(result.error == ErrorCode::Ambiguous);
    QCOMPARE(result.candidates, (QStringList{"echoA","echoAlt"}));
    candidate["priority"] = 3;
    fixture.putSlot("echoAlt", candidate);
    QCOMPARE(binding(fixture).target, QStringLiteral("echoAlt"));
    candidate["scope"] = "user";
    candidate["share"] = true;
    fixture.putSlot("echoAlt", candidate);
    QCOMPARE(binding(fixture).target, QStringLiteral("echoA"));
    fixture.policy.disabled.insert("echoA");
    QCOMPARE(binding(fixture).target, QStringLiteral("echoAlt"));
    candidate["share"] = false;
    fixture.putSlot("echoAlt", candidate);
    QVERIFY(binding(fixture).error == ErrorCode::Unavailable);
}

void CatalogTest::enforcesEffectiveGrantsAndCapabilities()
{
    Fixture fixture;
    fixture.policy.byScope["wsA"].callServices.remove("demo.echo@1");
    QVERIFY(binding(fixture).error == ErrorCode::Denied);
    QCOMPARE(binding(fixture, "pageB").target, QStringLiteral("echoB"));
    fixture.policy.byScope["wsA"] = fixture.policy.byScope.value("wsB");
    fixture.packages[2].ceiling.call.remove("echo");
    QVERIFY(binding(fixture).error == ErrorCode::Denied);
    fixture.packages[2].ceiling.call.insert("echo");
    fixture.policy.byScope["wsA"].provide.remove("demo.echo@1");
    QVERIFY(binding(fixture).error == ErrorCode::Unavailable);
    fixture.policy.byScope["wsA"] = fixture.policy.byScope.value("wsB");

    auto page = object(fixture.packages[2].manifest);
    auto needs = page.value("needs").toObject();
    auto echo = needs.value("echo").toObject();
    echo["features"] = QJsonArray{"stream"};
    needs["echo"] = echo;
    page["needs"] = needs;
    fixture.packages[2].manifest = bytes(page);
    QCOMPARE(binding(fixture).target, QStringLiteral("echoA"));
    auto broker = object(fixture.packages[0].manifest);
    broker["features"] = QJsonArray{"events"};
    fixture.packages[0].manifest = bytes(broker);
    QVERIFY(binding(fixture).error == ErrorCode::Unavailable);

    // 即使三方声明同一个未来能力，A 也不能假装已经支持。
    echo["features"] = QJsonArray{"future"};
    needs["echo"] = echo;
    page["needs"] = needs;
    page["features"] = QJsonArray{"future"};
    broker["features"] = QJsonArray{"future"};
    auto provider = object(echoBytes);
    provider["features"] = QJsonArray{"future"};
    fixture.packages[2].manifest = bytes(page);
    fixture.packages[0].manifest = bytes(broker);
    fixture.packages[3].manifest = bytes(provider);
    QVERIFY(binding(fixture).error == ErrorCode::Unavailable);
}

void CatalogTest::diagnosesRequiredCyclesAndPropagation()
{
    Fixture fixture;
    auto participant = object(desktopBytes);
    auto needs = participant.value("needs").toObject();
    auto page = needs.value("page").toObject();
    page["required"] = true;
    needs["page"] = page;
    participant["needs"] = needs;
    fixture.packages[1].manifest = bytes(participant);

    auto plan = fixture.resolve();
    QVERIFY(plan.value("pageA").error == ErrorCode::Cycle);
    QCOMPARE(plan.value("pageA").cycle, (QStringList{"desktopA","pageA","desktopA"}));
    QVERIFY(plan.value("pageA").bindings.value("surface").target.isEmpty());
    QVERIFY(plan.value("desktopA").provide.isEmpty());

    auto upstream = object(echoBytes);
    upstream["needs"] = QJsonObject{{"page", QJsonObject{{"service","ui.view.demo@1"},
        {"required",true},{"features",QJsonArray{}}}}};
    fixture.packages[3].manifest = bytes(upstream);
    fixture.packages[3].ceiling.call.insert("page");
    fixture.policy.bySlot["echoA"].call.insert("page");
    // 断开 page → echo，保留 echo → page，以便观察环外的阻塞传播。
    auto pageManifest = object(pageBytes);
    auto pageNeeds = pageManifest.value("needs").toObject();
    pageNeeds.remove("echo");
    pageManifest["needs"] = pageNeeds;
    fixture.packages[2].manifest = bytes(pageManifest);
    fixture.bind("pageA","echo",{});
    fixture.bind("pageB","echo",{});
    plan = fixture.resolve();
    QVERIFY(plan.value("echoA").error == ErrorCode::Unavailable);
    QVERIFY(plan.value("echoA").cycle.isEmpty());
    QVERIFY(plan.value("echoA").bindings.value("page").target.isEmpty());

    Fixture self;
    auto echoManifest = object(echoBytes);
    echoManifest["needs"] = QJsonObject{{"self", QJsonObject{{"service","demo.echo@1"},
        {"required",true},{"features",QJsonArray{}}}}};
    self.packages[3].manifest = bytes(echoManifest);
    self.packages[3].ceiling.call.insert("self");
    self.policy.bySlot["echoA"].call.insert("self");
    const auto selfPlan = self.resolve();
    QCOMPARE(selfPlan.value("echoA").cycle, (QStringList{"echoA","echoA"}));
    QVERIFY(selfPlan.value("pageA").error == ErrorCode::Unavailable);
}

void CatalogTest::handlesMissingDisabledAndManual()
{
    Fixture fixture;
    fixture.bind("desktopA","page","missing");
    auto plan = fixture.resolve();
    QVERIFY(!plan.value("desktopA").error);
    QVERIFY(plan.value("desktopA").bindings.value("page").error == ErrorCode::Unavailable);
    fixture.policy.disabled.insert("echoA");
    plan = fixture.resolve();
    QVERIFY(plan.value("echoA").error == ErrorCode::Disabled);
    QVERIFY(plan.value("pageA").error == ErrorCode::Unavailable);
    fixture.policy.disabled.clear();
    auto manual = object(echoBytes);
    manual["activation"] = "manual";
    manual["idleMs"] = 0;
    fixture.packages[3].manifest = bytes(manual);
    QVERIFY(fixture.resolve().value("echoA").error == ErrorCode::Disabled);
    fixture.policy.enabledManual.insert("echoA");
    QCOMPARE(binding(fixture).target, QStringLiteral("echoA"));
    fixture.packages[3].platform = Platform::Linux;
    QVERIFY(fixture.resolve().value("echoA").error == ErrorCode::Unavailable);
}

void CatalogTest::validatesDeploymentAndIndex()
{
    Fixture fixture;
    QVERIFY(std::holds_alternative<Error>(Catalog::load(
        R"json({"format":2,"format":2})json", fixture.packages, Platform::Windows)));
    auto scopes = fixture.lock.value("scopes").toObject();
    scopes["wsA"] = QJsonObject{{"kind","workspace"},{"parent","wsA"}};
    fixture.lock["scopes"] = scopes;
    QVERIFY(std::holds_alternative<Error>(fixture.load()));
    fixture.lock = object(lockBytes);
    fixture.bind("pageA","invented","echoA");
    QVERIFY(std::holds_alternative<Error>(fixture.load()));
    fixture.lock = object(lockBytes);
    fixture.lock["generation"] = "18446744073709551616";
    QVERIFY(std::holds_alternative<Error>(fixture.load()));
    fixture.lock = object(lockBytes);
    fixture.packages.append(fixture.packages.at(3));
    QVERIFY(std::holds_alternative<Error>(fixture.load()));
    fixture.packages.removeLast();
    fixture.packages.removeFirst();
    QCOMPARE(int(std::get<Error>(fixture.load()).code), int(ErrorCode::Unavailable));
}

void CatalogTest::isolatesMalformedPackages()
{
    const auto malformedEntries = {"../echo.exe", "a..b", "NUL.exe", "echo."};
    for (const auto *name : malformedEntries) {
        Fixture fixture;
        auto manifest = object(echoBytes);
        manifest["entry"] = QString::fromLatin1(name);
        fixture.packages[3].manifest = bytes(manifest);
        const auto loaded = fixture.load();
        const auto *catalog = std::get_if<Catalog>(&loaded);
        QVERIFY(catalog);
        QVERIFY(catalog->rejectedPackages().contains({"demo.echo","1.0.0"}));
        QVERIFY(binding(fixture).error == ErrorCode::Unavailable);
    }
    Fixture fixture;
    fixture.packages[3].manifest = pageBytes;
    QVERIFY(std::get<Catalog>(fixture.load()).rejectedPackages().contains({"demo.echo","1.0.0"}));
    fixture.packages[3].manifest = QByteArray(64*1024+1, ' ');
    QVERIFY(std::get<Catalog>(fixture.load()).rejectedPackages().contains({"demo.echo","1.0.0"}));
}

void CatalogTest::resolvesC01Fixture()
{
    const auto directory = qEnvironmentVariable("MW_C01_FIXTURE");
    if (directory.isEmpty())
        QSKIP("Set MW_C01_FIXTURE to the generated C01 fixture");
    const QDir root(directory);
    auto read = [&root](const QString &name) {
        QFile file(root.filePath(name));
        return file.open(QIODevice::ReadOnly) ? file.readAll() : QByteArray{};
    };
    const auto metadata = object(read("deployment.json"));
    QCOMPARE(metadata.value("format").toInt(), 1);
    QCOMPARE(metadata.value("profile").toString(), QStringLiteral("c01-fixture"));
    QVERIFY(metadata.value("launchable").isBool());
    QVERIFY(!metadata.value("launchable").toBool());
    QCOMPARE(metadata.value("entry").toString(), QStringLiteral("desktop"));
    auto strings = [](const QJsonValue &value) {
        QSet<QString> result;
        for (const auto &item : value.toArray())
            result.insert(item.toString());
        return result;
    };
    const QSet<QString> features{"events", "stream"};
    QVERIFY(strings(metadata.value("features")) == features);
#ifdef Q_OS_WIN
    const auto platform = Platform::Windows;
    const auto otherPlatform = Platform::Linux;
    const QString platformName = "windows", suffix = ".exe";
#else
    const auto platform = Platform::Linux;
    const auto otherPlatform = Platform::Windows;
    const QString platformName = "linux", suffix;
#endif
    const QMap<QString, QString> entryNames{
        {"bus","mw_system_bus"}, {"desktop","mw_desktop"}, {"chat","mw_ui_chat"},
        {"store","mw_storage_session"}, {"agent","mw_agent_default"},
        {"model","mw_model_provider"}, {"gateway","mw_model_gateway"}};
    const QJsonObject parameters = object(R"json({
        "bus":{},"desktop":{"workspace":"personal"},"chat":{"workspace":"personal","session":"main"},
        "agent":{"workspace":"personal"},"store":{"storageRoot":"store"},
        "model":{"profile":"fixture"},"gateway":{"profiles":"gateway.json"}
    })json");
    QCOMPARE(metadata.value("parameters").toObject(), parameters);
    QCOMPARE(object(read("gateway.json")), object(R"json({
        "fixture":{"endpoint":"http://127.0.0.1:18391/model","authorization":"Bearer c01-fixture"}
    })json"));

    auto lock = object(read("lock.json"));
    const auto index = metadata.value("packages").toObject();
    QCOMPARE(index.keys(), entryNames.keys());
    QList<VerifiedPackage> packages;
    Policy policy;
    ScopeGrants scope;
    const QMap<QString, QSet<QString>> allowedCalls{
        {"desktop",{"page"}}, {"chat",{"surface","read","agent"}},
        {"agent",{"read","write","model"}}, {"model",{"transport"}}};
    for (auto item = index.begin(); item != index.end(); ++item) {
        const auto row = item.value().toObject();
        QCOMPARE(row.value("platform").toString(), platformName);
        const auto manifest = row.value("manifest").toObject();
        const auto entry = manifest.value("entry").toString();
        QCOMPARE(entry, entryNames.value(item.key()) + suffix);
        const auto binary = read("bin/" + entry);
        QVERIFY(!binary.isEmpty());
        const auto actualHash = QCryptographicHash::hash(binary, QCryptographicHash::Sha256).toHex();
        QCOMPARE(actualHash, row.value("sha256").toString().toLatin1());
        const auto grant = row.value("grants").toObject();
        Grants ceiling{strings(grant.value("call")), strings(grant.value("provide")),
                       strings(grant.value("publish")), strings(grant.value("subscribe"))};
        QVERIFY(ceiling.call == allowedCalls.value(item.key()));
        scope.provide.unite(ceiling.provide);
        scope.subscribe.unite(ceiling.subscribe);
        packages.append({manifest.value("plugin").toString(), manifest.value("version").toString(),
                         platform, bytes(manifest), ceiling});
        policy.bySlot[item.key()] = ceiling;
    }
    scope.callServices = scope.provide;
    for (const auto &name : {"root","user","personal"})
        policy.byScope[name] = scope;

    const auto catalog = Catalog::load(bytes(lock), packages, platform);
    QVERIFY(std::holds_alternative<Catalog>(catalog));
    const auto plan = Resolver::resolve(std::get<Catalog>(catalog), policy);
    QCOMPARE(plan.size(), 6);
    for (auto item = plan.begin(); item != plan.end(); ++item) {
        QVERIFY2(!item->error, qPrintable(item.key()));
        for (auto edge = item->bindings.begin(); edge != item->bindings.end(); ++edge)
            if (allowedCalls.value(item.key()).contains(edge.key()))
                qInfo().noquote() << item.key() << edge.key() << edge->service << "->" << edge->target;
    }
    QCOMPARE(plan.value("desktop").bindings.value("page").target, QStringLiteral("chat"));
    QVERIFY(plan.value("chat").bindings.value("tool").target.isEmpty());
    QVERIFY(plan.value("agent").bindings.value("skill").target.isEmpty());

    auto changeSlot = [](QJsonObject deployment, const QString &name, const QString &key,
                         const QJsonValue &value) {
        auto collection = deployment.value("slots").toObject();
        auto slot = collection.value(name).toObject();
        slot[key] = value;
        collection[name] = slot;
        deployment["slots"] = collection;
        return deployment;
    };
    auto resolve = [&](const QJsonObject &deployment, const QList<VerifiedPackage> &installed,
                       const Policy &grants) {
        auto result = Catalog::load(bytes(deployment), installed, platform);
        return Resolver::resolve(std::get<Catalog>(result), grants);
    };
    const auto wrongVersion = changeSlot(lock, "model", "version", "0.1.1");
    QVERIFY(resolve(wrongVersion, packages, policy).value("agent").error.has_value());

    auto sibling = lock;
    auto scopes = sibling.value("scopes").toObject();
    scopes["other"] = scopes.value("personal");
    sibling["scopes"] = scopes;
    auto siblingPolicy = policy;
    siblingPolicy.byScope["other"] = scope;
    const auto crossScope = changeSlot(sibling, "model", "scope", "other");
    QVERIFY(resolve(crossScope, packages, siblingPolicy).value("agent").error.has_value());

    auto noStream = packages;
    for (auto &package : noStream) {
        if (package.plugin != "model.provider")
            continue;
        auto manifest = object(package.manifest);
        manifest["features"] = QJsonArray{};
        package.manifest = bytes(manifest);
    }
    QVERIFY(resolve(lock, noStream, policy).value("agent").error.has_value());

    auto unavailablePage = policy;
    unavailablePage.disabled.insert("chat");
    const auto noEntry = resolve(changeSlot(lock, "desktop", "bindings", QJsonObject{}), packages,
                                 unavailablePage);
    QVERIFY(!noEntry.value("desktop").error);
    QVERIFY(noEntry.value("desktop").bindings.value("page").target.isEmpty());

    auto noWrite = policy;
    noWrite.bySlot["agent"].call.remove("write");
    QVERIFY(resolve(lock, packages, noWrite).value("chat").error.has_value());

    auto modified = packages;
    for (auto &package : modified) {
        if (package.plugin != "ui.desktop")
            continue;
        auto manifest = object(package.manifest);
        auto needs = manifest.value("needs").toObject();
        auto page = needs.value("page").toObject();
        page["required"] = true;
        needs["page"] = page;
        manifest["needs"] = needs;
        package.manifest = bytes(manifest);
    }
    const auto cyclic = resolve(lock, modified, policy).value("desktop");
    QVERIFY(cyclic.error == ErrorCode::Cycle);
    QVERIFY(cyclic.cycle.contains("chat"));
    qInfo() << "required cycle:" << cyclic.cycle;

    modified = packages;
    for (auto &package : modified) {
        if (package.plugin == "system.bus")
            continue;
        package.platform = otherPlatform;
    }
    QVERIFY(resolve(lock, modified, policy).value("desktop").error.has_value());

    const auto candidates = metadata.value("candidates").toObject();
    QCOMPARE(candidates.size(), 4);
    for (const auto &api : {"model.openai.chat","model.openai.responses","model.anthropic.messages"}) {
        const auto row = candidates.value(api).toObject();
        QCOMPARE(row.value("status").toString(), QStringLiteral("artifact-missing"));
        QCOMPARE(row.value("provider").toString(), QString::fromLatin1(api));
    }
    const auto offline = candidates.value("offline").toObject();
    QCOMPARE(offline.value("status").toString(), QStringLiteral("artifact-missing"));
    QVERIFY(resolve(offline.value("lock").toObject(), packages, policy).value("chat").error.has_value());
    qInfo() << "C01 approved fixture graph resolved; offline model and three APIs await artifacts";
}

QTEST_APPLESS_MAIN(CatalogTest)
