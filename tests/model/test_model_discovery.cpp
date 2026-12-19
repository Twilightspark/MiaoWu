#include "test_model_discovery.h"
#include "plugins/system/modelgateway/catalog_cache.h"
#include "plugins/system/modelgateway/model_catalog.h"
#include <QDir>
#include <QNetworkReply>
#include <QTemporaryDir>
#include <QTcpServer>
#include <QTcpSocket>
#include <QTimer>
#include <QtTest>
#include <optional>

namespace {
using namespace mw::core;
using namespace mw::model;
using Outcome = Result<QList<ListedModel>>;
constexpr auto goodList = R"({"object":"list","data":[{"object":"model","id":"fixture-model","name":"Fixture","type":"chat"}]})";
constexpr auto emptyList = R"({"object":"list","data":[]})";

class FixtureNetwork final : public QNetworkAccessManager {
public:
    explicit FixtureNetwork(quint16 port) : port_(port) {}
    QList<QNetworkRequest> requests;
    QList<Operation> operations;

protected:
    QNetworkReply *createRequest(Operation method, const QNetworkRequest &original, QIODevice *data) override
    {
        requests.append(original);
        operations.append(method);
        QNetworkRequest rewritten(original);
        QUrl target("http://127.0.0.1");
        target.setPort(port_);
        target.setPath(original.url().path());
        rewritten.setUrl(target);
        return QNetworkAccessManager::createRequest(method, rewritten, data);
    }

private:
    quint16 port_;
};

class Fixture final : public QTcpServer {
public:
    QByteArray response;
    QList<QByteArray> received;

    Fixture()
    {
        connect(this, &QTcpServer::newConnection, this, [this] {
            while (auto *socket = nextPendingConnection()) {
                auto request = std::make_shared<QByteArray>();
                connect(socket, &QTcpSocket::disconnected, socket, &QObject::deleteLater);
                connect(socket, &QTcpSocket::readyRead, socket, [this, socket, request] {
                    *request += socket->readAll();
                    if (!request->contains("\r\n\r\n"))
                        return;
                    received.append(*request);
                    socket->disconnect(SIGNAL(readyRead()), socket, nullptr);
                    if (response.isEmpty())
                        return;
                    socket->write(response.left(response.size() / 2));
                    const auto tail = response.mid(response.size() / 2);
                    QTimer::singleShot(5, socket, [socket, tail] {
                        socket->write(tail);
                        socket->disconnectFromHost();
                    });
                });
            }
        });
    }

    void respond(int status, const QByteArray &body, bool truncated = false, QByteArray mime = "application/json")
    {
        response = "HTTP/1.1 " + QByteArray::number(status) + " Test\r\n"
            "Connection: close\r\nContent-Type: " + mime + "\r\nContent-Length: " +
            QByteArray::number(body.size() + (truncated ? 10 : 0)) + "\r\n" +
            (status == 302 ? "Location: /forbidden\r\n\r\n" : "\r\n") + body;
    }
};
} // namespace

void ModelDiscoveryTest::sources_data()
{
    QTest::addColumn<QString>("provider");
    QTest::addColumn<QString>("url");
    QTest::newRow("deepseek") << QString("deepseek") << QString("https://api.deepseek.com/models");
    QTest::newRow("go") << QString("opencode.go") << QString("https://opencode.ai/inference/go/v1/models");
    QTest::newRow("mimo") << QString("xiaomi.mimo") << QString("https://api.xiaomimimo.com/v1/models");
    QTest::newRow("minimax") << QString("minimax") << QString("https://api.minimax.cn/v1/models");
    QTest::newRow("kimi") << QString("kimi") << QString("https://api.moonshot.cn/v1/models");
}

