using System;
using System.Collections.Generic;

namespace MiaoWu.Core.Versions
{
    /// <summary>保留策略的计算结果。</summary>
    public sealed class VersionRetentionResult
    {
        public VersionRetentionResult()
        {
            RemovedIds = new List<string>();
            Remaining = new List<VersionSnapshot>();
        }

        /// <summary>可以删除的版本 id，按从旧到新排列。</summary>
        public List<string> RemovedIds { get; set; }

        public List<VersionSnapshot> Remaining { get; set; }

        public long RemainingBytes { get; set; }
    }

    /// <summary>
    /// 分层保留 + 配额。纯函数：只给「哪些版本可以删」，不碰磁盘，便于单元测试。
    /// </summary>
    /// <remarks>
    /// <para>时间分层按分支各自计算：最近 24 小时全留，1–7 天每小时最新一个，
    /// 7–30 天每天最新一个，30–365 天每周最新一个；更早的自动版本可以清理。</para>
    /// <para>手动保存、固定（pinned）、任何分支 head 与当前 head 永不自动删除。</para>
    /// <para>只允许删「叶子」或「分支最老的根」：删根时把子版本的 parent 清空，
    /// 不会留下指向不存在版本的断链；中间版本一律不删。</para>
    /// </remarks>
    public static class VersionRetentionPolicy
    {
        public static VersionRetentionResult SelectPrunable(
            IReadOnlyList<VersionSnapshot> snapshots,
            IReadOnlyList<VersionBranch> branches,
            string currentSnapshotId,
            DateTimeOffset now,
            int maxSnapshots,
            long maxBytes)
        {
            var result = new VersionRetentionResult();
            if (snapshots == null || snapshots.Count == 0)
            {
                return result;
            }

            var byId = new Dictionary<string, VersionSnapshot>(StringComparer.Ordinal);
            foreach (VersionSnapshot snapshot in snapshots)
            {
                if (snapshot != null && !string.IsNullOrEmpty(snapshot.Id))
                {
                    byId[snapshot.Id] = snapshot;
                }
            }

            var protectedIds = new HashSet<string>(StringComparer.Ordinal);
            if (branches != null)
            {
                foreach (VersionBranch branch in branches)
                {
                    if (branch != null && !string.IsNullOrEmpty(branch.HeadSnapshotId))
                    {
                        protectedIds.Add(branch.HeadSnapshotId);
                    }
                }
            }

            if (!string.IsNullOrEmpty(currentSnapshotId))
            {
                protectedIds.Add(currentSnapshotId);
            }

            foreach (VersionSnapshot snapshot in byId.Values)
            {
                if (snapshot.Trigger == VersionTrigger.Manual || snapshot.IsPinned)
                {
                    protectedIds.Add(snapshot.Id);
                }
            }

            // 分层保留：先按分支分组，再按时间桶各留最新一个。
            var kept = new HashSet<string>(StringComparer.Ordinal);
            var byBranch = new Dictionary<string, List<VersionSnapshot>>(StringComparer.Ordinal);
            foreach (VersionSnapshot snapshot in byId.Values)
            {
                string branch = string.IsNullOrEmpty(snapshot.Branch)
                    ? VersionBranchNames.Main
                    : snapshot.Branch;

                List<VersionSnapshot> group;
                if (!byBranch.TryGetValue(branch, out group))
                {
                    group = new List<VersionSnapshot>();
                    byBranch[branch] = group;
                }

                group.Add(snapshot);
            }

            foreach (List<VersionSnapshot> group in byBranch.Values)
            {
                group.Sort((a, b) => b.CreatedAt.CompareTo(a.CreatedAt));
                var seenBuckets = new HashSet<string>(StringComparer.Ordinal);
                foreach (VersionSnapshot snapshot in group)
                {
                    TimeSpan age = now - snapshot.CreatedAt;
                    if (age < TimeSpan.Zero)
                    {
                        kept.Add(snapshot.Id);
                        continue;
                    }

                    string bucket;
                    if (age < TimeSpan.FromHours(24))
                    {
                        kept.Add(snapshot.Id);
                        continue;
                    }

                    if (age < TimeSpan.FromDays(7))
                    {
                        bucket = "h:" + snapshot.CreatedAt.UtcDateTime.ToString("yyyyMMddHH");
                    }
                    else if (age < TimeSpan.FromDays(30))
                    {
                        bucket = "d:" + snapshot.CreatedAt.UtcDateTime.ToString("yyyyMMdd");
                    }
                    else if (age < TimeSpan.FromDays(365))
                    {
                        bucket = "w:" + StartOfWeek(snapshot.CreatedAt.UtcDateTime)
                            .ToString("yyyyMMdd");
                    }
                    else
                    {
                        // 超过一年：不再计入保留集合，交给配额与叶子规则决定。
                        continue;
                    }

                    if (seenBuckets.Add(bucket))
                    {
                        kept.Add(snapshot.Id);
                    }
                }
            }

            var parentOf = new Dictionary<string, string>(StringComparer.Ordinal);
            var childCount = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (VersionSnapshot snapshot in byId.Values)
            {
                childCount[snapshot.Id] = 0;
                parentOf[snapshot.Id] = null;
            }

            foreach (VersionSnapshot snapshot in byId.Values)
            {
                string parent = snapshot.ParentId;
                if (!string.IsNullOrEmpty(parent) && byId.ContainsKey(parent))
                {
                    parentOf[snapshot.Id] = parent;
                    childCount[parent] = childCount[parent] + 1;
                }
            }

            var remaining = new HashSet<string>(StringComparer.Ordinal);
            long totalBytes = 0;
            foreach (VersionSnapshot snapshot in byId.Values)
            {
                remaining.Add(snapshot.Id);
                totalBytes += Math.Max(0, snapshot.LibraryBytes);
            }

            // 候选分两档：先删分层保留之外的版本；配额仍然超限时，再退让到按时间
            // 分层保留、但不受保护的版本（手动 / 固定 / 分支 head 始终不动）。
            var tierCandidates = new List<VersionSnapshot>();
            var quotaCandidates = new List<VersionSnapshot>();
            foreach (VersionSnapshot snapshot in byId.Values)
            {
                if (protectedIds.Contains(snapshot.Id))
                {
                    continue;
                }

                quotaCandidates.Add(snapshot);
                if (!kept.Contains(snapshot.Id))
                {
                    tierCandidates.Add(snapshot);
                }
            }

            tierCandidates.Sort((a, b) => a.CreatedAt.CompareTo(b.CreatedAt));
            quotaCandidates.Sort((a, b) => a.CreatedAt.CompareTo(b.CreatedAt));

            // 分层保留先执行：不在保留集合里的版本，只要它是根或叶子就直接清理。
            RemoveEligible(
                tierCandidates,
                byId,
                parentOf,
                childCount,
                remaining,
                protectedIds,
                result.RemovedIds,
                ref totalBytes);

            Trim(
                quotaCandidates,
                byId,
                parentOf,
                childCount,
                remaining,
                protectedIds,
                maxSnapshots,
                maxBytes,
                result.RemovedIds,
                ref totalBytes);

            // 配额仍然超限：退让到分层保留的版本，但不动受保护项。
            if ((maxSnapshots > 0 && remaining.Count > maxSnapshots)
                || (maxBytes > 0 && totalBytes > maxBytes))
            {
                Trim(
                    quotaCandidates,
                    byId,
                    parentOf,
                    childCount,
                    remaining,
                    protectedIds,
                    maxSnapshots,
                    maxBytes,
                    result.RemovedIds,
                    ref totalBytes);
            }

            foreach (VersionSnapshot snapshot in byId.Values)
            {
                if (remaining.Contains(snapshot.Id))
                {
                    result.Remaining.Add(snapshot);
                }
            }

            result.Remaining.Sort((a, b) => b.CreatedAt.CompareTo(a.CreatedAt));
            result.RemainingBytes = Math.Max(0, totalBytes);
            return result;
        }

