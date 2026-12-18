#include "plugins/desktop/control/control.h"
#include "plugins/desktop/guard/lease.h"
#include <QDir>
#include <QTemporaryDir>
#include <QUuid>
#include <QTest>
#include "desktop_editor_fixture.h"

using namespace mw::desktop;

class VerifyControl : public QObject {
    Q_OBJECT
private slots:
    void selectedEditor()
    {
        QTemporaryDir temp(QDir::current().filePath("mw-h04-XXXXXX"));
        QVERIFY(temp.isValid());
        GuardLease guard(temp.path(),"p-fixture");
        QVERIFY(guard.ready() && guard.arm());
#ifdef Q_OS_WIN
        if (!onInputDesktop()) QSKIP("No interactive Windows input desktop");
        NativeEditor a(45,55),b(420,55);
        QVERIFY(a.editor && b.editor);
        QTest::qWait(50);
        QVERIFY(a.focus());
        const auto selected=identifyWindow(reinterpret_cast<quintptr>(a.window));
        const auto other=identifyWindow(reinterpret_cast<quintptr>(b.window));
        QVERIFY(selected && other);
        SemanticControl controls(reinterpret_cast<quintptr>(a.editor),temp.path(),"p-fixture");
        SemanticControl sensitive(reinterpret_cast<quintptr>(a.password),temp.path(),"p-fixture");
        QVERIFY(sensitive.observe(*selected).isEmpty());
        auto draft=[&](QString action,QString content){
            return DesktopAction{"op-"+QUuid::createUuid().toString(QUuid::Id128),action,content,
                                 controls.observe(*selected),guard.generation(),desktopClock()+4000};
        };
        const auto selection=draft("selectAll",{});
        QCOMPARE(controls.execute(*selected,selection,controls.digest(*selected,selection)),ActionStatus::Applied);
        const auto insert=draft("insert",QString::fromUtf8(u8"合成文本"));
        QVERIFY(!insert.observation.isEmpty());
        const auto approval=controls.digest(*selected,insert);
        QCOMPARE(controls.execute(*selected,insert,QByteArray(64,'a')),ActionStatus::Denied);
        QVERIFY(b.focus());
        QCOMPARE(controls.execute(*selected,insert,approval),ActionStatus::Changed);
        QCOMPARE(controls.execute(*other,insert,controls.digest(*other,insert)),ActionStatus::Changed);
        QVERIFY(a.focus());
        SetFocus(a.password);
        QCOMPARE(controls.execute(*selected,insert,approval),ActionStatus::Changed);
        QVERIFY(a.focus());

        QVERIFY(guard.halt("paused"));
        QCOMPARE(controls.execute(*selected,insert,approval),ActionStatus::Denied);
        QVERIFY(guard.arm());
        auto current=draft("insert",insert.text);
        current.observation=insert.observation;
        SendMessageW(a.editor,EM_SETSEL,1,1);
        QCOMPARE(controls.execute(*selected,current,controls.digest(*selected,current)),ActionStatus::Changed);
        SendMessageW(a.editor,EM_SETSEL,0,-1);
        const auto accepted=draft("insert",insert.text);
        const auto digest=controls.digest(*selected,accepted);
        QCOMPARE(controls.execute(*selected,accepted,digest),ActionStatus::Applied);
        QCOMPARE(controls.execute(*selected,accepted,digest),ActionStatus::Duplicate);
        wchar_t written[32]={},untouched[32]={},redacted[32]={};
        GetWindowTextW(a.editor,written,32);
        GetWindowTextW(b.editor,untouched,32);
        GetWindowTextW(a.password,redacted,32);
        QCOMPARE(QString::fromWCharArray(written),insert.text);
        QCOMPARE(QString::fromWCharArray(untouched),QString("first"));
        QCOMPARE(QString::fromWCharArray(redacted),QString("test redaction"));
        qInfo("editor_A_insertions=1 editor_B_insertions=0 password_insertions=0 duplicates=0");
#else
        SemanticControl controls(0,temp.path(),"p-fixture");
        const DesktopAction action{"op-"+QString(32,'a'),"insert","fixture",QString(64,'a'),guard.generation(),desktopClock()+4000};
        QVERIFY(controls.observe({}).isEmpty());
        QCOMPARE(controls.execute({},action,controls.digest({},action)),ActionStatus::Denied);
#endif
    }
};

QTEST_MAIN(VerifyControl)
#include "verify_control.moc"
