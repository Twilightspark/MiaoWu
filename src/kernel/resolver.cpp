#include "kernel/resolver.h"

#include <QQueue>
#include <algorithm>
#include <limits>

namespace mw::kernel {
using core::ErrorCode;
namespace {
using Resolution = QMap<QString, ResolvedSlot>;
using Graph = QMap<QString, QStringList>;

QStringList ancestry(const Catalog &catalog, QString scope)
{
    QStringList path;
    while (!scope.isEmpty()) {
        path.append(scope);
        scope = catalog.scopes().value(scope).parent;
    }
    return path;
}

void effectiveGrants(const Manifest &manifest, const Grants &ceiling, const Grants &grant,
                     const QStringList &ancestors, const Policy &policy, ResolvedSlot &slot)
{
    slot.provide = manifest.provides & ceiling.provide & grant.provide;
    slot.publish = manifest.publish & ceiling.publish & grant.publish;
    slot.subscribe = manifest.subscribe & ceiling.subscribe & grant.subscribe;
    for (const auto &scope : ancestors) {
        const auto policyForScope = policy.byScope.value(scope);
        slot.provide.intersect(policyForScope.provide);
        slot.publish.intersect(policyForScope.publish);
        slot.subscribe.intersect(policyForScope.subscribe);
    }
    for (auto it = slot.publish.begin(); it != slot.publish.end();) {
        if (it->startsWith(QStringLiteral("system.")))
            it = slot.publish.erase(it);
        else
            ++it;
    }
}

bool canCall(const QString &alias, const QString &service, const Grants &ceiling, const Grants &grant,
             const QStringList &ancestors, const Policy &policy)
{
    return ceiling.call.contains(alias) && grant.call.contains(alias) &&
        std::all_of(ancestors.cbegin(), ancestors.cend(), [&](const QString &scope) {
            return policy.byScope.value(scope).callServices.contains(service);
        });
}

Binding bind(const Need &need, const QString &explicitTarget, const QStringList &ancestors, const Manifest &source,
             const Catalog &catalog, const QStringList &providers)
{
    static const QSet<QString> supported{QStringLiteral("events"), QStringLiteral("stream")};
    Binding result{need.service, {}, {}, {}, need.required};
    if (!supported.contains(need.features) || !source.features.contains(need.features) ||
        !catalog.bus().features.contains(need.features)) {
        result.error = ErrorCode::Unavailable;
        return result;
    }
    int bestDistance = std::numeric_limits<int>::max();
    int bestPriority = std::numeric_limits<int>::min();
    QStringList winners;
    for (const auto &name : providers) {
        const auto &candidate = catalog.deployment().constFind(name).value();
        const int distance = ancestors.indexOf(candidate.scope);
        if (distance < 0 || (distance > 0 && !candidate.share) ||
            !catalog.manifest(candidate)->features.contains(need.features))
            continue;
        result.candidates.append(name);
        if (distance < bestDistance || (distance == bestDistance && candidate.priority > bestPriority)) {
            bestDistance = distance;
            bestPriority = candidate.priority;
            winners.clear();
        }
        if (distance == bestDistance && candidate.priority == bestPriority)
            winners.append(name);
    }
    if (!explicitTarget.isEmpty()) {
        if (result.candidates.contains(explicitTarget))
            result.target = explicitTarget;
    } else if (winners.size() == 1) {
        result.target = winners.front();
    } else if (winners.size() > 1) {
        result.error = ErrorCode::Ambiguous;
    }
    if (result.target.isEmpty() && !result.error)
        result.error = ErrorCode::Unavailable;
    return result;
}

// 两遍迭代遍历求强连通分量，避免大型部署图耗尽调用栈。
QStringList finishOrder(const Graph &graph)
{
    QStringList order;
    QSet<QString> visited;
    for (auto it = graph.cbegin(); it != graph.cend(); ++it) {
        if (visited.contains(it.key()))
            continue;
        QVector<QPair<QString, int>> stack{{it.key(), 0}};
        visited.insert(it.key());
        while (!stack.isEmpty()) {
            auto &frame = stack.last();
            const auto &edges = graph.constFind(frame.first).value();
            if (frame.second == edges.size()) {
                order.append(frame.first);
                stack.removeLast();
            } else {
                const auto &next = edges.at(frame.second++);
                if (!visited.contains(next)) {
                    visited.insert(next);
                    stack.append({next, 0});
                }
            }
        }
    }
    return order;
}

QStringList cyclePath(const Graph &graph, const QSet<QString> &component, const QString &root)
{
    QQueue<QString> pending;
    QMap<QString, QString> parent;
    pending.enqueue(root);
    parent.insert(root, {});
    while (!pending.isEmpty()) {
        const auto node = pending.dequeue();
        const auto &edges = graph.constFind(node).value();
        for (const auto &next : edges) {
            if (next == root) {
                QStringList path{root};
                for (auto step = node; !step.isEmpty(); step = parent.value(step))
                    path.prepend(step);
                return path;
            }
            if (component.contains(next) && !parent.contains(next)) {
                pending.enqueue(next);
                parent.insert(next, node);
            }
        }
    }
    return {};
}

void markCycles(const Graph &graph, const Graph &reverse, Resolution &plan)
{
    auto order = finishOrder(graph);
    QSet<QString> visited;
    while (!order.isEmpty()) {
        const auto seed = order.takeLast();
        if (visited.contains(seed))
            continue;
        QSet<QString> component{seed};
        QStringList stack{seed};
        visited.insert(seed);
        while (!stack.isEmpty()) {
            const auto node = stack.takeLast();
            const auto &edges = reverse.constFind(node).value();
            for (const auto &next : edges) {
                if (!visited.contains(next)) {
                    visited.insert(next);
                    component.insert(next);
                    stack.append(next);
                }
            }
        }
        if (component.size() == 1 && !graph.constFind(seed)->contains(seed))
            continue;
        const auto root = *std::min_element(component.cbegin(), component.cend());
        const auto path = cyclePath(graph, component, root);
        for (const auto &name : component) {
            auto &slot = plan[name];
            slot.cycle = path;
            slot.error = ErrorCode::Cycle;
        }
    }
}

void propagateBlocks(const Graph &reverse, Resolution &plan)
{
    QQueue<QString> blocked;
    for (auto it = plan.cbegin(); it != plan.cend(); ++it)
        if (it->error)
            blocked.enqueue(it.key());

    while (!blocked.isEmpty()) {
        const auto current = blocked.dequeue();
        const auto &dependents = reverse.constFind(current).value();
        for (const auto &name : dependents) {
            auto &slot = plan[name];
            if (!slot.error) {
                slot.error = ErrorCode::Unavailable;
                blocked.enqueue(name);
            }
        }
    }

    for (auto &slot : plan) {
        if (slot.error) {
            slot.provide.clear();
            slot.publish.clear();
            slot.subscribe.clear();
        }
        for (auto &binding : slot.bindings) {
            if (binding.target.isEmpty())
                continue;
            const auto &provider = plan.constFind(binding.target).value();
            if (slot.error || provider.error) {
                binding.error = slot.error.value_or(ErrorCode::Unavailable);
                binding.target.clear();
            }
        }
    }
}
} // namespace

QMap<QString, ResolvedSlot> Resolver::resolve(const Catalog &catalog, const Policy &policy)
{
    Resolution plan;
    QMap<QString, QStringList> providers;
    QMap<QString, QStringList> paths;
    const auto &deployment = catalog.deployment();

    for (auto it = deployment.cbegin(); it != deployment.cend(); ++it) {
        const auto &name = it.key();
        const auto *manifest = catalog.manifest(it.value());
        auto &slot = plan[name];
        slot.scope = it->scope;
        if (policy.disabled.contains(name) ||
            (manifest && manifest->activation == Activation::Manual && !policy.enabledManual.contains(name))) {
            slot.error = ErrorCode::Disabled;
            continue;
        }
        if (!manifest || !manifest->wire.contains(2)) {
            slot.error = ErrorCode::Unavailable;
            continue;
        }
        const auto ancestors = ancestry(catalog, it->scope);
        paths.insert(name, ancestors);
        effectiveGrants(*manifest, *catalog.ceiling(it.value()), policy.bySlot.value(name), ancestors, policy, slot);
        for (const auto &service : slot.provide)
            providers[service].append(name);
    }

    Graph graph, reverse;
    for (auto it = deployment.cbegin(); it != deployment.cend(); ++it) {
        const auto &name = it.key();
        graph[name];
        reverse[name];
        auto &slot = plan[name];
        if (slot.error)
            continue;
        const auto &manifest = *catalog.manifest(it.value());
        const auto &ceiling = *catalog.ceiling(it.value());
        const auto grant = policy.bySlot.value(name);
        const auto &ancestors = paths.constFind(name).value();
        for (auto need = manifest.needs.cbegin(); need != manifest.needs.cend(); ++need) {
            const auto &alias = need.key();
            Binding resolved{need->service, {}, {}, {}, need->required};
            if (!canCall(alias, need->service, ceiling, grant, ancestors, policy)) {
                resolved.error = ErrorCode::Denied;
            } else {
                resolved = bind(need.value(), it->bindings.value(alias), ancestors, manifest,
                                catalog, providers.value(need->service));
            }
            if (resolved.required) {
                if (!resolved.target.isEmpty()) {
                    graph[name].append(resolved.target);
                    reverse[resolved.target].append(name);
                } else if (!slot.error || resolved.error == ErrorCode::Denied) {
                    slot.error = resolved.error;
                }
            }
            slot.bindings.insert(alias, resolved);
        }
    }
    markCycles(graph, reverse, plan);
    propagateBlocks(reverse, plan);
    return plan;
}
} // namespace mw::kernel
