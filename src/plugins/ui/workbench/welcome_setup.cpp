#include "welcome_setup.h"

#include <QDir>
#include <QFile>
#include <QFileInfo>
#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QLockFile>
#include <QSaveFile>
#include <QRegularExpression>
#include <QTemporaryFile>
#include <QUuid>

#include <algorithm>
#include <optional>
#include <utility>
#include "plugins/system/modelgateway/model_catalog.h"

#ifdef Q_OS_WIN
#include <windows.h>
#include <wincrypt.h>
#else
#include <filesystem>
#endif

static void initializeProviderPresets()
{
    Q_INIT_RESOURCE(provider_presets);
}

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
QByteArray credentialBinding(const QString &id, const QString &endpoint, const QString &listEndpoint)
{
    return QByteArray("MiaoWu Workbench\n") + id.toUtf8() + '\n' + endpoint.toUtf8() + '\n' + listEndpoint.toUtf8();
}

QByteArray protectKey(const QString &key, QByteArray binding)
{
    auto secret = key.toUtf8();
    DATA_BLOB plain{static_cast<DWORD>(secret.size()),
                    reinterpret_cast<BYTE *>(secret.data())};
    DATA_BLOB encrypted{};
    DATA_BLOB scope{static_cast<DWORD>(binding.size()), reinterpret_cast<BYTE *>(binding.data())};
    const bool encryptedOk = CryptProtectData(&plain, L"MiaoWu Workbench", &scope, nullptr,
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
    static const auto providers = [] {
        initializeProviderPresets();
        QVector<WelcomeProvider> result{{{}, QString::fromUtf8(u8"暂不配置"), {}, {}, {}}};
        for (const auto *id : {"deepseek", "xiaomi.mimo", "opencode.go", "glm", "minimax", "kimi"}) {
            QFile preset(QStringLiteral(":/miaowu/providers/") + id + ".json");
            if (!preset.open(QIODevice::ReadOnly))
                continue;
            const auto data = QJsonDocument::fromJson(preset.readAll()).object();
            if (data.value("id").toString() != id || data.value("format").toInt() != 1)
                continue;
            WelcomeProvider provider{id, data.value("name").toString(), data.value("revision").toString(),
                                     data.value("status").toString(), {}};
            const auto models = data.value("models").toObject();
            for (auto item = models.constBegin(); item != models.constEnd(); ++item) {
                const auto model = item.value().toObject();
                WelcomeModel route{model.value("id").toString(), model.value("endpoint").toString(),
                                           model.value("protocol").toString(), model.value("maxOutput").toInt(),
                                           model.value("timeoutMs").toInt(), model.value("idleMs").toInt()};
                if (item.key() == "flash-current")
                    provider.models.prepend(route);
                else
                    provider.models.append(route);
            }
            result.push_back(std::move(provider));
        }
        return result;
    }();
    return providers;
}

WelcomeSetup::WelcomeSetup(QString directory, std::unique_ptr<QNetworkAccessManager> network)
    : directory_(QDir::cleanPath(std::move(directory))), catalog_(std::move(network)),
      cache_(catalog_, QDir(directory_).filePath("model-lists"))
{}

void WelcomeSetup::refreshModelLists() const
{
    if (!completed())
        return;
    for (const auto &provider : welcomeProviders())
        refreshSavedModelList(provider.id);
}

void WelcomeSetup::refreshSavedModelList(const QString &providerId) const
{
    const auto endpoint = catalog_.endpointFor(providerId).toString();
    if (endpoint.isEmpty())
        return;
    const auto row = providerConfiguration(providerId);
    const auto ref = row.value("credentialRef").toString();
    if (ref.isEmpty() || row.value("listEndpoint").toString() != endpoint)
        return;
    const auto key = credential(providerId);
    if (!key.isEmpty())
        cache_.refresh({providerId, "default", ref}, true, key,
                       [](mw::core::Result<mw::model::CatalogSnapshot>) {});
}

bool WelcomeSetup::completed() const
{
    const auto config = read(directory_ + "/config.json");
    return config && config->value("setupCompleted") == true
        && QDir::isAbsolutePath(config->value("workspace").toString());
}

QString WelcomeSetup::savedWorkspace() const
{
    const auto config = read(directory_ + "/config.json");
    return config ? config->value("workspace").toString() : QString{};
}

QString WelcomeSetup::savedProvider() const
{
    const auto config = read(directory_ + "/config.json");
    if (!config)
        return {};
    return config->value("providerSelection").toString(config->value("activeProvider").toString());
}

QJsonObject WelcomeSetup::activeChatRoute() const
{
    const auto config = read(directory_ + "/config.json");
    const auto id = config ? config->value("activeProvider").toString() : QString{};
    if (id.isEmpty() || id != savedProvider() || !completed())
        return {};
    auto row = providerConfiguration(id);
    if (row.value("model").toString().isEmpty())
        return {};
    for (const auto &provider : welcomeProviders()) {
        if (provider.id != id)
            continue;
        for (const auto &model : provider.models) {
            if (model.id == row.value("model").toString() && model.endpoint == row.value("endpoint").toString()
                && model.protocol == row.value("protocol").toString()) {
                row.insert("maxOutput", model.maxOutput);
                row.insert("timeoutMs", model.timeoutMs);
                row.insert("idleMs", model.idleMs);
                return row;
            }
        }
    }
    return {};
}

QJsonObject WelcomeSetup::providerConfiguration(const QString &providerId) const
{
    const auto stored = read(directory_ + "/provider.json");
    if (!stored)
        return {};
    const auto &providers = welcomeProviders();
    const auto entry = std::find_if(providers.begin(), providers.end(),
        [&](const WelcomeProvider &item) { return item.id == providerId; });
    if (entry == providers.end() || entry->id.isEmpty())
        return {};
    QJsonObject matched;
    for (const auto &value : stored->value("providers").toArray()) {
        const auto row = value.toObject();
        if (row.value("id").toString() != providerId)
            continue;
        if (!matched.isEmpty())
            return {};
        const auto revision = row.value("revision").toString();
        const auto model = row.value("model").toString();
        const bool legacyDeepSeek = providerId == "deepseek" && revision == "r2" && model == "deepseek-v4-flash";
        if (revision != entry->revision && !legacyDeepSeek)
            return {};
        if (!model.isEmpty()) {
            const auto route = std::find_if(entry->models.begin(), entry->models.end(), [&](const WelcomeModel &candidate) {
                return candidate.id == model && candidate.endpoint == row.value("endpoint").toString()
                    && candidate.protocol == row.value("protocol").toString();
            });
            if (route == entry->models.end())
                return {};
        } else if (!row.value("endpoint").toString().isEmpty() || !row.value("protocol").toString().isEmpty()) {
            return {};
        }
        matched = row;
    }
    return matched;
}

QByteArray WelcomeSetup::credential(const QString &providerId) const
{
    const auto row = providerConfiguration(providerId);
    if (row.isEmpty())
        return {};
#ifdef Q_OS_WIN
    const auto ref = row.value("credentialRef").toString();
    static const QRegularExpression safeRef(QStringLiteral(R"(\Acredential-[0-9a-f-]{36}\.dpapi\z)"));
    if (!safeRef.match(ref).hasMatch() || row.value("credentialProtection").toInt() != 2)
        return {};
    QFile file(QDir(directory_).filePath(ref));
    const QFileInfo info(file);
    if (info.isSymLink() || !info.isFile() || info.size() > 64 * 1024 || !file.open(QIODevice::ReadOnly))
        return {};
    auto encrypted = file.readAll();
    DATA_BLOB input{static_cast<DWORD>(encrypted.size()), reinterpret_cast<BYTE *>(encrypted.data())};
    auto binding = credentialBinding(providerId, row.value("endpoint").toString(), row.value("listEndpoint").toString());
    DATA_BLOB scope{static_cast<DWORD>(binding.size()), reinterpret_cast<BYTE *>(binding.data())};
    DATA_BLOB output{};
    if (!CryptUnprotectData(&input, nullptr, &scope, nullptr, nullptr, CRYPTPROTECT_UI_FORBIDDEN, &output))
        return {};
    const QByteArray bytes(reinterpret_cast<const char *>(output.pbData), output.cbData);
    SecureZeroMemory(output.pbData, output.cbData);
    LocalFree(output.pbData);
    return bytes;
#else
    return sessionKeys_.value(providerId);
#endif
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

QString WelcomeSetup::save(const QString &workspace, const QString &providerId, const QString &key,
                           const QString &modelId, const QString &authorizedListEndpoint, bool editing) const
{
    const auto &providers = welcomeProviders();
    const auto provider = std::find_if(providers.cbegin(), providers.cend(),
                                       [&](const auto &entry) { return entry.id == providerId; });
    if (provider == providers.cend())
        return QString::fromUtf8(u8"请选择预设提供商");

    const WelcomeModel *model = nullptr;
    if (provider->configuredPreset() || !modelId.isEmpty()) {
        const auto row = std::find_if(provider->models.begin(), provider->models.end(),
            [&](const WelcomeModel &item) { return modelId.isEmpty() || item.id == modelId; });
        if (row == provider->models.end())
            return QString::fromUtf8(u8"该模型尚无已审核的对话接入");
        model = &*row;
    }
    const bool usePreset = model != nullptr;
    const bool saveProvider = usePreset || !authorizedListEndpoint.isEmpty();
    if (!authorizedListEndpoint.isEmpty()) {
        if (catalog_.endpointFor(providerId).toString() != authorizedListEndpoint)
            return QString::fromUtf8(u8"模型列表地址需要重新确认");
    }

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
    const bool done = config->value("setupCompleted") == true
        && QDir::isAbsolutePath(config->value("workspace").toString());
    if (done && !editing)
        return {};
    if (editing && !done)
        return QString::fromUtf8(u8"请先完成首次设置");

    const auto previous = providerConfiguration(providerId);
    const auto savedRef = previous.value("credentialRef");
    const auto previousEndpoint = previous.value("endpoint").toString();
    const auto previousListEndpoint = previous.value("listEndpoint").toString();
    const bool reusable = editing && !previous.isEmpty()
        && (!model || previousEndpoint == model->endpoint)
        && (authorizedListEndpoint.isEmpty() || previousListEndpoint.isEmpty()
            || previousListEndpoint == authorizedListEndpoint);
    static const QRegularExpression validKey(R"(\A[!-~]{1,2048}\z)");
    const auto savedKey = saveProvider && key.isEmpty() && reusable ? credential(providerId) : QByteArray{};
    if (saveProvider && ((!key.isEmpty() && !validKey.match(key).hasMatch())
        || (key.isEmpty() && !authorizedListEndpoint.isEmpty() && savedKey.isEmpty())))
        return QString::fromUtf8(u8"请填写 API Key");
#ifdef Q_OS_WIN
    if (saveProvider && key.isEmpty() && savedKey.isEmpty())
        return QString::fromUtf8(u8"请填写 API Key");
#endif

    const auto path = QDir::cleanPath(editing ? config->value("workspace").toString() : workspace);
    const auto error = validateWorkspace(path, !editing && path != directory_);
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
    config->insert("providerSelection", saveProvider ? providerId : QString{});
    QSaveFile configFile(configPath);
    if (!stage(configFile, encode(*config)))
        return directoryError;

    auto nextProviders = *oldProviders;
    QString credentialPath;
    const bool removeAccount = editing && !saveProvider && !providerId.isEmpty();
    auto rows = nextProviders.value("providers").toArray();
    if (saveProvider || removeAccount) {
        for (int index = rows.size() - 1; index >= 0; --index)
            if (rows.at(index).toObject().value("id") == providerId)
                rows.removeAt(index);
    }
    if (saveProvider) {
        QJsonObject row{{"id", providerId}, {"revision", provider->revision},
                        {"model", model ? model->id : QString{}},
                        {"endpoint", model ? model->endpoint : QString{}},
                        {"protocol", model ? model->protocol : QString{}},
                        {"listEndpoint", authorizedListEndpoint}};
#ifdef Q_OS_WIN
        if (!key.isEmpty() || previousListEndpoint != authorizedListEndpoint) {
            const auto credentialRef = "credential-" + QUuid::createUuid().toString(QUuid::WithoutBraces) + ".dpapi";
            credentialPath = directory_ + "/" + credentialRef;
            QSaveFile credentialFile(credentialPath);
            const auto encrypted = protectKey(key.isEmpty() ? QString::fromUtf8(savedKey) : key,
                credentialBinding(providerId, row.value("endpoint").toString(), authorizedListEndpoint));
            if (encrypted.isEmpty() || !stage(credentialFile, encrypted) || !credentialFile.commit())
                return QString::fromUtf8(u8"无法保护并保存 API Key");
            row.insert("credentialRef", credentialRef);
        } else {
            row.insert("credentialRef", savedRef);
        }
        row.insert("credentialProtection", 2);
#else
        if (!key.isEmpty())
            row.insert("credentialRef", "session-" + QUuid::createUuid().toString(QUuid::Id128));
        else if (!savedRef.toString().isEmpty())
            row.insert("credentialRef", savedRef);
#endif
        rows.append(row);
    }
    nextProviders.insert("providers", rows);

    const bool hadProviders = QFileInfo::exists(providerPath);
    QSaveFile providerFile(providerPath);
    if (!stage(providerFile, encode(nextProviders)) || !providerFile.commit()) {
        if (!credentialPath.isEmpty())
            QFile::remove(credentialPath);
        return directoryError;
    }
    if (configFile.commit()) {
        if (!savedRef.toString().isEmpty() && (removeAccount ||
            (saveProvider && (!key.isEmpty() || previousListEndpoint != authorizedListEndpoint)))) {
            cache_.revoke({providerId, "default", savedRef.toString()});
        }
#ifndef Q_OS_WIN
        if (removeAccount)
            sessionKeys_.remove(providerId);
        if (saveProvider && !key.isEmpty())
            sessionKeys_.insert(providerId, key.toUtf8());
#endif
        return {};
    }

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
