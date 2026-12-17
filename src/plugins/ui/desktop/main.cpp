#include "plugins/ui/desktop/surface_host.h"
#include "sdk/plugin_host.h"

#include <QApplication>
#include <QLabel>
#include <QTimer>
#include <QTextLayout>
#include <QGlyphRun>
#include <QPushButton>
#include <QLineEdit>
#include <QFile>
#include <QFileInfo>
#include <QFrame>
#include <QScreen>
#include <QSaveFile>
#include <map>
#include <cstdio>

namespace {
using namespace mw::core;
using namespace mw::sdk;
using namespace mw::ui;

class Desktop final : public Plugin {
public:
    Desktop(QMap<QString,QString> aliases,QString workspace,QString testDir,
            SurfaceComponents components,bool restorePage,bool autoPage,QMap<QString,QString> pageEntries)
        : aliases_(std::move(aliases)),pageEntries_(std::move(pageEntries)),
          workspace_(std::move(workspace)),testDir_(std::move(testDir)),
          rebuildEvidence_(components == SurfaceComponents::Panels || restorePage),autoPage_(autoPage),wanted_(restorePage || autoPage),
          surface_([this](const QString &,const QString &caller,const QString &view,
                          const QString &action,JsonValue data) {
            const auto extension = extraViews_.value(view);
            const auto alias = extension.first == caller ? extension.second :
                (caller == pageOwner_ ? QStringLiteral("page") : aliases_.value(caller));
            if (alias.isEmpty() || !context_ || requests_.size() >= 64)
                return;
            const auto serial = ++serial_;
            const bool send = !autoPage_ && action == "send";
            const bool close = action == "closeChat" && caller == pageOwner_;
            if (send) {
                if (sending_)
                    return;
                sending_ = true;
                setSendEnabled(false);
            }
            QByteArray edited;
            if (rebuildEvidence_ && !testDir_.isEmpty() && action == "change")
                if (const auto *input = field(data,"message"); input && input->string())
                    edited = input->string()->toUtf8();
            auto request = context_->call(alias,"action",JsonValue(JsonValue::Object{
                {"viewId",JsonValue(view)},{"action",JsonValue(action)},{"values",std::move(data)}}),
                [this,serial,send,edited,close,caller,current = connection_](Result<JsonValue> result) {
                    if (!edited.isEmpty() && std::holds_alternative<JsonValue>(result))
                        evidence("draft",edited);
                    if (send && std::holds_alternative<Error>(result))
                        trace(errorCodeName(std::get<Error>(result).code));
                    requests_.erase(serial);
                    if (close && current == connection_ && caller == pageOwner_) {
                        const auto *value = std::get_if<JsonValue>(&result);
                        const auto *closed = value ? field(*value,"closed") : nullptr;
                        if (closed && closed->boolean() && *closed->boolean()) {
                            pageOwner_.clear();
                            pageView_.clear();
                            wanted_ = false;
                            if (navigation_) {
                                navigation_->setText(QString::fromUtf8(u8"打开页面"));
                                navigation_->setEnabled(pageAvailable_);
                                navigation_->show();
                            }
                        }
                    }
                    if (send) {
                        sending_ = false;
                        setSendEnabled(true);
                    }
                });
            if (auto *started = std::get_if<Request>(&request))
                requests_.emplace(serial,std::move(*started));
            else if (send) {
                trace(errorCodeName(std::get<Error>(request).code));
                sending_ = false;
                setSendEnabled(true);
            }
          },components)
    {}

