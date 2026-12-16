#pragma once
#include "sdk/plugin_host.h"
#include <QPointer>
#include <QTimer>
#include <memory>
#include <vector>

class QDialog;

namespace mw::approval {
class Approval final : public sdk::Plugin {
public:
    explicit Approval(QString workspace, bool interactive, int maximumPromptMs = 15000);
    ~Approval() override;
    core::Result<void> activate(sdk::Context &context) override;
    void deactivate(sdk::StopReason) override;
private:
    struct Prompt;
    void confirm(sdk::InvokeContext &invoke,const core::JsonValue &params,sdk::Responder &reply);
    void dismiss(bool report);

    QString workspace_;
    bool interactive_;
    int maximumPromptMs_;
    std::unique_ptr<Prompt> prompt_;
    QTimer monitor_;
    std::vector<sdk::Handle> handles_;
};
}
