#pragma once

#include <QMap>
#include <QSet>
#include <QStringList>

namespace mw::bus {
class SubscriberTable {
public:
    void set(const QString &instance, const QString &topic, bool enabled)
    {
        if (enabled)
            topics_[topic].insert(instance);
        else if (auto it = topics_.find(topic); it != topics_.end()) {
            it->remove(instance);
            if (it->isEmpty())
                topics_.erase(it);
        }
    }
    void retain(const QString &instance, const QSet<QString> &allowed = {})
    {
        for (const auto &topic : topics_.keys())
            if (!allowed.contains(topic))
                set(instance,topic,false);
    }
    QStringList recipients(const QString &topic) const { return topics_.value(topic).values(); }
private:
    QMap<QString,QSet<QString>> topics_;
};
} // namespace mw::bus
