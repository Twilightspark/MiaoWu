#pragma once

#include "sdk/plugin_host.h"
#include <QTimer>
#include <vector>

namespace mw::approval {
class ActionApproval final : public sdk::Plugin {
public:
    ActionApproval(QString scope, QString manager, bool interactive, bool sharing = false);
    ~ActionApproval() override;
    core::Result<void> activate(sdk::Context &context) override;
    void deactivate(sdk::StopReason) override;

private:
    struct Prompt;
    void confirm(sdk::InvokeContext &,const core::JsonValue &,sdk::Responder &);
    void dismiss(std::optional<bool> approved);

    QString scope_, manager_;
    bool interactive_, sharing_;
    std::unique_ptr<Prompt> prompt_;
    QTimer monitor_;
    std::vector<sdk::Handle> handles_;
};
}
