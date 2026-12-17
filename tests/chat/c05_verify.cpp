#include <QCoreApplication>
#include <QCryptographicHash>
#include <QDir>
#include <QElapsedTimer>
#include <QFile>
#include <QFileInfo>
#include <QJsonDocument>
#include <QJsonObject>
#include <QProcess>
#include <QSaveFile>
#include <QStandardPaths>
#include <QTemporaryDir>
#include <QThread>
#include <QUuid>

#include <cstdio>
#include <functional>
#include <stdexcept>

namespace {
QByteArray read(const QString &path)
{
    QFile file(path);
    return file.open(QIODevice::ReadOnly) ? file.readAll() : QByteArray{};
}

QByteArray hash(const QByteArray &data)
{
    return QCryptographicHash::hash(data,QCryptographicHash::Sha256).toHex();
}

void require(bool condition,const char *reason)
{
    if (!condition)
        throw std::runtime_error(reason);
}

void write(const QString &name,const QByteArray &bytes)
{
    QSaveFile file(name);
    require(file.open(QIODevice::WriteOnly) && file.write(bytes) == bytes.size() && file.commit(),"cannot write control file");
}

class Proof {
public:
    explicit Proof(QString root) : root_(std::move(root)), dataHome_(root_+"/c05-data-XXXXXX")
    {
        require(dataHome_.isValid(),"cannot isolate acceptance data");
#ifndef Q_OS_WIN
        qputenv("XDG_DATA_HOME",QFile::encodeName(dataHome_.path()));
#endif
        name_ = "c05-qa-"+QUuid::createUuid().toString(QUuid::Id128);
        const auto parent = QStandardPaths::writableLocation(QStandardPaths::AppLocalDataLocation);
        require(!parent.isEmpty(),"missing application data path");
        data_ = parent+"/profiles/"+name_;
        control_ = data_+"/controls/personal.";
        journal_ = data_+"/sessions/v1/personal/main.jsonl";
        profile_ = root_+"/profile-"+name_+".json";
        require(!QFileInfo::exists(data_) && !QFileInfo::exists(profile_),"acceptance data already exists");
        process_.setWorkingDirectory(root_);
        auto environment = QProcessEnvironment::systemEnvironment();
        environment.insert("MW_MODEL_SECRET_C05_QA","c05-secret-must-not-be-logged");
#ifdef Q_OS_WIN
        environment.insert("QT_QPA_PLATFORM","windows");
        const auto system = environment.value("SystemRoot");
        environment.insert("PATH",root_+";"+system+"/System32;"+system);
#else
        environment.insert("QT_QPA_PLATFORM","xcb");
        environment.insert("PATH","/usr/bin:/bin");
#endif
        process_.setProcessEnvironment(environment);
    }

    ~Proof()
    {
        if (interactive_)
            QFile::remove(control_+"page-test");
        if (process_.state()!=QProcess::NotRunning) {
            if (QFileInfo::exists(data_+"/controls")) {
                QFile request(control_+"command-close");
                if (request.open(QIODevice::WriteOnly))
                    request.write("close");
            }
            if (!process_.waitForFinished(3000)) {
                process_.kill();
                process_.waitForFinished(5000);
            }
        }
        QFile::remove(profile_);
    }

    void pageAction(const QByteArray &command)
    {
        write(control_+"page-test",command);
        if (!wait([&] { return read(control_+"page-match")==command; },30000)) {
            std::fprintf(stderr,"action failed %s\n",command.constData());
            require(false,"page action failed");
        }
        QFile::remove(control_+"page-test");
        QFile::remove(control_+"page-match");
    }

    QJsonObject tool(const QString &name,const QStringList &args)
    {
        QProcess p;
        p.setWorkingDirectory(root_);
        p.start(exe(name),args);
        require(p.waitForFinished(30000) && p.exitCode()==0,"project maintenance failed");
        return QJsonDocument::fromJson(p.readAllStandardOutput()).object();
    }

