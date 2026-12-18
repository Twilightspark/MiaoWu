#include <QtWidgets>
#include <QSslSocket>
#include "online_profile.h"

namespace {
QByteArray sha(const QByteArray &b)
{
    return QCryptographicHash::hash(b,QCryptographicHash::Sha256).toHex();
}

bool save(const QString &path,const QByteArray &bytes)
{
    if (QFileInfo(path).isSymLink()) return false;
    QSaveFile f(path);
    return f.open(QIODevice::WriteOnly) && f.write(bytes)==bytes.size() && f.commit();
}

bool valid(const QString &address,const QString &model,const QString &key)
{
    QUrl url(address,QUrl::StrictMode);
    return url.isValid() && url.scheme()=="https" && !url.host().isEmpty()
        && !url.authority().contains('@') && !url.hasQuery() && !url.hasFragment()
        && url.path().startsWith('/') && !address.contains('\\') && url.port(443)>0
        && QRegularExpression("\\A[A-Za-z0-9][A-Za-z0-9._:/-]{0,127}\\z").match(model).hasMatch()
        && QRegularExpression("\\A[!-~]{1,2048}\\z").match(key).hasMatch();
}

int launch(QString address, QString model, QString key, bool check)
{
    auto fail = [check](QString reason) {
        if (check) std::fprintf(stderr,"%s\n",reason.toUtf8().constData());
        else QMessageBox::warning(nullptr,QStringLiteral("喵悟"),reason);
        return 3;
    };
    if (!valid(address,model,key)) return fail(QStringLiteral("请检查 HTTPS 接口、模型名称和 API 密钥。"));
    if (!QSslSocket::supportsSsl()) return fail(QStringLiteral("无法加载安全连接组件，请重新安装喵悟。"));
    const QString root=QCoreApplication::applicationDirPath();
    QFile kernel(root+"/mw_kernel.exe");
    if (!kernel.open(QIODevice::ReadOnly) || sha(kernel.readAll())!=kernelDigest)
        return fail(QStringLiteral("程序文件不完整，请重新安装喵悟。"));
    kernel.close();
    auto plan=QJsonDocument::fromJson(profileTemplate).object();
    auto packages=plan["packages"].toObject();
    const QString state="online-"+QString::fromLatin1(sha(address.toUtf8()+'\n'+model.toUtf8()).left(32));
    plan["stateProfile"]=state;
    if (check) plan["mode"]="check";
    const QString name="online-"+QUuid::createUuid().toString(QUuid::Id128);
    const auto appArgs=QCoreApplication::arguments();
    auto home=QStandardPaths::writableLocation(QStandardPaths::AppLocalDataLocation);
    if (check && appArgs.size()==3) home=QDir::fromNativeSeparators(appArgs[2]);
    QString dir;
    for (;;) {
        dir=home+"/connections/"+name;
        if (!home.isEmpty() && QDir().mkpath(dir) &&
            QFileInfo(dir).canonicalFilePath().compare(dir,Qt::CaseInsensitive)==0) break;
        if (check) return fail(QStringLiteral("无法写入检查目录。"));
        QMessageBox::information(nullptr,QStringLiteral("选择数据目录"),
            QStringLiteral("当前用户目录不可写。请为喵悟选择一个仅自己使用的可写文件夹，用于保存连接设置和聊天记录。"));
        auto selected=QFileDialog::getExistingDirectory(nullptr,QStringLiteral("选择喵悟数据目录"));
        if (selected.isEmpty()) return 1;
        home=QDir(selected).filePath("MiaoWuDesktop");
    }
    const auto scope=plan["lock"].toObject()["slots"].toObject()["model"].toObject()["scope"].toString();
    QJsonObject adapter{{"connection","online"},{"revision","r1"},{"model",model}};
    QJsonObject route{{"endpoint",address},{"caller","model"},{"scope",scope},{"revision","r1"},
        {"protocol","chat-completions"},{"model",model},{"credentialEnv","MW_MODEL_SECRET_ONLINE"},
        {"fixture",false},{"openCodeGo",false},{"maxOutput",2048},{"timeoutMs",90000},{"idleMs",45000}};
    auto bindFile=[&](QString slot,QString option,QString file,QJsonObject obj){
        const QByteArray data=QJsonDocument(obj).toJson(QJsonDocument::Compact);
        if (!save(dir+"/"+file,data)) return false;
        const QString digest=QString::fromLatin1(sha(data));
        auto row=packages[slot].toObject();
        row["options"]=QJsonObject{
            {option,QJsonObject{{"type","resource-file"},{"value",file},{"sha256",digest}}},
            {option+"-sha256",QJsonObject{{"type","literal"},{"value",digest}}}};
        packages[slot]=row;
        return true;
    };
    if (!bindFile("model","config","chat.json",adapter)
        || !bindFile("gateway","profiles","routes.json",QJsonObject{{"online",route}}))
        return fail(QStringLiteral("无法保存连接配置。"));
    plan["packages"]=packages;
    const auto bytes=QJsonDocument(plan).toJson(QJsonDocument::Compact);
    if (!save(dir+"/profile-"+name+".json",bytes)) return fail(QStringLiteral("无法写入启动配置。"));
    QProcess process;
    auto env=QProcessEnvironment::systemEnvironment();
    for (const auto &k:env.keys())
        if (k.startsWith("MW_MODEL_SECRET_",Qt::CaseInsensitive)) env.remove(k);
    env.insert("MW_MODEL_SECRET_ONLINE",key);
    process.setProcessEnvironment(env);
    process.setWorkingDirectory(root);
    process.setProgram(kernel.fileName());
    process.setArguments({check ? "--check-online" : "--online-profile",name,QString::fromLatin1(sha(bytes)),home});
    // Keep the connection directory alive until the kernel has shut down.
    process.start();
    bool ok=process.waitForStarted(10000);
    if (ok) {
        auto prefs=QJsonDocument(QJsonObject{{"endpoint",address},{"model",model}}).toJson();
        if (!check) save(home+"/online.json",prefs);
        if (process.state()!=QProcess::NotRunning) {
            QEventLoop loop;
            QObject::connect(&process,QOverload<int,QProcess::ExitStatus>::of(&QProcess::finished),
                             &loop,&QEventLoop::quit);
            loop.exec();
        }
        ok=process.exitStatus()==QProcess::NormalExit && process.exitCode()==0;
    }
    if (check) {
        std::fprintf(stderr,"%s",process.readAllStandardError().constData());
        std::printf("%s",process.readAllStandardOutput().constData());
    }
    for (auto f:QStringList{"chat.json","routes.json","profile-"+name+".json"}) QFile::remove(dir+"/"+f);
    QDir().rmdir(dir);
    if (!ok) return fail(QStringLiteral("喵悟启动失败或已在运行。请先关闭同一连接的窗口，再重试。"));
    return 0;
}
}

