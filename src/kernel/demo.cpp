#include "kernel/demo.h"
#include "kernel/generation_controller.h"

#include <QCoreApplication>
#include <QDir>
#include <QFile>
#include <QSaveFile>
#include <QTemporaryDir>
#include <QUuid>
#include <cstdio>

namespace mw::kernel {
using namespace core;
namespace {
QString executable(const QString &base)
{
#ifdef Q_OS_WIN
    return QCoreApplication::applicationDirPath()+"/"+base+".exe";
#else
    return QCoreApplication::applicationDirPath()+"/"+base;
#endif
}

QByteArray read(const QString &path)
{
    QFile file(path);
    return file.open(QIODevice::ReadOnly) ? file.readAll() : QByteArray{};
}

bool save(const QString &path,const QByteArray &data)
{
    QSaveFile file(path);
    return file.open(QIODevice::WriteOnly) && file.write(data) == data.size() && file.commit();
}

Result<BusController::Plan> demoPlan()
{
#ifdef Q_OS_WIN
    const auto platform = Platform::Windows;
#else
    const auto platform = Platform::Linux;
#endif
    const Grants desktop{{"page"},{"ui.surface@1"},{},{"system.offline"}};
    const Grants page{{"surface","echo"},{"ui.view.demo@1"},{},{}};
    const Grants echo{{},{"demo.echo@1"},{},{}};
    struct PackageSpec { QString name,plugin; Grants ceiling; };
    const QList<PackageSpec> specs{
        {"bus","system.bus",{}},{"desktop","ui.desktop",desktop},
        {"page","demo.page",page},{"echo","demo.echo",echo}};
    QList<VerifiedPackage> packages;
    for (const auto &spec : specs)
        packages.append({spec.plugin,"1.0.0",platform,read(":/demo/"+spec.name+".json"),spec.ceiling});
    const auto result = Catalog::load(read(":/demo/lock.json"),packages,platform);
    if (const auto *error = std::get_if<Error>(&result))
        return *error;
    const auto &catalog = std::get<Catalog>(result);
    Policy policy;
    for (auto it = catalog.scopes().cbegin(); it != catalog.scopes().cend(); ++it)
        policy.byScope.insert(it.key(),{{"ui.surface@1","ui.view.demo@1","demo.echo@1"},
            {"ui.surface@1","ui.view.demo@1","demo.echo@1"},{},{"system.offline"}});
    for (auto it = catalog.deployment().cbegin(); it != catalog.deployment().cend(); ++it)
        if (const auto *grant = catalog.ceiling(it.value()))
            policy.bySlot.insert(it.key(),*grant);
    auto plan = Resolver::resolve(catalog,policy);
    if (plan.size() != 6)
        return Error{ErrorCode::Invalid,QStringLiteral("Demo requires six workspace slots")};
    for (const auto &entry : plan) {
        if (entry.error)
            return Error{*entry.error,QStringLiteral("Demo catalog rejected")};
        for (const auto &binding : entry.bindings)
            if (binding.target.isEmpty() || plan.value(binding.target).scope != entry.scope)
                return Error{ErrorCode::Denied,QStringLiteral("Demo binding not confined to workspace")};
    }
    return plan;
}

class DemoCheck {
public:
    DemoCheck(Supervisor &supervisor,QString directory) : supervisor_(supervisor),dir_(std::move(directory)) {}
    bool valid() const { return !dir_.isEmpty(); }
    bool complete() const { return complete_; }
    void timeout() const
    {
        for (const auto &side : {QString("A"),QString("B")})
            std::fprintf(stderr,"ws%s desktop=%d page=%d echo=%d ready=%d reply1=%d reply2=%d trace=[%s]\n",
                qPrintable(side),up("desktop",side),up("page",side),up("echo",side),
                read(path(side,"ready")) == "mounted",read(path(side,"reply1")).size(),
                read(path(side,"reply2")).size(),read(path(side,"trace")).constData());
        std::fprintf(stderr,"A12 demo deadline exceeded at step %d\n",step_);
    }