void ModelDiscoveryTest::sources()
{
    QFETCH(QString, provider);
    QFETCH(QString, url);
    Fixture fixture;
    fixture.respond(200, goodList);
    QVERIFY(fixture.listen(QHostAddress::LocalHost));
    auto network = std::make_unique<FixtureNetwork>(fixture.serverPort());
    const auto *probe = network.get();
    ModelCatalogClient client(std::move(network));
    std::optional<Outcome> result;
    const auto started = client.refresh(provider, true, "fixture-key", [&](Outcome value) {
        result = std::move(value);
    });
    QVERIFY(std::holds_alternative<quint64>(started));
    QTRY_VERIFY(result.has_value());
    QVERIFY(std::holds_alternative<QList<ListedModel>>(*result));
    const auto list = std::get<QList<ListedModel>>(*result);
    QCOMPARE(list.size(), 1);
    QCOMPARE(list.front().id, QString("fixture-model"));
    QCOMPARE(list.front().name, QString("Fixture"));
    QCOMPARE(fixture.received.size(), 1);
    QCOMPARE(probe->operations.front(), QNetworkAccessManager::GetOperation);
    QCOMPARE(probe->requests.front().url(), QUrl(url));
    const auto request = fixture.received.front();
    QVERIFY(request.startsWith("GET " + QUrl(url).path().toUtf8() + " "));
    QVERIFY(request.contains("Authorization: Bearer fixture-key\r\n"));
    QCOMPARE(request.indexOf("\r\n\r\n"), request.size() - 4);
}

void ModelDiscoveryTest::unauthorizedMakesNoRequest()
{
    auto network = std::make_unique<FixtureNetwork>(0);
    const auto *probe = network.get();
    ModelCatalogClient client(std::move(network));
    const auto unexpected = [](Outcome) { QFAIL("Unexpected completion"); };
    QCOMPARE(std::get<Error>(client.refresh("deepseek", false, "fixture-key", unexpected)).code, ErrorCode::Denied);
    QCOMPARE(std::get<Error>(client.refresh("deepseek", true, "", unexpected)).code, ErrorCode::Denied);
    QCOMPARE(std::get<Error>(client.refresh("deepseek", true, "bad\r\nheader", unexpected)).code, ErrorCode::Denied);
    QCOMPARE(std::get<Error>(client.refresh("glm", true, "fixture-key", unexpected)).code, ErrorCode::Unsupported);
    QVERIFY(probe->operations.isEmpty());
}

void ModelDiscoveryTest::responses_data()
{
    QTest::addColumn<int>("status");
    QTest::addColumn<QByteArray>("body");
    QTest::addColumn<QByteArray>("mime");
    QTest::addColumn<bool>("truncate");
    QTest::addColumn<int>("code");
    using E = ErrorCode;
    const auto row = [](const char *tag, int status, QByteArray body, E code,
                        QByteArray mime = "application/json", bool truncate = false) {
        QTest::newRow(tag) << status << body << mime << truncate << int(code);
    };
    QTest::newRow("empty") << 200 << QByteArray(emptyList) << QByteArray("application/json") << false << -1;
    row("bad-json", 200, "{", E::Protocol);
    row("wrong-mime", 200, emptyList, E::Protocol, "text/html");
    row("oversized", 200, QByteArray(512 * 1024 + 1, 'x'), E::Protocol);
    row("truncated", 200, emptyList, E::Unavailable, "application/json", true);
    row("redirect", 302, "private response", E::Denied);
    row("401", 401, "private response", E::Denied);
    row("403", 403, "private response", E::Denied);
    row("429", 429, "private response", E::Busy);
    row("503", 503, "private response", E::Unavailable);
    row("continuation", 200, R"({"object":"list","data":[],"has_more":true,"next":"https://other.invalid/models"})",
        E::Protocol);
    row("duplicate-cursor", 200, R"({"object":"list","data":[],"next_cursor":"x","next_cursor":"x"})", E::Protocol);
    row("duplicate-model", 200, R"({"object":"list","data":[{"object":"model","id":"x"},{"object":"model","id":"x"}]})",
        E::Protocol);
    QByteArray many = R"({"object":"list","data":[)";
    for (int i = 0; i < 513; ++i) {
        if (i)
            many += ',';
        many += R"({"object":"model","id":"test)" + QByteArray::number(i) + "\"}";
    }
    row("too-many", 200, many + "]}", E::Protocol);
}

