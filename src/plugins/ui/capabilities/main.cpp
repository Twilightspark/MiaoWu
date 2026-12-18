#include "core/json_value.h"

#include <QApplication>
#include <QCloseEvent>
#include <QCryptographicHash>
#include <QDirIterator>
#include <QFileDialog>
#include <QFormLayout>
#include <QCheckBox>
#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QLabel>
#include <QLineEdit>
#include <QPlainTextEdit>
#include <QProcess>
#include <QPushButton>
#include <QRegularExpression>
#include <QSet>
#include <QTreeWidget>
#include <cstdio>

namespace {
using mw::core::JsonValue;

#ifdef Q_OS_WIN
const QString launcherName="MiaoWu.exe";
const QString nativePlatform="windows";
#else
const QString launcherName="MiaoWu";
const QString nativePlatform="linux";
#endif

struct Candidate {
    QDir directory;
    QString profile;
    QString profileDigest;
    QJsonObject descriptor;
};

bool matches(const QString &text,const QString &pattern)
{
    return QRegularExpression(QStringLiteral("\\A(?:")+pattern+QStringLiteral(")\\z")).match(text).hasMatch();
}

bool ordinaryFile(const QDir &root,const QString &name)
{
    if (!matches(name,QStringLiteral("[A-Za-z0-9_.+-]+(?:/[A-Za-z0-9_.+-]+)*")))
        return false;
    const auto pieces=name.split('/');
    if (pieces.contains(".") || pieces.contains(".."))
        return false;
    const QFileInfo info(root.filePath(name));
    return !info.isSymLink() && info.isFile() && info.canonicalFilePath()==info.absoluteFilePath();
}

bool hasDigest(QIODevice &input,const QString &digest)
{
    QCryptographicHash hash(QCryptographicHash::Sha256);
    return matches(digest,"[0-9a-f]{64}") && hash.addData(&input) &&
           QString::fromLatin1(hash.result().toHex())==digest;
}

QJsonObject readApproved(const QDir &root,const QString &name,const QString &digest)
{
    if (!ordinaryFile(root,name))
        return {};
    QFile file(root.filePath(name));
    if (!file.open(QIODevice::ReadOnly) || file.size()>256*1024)
        return {};
    const auto bytes=file.read(256*1024+1);
    if (bytes.size()>256*1024 || !file.atEnd() || !matches(digest,"[0-9a-f]{64}") ||
        QString::fromLatin1(QCryptographicHash::hash(bytes,QCryptographicHash::Sha256).toHex())!=digest ||
        !std::holds_alternative<JsonValue>(JsonValue::parse(bytes)))
        return {};
    return QJsonDocument::fromJson(bytes).object();
}

QString checkCandidate(const QString &directory,const QString &profile,const QString &approval,Candidate &result)
{
    const QFileInfo path(directory);
    const auto canonical=path.canonicalFilePath();
    if (!path.isDir() || path.isSymLink() || canonical.isEmpty() || canonical.startsWith("//"))
        return QObject::tr("Choose a local candidate directory.");
    if (!matches(profile,"[a-z0-9][a-z0-9-]{0,47}"))
        return QObject::tr("Invalid profile name.");
    const QDir root(canonical);
    const auto manifest=readApproved(root,"candidate.json",approval);
    if (manifest.value("format").toInt()!=1 || manifest.value("wire").toString()!="MW/2")
        return QObject::tr("Candidate manifest failed validation.");
    if (manifest.value("platform").toString()!=nativePlatform)
        return QObject::tr("Candidate targets a different platform.");
    const auto profiles=manifest.value("profiles").toObject();
    auto profileDigest=profiles.value(profile).toString();
    if (profileDigest.isEmpty() && profile=="c05-trial" && manifest.value("candidate").toString()=="offline-trial")
        profileDigest=profiles.value("default").toString();
    const auto inventory=manifest.value("programs_and_resources").toObject();
    const auto profileName="profile-"+profile+".json";
    if (profileDigest.isEmpty() || inventory.value(profileName).toString()!=profileDigest ||
        !inventory.contains(launcherName))
        return QObject::tr("The selected profile or launcher is missing from the inventory.");
    QSet<QString> allowed{"candidate.json","SHA256SUMS.txt"};
    const auto verifyFile=[&](const QString &name,const QString &digest) {
        if (!ordinaryFile(root,name))
            return false;
        QFile file(root.filePath(name));
        if (!file.open(QIODevice::ReadOnly) || !hasDigest(file,digest))
            return false;
        allowed.insert(name);
        return true;
    };
    for (auto file=inventory.constBegin();file!=inventory.constEnd();++file)
        if (!verifyFile(file.key(),file.value().toString()))
            return QObject::tr("Candidate file failed validation: %1").arg(file.key());
    const auto external=manifest.value("external").toObject();
    const auto externalName=external.value("name").toString();
    if (!externalName.isEmpty() && !verifyFile(externalName,external.value("sha256").toString()))
        return QObject::tr("Install the approved external resource before launching.");
    QDirIterator files(root.absolutePath(),QDir::AllEntries|QDir::Hidden|QDir::System|QDir::NoDotAndDotDot,
                       QDirIterator::Subdirectories);
    while (files.hasNext()) {
        const auto item=files.next();
        const auto info=files.fileInfo();
        if (info.isSymLink() || (!info.isDir() && !allowed.contains(root.relativeFilePath(item))))
            return QObject::tr("Candidate contains a file or link outside the inventory.");
        if (info.isDir() && info.canonicalFilePath()!=info.absoluteFilePath())
            return QObject::tr("Candidate contains a redirected directory.");
    }
    const auto descriptor=readApproved(root,profileName,profileDigest);
    if (descriptor.value("mode").toString()!="installed" ||
        descriptor.value("platform")!=manifest.value("platform") ||
        descriptor.value("packages").toObject().isEmpty())
        return QObject::tr("The approved profile is not an installed composition.");
    result={root,profile,profileDigest,descriptor};
    return {};
}

class Window final : public QWidget {
public:
    Window()
    {
        setWindowTitle(tr("MiaoWu Capabilities"));
        resize(860,540);
        auto *layout=new QVBoxLayout(this);
        auto *form=new QFormLayout;
        auto *directoryRow=new QHBoxLayout;
        directoryRow->addWidget(&directory_);
        auto *browse=new QPushButton(tr("Browse…"),this);
        directoryRow->addWidget(browse);
        form->addRow(tr("Candidate directory"),directoryRow);
        form->addRow(tr("Profile name"),&profile_);
        form->addRow(tr("Approved manifest SHA-256"),&approval_);
        layout->addLayout(form);
        auto *actions=new QHBoxLayout;
        actions->addWidget(&inspect_);
        actions->addWidget(&launch_);
        actions->addWidget(&diagnostics_);
        actions->addStretch();
        layout->addLayout(actions);
        status_.setWordWrap(true);
        layout->addWidget(&status_);
        inventory_.setHeaderLabels({tr("Slot"),tr("Plugin"),tr("Version / activation"),tr("Service, binding or setting")});
        layout->addWidget(&inventory_,1);
        output_.setReadOnly(true);
        output_.setMaximumBlockCount(200);
        output_.hide();
        layout->addWidget(&output_);
        launch_.setEnabled(false);
        connect(browse,&QPushButton::clicked,this,[this] {
            const auto selected=QFileDialog::getExistingDirectory(this,tr("Choose a candidate"),directory_.text());
            if (!selected.isEmpty()) {
                approval_.clear();
                directory_.setText(selected);
                const auto profiles=QDir(selected).entryList({"profile-*.json"},QDir::Files|QDir::NoSymLinks);
                profile_.setText(profiles.size()==1 ? profiles.first().mid(8).chopped(5) : QString{});
            }
        });
        for (auto *field : {&directory_,&profile_,&approval_})
            connect(field,&QLineEdit::textChanged,this,[this] {
                inventory_.clear();
                launch_.setEnabled(false);
                status_.clear();
            });
        connect(&inspect_,&QPushButton::clicked,this,[this] {
            Candidate candidate;
            if (!verify(candidate))
                return;
            showInventory(candidate.descriptor);
            launch_.setEnabled(process_.state()==QProcess::NotRunning);
            status_.setText(tr("Verified the selected composition."));
        });
        connect(&launch_,&QPushButton::clicked,this,[this] {
            Candidate candidate;
            if (!verify(candidate))
                return;
            inspect_.setEnabled(false);
            launch_.setEnabled(false);
            output_.clear();
            status_.setText(tr("Starting the selected composition…"));
            process_.setWorkingDirectory(candidate.directory.absolutePath());
            process_.start(candidate.directory.filePath(launcherName),
                           {"--profile",candidate.profile,candidate.profileDigest});
        });
        connect(&diagnostics_,&QCheckBox::toggled,this,[this](bool checked) {
            output_.clear();
            output_.setVisible(checked);
        });
        process_.setProcessChannelMode(QProcess::MergedChannels);
        connect(&process_,&QProcess::readyRead,this,[this] {
            const auto bytes=process_.readAll();
            if (diagnostics_.isChecked())
                output_.appendPlainText(QString::fromUtf8(bytes.right(8192)));
        });
        connect(&process_,&QProcess::started,this,[this] {
            status_.setText(tr("Close the running workspace before switching compositions."));
        });
        connect(&process_,&QProcess::errorOccurred,this,[this](QProcess::ProcessError error) {
            if (error==QProcess::FailedToStart)
                stopped(tr("Could not start the approved launcher."));
        });
        connect(&process_,qOverload<int,QProcess::ExitStatus>(&QProcess::finished),this,
                [this](int code,QProcess::ExitStatus status) {
            stopped(status==QProcess::NormalExit && code==0 ? tr("Workspace closed.") :
                    tr("Workspace exited with code %1.").arg(code));
        });
    }

