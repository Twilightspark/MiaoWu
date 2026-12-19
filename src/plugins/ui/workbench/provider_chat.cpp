#include "provider_chat.h"

#include <QCoreApplication>
#include <QCryptographicHash>
#include <QDir>
#include <QFileInfo>
#include <QJsonDocument>
#include <QRegularExpression>
#include <QSaveFile>
#include <QSslSocket>
#include <QUuid>

namespace mw::workbench {
namespace {

constexpr auto secretEnv = "MW_MODEL_SECRET_WORKBENCH";

QByteArray digest(const QByteArray &bytes)
{
    return QCryptographicHash::hash(bytes, QCryptographicHash::Sha256).toHex();
}

bool write(const QString &path, const QByteArray &bytes)
{
    QSaveFile file(path);
    return file.open(QIODevice::WriteOnly) && file.write(bytes) == bytes.size() && file.commit();
}

QString kernelName()
{
#ifdef Q_OS_WIN
    return QStringLiteral("mw_kernel.exe");
#else
    return QStringLiteral("mw_kernel");
#endif
}

}

ProviderChat::ProviderChat()
{
    process_.setStandardInputFile(QProcess::nullDevice());
    process_.setStandardOutputFile(QProcess::nullDevice());
    process_.setStandardErrorFile(QProcess::nullDevice());
    QObject::connect(&process_, QOverload<int, QProcess::ExitStatus>::of(&QProcess::finished),
                     &process_, [this] { clearConnection(); });
    QObject::connect(&process_, &QProcess::errorOccurred, &process_, [this](QProcess::ProcessError error) {
        if (error == QProcess::FailedToStart)
            clearConnection();
    });
    QObject::connect(&process_, &QProcess::started, &process_, [this] {
        process_.setProcessEnvironment(QProcessEnvironment{});
    });
}

ProviderChat::~ProviderChat()
{
    if (running()) {
        process_.terminate();
        if (!process_.waitForFinished(1500)) {
            process_.kill();
            process_.waitForFinished(1500);
        }
    }
    clearConnection();
}

void ProviderChat::clearConnection()
{
    if (connection_.isEmpty())
        return;
    QFile::remove(connection_ + "/adapter.json");
    QFile::remove(connection_ + "/routes.json");
    QFile::remove(connection_ + "/profile-" + profileName_ + ".json");
    QDir().rmdir(connection_);
    connection_.clear();
    profileName_.clear();
}

bool ProviderChat::available() const
{
    const QDir installation(QCoreApplication::applicationDirPath());
    return QFileInfo(installation.filePath(kernelName())).isExecutable()
        && QFileInfo(installation.filePath("workbench-chat-chat-completions.json")).isFile();
}

bool ProviderChat::running() const { return process_.state() != QProcess::NotRunning; }

bool ProviderChat::start(const QJsonObject &route, const QByteArray &key, const QString &stateDirectory)
{
    const auto protocol = route.value("protocol").toString();
    const auto provider = route.value("id").toString();
    const auto model = route.value("model").toString();
    const auto endpoint = route.value("endpoint").toString();
    const auto revision = route.value("revision").toString();
    static const QRegularExpression credentialFormat(R"(\A[!-~]{1,2048}\z)");
    if (running() || provider.isEmpty() || model.isEmpty() || endpoint.isEmpty() || revision.isEmpty()
        || (protocol != "chat-completions" && protocol != "responses" && protocol != "messages")
        || !credentialFormat.match(QString::fromLatin1(key)).hasMatch() || !QSslSocket::supportsSsl())
        return false;

    const QDir installation(QFileInfo(QCoreApplication::applicationDirPath()).canonicalFilePath());
    QFile descriptor(installation.filePath("workbench-chat-" + protocol + ".json"));
    const QFileInfo templateInfo(descriptor);
    if (templateInfo.isSymLink() || !templateInfo.isFile() || templateInfo.size() > 256 * 1024
        || !descriptor.open(QIODevice::ReadOnly))
        return false;
    auto plan = QJsonDocument::fromJson(descriptor.read(256 * 1024 + 1)).object();
    auto packages = plan.value("packages").toObject();
    const auto routes = plan.value("lock").toObject().value("slots").toObject();
    const auto scope = routes.value("model").toObject().value("scope").toString();
    if (scope != "personal" || !packages.value("model").isObject() || !packages.value("gateway").isObject())
        return false;
    const auto identity = QJsonDocument(QJsonObject{{"provider", provider}, {"protocol", protocol},
        {"endpoint", endpoint}, {"model", model}, {"revision", revision},
        {"account", route.value("credentialRef").toString()}}).toJson(QJsonDocument::Compact);
    plan.insert("stateProfile", "online-" + QString::fromLatin1(digest(identity).left(32)));
    const auto home = QFileInfo(stateDirectory).canonicalFilePath();
    if (home.isEmpty() || !QDir(home).mkpath("connections")
        || QFileInfo(home + "/connections").isSymLink())
        return false;
    const auto name = "online-" + QUuid::createUuid().toString(QUuid::Id128);
    const auto target = home + "/connections/" + name;
    if (!QDir().mkdir(target))
        return false;
    connection_ = target;
    profileName_ = name;
    const auto bind = [&](const char *slot, const QString &option, const QString &file, const QJsonObject &value) {
        const auto raw = QJsonDocument(value).toJson(QJsonDocument::Compact);
        if (!write(target + "/" + file, raw))
            return false;
        auto row = packages.value(slot).toObject();
        const auto fingerprint = QString::fromLatin1(digest(raw));
        row.insert("options", QJsonObject{{option, QJsonObject{{"type", "resource-file"}, {"value", file},
                                                               {"sha256", fingerprint}}},
            {option + "-sha256", QJsonObject{{"type", "literal"}, {"value", fingerprint}}}});
        packages.insert(slot, row);
        return true;
    };
    const bool go = provider == "opencode.go";
    QJsonObject adapter{{"connection", "selected"}, {"revision", revision}, {"model", model}};
    if (go)
        adapter.insert("goSession", QStringLiteral("main-") + QUuid::createUuid().toString(QUuid::Id128));
    const QJsonObject gateway{{"endpoint", endpoint}, {"caller", "model"}, {"scope", scope},
        {"revision", revision}, {"protocol", protocol}, {"model", model}, {"credentialEnv", secretEnv},
        {"fixture", false}, {"openCodeGo", go}, {"maxOutput", route.value("maxOutput")},
        {"timeoutMs", route.value("timeoutMs")}, {"idleMs", route.value("idleMs")}};
    if (!bind("model", "config", "adapter.json", adapter)
        || !bind("gateway", "profiles", "routes.json", {{"selected", gateway}})) {
        clearConnection();
        return false;
    }
    auto chat = packages.value("chat").toObject();
    auto options = chat.value("options").toObject();
    options.insert("model", QJsonObject{{"type", "literal"}, {"value", "Online"}});
    chat.insert("options", options);
    packages.insert("chat", chat);
    plan.insert("packages", packages);
    const auto bytes = QJsonDocument(plan).toJson(QJsonDocument::Compact);
    const QFileInfo kernel(installation.filePath(kernelName()));
    if (kernel.isSymLink() || !kernel.isExecutable() || !write(target + "/profile-" + name + ".json", bytes)) {
        clearConnection();
        return false;
    }
    auto environment = QProcessEnvironment::systemEnvironment();
    for (const auto *variable : {"DEEPSEEK_API", "MIMO_API", "OPENCODE_GO_API", "GLM_API", "MINIMAX_API", "KIMI_API"})
        environment.remove(variable);
    for (const auto &variable : environment.keys())
        if (variable.startsWith("MW_MODEL_SECRET_", Qt::CaseInsensitive))
            environment.remove(variable);
    environment.insert(secretEnv, QString::fromLatin1(key));
    process_.setProcessEnvironment(environment);
    process_.setWorkingDirectory(installation.absolutePath());
    process_.start(kernel.absoluteFilePath(),
                   {"--online-profile", name, QString::fromLatin1(digest(bytes)), home});
    return true;
}

}
