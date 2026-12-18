#pragma once

#include <QObject>

class ProtocolTest : public QObject {
    Q_OBJECT
private slots:
    void allEnvelopes();
    void nestedAndNumericFields();
    void fragmentsAndCoalescing();
    void invalidLengthAndEof();
    void bodyLimitAndInvalidBody();
    void maintenanceVersionBoundary();
};
