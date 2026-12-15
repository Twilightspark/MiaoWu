#pragma once

#include <QString>

namespace mw::core {
class IdSource {
public:
    virtual ~IdSource() = default;
    // 逻辑标识可注入。认证凭据由后续平台安全随机源提供。
    virtual QString next() = 0;
};
} // namespace mw::core
