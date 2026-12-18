#include "kernel/profile.h"
#include "kernel/generation_controller.h"
#include "core/json_value.h"

#include <QCoreApplication>
#include <QCryptographicHash>
#include <QDir>
#include <QFile>
#include <QFileInfo>
#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QRegularExpression>
#include <QStandardPaths>
#include <QUuid>
#include <cstdio>
#include <algorithm>
#include <QSysInfo>

namespace mw::kernel {
namespace {
bool matches(const QString &value, const QString &pattern)
{
    return QRegularExpression("\\A(?:"+pattern+")\\z").match(value).hasMatch();
}

bool keys(const QJsonObject &object, const QStringList &expected)
{
    const auto actual = object.keys();
    return QSet<QString>(actual.begin(),actual.end()) == QSet<QString>(expected.begin(),expected.end());
}

bool readSet(const QJsonValue &value, QSet<QString> &out)
{
    if (!value.isArray())
        return false;
    for (const auto &item : value.toArray()) {
        const auto name = item.toString();
        if (!matches(name,"[A-Za-z][A-Za-z0-9_.@-]{0,95}") || out.contains(name))
            return false;
        out.insert(name);
    }
    return true;
}

bool samePath(const QString &a, const QString &b)
{
#ifdef Q_OS_WIN
    return a.compare(b,Qt::CaseInsensitive) == 0;
#else
    return a == b;
#endif
}

bool checkFile(const QString &path, const QByteArray &sha)
{
    QFile file(path);
    QCryptographicHash hash(QCryptographicHash::Sha256);
    return matches(QString::fromLatin1(sha),"[0-9a-f]{64}") &&
        samePath(QFileInfo(path).canonicalFilePath(),path) && !QFileInfo(path).isSymLink() && QFileInfo(path).isFile() &&
        file.open(QIODevice::ReadOnly) && hash.addData(&file) && hash.result().toHex() == sha;
}

struct Program {
    QString file;
    QStringList args;
    bool writer;
    QSet<QString> secretEnv;
};

struct Profile {
    QString entry, bus;
    quint64 revision;
    QSet<QString> features;
    BusController::Plan routes;
    QList<GenerationController::PeerSpec> startup;
    QMap<QString,Program> demand;
    QMap<QString,QSet<QString>> demandFeatures;
    QSet<QString> directories;
};

QStringList arguments(const QJsonObject &options, const QString &root, const QString &data, QSet<QString> &directories, bool &valid)
{
    QStringList result;
    for (auto option = options.begin(); option != options.end(); ++option) {
        const auto spec = option.value().toObject();
        const auto value = spec.value("value").toString();
        const auto type = spec.value("type").toString();
        const bool resource = type == "resource-file";
        const bool pinned = resource && spec.contains("sha256");
        const QStringList fields = pinned ? QStringList{"type","value","sha256"} : QStringList{"type","value"};
        if (!keys(spec,fields) || !matches(option.key(),"[a-z][a-z0-9-]{0,47}") ||
            (resource && value.contains("..")) ||
            !matches(value,resource ? "[A-Za-z0-9][A-Za-z0-9_.-]{0,95}\\.[a-z0-9]{1,8}" :
                     "[A-Za-z0-9][A-Za-z0-9_-]{0,95}")) {
            valid = false;
            break;
        }
        if (!resource && type != "literal" && type != "data-child" && type != "data-directory") {
            valid = false;
            break;
        }
        const auto path = (resource ? root : data)+"/"+value;
        const QFileInfo info(path);
        if (type != "literal" && (info.isSymLink() ||
                (info.exists() && !samePath(info.canonicalFilePath(),path)))) {
            valid = false;
            break;
        }
        if (pinned && !checkFile(path,spec.value("sha256").toString().toLatin1())) {
            valid = false;
            break;
        }
        if (type == "data-directory")
            directories.insert(path);
        result << "--"+option.key()+"="+(type == "literal" ? value : path);
    }
    return result;
}

std::optional<Profile> preflight(const QJsonObject &config, const QString &root, const QString &data,
                                 const QString &configRoot)
{
#ifdef Q_OS_WIN
    const auto platform = Platform::Windows;
    const QString os = "windows", suffix = ".exe";
#else
    const auto platform = Platform::Linux;
    const QString os = "linux", suffix;
#endif
    auto *reason = "metadata";
    const auto reject = [&]() -> std::optional<Profile> {
        std::fprintf(stderr,"Profile preflight rejected: %s\n",reason);
        return {};
    };
    auto metadata=config;
    metadata.remove("stateProfile");
    if (!keys(metadata,{"format","mode","platform","entry","packages","lock"}) ||
        config.value("format").toInt() != 1 || config.value("platform").toString() != os ||
        QSysInfo::currentCpuArchitecture() != "x86_64")
        return reject();

    QList<VerifiedPackage> packages;
    QMap<QString,Program> programs;
    Policy policy;
    ScopeGrants allowed;
    QSet<QString> directories;
    const auto rows = config.value("packages").toObject();
    reason = "package, grants or parameters";
    for (auto row = rows.begin(); row != rows.end(); ++row) {
        if (!matches(row.key(),"[A-Za-z][A-Za-z0-9_-]{0,95}"))
            return reject();
        auto item = row.value().toObject();
        QSet<QString> secretEnv;
        if (item.contains("secretEnv") &&
            (!readSet(item.take("secretEnv"),secretEnv) || secretEnv.size()>32))
            return reject();
        for (const auto &variable : secretEnv)
            if (!matches(variable,"MW_MODEL_SECRET_[A-Z0-9_]{1,64}"))
                return reject();
        if (!keys(item,{"manifest","sha256","grants","options","writer"}) ||
            !item.value("options").isObject() || !item.value("writer").isBool())
            return reject();
        const auto manifest = item.value("manifest").toObject();
        const auto file = manifest.value("entry").toString();
        if (!matches(file,"[A-Za-z0-9][A-Za-z0-9_-]{0,95}"+(suffix.isEmpty() ? QString{} : QStringLiteral("\\.exe"))) ||
            !QFileInfo(root+"/"+file).isExecutable() ||
            !checkFile(root+"/"+file,item.value("sha256").toString().toLatin1()))
            return reject();

        const auto grants = item.value("grants").toObject();
        Grants grant;
        if (!keys(grants,{"call","provide","publish","subscribe"}) ||
            !readSet(grants.value("call"),grant.call) || !readSet(grants.value("provide"),grant.provide) ||
            !readSet(grants.value("publish"),grant.publish) || !readSet(grants.value("subscribe"),grant.subscribe))
            return reject();
        if (!secretEnv.isEmpty() && (row.key() == "bus" || !grant.provide.contains("model.sse@1")))
            return reject();
        const auto needs = manifest.value("needs").toObject();
        for (const auto &alias : grant.call)
            if (!needs.contains(alias))
                return reject();
        bool valid = true;
        const bool connection = row.key()=="model" || row.key()=="gateway";
        const auto args = arguments(item.value("options").toObject(),connection ? configRoot : root,
                                    data,directories,valid);
        if (!valid)
            return reject();
        packages.append({manifest.value("plugin").toString(),manifest.value("version").toString(),platform,
                         QJsonDocument(manifest).toJson(QJsonDocument::Compact),grant});
        programs.insert(row.key(),{root+"/"+file,args,item.value("writer").toBool(),secretEnv});
        policy.bySlot.insert(row.key(),grant);
        allowed.provide.unite(grant.provide);
        allowed.publish.unite(grant.publish);
        allowed.subscribe.unite(grant.subscribe);
    }
    allowed.callServices = allowed.provide;
    reason = "catalog";
    const auto loaded = Catalog::load(QJsonDocument(config.value("lock").toObject())
                                      .toJson(QJsonDocument::Compact),packages,platform);
    const auto *catalog = std::get_if<Catalog>(&loaded);
    if (!catalog || !catalog->rejectedPackages().isEmpty() || !programs.contains("bus") ||
        programs.size() != catalog->deployment().size()+1 ||
        QFileInfo(programs.value("bus").file).fileName() != catalog->bus().entry ||
        rows.value("bus").toObject().value("manifest").toObject().value("plugin").toString() != "system.bus" ||
        !programs.value("bus").args.isEmpty() || programs.value("bus").writer)
        return reject();
    const QSet<QString> supported{"events","stream"};
    for (auto scope = catalog->scopes().begin(); scope != catalog->scopes().end(); ++scope)
        policy.byScope.insert(scope.key(),allowed);
    Profile plan{config.value("entry").toString(),programs.value("bus").file,catalog->generation(),
                 catalog->bus().features & supported,Resolver::resolve(*catalog,policy),{},{},{},std::move(directories)};

    reason = "unusable slot or entry";
    for (auto it = catalog->deployment().begin(); it != catalog->deployment().end(); ++it) {
        const auto declaration = catalog->manifest(it.value());
        const auto slot = plan.routes.value(it.key());
        const auto row = rows.value(it.key()).toObject().value("manifest").toObject();
        if (!declaration || !programs.contains(it.key()) || it.key() == "bus" || slot.error ||
            row.value("plugin").toString() != it->plugin || row.value("version").toString() != it->version ||
            slot.provide != policy.bySlot.value(it.key()).provide ||
            slot.publish != policy.bySlot.value(it.key()).publish ||
            slot.subscribe != policy.bySlot.value(it.key()).subscribe)
            return reject();
        for (const auto &alias : policy.bySlot.value(it.key()).call)
            if (slot.bindings.value(alias).target.isEmpty())
                return reject();
        const auto program = programs.value(it.key());
        const auto features = plan.features & declaration->features;
        if (declaration->activation == Activation::Startup && !program.writer)
            plan.startup.append({it.key(),it.key(),program.file,program.args,features,it.key()!=plan.entry,false,program.secretEnv});
        else if (declaration->activation == Activation::Demand || declaration->activation == Activation::View) {
            plan.demand.insert(it.key(),program);
            plan.demandFeatures.insert(it.key(),features);
        } else
            return reject();
    }
    const auto entry = std::find_if(plan.startup.begin(),plan.startup.end(),[&](const auto &peer) {
        return peer.slot == plan.entry;
    });
    if (entry == plan.startup.end())
        return reject();
    return plan;
}
} // namespace

int runProfile(const QString &name, const QByteArray &digest, bool check, const QString &onlineHome)
{
    if (!matches(name,"[a-z][a-z0-9-]{0,47}"))
        return 2;
    const auto root = QFileInfo(QCoreApplication::applicationDirPath()).canonicalFilePath();
    const bool online=!onlineHome.isEmpty();
    QCoreApplication::setApplicationName(online ? QStringLiteral("MiaoWuDesktop") : QStringLiteral("MiaoWu"));
    const auto home = online ? onlineHome : QStandardPaths::writableLocation(QStandardPaths::AppLocalDataLocation);
    if (online && (!QDir::isAbsolutePath(home) || !samePath(QFileInfo(home).canonicalFilePath(),home) ||
                   !matches(name,"online-[a-f0-9]{32}")))
        return 2;
    const auto configRoot = online ? home+"/connections/"+name : root;
    const auto file = configRoot+"/profile-"+name+".json";
    QFile input(file);
    if (root.isEmpty() || QFileInfo(file).isSymLink() ||
        !samePath(QFileInfo(file).canonicalFilePath(),file) || !input.open(QIODevice::ReadOnly)) {
        std::fputs("Profile descriptor missing or outside installation\n",stderr);
        return 3;
    }
    const auto bytes = input.read(256*1024+1);
    if (bytes.size() > 256*1024 || !input.atEnd() || !matches(QString::fromLatin1(digest),"[0-9a-f]{64}") ||
        QCryptographicHash::hash(bytes,QCryptographicHash::Sha256).toHex() != digest ||
        !std::holds_alternative<core::JsonValue>(core::JsonValue::parse(bytes))) {
        std::fputs("Invalid profile or pinned digest\n",stderr);
        return 3;
    }
    const auto config = QJsonDocument::fromJson(bytes).object();
    const bool interactiveCheck=check && config.value("mode").toString()=="interactive-check";
    if (!interactiveCheck && config.value("mode").toString() != (check ? "check" : "installed"))
        return 3;
    const auto user = check ? configRoot+"/check-data" : home;
    const auto stateProfile=config.contains("stateProfile") ? config.value("stateProfile").toString() : name;
    if (!matches(stateProfile,"[a-z][a-z0-9-]{0,47}")) {
        std::fputs("Profile state identity is invalid\n",stderr);
        return 3;
    }
    const auto data = QDir::cleanPath(QDir::fromNativeSeparators(user)+"/profiles/"+stateProfile);
    const auto plan = preflight(config,root,data,configRoot);
    if (!plan)
        return 3;
    QString existing = data;
    while (!QFileInfo(existing).exists() && !QFileInfo(existing).isSymLink())
        existing = QFileInfo(existing).absolutePath();
    const QDir ancestor(existing);
    if (user.isEmpty() || !samePath(ancestor.canonicalPath(),ancestor.absolutePath())) {
        std::fputs("Profile data root missing or redirected\n",stderr);
        return 3;
    }
    if (!QDir().mkpath(data) || !samePath(QFileInfo(data).canonicalFilePath(),data)) {
        std::fputs("Cannot create profile data directory\n",stderr);
        return 3;
    }
    QLockFile lock(data+"/runtime.lock");
    lock.setStaleLockTime(0);
    if (!lock.tryLock(0)) {
        std::fputs("Profile already running\n",stderr);
        return 3;
    }

    for (const auto &path : plan->directories)
        if (!QDir().mkpath(path) || !samePath(QFileInfo(path).canonicalFilePath(),path)) {
            std::fputs("Cannot create approved profile directory\n",stderr);
            return 3;
        }

    core::SteadyClock clock;
    Supervisor supervisor(clock);
    GenerationController bus(supervisor,clock);
    auto *app = QCoreApplication::instance();
    bool ready = false, failed = false;
    quint64 firstEpoch = 0;
    for (auto it = plan->routes.begin(); it != plan->routes.end(); ++it)
        std::printf("slot %s scope %s\n",qPrintable(it.key()),qPrintable(it->scope));
    std::printf("profile %s sha256 %s\n",qPrintable(name),digest.constData());

    QObject::connect(&bus,&GenerationController::activated,app,[&](quint64 epoch) {
        std::printf("activated epoch %llu\n",static_cast<unsigned long long>(epoch));
        std::fflush(stdout);
        ready = true;
        if (!check || interactiveCheck)
            return;
        if (!firstEpoch) {
            firstEpoch = epoch;
            QTimer::singleShot(3000,app,[&] { supervisor.terminate("system.bus"); });
        } else if (epoch > firstEpoch) {
            bus.stop();
        }
    });
    QObject::connect(&bus,&GenerationController::peerUnavailable,app,[&](const QString &slot) {
        if (slot == plan->entry) {
            failed = (check && !interactiveCheck) || !ready;
            bus.stop();
        }
    });
    QObject::connect(&bus,&GenerationController::failed,app,[&](const QString &reason) {
        failed = true;
        std::fprintf(stderr,"Profile failed: %s\n",qPrintable(reason));
        app->exit(1);
    });
    QTimer reaping;
    reaping.setInterval(25);
    QObject::connect(&bus,&GenerationController::stopped,app,[&] { reaping.start(); });
    QObject::connect(&reaping,&QTimer::timeout,app,[&] {
        bool residual = supervisor.contains("system.bus");
        for (const auto &slot : plan->routes.keys())
            residual |= supervisor.contains(slot);
        if (residual)
            return;
        std::puts("stopped residual=0");
        app->exit(!failed && ready && !residual && (!check || bus.epoch()>firstEpoch) ? 0 : 1);
    });
    for (auto it = plan->demand.begin(); it != plan->demand.end(); ++it)
        bus.setDemandProgram(it.key(),it->file,it->args,plan->demandFeatures.value(it.key()),it->writer,it->secretEnv);
    if (!std::holds_alternative<std::monostate>(bus.start(plan->bus,"profile-"+QUuid::createUuid().toString(QUuid::WithoutBraces),
                    plan->features,plan->routes,plan->revision,plan->startup)))
        return 1;
    if (failed)
        return 1;
    if (check)
        QTimer::singleShot(interactiveCheck ? 360000 : 30000,app,[&] { failed = true; bus.stop(); });
    return app->exec();
}
} // namespace mw::kernel
