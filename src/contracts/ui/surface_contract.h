#pragma once
#include "core/json_value.h"

namespace mw::ui {
struct Node {
    QString type;
    QString id;
    QString text;
    QString action;
    std::vector<Node> children;
};

enum class SurfaceComponents { Base, Panels };

bool validId(const QString &value);
const core::JsonValue *field(const core::JsonValue &value,const QString &key);
core::Result<Node> parseTree(const core::JsonValue &value,SurfaceComponents components = SurfaceComponents::Base);
core::JsonValue capabilities(SurfaceComponents components = SurfaceComponents::Base);
} // namespace mw::ui