    Result<void> activate(Context &context) override
    {
        context_ = &context;
        for (const auto &method : {"capabilities","mount","patch","unmount"}) {
            auto handle = context.provide("ui.surface@1",QString::fromLatin1(method),
                [this,method](InvokeContext &invoke,const JsonValue &params,Responder &reply) {
                    auto response = surface_.invoke(invoke.scope,invoke.caller,QString::fromLatin1(method),params);
                    if (const auto *error = std::get_if<Error>(&response))
                        reply.error(error->code,error->message);
                    else {
                        if (QLatin1String(method) == "mount" && invoke.caller == pageOwner_ &&
                            surface_.viewOwner(pageView_).isEmpty()) {
                            const auto *view = field(params,"viewId");
                            if (view && view->string())
                                pageView_ = *view->string();
                        }
                        reply.result(std::get<JsonValue>(std::move(response)));
                    }
                });
            if (auto *error = std::get_if<Error>(&handle))
                return *error;
            handles_.push_back(std::get<Handle>(std::move(handle)));
        }
        auto subscription = context.subscribe("system.offline",[this](const JsonValue &event) {
            if (const auto *source = field(event,"source"); source && source->string() && *source->string()=="kernel")
                if (const auto *data = field(event,"data"))
                    if (const auto *instance = field(*data,"instance"); instance && instance->string()) {
                        surface_.offline(*instance->string());
                        for (auto it=extraViews_.begin();it!=extraViews_.end();) {
                            if (it.value().first==*instance->string())
                                it=extraViews_.erase(it);
                            else
                                ++it;
                        }
                        if (*instance->string() == pageOwner_) {
                            pageOwner_.clear();
                            pageView_.clear();
                            if (autoPage_) navigation_->show();
                            wanted_ = autoPage_;
                            if (autoPage_)
                                QTimer::singleShot(0,&surface_,[this] { openPage(); });
                            sending_ = false;
                        }
                    }
        });
        if (auto *error = std::get_if<Error>(&subscription))
            return *error;
        handles_.push_back(std::get<Handle>(std::move(subscription)));
        auto observer = context.onDisconnect([this] {
            surface_.resetViews();
            ++connection_;
            requests_.clear();
            extraViews_.clear();
            pageOwner_.clear();
            pageView_.clear();
            if (autoPage_ && navigation_) navigation_->show();
            opening_ = sending_ = false;
        });
        if (auto *error = std::get_if<Error>(&observer))
            return *error;
        handles_.push_back(std::get<Handle>(std::move(observer)));
        if (!workspace_.isEmpty()) {
            surface_.resize(380,260);
            if (const auto *screen = QApplication::primaryScreen()) {
                const auto region = screen->availableGeometry();
                const int width = qMax(280,qMin(520,region.width()/2-30));
                surface_.resize(width,260);
                surface_.move(region.left()+15+(workspace_.endsWith("B") ? region.width()/2 : 0),region.top()+45);
            }
            if (autoPage_)
                surface_.resize(640,480);
            surface_.setWindowTitle(QString::fromUtf8(u8"喵悟 · ")+workspace_);
            navigation_ = surface_.navigation(QString::fromUtf8(autoPage_ ? u8"打开页面" : u8"打开回声演示"));
            navigation_->setEnabled(false);
            QObject::connect(navigation_,&QPushButton::clicked,navigation_,[this] {
                wanted_ = true;
                openPage();
            });
            handles_.push_back(context.watch("page",[this](bool available) {
                pageAvailable_ = available;
                navigation_->setEnabled(available && !opening_);
                if (available && wanted_) {
                    if (autoPage_)
                        QTimer::singleShot(0,&surface_,[this] { openPage(); });
                    else
                        openPage();
                }
            }));
            for (auto it=pageEntries_.cbegin();it!=pageEntries_.cend();++it)
                addOptionalPage(it.key(),it.value());
            if (!testDir_.isEmpty()) {
                QObject::connect(&testTimer_,&QTimer::timeout,&testTimer_,[this] { runTestAction(); });
                testTimer_.start(25);
            }
        }
        surface_.show();
        return std::monostate{};
    }

