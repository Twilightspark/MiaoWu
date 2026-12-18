#include "welcome_setup.h"

#include <QDir>
#include <QFile>
#include <QFileInfo>
#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QLockFile>
#include <QSaveFile>
#include <QTemporaryFile>
#include <QUuid>

#include <algorithm>
#include <optional>
#include <utility>

#ifdef Q_OS_WIN
#include <windows.h>
#include <wincrypt.h>
#else
#include <filesystem>
#endif

namespace mw::workbench {
namespace {
constexpr qint64 configLimit = 256 * 1024;

std::optional<QJsonObject> read(const QString &path, const QJsonObject &missing = {})
{
    const QFileInfo info(path);
    if (info.isSymLink())
        return {};
    if (!info.exists())
        return missing;
    if (!info.isFile() || info.size() > configLimit)
        return {};
    QFile file(path);
    if (!file.open(QIODevice::ReadOnly))
        return {};
    const auto json = QJsonDocument::fromJson(file.read(configLimit + 1));
    if (!json.isObject())
        return {};
    const auto object = json.object();
    if (object.contains("version"))
        return object.value("version") == 1 ? std::optional<QJsonObject>(object) : std::nullopt;
    // Earlier desktop settings use a different version field. Only migrate the
    // known settings shape, never an arbitrary schemaVersion document.
    if (info.fileName() == "config.json" && object.value("schemaVersion") == 1
        && object.value("firstLaunch").isBool() && object.value("ui").isObject()
        && object.value("agent").isObject())
        return object;
    return {};
}

bool stage(QSaveFile &file, const QByteArray &bytes)
{
    file.setDirectWriteFallback(false);
    return bytes.size() <= configLimit && file.open(QIODevice::WriteOnly)
        && file.write(bytes) == bytes.size();
}

QByteArray encode(const QJsonObject &object)
{
    return QJsonDocument(object).toJson(QJsonDocument::Indented);
}

#ifdef Q_OS_WIN
QByteArray protectKey(const QString &key)
{
    auto secret = key.toUtf8();
    DATA_BLOB plain{static_cast<DWORD>(secret.size()),
                    reinterpret_cast<BYTE *>(secret.data())};
    DATA_BLOB encrypted{};
    const bool encryptedOk = CryptProtectData(&plain, L"MiaoWu Workbench", nullptr, nullptr,
                                              nullptr, CRYPTPROTECT_UI_FORBIDDEN, &encrypted);
    SecureZeroMemory(secret.data(), static_cast<size_t>(secret.size()));
    if (!encryptedOk)
        return {};
    const QByteArray bytes(reinterpret_cast<const char *>(encrypted.pbData), encrypted.cbData);
    LocalFree(encrypted.pbData);
    return bytes;
}
#endif
}

const QVector<WelcomeProvider> &welcomeProviders()
{
    static const QVector<WelcomeProvider> providers{
        {{}, QString::fromUtf8(u8"暂不配置"), {}, {}, {}},
        {"deepseek", "DeepSeek", "r2", "deepseek-v4-flash", "https://api.deepseek.com/chat/completions"},
        {"xiaomi.mimo", "MiMo", "r2", "mimo-v2.6-flash", "https://api.xiaomimimo.com/v1/chat/completions"},
        {"opencode.go", "OpenCode Go", "r1", "deepseek-v4.1-flash", "https://opencode.ai/inference/go/openai/v1/chat/completions"},
        {"glm", "GLM", {}, {}, {}},
        {"minimax", "MiniMax", {}, {}, {}},
        {"kimi", "Kimi", {}, {}, {}},
    };
    return providers;
}

WelcomeSetup::WelcomeSetup(QString directory)
    : directory_(QDir::cleanPath(std::move(directory)))
{}

bool WelcomeSetup::completed() const
{
    const auto config = read(directory_ + "/config.json");
    return config && config->value("setupCompleted") == true
        && QDir::isAbsolutePath(config->value("workspace").toString());
}

QString WelcomeSetup::validateWorkspace(const QString &path, bool mustBeEmpty)
{
    const QFileInfo info(path);
    if (!info.isAbsolute() || !info.isDir() || info.isSymLink() || !info.isReadable())
        return QString::fromUtf8(u8"请选择可读写的文件夹");
    if (!mustBeEmpty)
        return {};
#ifdef Q_OS_WIN
    WIN32_FIND_DATAW entry{};
    const auto pattern = QDir::toNativeSeparators(QDir(path).filePath("*")).toStdWString();
    const auto search = FindFirstFileW(pattern.c_str(), &entry);
    if (search == INVALID_HANDLE_VALUE)
        return GetLastError() == ERROR_FILE_NOT_FOUND ? QString() : QString::fromUtf8(u8"无法读取文件夹");
    bool empty = true;
    do {
        const auto name = QString::fromWCharArray(entry.cFileName);
        empty = name == "." || name == "..";
    } while (empty && FindNextFileW(search, &entry));
    const bool complete = !empty || GetLastError() == ERROR_NO_MORE_FILES;
    FindClose(search);
    if (!complete)
        return QString::fromUtf8(u8"无法读取文件夹");
#else
        std::error_code error;
        const auto directory = std::filesystem::u8path(path.toUtf8().constData());
        const std::filesystem::directory_iterator entries(directory, error);
        if (error)
            return QString::fromUtf8(u8"无法读取文件夹");
        const bool empty = entries == std::filesystem::directory_iterator{};
#endif
    return empty ? QString() : QString::fromUtf8(u8"文件夹非空，请重新选择");
}

QString WelcomeSetup::save(const QString &workspace, const QString &providerId, const QString &key) const
{
    const auto &providers = welcomeProviders();
    const auto provider = std::find_if(providers.cbegin(), providers.cend(),
                                       [&](const auto &entry) { return entry.id == providerId; });
    if (provider == providers.cend())
        return QString::fromUtf8(u8"请选择预设提供商");

    const bool usePreset = provider->configuredPreset();
#ifdef Q_OS_WIN
    if (usePreset && (key.trimmed().isEmpty() || key.size() > 4096))
        return QString::fromUtf8(u8"请填写 API Key");
#else
    Q_UNUSED(key)
#endif

    const auto directoryError = QString::fromUtf8(u8"无法写入配置目录");
    if (!QDir::isAbsolutePath(directory_) || QFileInfo(directory_).isSymLink()
        || !QDir().mkpath(directory_))
        return directoryError;
    QLockFile lock(directory_ + "/welcome-setup.lock");
    if (!lock.tryLock(0))
        return QString::fromUtf8(u8"配置目录不可写或正在使用");

    const auto configPath = directory_ + "/config.json";
    const auto providerPath = directory_ + "/provider.json";
    auto config = read(configPath);
    const auto oldProviders = read(providerPath, {{"version", 1}, {"providers", QJsonArray{}}});
    if (!config)
        return QString::fromUtf8(u8"请检查 config.json 格式或版本");
    if (!oldProviders || !oldProviders->value("providers").isArray())
        return QString::fromUtf8(u8"请检查 provider.json 格式或版本");
    if (config->value("setupCompleted") == true && QDir::isAbsolutePath(config->value("workspace").toString()))
        return {};

    const auto path = QDir::cleanPath(workspace);
    const auto error = validateWorkspace(path, path != directory_);
    if (!error.isEmpty())
        return error;
    {
        QTemporaryFile probe(path + "/.miaowu-write-XXXXXX");
        if (!probe.open())
            return QString::fromUtf8(u8"工作空间不可写");
    }

    config->insert("version", 1);
    config->insert("workspace", path);
    config->insert("setupCompleted", true);
    config->insert("activeProvider", usePreset ? QJsonValue(providerId) : QJsonValue(QJsonValue::Null));
    QSaveFile configFile(configPath);
    if (!stage(configFile, encode(*config)))
        return directoryError;

    auto nextProviders = *oldProviders;
    QString credentialPath;
    if (usePreset) {
        QJsonObject row{{"id", providerId}, {"revision", provider->revision}, {"model", provider->model},
                        {"endpoint", provider->endpoint}, {"protocol", "chat-completions"}};
#ifdef Q_OS_WIN
        const auto credentialRef = "credential-" + QUuid::createUuid().toString(QUuid::WithoutBraces) + ".dpapi";
        credentialPath = directory_ + "/" + credentialRef;
        QSaveFile credential(credentialPath);
        const auto encrypted = protectKey(key);
        if (encrypted.isEmpty() || !stage(credential, encrypted) || !credential.commit())
            return QString::fromUtf8(u8"无法保护并保存 API Key");
        row.insert("credentialRef", credentialRef);
#endif
        auto rows = nextProviders.value("providers").toArray();
        for (int index = rows.size() - 1; index >= 0; --index)
            if (rows.at(index).toObject().value("id") == providerId)
                rows.removeAt(index);
        rows.append(row);
        nextProviders.insert("providers", rows);
    }

    const bool hadProviders = QFileInfo::exists(providerPath);
    QSaveFile providerFile(providerPath);
    if (!stage(providerFile, encode(nextProviders)) || !providerFile.commit()) {
        if (!credentialPath.isEmpty())
            QFile::remove(credentialPath);
        return directoryError;
    }
    if (configFile.commit())
        return {};

    // config.json is the commit marker. Keep a valid provider record if the rollback also fails.
    bool restored = false;
    if (hadProviders) {
        QSaveFile restore(providerPath);
        restored = stage(restore, encode(*oldProviders)) && restore.commit();
    } else {
        restored = QFile::remove(providerPath);
    }
    if (restored && !credentialPath.isEmpty())
        QFile::remove(credentialPath);
    return restored ? directoryError : QString::fromUtf8(u8"首次设置未完成，提供商配置需要复核");
}

}