    void project()
    {
        interactive_=true;
        const auto scope=QStringLiteral("p-")+QString(32,'a');
        data_=root_+"/check-data/profiles/"+name_;
        control_=data_+"/controls/"+scope+".";
        const auto storage=data_+"/sessions";
        const auto state=data_+"/state";
        journal_=storage+"/v1/"+scope+"/main.jsonl";
        require(!QFileInfo::exists(data_) && QDir().mkpath(state) &&
                QDir().mkpath(QFileInfo(journal_).absolutePath()),"cannot prepare project data");
        const auto doc=data_+"/example.txt";
        write(doc,"Project colour: saffron");
        const auto revision=tool("mw_knowledge",{"put",state,scope,"colour","new",doc}).value("revision").toString();
        write(doc,"Project style: compact");
        tool("mw_memory",{"put",state,scope,"style","new",doc});
        auto seed=[&](int last) {
            for (int seq=rows_+1;seq<=last;++seq) {
                const auto number=QString::number(seq);
                QString text="OK";
                if (seq==1)
                    text="Keep the project code 42.";
                else if (seq==13)
                    text="Correction: the new project code is 43.";
                else if (seq==5)
                    text="Pending: deliver the draft.";
                else if (seq%2 && seq>=7 && seq<=19)
                    text=QStringLiteral(" 1234").repeated(700);
                QJsonObject row{{"seq",number},{"sessionId","main"},{"turnId","seed"+QString::number((seq+1)/2)},
                                {"operationId","op"+number},{"kind",seq%2 ? "user" : "assistant"},{"text",text}};
                snapshot_+=QJsonDocument(row).toJson(QJsonDocument::Compact)+'\n';
            }
            rows_=last;
            write(journal_,snapshot_);
        };
        seed(32);
        start("project");
        pageAction("input|page|message|knowledge|colour");
        pageAction("observe|page|citation|saffron");
        tool("mw_knowledge",{"revoke",state,scope,"colour",revision});
        pageAction(QString::fromUtf8(u8"observe|page|citation|未找到有效来源").toUtf8());
        pageAction("input|page|message|memory|style");
        pageAction("observe|page|citation|compact");
        pageAction("input|page|message|fork|branch 4");
        pageAction("observe|page|sessionName|branch");
        pageAction("input|page|message|directory|list");
        pageAction("observe|page|status|branch");
        pageAction("input|page|message|selectSession|main");
        pageAction("observe|page|sessionName|main");
        require(!turn("compact-1",QString::fromUtf8(u8"只回复一个字：好")).isEmpty(),"first context turn failed");
        stop();
        const auto first=read(journal_+".checkpoint");
        require(first.contains("#13 Correction") && first.contains("#5 Pending") &&
                first.contains("#1 Keep") && !first.contains("saffron"),"context validation failed");
        seed(48);
        start("project");
        require(!turn("compact-2",QString::fromUtf8(u8"只回复一个字：是")).isEmpty(),"second context turn failed");
        stop();
        const auto second=read(journal_+".checkpoint");
        require(second!=first && second.contains("#13 Correction") && second.contains("#5 Pending") &&
                second.contains("#1 Keep") && !second.contains("saffron"),"checkpoint stale");
        const auto bundle=data_+"/export.json";
        tool("mw_session_backup",{"export","project",scope,storage,bundle,state});
        const auto before=data_+"-before";
        require(QDir().rename(data_,before),"stage recovery");
        tool("mw_session_backup",{"restore-profile","project",scope,before+"/export.json",data_});
        start("project");
        pageAction("observe|page|history|Pending");
        pageAction("input|page|message|memory|style");
        pageAction("observe|page|citation|compact");
        require(!turn("recovered",QString::fromUtf8(u8"只回复一个字：好")).isEmpty(),"recovered chat failed");
        stop();
        for (const auto &directory : {data_,before}) {
            QElapsedTimer elapsed;
            elapsed.start();
            while (QFileInfo::exists(directory) && !QDir(directory).removeRecursively()) {
                require(elapsed.elapsed()<5000,"cannot release project data");
                QThread::msleep(100);
            }
        }
        std::puts("E project PASS");
    }