    void deactivate(StopReason) override
    {
        testTimer_.stop();
        requests_.clear();
        handles_.clear();
        context_ = nullptr;
        surface_.resetViews();
        surface_.hide();
    }

private:
    void addOptionalPage(const QString &alias,const QString &title)
    {
        auto *button=surface_.navigation(title);
        button->setObjectName("page-entry-"+alias);
        button->setEnabled(false);
        button->hide();
        handles_.push_back(context_->watch(alias,[button](bool available) {
            button->setEnabled(available);
            button->setVisible(available);
        }));
        QObject::connect(button,&QPushButton::clicked,button,[this,button,alias] {
            if (!context_ || requests_.size()>=64)
                return;
            const auto serial=++serial_, generation=connection_;
            button->setEnabled(false);
            auto request=context_->call(alias,"open",JsonValue(JsonValue::Object{}),
                [this,button,alias,serial,generation](Result<JsonValue> result) {
                    requests_.erase(serial);
                    if (connection_!=generation)
                        return;
                    button->setEnabled(true);
                    const auto *value=std::get_if<JsonValue>(&result);
                    const auto *id=value ? field(*value,"viewId") : nullptr;
                    if (id && id->string()) {
                        const auto owner=surface_.viewOwner(*id->string());
                        if (!owner.isEmpty()) {
                            extraViews_.insert(*id->string(),qMakePair(owner,alias));
                            if (!testDir_.isEmpty())
                                evidence("page-match",QString("open|"+alias).toUtf8());
                        }
                    } else if (const auto *error=std::get_if<Error>(&result)) {
                        button->setToolTip(error->message);
                    }
                });
            if (auto *started=std::get_if<Request>(&request))
                requests_.emplace(serial,std::move(*started));
            else
                button->setEnabled(true);
        });
    }

    void setSendEnabled(bool enabled)
    {
        for (auto *button : surface_.findChildren<QPushButton *>("send"))
            button->setEnabled(enabled);
    }

    void openPage()
    {
        if (!context_ || !pageAvailable_ || opening_ || !pageOwner_.isEmpty())
            return;
        opening_ = true;
        navigation_->setEnabled(false);
        const auto serial = ++serial_;
        const auto connection = connection_;
        auto result = context_->call("page","open",JsonValue(JsonValue::Object{}),
            [this,serial,connection](Result<JsonValue> completed) {
                requests_.erase(serial);
                if (connection != connection_)
                    return;
                opening_ = false;
                navigation_->setEnabled(pageAvailable_);
                if (const auto *value = std::get_if<JsonValue>(&completed)) {
                    const auto *id = field(*value,"viewId");
                    if (id && id->string()) {
                        pageView_=*id->string();
                        pageOwner_=surface_.viewOwner(pageView_);
                    }
                } else {
                    const auto code = std::get<Error>(completed).code;
                    if (autoPage_)
                        navigation_->setText(QString::fromUtf8(u8"重新打开页面 · ")+
                                             QString::fromLatin1(errorCodeName(code)));
                    if (code == ErrorCode::Unsupported) {
                        navigation_->setToolTip(std::get<Error>(completed).message);
                        navigation_->setEnabled(false);
                    }
                    if (code == ErrorCode::Unavailable || (autoPage_ && code == ErrorCode::Busy))
                        retryOpen(connection);
                }
                if (!pageOwner_.isEmpty()) {
                    retryBudget_ = 100;
                    if (autoPage_) {
                        navigation_->hide();
                        if (auto *input = surface_.findChild<QLineEdit *>())
                            input->setFocus();
                    }
                    if (!testDir_.isEmpty()) {
                        const auto view = *field(std::get<JsonValue>(completed),"viewId")->string();
                        if (rebuildEvidence_)
                            recordMount(view);
                        if (connection && !firstView_.isEmpty() && view != firstView_) {
                            auto *input = surface_.findChild<QLineEdit *>("message");
                            auto *label = surface_.findChild<QLabel *>("answer");
                            if (input && label && input->text() == label->text()) {
                                QSaveFile evidence(testDir_+"/"+workspace_+".rebuilt");
                                const auto bytes = input->text().toUtf8();
                                if (evidence.open(QIODevice::WriteOnly) && evidence.write(bytes) == bytes.size())
                                    evidence.commit();
                            }
                        } else if (!connection) {
                            firstView_ = view;
                        }
                        QFile ready(testDir_+"/"+workspace_+".ready");
                        if (ready.open(QIODevice::WriteOnly))
                            ready.write("mounted");
                    }
                }
            });
        if (auto *request = std::get_if<Request>(&result))
            requests_.emplace(serial,std::move(*request));
        else {
            navigation_->setEnabled(pageAvailable_);
            opening_ = false;
            if (autoPage_) {
                navigation_->setText(QString::fromUtf8(u8"重新打开页面 · ")+
                    QString::fromLatin1(errorCodeName(std::get<Error>(result).code)));
                retryOpen(connection);
            }
        }
    }

