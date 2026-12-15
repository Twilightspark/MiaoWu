#pragma once
#include <QObject>

class BusTest : public QObject {
    Q_OBJECT
private slots:
    void eventIsolationAndStreamOrder();
    void catalogIsAtomic();
    void credentialExpiresAndCannotBeReused();
    void supervisesRealBus();
};
