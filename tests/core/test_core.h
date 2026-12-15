#pragma once

#include <QObject>

class CoreTest : public QObject {
    Q_OBJECT
private slots:
    void retainsNumericLexemes();
    void roundTripsUnicodeAndControls();
    void rejectsDuplicateDecodedKeys();
    void rejectsMalformedInput_data();
    void rejectsMalformedInput();
    void boundsDepthInBothDirections();
    void injectsTimeAndIdentifiers();
};