    void retryOpen(quint64 connection)
    {
        if (retryBudget_ <= 0)
            return;
        --retryBudget_;
        QTimer::singleShot(100,&surface_,[this,connection] {
            if (connection == connection_ && wanted_)
                openPage();
        });
    }

    void evidence(const QString &name,const QByteArray &bytes)
    {
        QSaveFile file(testDir_+"/"+workspace_+"."+name);
        if (file.open(QIODevice::WriteOnly) && file.write(bytes) == bytes.size())
            file.commit();
    }

    void recordMount(const QString &view)
    {
        const auto *input = surface_.findChild<QLineEdit *>("message");
        const auto *answer = surface_.findChild<QLabel *>("answer");
        if (!input || !answer)
            return;
        const auto data = JsonValue(JsonValue::Object{{"viewId",JsonValue(view)},
            {"draft",JsonValue(input->text())},{"answer",JsonValue(answer->text())},
            {"panel",JsonValue(surface_.findChild<QFrame *>("root") != nullptr)}});
        const auto encoded = data.toJson();
        if (const auto *bytes = std::get_if<QByteArray>(&encoded))
            evidence("snapshot",*bytes);
    }

    void trace(const QByteArray &state)
    {
        if (testDir_.isEmpty() || state == lastState_)
            return;
        QFile file(testDir_+"/"+workspace_+".trace");
        if (file.open(QIODevice::WriteOnly | QIODevice::Append) && file.write(state+" ") > 0)
            lastState_ = state;
    }

    void runTestAction()
    {
        // 本地验收驱动只操作实际控件，业务数据仍走完整 MW/2 路径。
        if (runOptionalPageTest())
            return;
        QByteArray command;
        QString phase;
        for (const auto &candidate : {"close","cancel","draft","echo2","echo1","open"}) {
            QFile control(testDir_+"/"+workspace_+".command-"+QString::fromLatin1(candidate));
            if (control.open(QIODevice::ReadOnly)) {
                command = control.readAll().trimmed();
                phase = QString::fromLatin1(candidate);
                break;
            }
        }
        if (phase.isEmpty())
            return;
        if (command == "close") {
            surface_.close();
            return;
        }
        if (command == "cancel" && !pageOwner_.isEmpty()) {
            if (auto *button = surface_.findChild<QPushButton *>("cancel"); button && button->isEnabled() && lastTest_ != command) {
                lastTest_ = command;
                button->click();
            }
            return;
        }
        if (command == "open" && navigation_->isEnabled() && !wanted_) {
            navigation_->click();
            return;
        }
        if (rebuildEvidence_ && command.startsWith("draft:") && !pageOwner_.isEmpty()) {
            if (lastTest_ != command)
                if (auto *input = surface_.findChild<QLineEdit *>("message")) {
                    lastTest_ = command;
                    const auto draft = QString::fromUtf8(command.mid(6));
                    input->setText(draft);
                    input->textEdited(draft);
                }
            return;
        }
        if (!command.startsWith("echo:") || pageOwner_.isEmpty())
            return;
        auto *label = surface_.findChild<QLabel *>("answer");
        auto *input = surface_.findChild<QLineEdit *>("message");
        auto *button = surface_.findChild<QPushButton *>("send");
        if (!input || !button || !label)
            return;
        // A persisted terminal can be observed before the chat page receives its
        // reply and refreshes the saved status. Keep the next test action pending.
        if (autoPage_) {
            const auto *status = surface_.findChild<QLabel *>("status");
            if (!status || status->text().startsWith(QString::fromUtf8(u8"生成中")))
                return;
        }
        const auto payload = QString::fromUtf8(command.mid(5));
        if (lastTest_ != command && button->isEnabled()) {
            lastTest_ = command;
            input->setText(payload);
            trace(phase.toLatin1()+"-click");
            button->click();
        }
        if (label->text().startsWith(QString::fromUtf8(u8"回声失败 ")))
            trace("echo-error-"+label->text().section(' ',-1).toLatin1());
        const auto path = testDir_+"/"+workspace_+".reply"+phase.right(1);
        if (label->text() == payload && !QFileInfo::exists(path)) {
            trace(phase.toLatin1()+"-matched");
            QSaveFile evidence(path);
            const auto bytes = payload.toUtf8();
            if (evidence.open(QIODevice::WriteOnly) && evidence.write(bytes) == bytes.size())
                evidence.commit();
        }
    }

