#pragma once

#include <QObject>

class ModelDiscoveryTest final : public QObject {
    Q_OBJECT

private slots:
    void sources_data();
    void sources();
    void unauthorizedMakesNoRequest();
    void responses_data();
    void responses();
    void timeoutAndCancel();
    void cacheKeepsLastCompleteSnapshot();
    void cacheCoalescesAndIsolatesAccounts();
    void catalogMergeKeepsReviewedRoutes();
};
