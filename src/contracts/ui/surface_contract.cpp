#include "contracts/ui/surface_contract.h"

#include <QRegularExpression>
#include <QSet>

namespace mw::ui {
using namespace core;
namespace {
const QStringList types{"column@1","input@1","button@1","label@1"};

Result<Node> parse(const JsonValue &value,int depth,int &count,QSet<QString> &ids,SurfaceComponents components)
{
    const Error invalid{ErrorCode::Invalid,QStringLiteral("Invalid component tree")};
    if (depth > 12 || ++count > 256 || !value.object())
        return invalid;
    const auto *type = field(value,"type");
    const auto *id = field(value,"id");
    if (!type || !type->string() || !id || !id->string() || !validId(*id->string()) ||
        ids.contains(*id->string()))
        return invalid;
    const bool panel = *type->string() == "panel@1" && components == SurfaceComponents::Panels;
    if (!types.contains(*type->string()) && !panel)
        return Error{ErrorCode::Unsupported,QStringLiteral("Unknown component")};
    ids.insert(*id->string());
    Node node{*type->string(),*id->string(),{},{},{}};
    if (node.type == "column@1" || panel) {
        const auto *children = field(value,"children");
        if (!children || !children->array() || value.object()->size() != 3)
            return invalid;
        for (const auto &child : *children->array()) {
            auto result = parse(child,depth+1,count,ids,components);
            if (const auto *error = std::get_if<Error>(&result))
                return *error;
            node.children.push_back(std::get<Node>(std::move(result)));
        }
    } else {
        const bool button = node.type == "button@1";
        const auto *text = field(value,"text");
        const auto *action = field(value,"action");
        if (value.object()->size() != (button ? 4u : 3u) || !text || !text->string() ||
            (button && (!action || !action->string() || !validId(*action->string()))))
            return invalid;
        node.text = *text->string();
        if (button)
            node.action = *action->string();
    }
    return node;
}
}

bool validId(const QString &value)
{
    static const QRegularExpression pattern(QStringLiteral("\\A[A-Za-z][A-Za-z0-9_-]{0,95}\\z"));
    return pattern.match(value).hasMatch();
}

const JsonValue *field(const JsonValue &value,const QString &key)
{
    if (const auto *object = value.object()) {
        const auto it = object->find(key);
        if (it != object->end())
            return &it->second;
    }
    return nullptr;
}

Result<Node> parseTree(const JsonValue &value,SurfaceComponents components)
{
    QSet<QString> ids;
    int count = 0;
    return parse(value,1,count,ids,components);
}

JsonValue capabilities(SurfaceComponents components)
{
    JsonValue::Array names;
    for (const auto &name : types)
        names.emplace_back(name);
    if (components == SurfaceComponents::Panels)
        names.emplace_back(QStringLiteral("panel@1"));
    return JsonValue(JsonValue::Object{{"components",JsonValue(std::move(names))}});
}
} // namespace mw::ui