    void extensions()
    {
        interactive_=true;
        data_=root_+"/check-data/profiles/"+name_;
        control_=data_+"/controls/personal.";
        journal_=data_+"/sessions/v1/personal/main.jsonl";
        require(!QFileInfo::exists(data_),"test directory already exists");
        require(QDir().mkpath(data_+"/controls"),"cannot create isolated control directory");
        smoke();
        start("base");
        require(!turn("original",QString::fromUtf8(u8"只回复一个字：好")).isEmpty(),"empty initial answer");
        stop();
        start("help");
        require(!turn("help",QString::fromUtf8(u8"只回复一个字：是")).isEmpty(),"empty help answer");
        stop();
        start("direct");
        require(!turn("direct",QString::fromUtf8(u8"只回复一个字：对")).isEmpty(),"empty direct answer");
        stop();
        auto action=[this](const QByteArray &command) { pageAction(command); };
        start("search");
        action("open|search");
        action(QString::fromUtf8(u8"input|search|query|search|只回复").toUtf8());
        action("observe|search|matches|#1");
        stop();
        start("viewer");
        action("open|viewer");
        action("observe|viewer|document|DE-M1");
        stop();
        start("search");
        action("open|search");
        stop();
        start("base");
        require(!turn("rollback",QString::fromUtf8(u8"只回复一个字：好")).isEmpty(),"empty rollback answer");
        stop();
        require(rows_==8 && read(journal_)==snapshot_,"history changed on rollback");
        require(QDir(data_).removeRecursively(),"cannot release test data");
        std::puts("D lifecycle PASS");
    }

    void run()
    {
        smoke();
        checkDelta("model","model","c05_model_fixture");
        checkDelta("agent","agent","c05_agent_fixture");
        checkDelta("bad-model","model","mw_model_local");
        checkDelta("bad-agent","agent","mw_agent_default");
        const auto first = QString::fromUtf8(u8"请记住我的猫叫小橘。请回复这只猫的名字。");
        const auto recall = QString::fromUtf8(u8"刚才我说猫叫什么？只回复名字。");
        const auto cat = QString::fromUtf8(u8"小橘");
        const auto marker = QString::fromUtf8(u8"【验收助手】");
        const auto fixtureCount = QString::fromUtf8(u8"输入条数 5");

        start("base");
        require(turn("base-1",first).contains(cat),"unexpected first real answer");
        require(turn("base-2",recall).contains(cat),"real model did not retain the first turn");
        stop();

        start("model");
        require(turn("model-swap",QString::fromUtf8(u8"模型替换验证")).contains(fixtureCount),
                "replacement model did not read two prior turns");
        require(turn("model-crash","C05-model-exit","failed").isEmpty(),"fault saved a partial answer");
        stop();

        rejected("bad-model");
        start("base");
        const auto restored = turn("model-rollback",QString::fromUtf8(u8"请只回复：好的。"));
        require(!restored.isEmpty() && !restored.contains(fixtureCount),"real model rollback answer missing");
        stop();

        start("agent");
        const auto alternate = turn("agent-swap",recall);
        require(alternate.startsWith(marker) && alternate.contains(cat),"replacement agent did not recover the fact from the journal");
        stop();

        rejected("bad-agent");
        start("base");
        require(turn("cancel",QString::fromUtf8(u8"请详细介绍猫的习性。"),"cancelled").isEmpty(),"cancel saved a partial answer");
        const auto final = turn("agent-rollback",QString::fromUtf8(u8"请只回复：好。"));
        require(!final.isEmpty() && !final.contains(marker),"original agent did not deliver the final answer");
        stop();

        start("base");
        stop();
        require(rows_==16 && read(journal_)==snapshot_,"unexpected operations after reopen");
        std::printf("journal rows=%d user=8 assistant=6 failed=1 cancelled=1 sha256=%s\n",
                    rows_,hash(snapshot_).constData());
        require(QDir(data_).removeRecursively(),"cannot remove isolated acceptance state");
        std::puts("C05=PASS");
    }

private:
    QString exe(const QString &name) const
    {
#ifdef Q_OS_WIN
        return root_+"/"+name+".exe";
#else
        return root_+"/"+name;
#endif
    }

    QByteArray config(const QString &name) const { return read(root_+"/qa/"+name+".json"); }

