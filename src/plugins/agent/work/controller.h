#pragma once

#include "sdk/plugin_host.h"

namespace mw::work {
class Controller {
public:
    Controller(sdk::Context &context,QString workspace,QString client,std::function<bool(const QString &)> chatting,
               QString taskResource = {},QString taskDigest = {});
    ~Controller();
    core::Result<void> activate();
    bool accepting(const QString &session) const;
private:
    struct Runtime;
    std::unique_ptr<Runtime> runtime_;
};
}
