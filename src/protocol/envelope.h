#pragma once

#include "core/json_value.h"

namespace mw::protocol {
enum class Direction {
    KernelToBus, BusToKernel, KernelToPlugin, PluginToKernel, PluginToBus, BusToPlugin
};

class Envelope {
public:
    static core::Result<void> validate(const core::JsonValue &message, Direction direction);
};
} // namespace mw::protocol