    bool checkWidgets(const QString &directory,const QString &profile,const QString &pin)
    {
        directory_.setText(directory);
        profile_.setText(profile);
        approval_.setText(pin);
        inspect_.click();
        if (!launch_.isEnabled() || inventory_.topLevelItemCount()==0 || output_.isVisible())
            return false;
        diagnostics_.click();
        if (!output_.isVisible())
            return false;
        diagnostics_.click();
        approval_.clear();
        return !launch_.isEnabled() && !output_.isVisible() && !inventory_.topLevelItemCount();
    }

protected:
    void closeEvent(QCloseEvent *event) override
    {
        if (process_.state()!=QProcess::NotRunning) {
            status_.setText(tr("Close the workspace before closing Capabilities."));
            event->ignore();
        }
    }

private:
    bool verify(Candidate &candidate)
    {
        const auto error=checkCandidate(directory_.text(),profile_.text().trimmed(),approval_.text().trimmed(),candidate);
        if (error.isEmpty())
            return true;
        stopped(error);
        return false;
    }

    void stopped(const QString &message)
    {
        launch_.setEnabled(false);
        inspect_.setEnabled(true);
        status_.setText(message);
    }

    void showInventory(const QJsonObject &descriptor)
    {
        inventory_.clear();
        const auto lockedSlots=descriptor.value("lock").toObject().value("slots").toObject();
        const auto packages=descriptor.value("packages").toObject();
        for (auto item=packages.constBegin();item!=packages.constEnd();++item) {
            const auto row=item.value().toObject();
            const auto manifest=row.value("manifest").toObject();
            auto *slot=new QTreeWidgetItem(&inventory_,{
                item.key(),manifest.value("plugin").toString(),
                manifest.value("version").toString()+" / "+manifest.value("activation").toString()});
            auto add=[slot](const QString &kind,const QString &name) {
                new QTreeWidgetItem(slot,{QString(),QString(),kind,name});
            };
            for (const auto &service : row.value("grants").toObject().value("provide").toArray())
                add(tr("Provides"),service.toString());
            const auto bindings=lockedSlots.value(item.key()).toObject().value("bindings").toObject();
            for (auto binding=bindings.constBegin();binding!=bindings.constEnd();++binding)
                add(tr("Binding"),binding.key()+" → "+binding.value().toString());
            for (const auto &setting : row.value("options").toObject().keys())
                add(tr("Setting"),setting);
        }
        inventory_.expandAll();
        for (int column=0;column<3;++column)
            inventory_.resizeColumnToContents(column);
    }

    QLineEdit directory_,profile_,approval_;
    QPushButton inspect_{tr("Verify and inspect")},launch_{tr("Open composition")};
    QCheckBox diagnostics_{tr("Show launcher diagnostics")};
    QLabel status_;
    QTreeWidget inventory_;
    QPlainTextEdit output_;
    QProcess process_;
};
}

int main(int argc,char **argv)
{
    QApplication app(argc,argv);
    const auto args=app.arguments();
    if (args.size()==5 && args.at(1)=="--check-ui") {
        Window window;
        window.show();
        app.processEvents();
        if (!window.checkWidgets(args.at(2),args.at(3),args.at(4)))
            return 3;
        std::puts("Capabilities inventory, diagnostics and invalidation PASS");
        return 0;
    }
    if (args.size()==5 && args.at(1)=="--inspect") {
        Candidate candidate;
        const auto error=checkCandidate(args.at(2),args.at(3),args.at(4),candidate);
        if (!error.isEmpty()) {
            std::fprintf(stderr,"%s\n",qPrintable(error));
            return 3;
        }
        std::puts("Approved candidate inventory verified");
        return 0;
    }
    if (args.size()!=1)
        return 2;
    Window window;
    window.show();
    return app.exec();
}
