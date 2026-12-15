#pragma once
#include <QObject>

class CatalogTest : public QObject {
    Q_OBJECT
private slots:
    void resolvesTwoWorkspaces();
    void resolvesPriorityAndRejectsFallback();
    void enforcesEffectiveGrantsAndCapabilities();
    void diagnosesRequiredCyclesAndPropagation();
    void handlesMissingDisabledAndManual();
    void validatesDeploymentAndIndex();
    void isolatesMalformedPackages();
};