int main(int argc,char **argv)
{
    QApplication app(argc,argv);
    app.setApplicationName("MiaoWuDesktop");
    app.setWindowIcon(QIcon(app.applicationDirPath()+"/MiaoWu.ico"));
    app.setQuitOnLastWindowClosed(false);
    if (app.arguments().value(1)=="--check-online") {
        if (valid("http://example.org/api","test","fake") ||
            valid("https://a@host/api","test","fake") ||
            valid("https://host/api?key=test","test","fake")) return 2;
        return launch("https://example.invalid/v1/chat/completions","test","test-only",true);
    }
    QDialog dialog;
    dialog.setWindowTitle(QStringLiteral("喵悟"));
    dialog.setFont(QFont("Microsoft YaHei UI",10));
    dialog.setMinimumWidth(500);
    auto layout=new QVBoxLayout(&dialog);
    layout->setSpacing(12);
    layout->setContentsMargins(26,22,26,24);
    layout->addWidget(new QLabel(QStringLiteral("<h2>连接在线模型</h2>使用兼容 OpenAI Chat Completions 的服务。")));
    QFile prefs(QStandardPaths::writableLocation(QStandardPaths::AppLocalDataLocation)+"/online.json");
    QJsonObject last;
    if (prefs.open(QIODevice::ReadOnly)) last=QJsonDocument::fromJson(prefs.read(8192)).object();
    auto field=[&](QString title,QString hint,QString value){
        layout->addWidget(new QLabel(title));
        auto edit=new QLineEdit(value);
        edit->setPlaceholderText(hint);
        edit->setMinimumHeight(32);
        layout->addWidget(edit);
        return edit;
    };
    auto url=field(QStringLiteral("接口地址"),"https://api.example.com/v1/chat/completions",last["endpoint"].toString());
    auto model=field(QStringLiteral("模型名称"),QStringLiteral("填写服务商提供的模型 ID"),last["model"].toString());
    auto pwd=field(QStringLiteral("API 密钥"),QStringLiteral("仅本次使用，不保存密钥"),{});
    pwd->setEchoMode(QLineEdit::Password);
    auto notice=new QLabel(QStringLiteral("请核对服务商地址。发送消息或执行模型任务时，输入及相关上下文会发送到上述服务。"));
    notice->setWordWrap(true);
    layout->addWidget(notice);
    auto buttons=new QDialogButtonBox;
    auto start=buttons->addButton(QStringLiteral("进入喵悟"),QDialogButtonBox::AcceptRole);
    start->setDefault(true);
    buttons->addButton(QStringLiteral("取消"),QDialogButtonBox::RejectRole);
    layout->addWidget(buttons);
    QObject::connect(buttons,&QDialogButtonBox::rejected,&dialog,&QDialog::reject);
    QObject::connect(start,&QPushButton::clicked,[&]{
        if (valid(url->text().trimmed(),model->text().trimmed(),pwd->text().trimmed())) dialog.accept();
        else QMessageBox::information(&dialog,QStringLiteral("检查连接设置"),
            QStringLiteral("请填写完整 HTTPS 接口地址、模型 ID 和 API 密钥。地址中不能包含密钥、查询参数或片段。"));
    });
    if (!last.isEmpty()) pwd->setFocus();
    if (dialog.exec()!=QDialog::Accepted) return 0;
    const auto secret=pwd->text().trimmed();
    pwd->clear();
    return launch(url->text().trimmed(),model->text().trimmed(),secret,false);
}