    bool runOptionalPageTest()
    {
        QFile control(testDir_+"/"+workspace_+".page-test");
        if (!control.open(QIODevice::ReadOnly))
            return false;
        const auto command=control.read(1024).trimmed();
        if (command.isEmpty() || command==lastTest_)
            return true;
        const auto parts=QString::fromUtf8(command).split('|');
        if (parts.size()==2 && parts[0]=="open" && pageEntries_.contains(parts[1])) {
            auto *button=surface_.findChild<QPushButton *>("page-entry-"+parts[1]);
            if (button && button->isEnabled()) {
                lastTest_=command;
                button->click();
            }
        } else if (parts.size()==5 && parts[0]=="input" && validId(parts[2]) && validId(parts[3])) {
            auto *root=optionalPageRoot(parts[1]);
            auto *input=root ? root->findChild<QLineEdit *>(parts[2]) : nullptr;
            auto *button=root ? root->findChild<QPushButton *>(parts[3]) : nullptr;
            if (input && button && button->isEnabled()) {
                lastTest_=command;
                input->setText(parts[4]);
                button->click();
                evidence("page-match",command);
            }
        } else if (parts.size()==4 && parts[0]=="observe" && validId(parts[2])) {
            auto *root=optionalPageRoot(parts[1]);
            const auto *label=root ? root->findChild<QLabel *>(parts[2]) : nullptr;
            if (label && !label->text().isEmpty() && !label->text().contains(parts[3]))
                trace("unmatched-"+parts[2].toLatin1()+"-"+QByteArray::number(label->text().size()));
            if (label && label->text().contains(parts[3])) {
                lastTest_=command;
                evidence("page-match",command);
            }
        }
        return true;
    }

    QWidget *optionalPageRoot(const QString &alias)
    {
        if (alias=="page" && !pageOwner_.isEmpty())
            return surface_.viewRoot(pageOwner_,pageView_);
        for (auto it=extraViews_.cbegin();it!=extraViews_.cend();++it)
            if (it.value().second==alias)
                return surface_.viewRoot(it.value().first,it.key());
        return nullptr;
    }

