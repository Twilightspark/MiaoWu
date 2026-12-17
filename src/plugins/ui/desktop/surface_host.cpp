#include "plugins/ui/desktop/surface_host.h"

#include <QFrame>
#include <QLabel>
#include <QLineEdit>
#include <QPushButton>
#include <QVBoxLayout>
#include <algorithm>
#include <limits>

namespace mw::ui {
using namespace core;
namespace {
Error invalid() { return {ErrorCode::Invalid,QStringLiteral("Invalid surface payload")}; }
Error conflict() { return {ErrorCode::Conflict,QStringLiteral("Stale surface revision or view")}; }
JsonValue revision(quint64 value)
{
    return JsonValue(JsonValue::Object{{"revision",JsonValue(QString::number(value))}});
}
}

SurfaceHost::SurfaceHost(Action action,SurfaceComponents components)
    : layout_(new QVBoxLayout(this)),action_(std::move(action)),components_(components)
{
    setWindowTitle(QStringLiteral("MiaoWu"));
}

QPushButton *SurfaceHost::navigation(const QString &title)
{
    auto *button = new QPushButton(title,this);
    layout_->insertWidget(0,button);
    return button;
}

QString SurfaceHost::viewOwner(const QString &view) const
{
    QString owner;
    for (const auto &entry : views_)
        if (std::get<2>(entry.first) == view) {
            if (!owner.isEmpty())
                return {};
            owner = std::get<1>(entry.first);
        }
    return owner;
}

QWidget *SurfaceHost::viewRoot(const QString &caller,const QString &view) const
{
    for (const auto &entry : views_)
        if (std::get<1>(entry.first)==caller && std::get<2>(entry.first)==view)
            return entry.second.root;
    return nullptr;
}

SurfaceHost::Reply SurfaceHost::invoke(const QString &scope,const QString &caller,
                                      const QString &method,const JsonValue &params)
{
    if (!params.object())
        return invalid();
    if (method == "capabilities")
        return params.object()->empty() ? Reply(capabilities(components_)) : Reply(invalid());
    const auto *id = field(params,"viewId");
    if (!id || !id->string() || !validId(*id->string()) || !validId(scope) || !validId(caller))
        return invalid();
    const Key key{scope,caller,*id->string()};
    const bool otherOwner = std::any_of(views_.cbegin(),views_.cend(),[&](const auto &entry) {
        return std::get<0>(entry.first) == scope && std::get<2>(entry.first) == *id->string() &&
               std::get<1>(entry.first) != caller;
    });
    if (method == "mount") {
        const auto *tree = field(params,"tree");
        return tree && params.object()->size() == 2 ? mount(key,*tree) : Reply(invalid());
    }
    if (otherOwner && !views_.count(key))
        return Error{ErrorCode::Denied,QStringLiteral("View belongs to another instance")};
    if (method == "patch")
        return patch(key,params);
    if (method == "unmount") {
        if (params.object()->size() != 1)
            return invalid();
        unmount(key);
        return JsonValue(JsonValue::Object{});
    }
    return Error{ErrorCode::NotFound,QStringLiteral("Surface method not found")};
}

SurfaceHost::Reply SurfaceHost::mount(const Key &key,const JsonValue &tree)
{
    if (views_.count(key) || retired_.count(key))
        return conflict();
    auto parsed = parseTree(tree,components_);
    if (const auto *error = std::get_if<Error>(&parsed))
        return *error;
    auto &view = views_[key];
    // 使用单独容器标识本次挂载，忽略被释放控件的迟到信号。
    view.root = new QWidget(this);
    auto *layout = new QVBoxLayout(view.root);
    layout->addWidget(build(std::get<Node>(parsed),key,view,view.root));
    layout_->addWidget(view.root);
    view.root->show();
    return revision(view.revision);
}

QWidget *SurfaceHost::build(const Node &node,const Key &key,View &view,QWidget *parent)
{
    QWidget *widget = nullptr;
    const auto root = view.root;
    if (node.type == "column@1" || node.type == "panel@1") {
        if (node.type == "panel@1") {
            auto *panel = new QFrame(parent);
            panel->setFrameShape(QFrame::StyledPanel);
            widget = panel;
        } else {
            widget = new QWidget(parent);
        }
        auto *layout = new QVBoxLayout(widget);
        for (const auto &child : node.children)
            layout->addWidget(build(child,key,view,widget));
    } else if (node.type == "label@1") {
        auto *label = new QLabel(parent);
        label->setTextFormat(Qt::PlainText);
        label->setText(node.text);
        label->setWordWrap(true);
        view.labels.insert(node.id,label);
        widget = label;
    } else if (node.type == "input@1") {
        auto *input = new QLineEdit(parent);
        input->setMaxLength(std::numeric_limits<int>::max());
        input->setText(node.text);
        view.inputs.insert(node.id,input);
        connect(input,&QLineEdit::textEdited,input,[this,key,root] { dispatch(key,root,"change"); });
        widget = input;
    } else {
        auto text = node.text;
        text.replace("&","&&");
        auto *button = new QPushButton(text,parent);
        const auto action = node.action;
        connect(button,&QPushButton::clicked,button,[this,key,root,action] { dispatch(key,root,action); });
        widget = button;
    }
    widget->setObjectName(node.id);
    return widget;
}

SurfaceHost::Reply SurfaceHost::patch(const Key &key,const JsonValue &params)
{
    const auto *base = field(params,"base");
    const auto *changes = field(params,"changes");
    if (params.object()->size() != 3 || !base || !base->string() || !changes ||
        !changes->array() || changes->array()->empty() || changes->array()->size() > 256)
        return invalid();
    auto view = views_.find(key);
    if (view == views_.end() || *base->string() != QString::number(view->second.revision) ||
        view->second.revision == std::numeric_limits<quint64>::max())
        return conflict();
    QMap<QString,QString> updates;
    for (const auto &change : *changes->array()) {
        const auto *id = field(change,"id");
        const auto *text = field(change,"text");
        if (!change.object() || change.object()->size() != 2 || !id || !id->string() ||
            !text || !text->string() || updates.contains(*id->string()) ||
            !view->second.labels.contains(*id->string()))
            return invalid();
        updates.insert(*id->string(),*text->string());
    }
    for (auto it = updates.cbegin(); it != updates.cend(); ++it)
        view->second.labels.value(it.key())->setText(it.value());
    return revision(++view->second.revision);
}

void SurfaceHost::dispatch(const Key &key,QWidget *root,const QString &action)
{
    const auto view = views_.find(key);
    if (!action_ || view == views_.end() || root != view->second.root)
        return;
    JsonValue::Object values;
    for (auto input = view->second.inputs.cbegin(); input != view->second.inputs.cend(); ++input)
        values.emplace(input.key(),JsonValue(input.value()->text()));
    action_(std::get<0>(key),std::get<1>(key),std::get<2>(key),action,JsonValue(std::move(values)));
}

void SurfaceHost::unmount(const Key &key)
{
    auto view = views_.extract(key);
    if (view.empty())
        return;
    retired_.insert(key);
    auto *root = view.mapped().root;
    root->hide();
    layout_->removeWidget(root);
    root->deleteLater();
}

void SurfaceHost::offline(const QString &caller)
{
    for (auto it = views_.begin(); it != views_.end();) {
        if (std::get<1>(it->first) == caller) {
            const auto key = it->first;
            ++it;
            unmount(key);
        } else {
            ++it;
        }
    }
}

void SurfaceHost::resetViews()
{
    while (!views_.empty()) {
        const auto key = views_.begin()->first;
        unmount(key);
    }
}
} // namespace mw::ui
