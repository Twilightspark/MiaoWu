#pragma once

#include "mailbox.h"

namespace mw::headless {

QJsonObject reviewable(const Mailbox &mailbox,const QString &target);
QString authorize(Mailbox &mailbox,const QString &target,int revision);

}
