#include "plugins/desktop/clipboard/clipboard.h"
#include <QTest>
#include <QWidget>
#include "desktop_editor_fixture.h"

using namespace mw::desktop;
class VerifyClipboard : public QObject {
    Q_OBJECT
private slots:
    void concurrentUpdateAndTargetSwitch()
    {
#ifdef Q_OS_WIN
        if (!onInputDesktop()) QSKIP("No interactive Windows input desktop");
        NativeEditor a(40,55),b(420,55);
        QVERIFY(a.window && a.editor && b.window && b.editor);
        QTest::qWait(40);
        QVERIFY(a.focus());
        const auto id=identifyWindow(reinterpret_cast<quintptr>(a.window));
        QVERIFY(id);
        if (!OpenClipboard(a.window)) QSKIP("Clipboard is busy");
        const auto formats=CountClipboardFormats();
        CloseClipboard();
        if (formats!=0) QSKIP("Existing data preserved in this test session");
        struct RestoreEmpty {
            HWND owner;
            quint32 expected=0;
            ~RestoreEmpty()
            {
                if (expected && OpenClipboard(owner)) {
                    if (GetClipboardSequenceNumber()==expected)
                        EmptyClipboard();
                    CloseClipboard();
                }
            }
        } cleanup{a.window};
        const auto owner=reinterpret_cast<quintptr>(a.window);
        auto version=clipboardVersion();
        if (!version) {
            QVERIFY(OpenClipboard(a.window));
            const auto cleared=EmptyClipboard();
            CloseClipboard();
            QVERIFY(cleared);
            version=clipboardVersion();
        }
        QVERIFY(version);
        QCOMPARE(writeClipboard(owner,*id,version,QString::fromUtf8(u8"第一版")),ClipboardResult::Applied);
        cleanup.expected=clipboardVersion();
        const auto prior=cleanup.expected;
        const auto first=readClipboard(owner,*id,prior);
        QVERIFY(first && *first==QString::fromUtf8(u8"第一版"));
        QCOMPARE(writeClipboard(owner,*id,prior,"newer clipboard"),ClipboardResult::Applied);
        cleanup.expected=clipboardVersion();
        const auto current=cleanup.expected;
        QVERIFY(current!=prior);
        QCOMPARE(writeClipboard(owner,*id,prior,"stale operation"),ClipboardResult::Changed);
        QVERIFY(!readClipboard(owner,*id,prior));
        QVERIFY(b.focus());
        QCOMPARE(writeClipboard(owner,*id,current,"foreign target"),ClipboardResult::Denied);
        QVERIFY(!readClipboard(owner,*id,current));
        QVERIFY(a.focus());
        const auto latest=readClipboard(owner,*id,current);
        QVERIFY(latest && *latest=="newer clipboard");
        QCOMPARE(clipboardVersion(),current);
        qInfo("newer_clipboard_preserved=1 stale_writes=0 mismatched_target_writes=0");
#else
        QCOMPARE(clipboardVersion(),quint32(0));
        QVERIFY(!readClipboard(0,{},1));
        QCOMPARE(writeClipboard(0,{},1,"fixture"),ClipboardResult::Denied);
#endif
    }
};

QTEST_MAIN(VerifyClipboard)
#include "verify_clipboard.moc"
