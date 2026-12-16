#pragma once

#include "core/clock.h"
#include "core/json_value.h"

#include <QObject>
#include <QSet>
#include <QTimer>
#include <map>
#include <memory>

namespace mw::kernel {
class Supervisor : public QObject {
    Q_OBJECT
public:
    enum class Role { Bus, Plugin };

    explicit Supervisor(const core::Clock &clock, QString guardPath = {}, QObject *parent = nullptr);
    ~Supervisor() override;

    core::Result<void> start(const QString &slot, Role role, const QString &absoluteProgram,
                             const QStringList &arguments = {},const QSet<QString> &secretEnv = {});
    core::Result<void> send(const QString &slot, const core::JsonValue &message);
    core::Result<void> stop(const QString &slot);
    void terminate(const QString &slot);
    bool contains(const QString &slot) const;
    void poll();

signals:
    void messageReceived(const QString &slot, const mw::core::JsonValue &message);
    void failed(const QString &slot, const QString &code, const QString &reason);
    void stopped(const QString &slot);

private:
    struct Child;
    using ChildPtr = std::shared_ptr<Child>;

    ChildPtr child(const QString &slot) const;
    core::Result<void> write(const ChildPtr &entry, const core::JsonValue &message);
    void read(const QString &slot);
    void finish(const QString &slot);
    void fail(const QString &slot, const ChildPtr &entry, const core::Error &error);

    const core::Clock &clock_;
    QString guardPath_;
    QTimer timer_;
    std::map<QString, ChildPtr> children_;
};
} // namespace mw::kernel
