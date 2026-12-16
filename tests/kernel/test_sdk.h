#pragma once
#include <QObject>

class SdkTest : public QObject {
    Q_OBJECT
private slots:
    void coldRpcAndCancellation();
    void recoversTwentyBusFailures();
    void handoverRuns_data();
    void handoverRuns();
    void statelessSwap_data();
    void statelessSwap();
    void nestedDisposalAndLimits();
    void subscriptionIntentIsDeduplicated();
    void queuedCallbacksExpire();
    void rejectsIncorrectWelcome();
    void exitsOnControlEof();
    void activatesOnceAcrossRealBusReconnect();
};
