#include "plugins/desktop/target/target.h"

#include <QJsonObject>
#include <QTest>
#include <QWidget>
#include <memory>

using namespace mw::desktop;

class VerifyTarget : public QObject {
    Q_OBJECT
private slots:
    void backend()
    {
        const auto report=capabilities();
        QCOMPARE(report["wire"].toString(),QString("MW/2"));
#ifdef Q_OS_WIN
        QCOMPARE(report["backend"].toString(),QString("win32"));
        QVERIFY(report["target"].toBool());
#else
        QVERIFY(!report["target"].toBool());
        QVERIFY(!Targets().available());
        const auto display=qgetenv("DISPLAY"), wayland=qgetenv("WAYLAND_DISPLAY"),type=qgetenv("XDG_SESSION_TYPE");
        qunsetenv("DISPLAY");
        qunsetenv("WAYLAND_DISPLAY");
        qunsetenv("XDG_SESSION_TYPE");
        QCOMPARE(capabilities()["reason"].toString(),QString("noDisplay"));
        qputenv("DISPLAY",":55");
        QCOMPARE(capabilities()["reason"].toString(),QString("atSpiUnavailable"));
        qputenv("WAYLAND_DISPLAY","wayland-qa");
        QCOMPARE(capabilities()["reason"].toString(),QString("portalUnavailable"));
        if (display.isNull()) qunsetenv("DISPLAY"); else qputenv("DISPLAY",display);
        if (wayland.isNull()) qunsetenv("WAYLAND_DISPLAY"); else qputenv("WAYLAND_DISPLAY",wayland);
        if (type.isNull()) qunsetenv("XDG_SESSION_TYPE"); else qputenv("XDG_SESSION_TYPE",type);
#endif
        QVERIFY(!identifyWindow(0));
    }

    void sameTitleAndRebuild()
    {
#ifdef Q_OS_WIN
        Targets targets;
        QVERIFY(targets.available());
        auto first=std::make_unique<QWidget>();
        QWidget second;
        first->setWindowTitle("MiaoWu H01 fixture");
        second.setWindowTitle(first->windowTitle());
        first->show();
        second.show();
        QTest::qWait(80);
        const auto firstId=identifyWindow(first->winId()),secondId=identifyWindow(second.winId());
        QVERIFY(firstId && secondId && firstId->window!=secondId->window);
        int matches=0;
        for (const auto &item : windowChoices())
            if (item.title==first->windowTitle() && (item.id==*firstId || item.id==*secondId))
                ++matches;
        QCOMPARE(matches,2);
        const auto previous=targets.choose(*firstId),other=targets.choose(*secondId);
        QVERIFY(!previous.isEmpty() && !other.isEmpty() && previous!=other);
        QVERIFY(targets.inspect(previous) && targets.inspect(other));
        auto recycled=*firstId;
        ++recycled.processStarted;
        QVERIFY(targets.choose(recycled).isEmpty());
        recycled=*firstId;
        ++recycled.session;
        QVERIFY(targets.choose(recycled).isEmpty());
        first.reset();
        QTRY_VERIFY(!targets.inspect(previous));
        QVERIFY(targets.inspect(other));
        first=std::make_unique<QWidget>();
        first->setWindowTitle(second.windowTitle());
        first->show();
        QTest::qWait(80);
        const auto replacement=identifyWindow(first->winId());
        QVERIFY(replacement);
        const auto replacementRef=targets.choose(*replacement);
        QVERIFY(!replacementRef.isEmpty() && replacementRef!=previous);
        first->hide();
        QTRY_VERIFY(!targets.inspect(replacementRef));
        QVERIFY(targets.release(other));
        QVERIFY(!targets.inspect(other));
        const auto closing=targets.choose(*secondId);
        QVERIFY(!closing.isEmpty());
        targets.stop();
        QVERIFY(!targets.inspect(closing));
#else
        QVERIFY(windowChoices().isEmpty());
        Targets targets;
        QVERIFY(targets.choose({}).isEmpty());
        QVERIFY(!targets.inspect("target-00000000000000000000000000000000"));
#endif
    }
};

QTEST_MAIN(VerifyTarget)
#include "verify_target.moc"
