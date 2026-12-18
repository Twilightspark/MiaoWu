#include "plugins/desktop/observe/observe.h"
#include <QJsonDocument>
#include <QTest>
#include "desktop_editor_fixture.h"

using namespace mw::desktop;
class VerifyObserve : public QObject {
    Q_OBJECT
private slots:
    void readOnlyAndRedaction()
    {
#ifdef Q_OS_WIN
        if (!onInputDesktop()) QSKIP("No interactive Windows input desktop");
        NativeEditor window;
        QVERIFY(window.window && window.editor && window.password);
        QTest::qWait(30);
        const auto identity=identifyWindow(reinterpret_cast<quintptr>(window.window));
        QVERIFY(identity);
        const auto observation=observeControls(*identity);
        QVERIFY(observation);
        QCOMPARE(observation->controls.size(),2);
        const auto data=QJsonDocument(observation->controls).toJson();
        QVERIFY(data.contains("password"));
        QVERIFY(data.contains("sensitive"));
        QVERIFY(!data.contains("redaction") && !data.contains("first"));
        auto denied=*identity;
        ++denied.processStarted;
        QVERIFY(!observeControls(denied));
        ShowWindow(window.window,SW_HIDE);
        QVERIFY(!observeControls(*identity));
#else
        QVERIFY(!observeControls(WindowIdentity{}));
#endif
    }

    void selectedRegionOnly()
    {
#ifdef Q_OS_WIN
        if (!onInputDesktop()) QSKIP("No interactive Windows input desktop");
        NativeEditor window;
        QVERIFY(window.window && window.editor);
        QTest::qWait(60);
        QVERIFY(window.focus());
        const auto identity=identifyWindow(reinterpret_cast<quintptr>(window.window));
        QVERIFY(identity);
        const auto observation=observeControls(*identity);
        QVERIFY(observation);
        const QRect allowed(14,27,60,12);
        QVERIFY(!captureRegion(*identity,{-1,0,12,12}));
        QVERIFY(!captureRegion(*identity,{12,60,12,12}));
        QVERIFY(!captureRegion(*identity,{10,10,513,12}));
        if (observation->dpi!=96) {
            QVERIFY(!captureRegion(*identity,allowed));
            return;
        }
        const auto image=captureRegion(*identity,allowed);
        QVERIFY(image);
        QCOMPARE(image->size(),allowed.size());
        NativeEditor blocker;
        QTest::qWait(50);
        QVERIFY(blocker.focus());
        QVERIFY(!captureRegion(*identity,allowed));
        ShowWindow(blocker.window,SW_HIDE);
        QVERIFY(window.focus());
        QVERIFY(captureRegion(*identity,allowed));
        ShowWindow(window.window,SW_HIDE);
        QVERIFY(!captureRegion(*identity,allowed));
#else
        QVERIFY(!captureRegion(WindowIdentity{},{0,0,8,8}));
#endif
    }
};

QTEST_MAIN(VerifyObserve)
#include "verify_observe.moc"
