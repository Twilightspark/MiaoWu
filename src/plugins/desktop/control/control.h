#pragma once

#include "plugins/desktop/target/target.h"
#include <QByteArray>
#include <QSet>
#include <QString>

namespace mw::desktop {

enum class ActionStatus { Applied, Denied, Changed, Duplicate, NeedsReview };

struct DesktopAction {
    QString operationId, action, text, observation, generation;
    qint64 deadline=0;
};

class SemanticControl {
public:
    SemanticControl(quintptr editor,QString leaseDirectory,QString scope);
    QString observe(const WindowIdentity &selected) const;
    QByteArray digest(const WindowIdentity &selected,const DesktopAction &action) const;
    ActionStatus execute(const WindowIdentity &selected,const DesktopAction &action,const QByteArray &approvedDigest);
private:
    quintptr editor_;
    QString leaseDirectory_,scope_;
    QSet<QString> entered_;
};

}