    void checkDelta(const QString &candidate,const QString &slot,const QString &executable)
    {
        auto base = QJsonDocument::fromJson(config("base")).object();
        auto changed = QJsonDocument::fromJson(config(candidate)).object();
        auto basePackages = base.take("packages").toObject(), changedPackages = changed.take("packages").toObject();
        auto baseLock = base.take("lock").toObject(), changedLock = changed.take("lock").toObject();
        auto baseSlots = baseLock.take("slots").toObject(), changedSlots = changedLock.take("slots").toObject();
        const auto oldRow = basePackages.take(slot).toObject(), newRow = changedPackages.take(slot).toObject();
        const auto oldSlot = baseSlots.take(slot).toObject(), newSlot = changedSlots.take(slot).toObject();
        require(!oldRow.isEmpty() && !newRow.isEmpty() && !oldSlot.isEmpty() && !newSlot.isEmpty() &&
                oldSlot!=newSlot && base==changed && basePackages==changedPackages &&
                baseLock==changedLock && baseSlots==changedSlots,"profile differs outside its slot whitelist");
        const auto entry = newRow.value("manifest").toObject().value("entry").toString();
        require(entry==QFileInfo(exe(executable)).fileName(),"unexpected executable in candidate");
        const auto oldHash = oldRow.value("sha256").toString().toLatin1();
        const auto newHash = newRow.value("sha256").toString().toLatin1();
        require(newHash==hash(read(exe(executable))),"candidate executable hash mismatch");
        if (!candidate.startsWith("bad-"))
            require(newHash!=oldHash,"replacement executable has same digest");
        std::printf("whitelist %s slot=%s before=%s after=%s\n",qPrintable(candidate),qPrintable(slot),
                    oldHash.constData(),newHash.constData());
    }

    void collect()
    {
        output_+=process_.readAllStandardOutput();
        errors_+=process_.readAllStandardError();
        require(output_.size()+errors_.size()<65536,"candidate logs exceeded bound");
    }

    bool wait(const std::function<bool()> &condition,int timeout)
    {
        QElapsedTimer clock;
        clock.start();
        do {
            collect();
            if (condition())
                return true;
            process_.waitForReadyRead(45);
        } while (process_.state()!=QProcess::NotRunning && clock.elapsed()<timeout);
        collect();
        return condition();
    }

    void clearControls()
    {
        for (const auto *file : {"command-echo1","command-close","command-cancel","ready"})
            QFile::remove(control_+file);
    }

    void launch(const QString &candidate)
    {
        require(process_.state()==QProcess::NotRunning && read(journal_)==snapshot_,"launch with unexpected live process or journal");
        clearControls();
        auto descriptor = config(candidate);
        require(!descriptor.isEmpty(),"missing candidate descriptor");
        if (interactive_) {
            auto profile=QJsonDocument::fromJson(descriptor).object();
            profile.insert("mode","interactive-check");
            descriptor=QJsonDocument(profile).toJson(QJsonDocument::Compact);
        }
        write(profile_,descriptor);
        output_.clear();
        errors_.clear();
        process_.start(exe("MiaoWu"),{interactive_ ? "--check-profile" : "--profile",name_,QString::fromLatin1(hash(descriptor))});
        require(process_.waitForStarted(10000),"launcher did not start");
        std::printf("profile %s sha256=%s journal_before=%d\n",qPrintable(candidate),hash(descriptor).constData(),rows_);
        std::fflush(stdout);
    }

    void start(const QString &candidate)
    {
        launch(candidate);
        if (!wait([this] { return output_.contains("activated epoch") && QFileInfo::exists(control_+"ready"); },20000)) {
            std::fprintf(stderr,"native startup: %s %s\n",output_.constData(),errors_.constData());
            require(false,"native page did not mount");
        }
        require(read(journal_)==snapshot_,"starting the profile replayed the journal");
    }

    void rejected(const QString &candidate)
    {
        launch(candidate);
        require(process_.waitForFinished(15000) && process_.exitCode()==3,"incorrect version was not rejected");
        collect();
        require(!output_.contains("activated epoch") && read(journal_)==snapshot_,"invalid candidate altered state");
        checkLogs();
        std::printf("rejected %s exit=3 journal_unchanged=%d\n",qPrintable(candidate),rows_);
    }

