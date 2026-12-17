#pragma once

#include "contracts/ui/surface_contract.h"

#include <QWidget>
#include <QPointer>
#include <QMap>
#include <functional>
#include <memory>
#include <tuple>
#include <set>

class QVBoxLayout;
class QLabel;
class QPushButton;
class QLineEdit;

namespace mw::ui {
class SurfaceHost final : public QWidget {
public:
    using Reply = core::Result<core::JsonValue>;
    using Action = std::function<void(const QString &scope,const QString &caller,const QString &view,
                                      const QString &action,core::JsonValue values)>;
    explicit SurfaceHost(Action action = {},SurfaceComponents components = SurfaceComponents::Base);
    Reply invoke(const QString &scope,const QString &caller,const QString &method,const core::JsonValue &params);
    QPushButton *navigation(const QString &title);
    QString viewOwner(const QString &view) const;
    QWidget *viewRoot(const QString &caller,const QString &view) const;
    void offline(const QString &caller);
    void resetViews();

private:
    using Key = std::tuple<QString,QString,QString>;
    struct View {
        QWidget *root = nullptr;
        quint64 revision = 1;
        QMap<QString,QLabel *> labels;
        QMap<QString,QLineEdit *> inputs;
    };
    Reply mount(const Key &,const core::JsonValue &);
    Reply patch(const Key &,const core::JsonValue &);
    void unmount(const Key &);
    QWidget *build(const Node &,const Key &,View &,QWidget *parent);
    void dispatch(const Key &,QWidget *root,const QString &action);

    QVBoxLayout *layout_;
    Action action_;
    const SurfaceComponents components_;
    std::map<Key,View> views_;
    std::set<Key> retired_;
};
} // namespace mw::ui
