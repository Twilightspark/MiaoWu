#pragma once

#include <QObject>

class SupervisorTest : public QObject {
    Q_OBJECT
private slots:
    void privateEndpoint();
    void independentControlAndGracefulStop();
    void rejectsTruncatedControl();
    void heartbeatAndStopDeadlines();
    void parentDeathReclaimsTree();
    void controlEofEndsPeer();
};