    void stop()
    {
        write(control_+"command-close","close");
        require(process_.waitForFinished(25000) && process_.exitCode()==0,"native profile shutdown failed");
        collect();
        require(output_.contains("stopped residual=0") && read(journal_)==snapshot_,"residual process or duplicate journal row");
        checkLogs();
        std::puts("native exit=0 residual=0");
    }

    void checkLogs()
    {
        const auto transcript = output_+errors_+read(control_+"trace");
        require(!transcript.contains("c05-secret-must-not-be-logged"),"credential in runtime logs");
        for (const auto &phrase : prompts_)
            require(!transcript.contains(phrase),"user content in runtime logs");
        const auto marker = QString::fromUtf8(u8"小橘").toUtf8();
        require(!transcript.contains(marker),"answer content in runtime logs");
    }

    QString turn(const char *label,const QString &question,const QString &kind = "assistant")
    {
        prompts_.append(question.toUtf8());
        QElapsedTimer timer;
        timer.start();
        write(control_+"command-echo1","echo:"+question.toUtf8());
        const auto observed = [&](int count) { return read(journal_).count('\n') >= count; };
        require(wait([&] { return observed(rows_+1); },16000),"user turn did not persist");
        if (kind=="cancelled")
            write(control_+"command-cancel","cancel");
        require(wait([&] { return observed(rows_+2); },125000),"turn terminal did not persist");
        QFile::remove(control_+"command-echo1");
        QFile::remove(control_+"command-cancel");
        const auto bytes = read(journal_);
        require(bytes.startsWith(snapshot_) && bytes.endsWith('\n') && bytes.count('\n')==rows_+2,
                "journal was rewritten or a turn was duplicated");
        const auto lines = bytes.mid(snapshot_.size()).split('\n');
        const auto user = QJsonDocument::fromJson(lines.at(0)).object();
        const auto end = QJsonDocument::fromJson(lines.at(1)).object();
        const auto id = user.value("turnId").toString();
        require(!id.isEmpty() && !turns_.contains(id) && id==end.value("turnId").toString() &&
                user.value("operationId")==id+"-user" && end.value("operationId")==id+"-end" &&
                user.value("seq")==QString::number(rows_+1) && end.value("seq")==QString::number(rows_+2) &&
                user.value("kind")=="user" && user.value("text")==question && end.value("kind")==kind,
                "unexpected turn identity, payload or terminal");
        turns_.append(id);
        snapshot_=bytes;
        rows_+=2;
        std::printf("turn %s terminal=%s count=%d ms=%lld\n",label,qPrintable(kind),rows_,static_cast<long long>(timer.elapsed()));
        std::fflush(stdout);
        return end.value("text").toString();
    }

    void smoke()
    {
        process_.start(exe("mw_desktop"),{"--check-surface"});
        require(process_.waitForStarted(10000) && process_.waitForFinished(15000) && process_.exitCode()==0,
                "native surface prerequisite failed");
        const auto result = process_.readAllStandardOutput();
        require(result.contains("Surface Widgets smoke passed") && result.contains("Chinese glyphs: 2/2"),
                "native surface or Chinese font not verified");
        std::printf("%s",result.constData());
    }

    QString root_,name_,data_,control_,profile_,journal_;
    QTemporaryDir dataHome_;
    QProcess process_;
    QByteArray output_,errors_,snapshot_;
    QList<QByteArray> prompts_;
    QStringList turns_;
    int rows_ = 0;
    bool interactive_ = false;
};
}

int main(int argc,char **argv)
{
    QCoreApplication app(argc,argv);
    QCoreApplication::setApplicationName("MiaoWu");
    try {
        const bool extensions=argc==3 && app.arguments().at(2)=="--extensions";
        const bool project=argc==3 && app.arguments().at(2)=="--project";
        require(argc==2 || extensions || project,"usage: c05_verify ACCEPTANCE_DIRECTORY [--extensions|--project]");
        const auto directory = QFileInfo(app.arguments().at(1)).canonicalFilePath();
        require(!directory.isEmpty(),"acceptance directory missing");
        Proof proof(directory);
        if (project)
            proof.project();
        else if (extensions)
            proof.extensions();
        else
            proof.run();
        return 0;
    } catch (const std::exception &error) {
        std::fprintf(stderr,"C05=FAIL %s\n",error.what());
        return 1;
    }
}