void ModelDiscoveryTest::responses()
{
    QFETCH(int, status);
    QFETCH(QByteArray, body);
    QFETCH(QByteArray, mime);
    QFETCH(bool, truncate);
    QFETCH(int, code);
    Fixture fixture;
    fixture.respond(status, body, truncate, mime);
    QVERIFY(fixture.listen(QHostAddress::LocalHost));
    auto network = std::make_unique<FixtureNetwork>(fixture.serverPort());
    const auto *probe = network.get();
    ModelCatalogClient client(std::move(network));
    std::optional<Outcome> result;
    int completions = 0;
    const auto started = client.refresh("deepseek", true, "fixture-key", [&](Outcome value) {
        ++completions;
        result = std::move(value);
    });
    QVERIFY(std::holds_alternative<quint64>(started));
    QTRY_VERIFY(result.has_value());
    if (code < 0) {
        QVERIFY(std::holds_alternative<QList<ListedModel>>(*result));
        QVERIFY(std::get<QList<ListedModel>>(*result).isEmpty());
    } else {
        QVERIFY(std::holds_alternative<Error>(*result));
        QCOMPARE(int(std::get<Error>(*result).code), code);
        QVERIFY(!std::get<Error>(*result).message.contains("private response"));
    }
    QCOMPARE(probe->operations.size(), 1);
    client.cancel(std::get<quint64>(started));
    QCOMPARE(completions, 1);
}

void ModelDiscoveryTest::timeoutAndCancel()
{
    Fixture fixture;
    QVERIFY(fixture.listen(QHostAddress::LocalHost));
    ModelCatalogClient client(std::make_unique<FixtureNetwork>(fixture.serverPort()));
    QList<ErrorCode> outcomes;
    const auto done = [&outcomes](Outcome value) { outcomes.append(std::get<Error>(value).code); };
    const auto held = client.refresh("deepseek", true, "fixture-key", done, 1000);
    QVERIFY(std::holds_alternative<quint64>(held));
    QTRY_COMPARE(fixture.received.size(), 1);
    client.cancel(std::get<quint64>(held));
    QVERIFY(std::holds_alternative<quint64>(client.refresh("deepseek", true, "fixture-key", done, 100)));
    QTRY_COMPARE(outcomes.size(), 2);
    QCOMPARE(outcomes.front(), ErrorCode::Cancelled);
    QCOMPARE(outcomes.back(), ErrorCode::Timeout);
}

void ModelDiscoveryTest::cacheKeepsLastCompleteSnapshot()
{
    QTemporaryDir directory(QDir::current().filePath("model-catalog-XXXXXX"));
    QVERIFY(directory.isValid());
    Fixture fixture;
    fixture.respond(200, goodList);
    QVERIFY(fixture.listen(QHostAddress::LocalHost));
    ModelCatalogClient client(std::make_unique<FixtureNetwork>(fixture.serverPort()));
    qint64 now = 1000;
    const CatalogScope scope{"deepseek", "default", "account-v1"};
    using Refresh = Result<CatalogSnapshot>;
    std::optional<Refresh> result;
    const auto complete = [&](Refresh value) { result = std::move(value); };
    CatalogCache cache(client, directory.path(), [&] { return now; });
    QVERIFY(std::holds_alternative<std::monostate>(cache.refresh(scope, true, "test-key", complete)));
    QTRY_VERIFY(result.has_value());
    QVERIFY(std::holds_alternative<CatalogSnapshot>(*result));
    const auto snapshot = std::get<CatalogSnapshot>(*result);
    QCOMPARE(snapshot.fetchedAtMs, now);
    QVERIFY(!snapshot.isStale(1500, 1000));
    QVERIFY(snapshot.isStale(2000, 1000));

    fixture.respond(200, R"({"object":"list","data":[],"has_more":true,"next_cursor":"more"})");
    result.reset();
    now++;
    QVERIFY(std::holds_alternative<std::monostate>(cache.refresh(scope, true, "test-key", complete)));
    QTRY_VERIFY(result.has_value());
    QCOMPARE(std::get<Error>(*result).code, ErrorCode::Protocol);
    const auto old = std::get<std::optional<CatalogSnapshot>>(cache.restore(scope));
    QVERIFY(old.has_value());
    QCOMPARE(old->models.front().id, QString("fixture-model"));
    QCOMPARE(old->fetchedAtMs, qint64(1000));
    QVERIFY(old->isStale(now, 1000));

    CatalogCache reopened(client, directory.path());
    const auto offline = std::get<std::optional<CatalogSnapshot>>(reopened.restore(scope));
    QVERIFY(offline.has_value());
    QCOMPARE(offline->models.front().id, QString("fixture-model"));
    QCOMPARE(fixture.received.size(), 2);

    fixture.respond(200, emptyList);
    result.reset();
    QVERIFY(std::holds_alternative<std::monostate>(cache.refresh(scope, true, "test-key", complete)));
    QTRY_VERIFY(result.has_value());
    const auto empty = std::get<std::optional<CatalogSnapshot>>(reopened.restore(scope));
    QVERIFY(empty.has_value());
    QVERIFY(empty->models.isEmpty());
    QCOMPARE(empty->fetchedAtMs, now);
}