        /// <summary>分层保留：不在保留集合里的根 / 叶子直接删除，中间版本跳过。</summary>
        private static void RemoveEligible(
            List<VersionSnapshot> candidates,
            Dictionary<string, VersionSnapshot> byId,
            Dictionary<string, string> parentOf,
            Dictionary<string, int> childCount,
            HashSet<string> remaining,
            HashSet<string> protectedIds,
            List<string> removedIds,
            ref long totalBytes)
        {
            foreach (VersionSnapshot candidate in candidates)
            {
                TryRemoveEligible(
                    candidate,
                    byId,
                    parentOf,
                    childCount,
                    remaining,
                    protectedIds,
                    removedIds,
                    ref totalBytes);
            }
        }

        /// <summary>
        /// 分层保留的“可删”判定：不在保留集合、未受保护，且是分支根或叶子
        /// （中间版本删了会断链）。返回是否真的删除。两档清理共用这一份，
        /// 避免两个循环各写一遍判定而漂移。
        /// </summary>
        private static bool TryRemoveEligible(
            VersionSnapshot candidate,
            Dictionary<string, VersionSnapshot> byId,
            Dictionary<string, string> parentOf,
            Dictionary<string, int> childCount,
            HashSet<string> remaining,
            HashSet<string> protectedIds,
            List<string> removedIds,
            ref long totalBytes)
        {
            if (!remaining.Contains(candidate.Id) || protectedIds.Contains(candidate.Id))
            {
                return false;
            }

            int children = childCount[candidate.Id];
            bool isRootOfBranch = parentOf[candidate.Id] == null;
            if (children > 0 && !isRootOfBranch)
            {
                return false;
            }

            Remove(
                candidate,
                byId,
                parentOf,
                childCount,
                remaining,
                removedIds,
                ref totalBytes);
            return true;
        }