    void poll(bool rebuild)
    {
        switch (step_) {
        case 0:
            if (!up("desktop","A") || !up("desktop","B"))
                return;
            if (up("page","A") || up("page","B") || up("echo","A") || up("echo","B")) {
                reject("Workspace plugins started before navigation");
                return;
            }
            if (command("A","open","open") && command("B","open","open"))
                ++step_;
            break;
        case 1:
            if (read(path("A","ready")) != "mounted" || read(path("B","ready")) != "mounted")
                return;
            if (!up("page","A") || !up("page","B") || up("echo","A") || up("echo","B")) {
                reject("Echo service did not start on demand");
                return;
            }
            if (command("A","echo1",QByteArray("echo:")+firstA()) && command("B","echo1",QByteArray("echo:")+firstB()))
                ++step_;
            break;
        case 2:
            if (read(path("A","reply1")) != firstA() || read(path("B","reply1")) != firstB())
                return;
            if (!up("echo","A") || !up("echo","B")) {
                reject("Echo slot did not stay available");
                return;
            }
            std::puts("A12 first: independent Chinese echo in wsA and wsB");
            if (rebuild) {
                step_ = 6;
                supervisor_.terminate("system.bus");
                return;
            }
            if (command("A","close","close"))
                ++step_;
            break;
        case 6:
            if (read(path("A","rebuilt")) != firstA() || read(path("B","rebuilt")) != firstB())
                return;
            std::puts("A14 rebuilt: both new views restored draft and answer");
            if (command("A","close","close"))
                step_ = 3;
            break;
        case 3:
            if (up("desktop","A") || up("page","A") || up("echo","A"))
                return;
            if (!up("desktop","B") || !up("page","B") || !up("echo","B")) {
                reject("Closing wsA affected wsB");
                return;
            }
            if (command("B","echo2",QByteArray("echo:")+secondB()))
                ++step_;
            break;
        case 4:
            if (read(path("B","reply2")) != secondB())
                return;
            if (read(path("A","reply1")) != firstA() || up("desktop","A") ||
                up("page","A") || up("echo","A")) {
                reject("Closed workspace resumed activity");
                return;
            }
            std::puts("A12 second: wsA reaped, wsB echoed again");
            complete_ = command("B","close","close");
            ++step_;
            break;
        }
    }

private:
    QString path(const QString &suffix,const QString &ext) const { return dir_+"/ws"+suffix+"."+ext; }
    bool up(const QString &role,const QString &suffix) const { return supervisor_.contains(role+suffix); }
    static QByteArray firstA() { return QByteArray(u8"甲工作区 <b>原样</b>"); }
    static QByteArray firstB() { return QByteArray(u8"乙工作区 & 独立"); }
    static QByteArray secondB() { return QByteArray(u8"乙侧继续回声"); }
    bool command(const QString &scope,const QString &phase,const QByteArray &data)
    {
        if (save(path(scope,"command-"+phase),data))
            return true;
        reject("Cannot write test command");
        return false;
    }
    void reject(const char *message)
    {
        std::fprintf(stderr,"A12: %s (step %d)\n",message,step_);
        QCoreApplication::exit(1);
    }

    Supervisor &supervisor_;
    QString dir_;
    int step_ = 0;
    bool complete_ = false;
};
} // namespace

int runDemo(bool check,bool rebuild,bool panels)
{
    const auto result = demoPlan();
    if (const auto *error = std::get_if<Error>(&result)) {
        std::fprintf(stderr,"Demo plan: %s\n",qPrintable(error->message));
        return 1;
    }
    const auto testData = check ? std::make_unique<QTemporaryDir>(QDir::current().filePath("demo-check-XXXXXX")) : nullptr;
    SteadyClock clock;
    Supervisor supervisor(clock);
    if (check)
        QObject::connect(&supervisor,&Supervisor::failed,&supervisor,
            [](const QString &slot,const QString &code,const QString &reason) {
                std::fprintf(stderr,"demo supervisor %s %s %s\n",qPrintable(slot),qPrintable(code),qPrintable(reason));
            });
    DemoCheck smoke(supervisor,testData && testData->isValid() ? testData->path() : QString{});
    if (check && !smoke.valid())
        return 1;

    GenerationController bus(supervisor,clock);
    QSet<QString> openWorkspaces{"wsA","wsB"};
    QList<GenerationController::PeerSpec> peers;
    const QSet<QString> features{"events","stream"};
    for (const auto &suffix : {QString("A"),QString("B")}) {
        QStringList args{"--workspace=ws"+suffix};
        if (panels)
            args.append("--surface-panels");
        if (check)
            args.append("--check-dir="+testData->path());
        peers.append({"desktop"+suffix,"desktopProc"+suffix,executable("mw_desktop"),args,features,false});
        bus.setDemandProgram("page"+suffix,executable("mw_demo_page"),{},features);
        bus.setDemandProgram("echo"+suffix,executable("mw_demo_echo"),{},features);
    }
    auto *app = QCoreApplication::instance();
    QTimer timer;
    QObject::connect(&timer,&QTimer::timeout,app,[&] { smoke.poll(rebuild); });
    QObject::connect(&bus,&GenerationController::activated,app,[&] {
        if (check && !timer.isActive())
            timer.start(40);
    });
    QObject::connect(&bus,&GenerationController::peerUnavailable,app,[&](const QString &slot) {
        if (!slot.startsWith("desktop"))
            return;
        const auto scope = "ws"+slot.right(1);
        if (!openWorkspaces.remove(scope))
            return;
        if (!std::holds_alternative<std::monostate>(bus.closeWorkspace(scope))) {
            QCoreApplication::exit(1);
            return;
        }
        if (openWorkspaces.isEmpty()) {
            timer.stop();
            bus.stop();
        }
    });
    QObject::connect(&bus,&GenerationController::failed,app,[&](const QString &reason) {
        std::fprintf(stderr,"Demo bus: %s\n",qPrintable(reason));
        QCoreApplication::exit(1);
    });
    QObject::connect(&bus,&GenerationController::stopped,app,[&] {
        QCoreApplication::exit(!check || smoke.complete() ? 0 : 1);
    });
    const auto run = QStringLiteral("demo-")+QUuid::createUuid().toString(QUuid::WithoutBraces);
    if (!std::holds_alternative<std::monostate>(bus.start(executable("mw_system_bus"),run,features,
                                                        std::get<BusController::Plan>(result),1,peers)))
        return 1;
    if (check)
        QTimer::singleShot(90000,app,[&] { smoke.timeout(); QCoreApplication::exit(1); });
    return QCoreApplication::exec();
}
} // namespace mw::kernel