void ModelDiscoveryTest::cacheCoalescesAndIsolatesAccounts()
{
    QTemporaryDir directory(QDir::current().filePath("model-catalog-XXXXXX"));
    QVERIFY(directory.isValid());
    Fixture fixture;
    QVERIFY(fixture.listen(QHostAddress::LocalHost));
    ModelCatalogClient client(std::make_unique<FixtureNetwork>(fixture.serverPort()));
    CatalogCache cache(client, directory.path());
    const CatalogScope first{"deepseek", "default", "account-v1"};
    const CatalogScope second{"deepseek", "default", "account-v2"};
    const CatalogScope otherRegion{"deepseek", "cn", "account-v2"};
    const auto missing = [&](const CatalogScope &scope) {
        return !std::get<std::optional<CatalogSnapshot>>(cache.restore(scope));
    };
    int cancelled = 0;
    const auto oldCaller = [&](Result<CatalogSnapshot> result) {
        if (const auto *failure = std::get_if<Error>(&result); failure && failure->code == ErrorCode::Cancelled)
            ++cancelled;
    };
    QVERIFY(std::holds_alternative<std::monostate>(cache.refresh(first, true, "test-key-1", oldCaller)));
    QVERIFY(std::holds_alternative<std::monostate>(cache.refresh(first, true, "test-key-1", oldCaller)));
    QTRY_COMPARE(fixture.received.size(), 1);
    fixture.respond(200, goodList);
    std::optional<Result<CatalogSnapshot>> completed;
    const auto newCaller = [&](Result<CatalogSnapshot> result) { completed = std::move(result); };
    QVERIFY(std::holds_alternative<std::monostate>(cache.refresh(second, true, "test-key-2", newCaller)));
    QCOMPARE(cancelled, 2);
    QTRY_VERIFY(completed.has_value());
    QVERIFY(std::holds_alternative<CatalogSnapshot>(*completed));
    QVERIFY(missing(first));
    QVERIFY(!missing(second));
    QVERIFY(missing(otherRegion));
    QCOMPARE(fixture.received.size(), 2);
    fixture.response.clear();
    QVERIFY(std::holds_alternative<std::monostate>(cache.refresh(second, true, "test-key-2", oldCaller)));
    QTRY_COMPARE(fixture.received.size(), 3);
    QVERIFY(std::holds_alternative<std::monostate>(cache.revoke(second)));
    QCOMPARE(cancelled, 3);
    QVERIFY(missing(second));
    QCOMPARE(fixture.received.size(), 3);
}

void ModelDiscoveryTest::catalogMergeKeepsReviewedRoutes()
{
    using Origin = CatalogChoice::Origin;
    const QList<CatalogChoice> builtin{
        {"retired", "Retired", "chat-completions", Origin::Builtin, true, false},
        {"known", "Builtin known", "chat-completions", Origin::Builtin, true, false},
        {"known", "Builtin known", "responses", Origin::Builtin, true, false},
    };
    const CatalogSnapshot snapshot{{{"known", "From account", "chat"}, {"new", "Unknown", "chat"}}, 1000};
    const auto choices = mergeCatalog(builtin, snapshot, "retired", "chat-completions");
    QCOMPARE(choices.size(), 4);
    QCOMPARE(choices.at(0).protocol, QString("chat-completions"));
    QCOMPARE(choices.at(1).protocol, QString("responses"));
    QCOMPARE(choices.at(0).origin, Origin::Account);
    QCOMPARE(choices.at(2).id, QString("new"));
    QVERIFY(!choices.at(2).selectable);
    QCOMPARE(choices.back().id, QString("retired"));
    QVERIFY(choices.back().removed);
    QVERIFY(!mergeCatalog(builtin, std::nullopt, "retired", "chat-completions").front().removed);
}

QTEST_GUILESS_MAIN(ModelDiscoveryTest)