        private static void Trim(
            List<VersionSnapshot> candidates,
            Dictionary<string, VersionSnapshot> byId,
            Dictionary<string, string> parentOf,
            Dictionary<string, int> childCount,
            HashSet<string> remaining,
            HashSet<string> protectedIds,
            int maxSnapshots,
            long maxBytes,
            List<string> removedIds,
            ref long totalBytes)
        {
            foreach (VersionSnapshot candidate in candidates)
            {
                bool overCount = maxSnapshots > 0 && remaining.Count > maxSnapshots;
                bool overBytes = maxBytes > 0 && totalBytes > maxBytes;
                if (!overCount && !overBytes)
                {
                    return;
                }

                TryRemoveEligible(
                    candidate,
                    byId,
                    parentOf,
                    childCount,
                    remaining,
                    protectedIds,
                    removedIds,
                    ref totalBytes);
            }
        }

        private static void Remove(
            VersionSnapshot candidate,
            Dictionary<string, VersionSnapshot> byId,
            Dictionary<string, string> parentOf,
            Dictionary<string, int> childCount,
            HashSet<string> remaining,
            List<string> removedIds,
            ref long totalBytes)
        {
            if (childCount[candidate.Id] > 0)
            {
                // 删最老的根：把子版本提升为新的根，不留断链。
                foreach (VersionSnapshot child in byId.Values)
                {
                    if (string.Equals(parentOf[child.Id], candidate.Id, StringComparison.Ordinal))
                    {
                        parentOf[child.Id] = null;
                    }
                }
            }

            remaining.Remove(candidate.Id);
            removedIds.Add(candidate.Id);
            totalBytes -= Math.Max(0, candidate.LibraryBytes);

            string parent = parentOf[candidate.Id];
            if (!string.IsNullOrEmpty(parent) && childCount.ContainsKey(parent))
            {
                childCount[parent] = Math.Max(0, childCount[parent] - 1);
            }

            childCount[candidate.Id] = 0;
            parentOf[candidate.Id] = null;
        }

        private static DateTime StartOfWeek(DateTime utc)
        {
            int offset = ((int)utc.DayOfWeek + 6) % 7;
            return utc.Date.AddDays(-offset);
        }
    }
}