    QMap<QString,QString> aliases_;
    QMap<QString,QString> pageEntries_;
    QMap<QString,QPair<QString,QString>> extraViews_;
    QString workspace_,testDir_,pageOwner_,pageView_,firstView_;
    QPushButton *navigation_ = nullptr;
    QTimer testTimer_;
    QByteArray lastTest_,lastState_;
    quint64 connection_ = 0;
    int retryBudget_ = 100;
    const bool rebuildEvidence_, autoPage_;
    bool pageAvailable_ = false, wanted_ = false, opening_ = false, sending_ = false;
    SurfaceHost surface_;
    Context *context_ = nullptr;
    std::vector<Handle> handles_;
    std::map<quint64,Request> requests_;
    quint64 serial_ = 0;
};

int checkSurface()
{
    SurfaceHost host;
    const auto literal = QString::fromUtf8(u8"<b>喵悟</b>");
    const auto params = JsonValue(JsonValue::Object{{"viewId",JsonValue(QStringLiteral("check"))},
        {"tree",JsonValue(JsonValue::Object{{"type",JsonValue(QStringLiteral("label@1"))},
            {"id",JsonValue(QStringLiteral("status"))},{"text",JsonValue(literal)}})}});
    const auto mounted = host.invoke("ws","test","mount",params);
    if (std::holds_alternative<Error>(mounted))
        return 2;
    host.show();
    QTimer::singleShot(0,&host,[&] {
        const auto *label = host.findChild<QLabel *>("status");
        if (!label || label->text() != literal || label->textFormat() != Qt::PlainText ||
            !label->isVisible() || QApplication::font().family().isEmpty()) {
            QApplication::exit(3);
            return;
        }
        if (QApplication::platformName() != "offscreen") {
            QTextLayout glyphs(QString::fromUtf8(u8"喵悟"),label->font());
            glyphs.beginLayout();
            glyphs.createLine();
            glyphs.endLayout();
            int mapped = 0;
            for (const auto &run : glyphs.glyphRuns())
                for (const auto glyph : run.glyphIndexes())
                    if (glyph)
                        ++mapped;
            if (mapped != 2) {
                std::fputs("Chinese glyph fallback unavailable\n",stderr);
                QApplication::exit(4);
                return;
            }
            std::printf("Surface Chinese glyphs: %d/2\n",mapped);
        }
        std::printf("Surface Widgets smoke passed (%s)\n",qPrintable(QApplication::platformName()));
        QApplication::exit(0);
    });
    return QApplication::exec();
}
} // namespace

int main(int argc,char **argv)
{
    QApplication app(argc,argv);
    const auto arguments = app.arguments().mid(1);
    if (arguments == QStringList{"--check-surface"})
        return checkSurface();
    QMap<QString,QString> aliases,pageEntries;
    QSet<QString> calls;
    QString workspace,testDir;
    auto components = SurfaceComponents::Base;
    bool restorePage = false, autoPage = false;
    // 由受信发行组合注入实例到别名的映射，业务帧不允许填入别名。
    for (const auto &argument : arguments) {
        if (argument == "--surface-panels") {
            components = SurfaceComponents::Panels;
            continue;
        }
        if (argument == "--auto-page=on") {
            autoPage = true;
            continue;
        }
        if (argument == "--restore-page") {
            restorePage = true;
            continue;
        }
        if (argument.startsWith("--workspace=")) {
            if (!workspace.isEmpty())
                return 2;
            workspace = argument.mid(12);
            if (!validId(workspace))
                return 2;
            calls.insert("page");
            continue;
        }
        if (argument.startsWith("--check-dir=")) {
            if (!testDir.isEmpty())
                return 2;
            testDir = argument.mid(12);
            continue;
        }
        if (argument.startsWith("--page-entry-")) {
            const auto parts=argument.mid(13).split('=');
            if (parts.size()!=2 || !validId(parts[0]) || parts[0]=="page" || !validId(parts[1]) ||
                pageEntries.size()>=8 || pageEntries.contains(parts[0]))
                return 2;
            auto title=parts[1];
            pageEntries.insert(parts[0],title.replace('_',' '));
            calls.insert(parts[0]);
            continue;
        }
        const auto parts = argument.split('=');
        if (parts.size() != 2 || !validId(parts[0]) || !validId(parts[1]) || aliases.contains(parts[0]))
            return 2;
        aliases.insert(parts[0],parts[1]);
        calls.insert(parts[1]);
    }
    if ((restorePage || autoPage || !pageEntries.isEmpty()) && workspace.isEmpty())
        return 2;
    Desktop plugin(std::move(aliases),std::move(workspace),std::move(testDir),components,restorePage,autoPage,
                   std::move(pageEntries));
    return runPlugin(plugin,{{"ui.surface@1"},calls,{"system.offline"}});
}
