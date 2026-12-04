using System;
using System.Collections.Generic;

namespace MiaoWu.Core.Versions
{
    /// <summary>
    /// <c>.miaowu\versions\index.json</c> 的内存形态：派生索引，损坏或与
    /// snapshots 目录不一致时可以从清单头行重建，因此写失败不丢历史。
    /// </summary>
    public sealed class VersionLibraryIndex
    {
        public const int CurrentSchemaVersion = 1;

        public VersionLibraryIndex()
        {
            SchemaVersion = CurrentSchemaVersion;
            Refs = new Dictionary<string, string>(StringComparer.Ordinal);
            Snapshots = new List<VersionSnapshot>();
        }

        public int SchemaVersion { get; set; }

        /// <summary>规范化后的工作区路径，用于发现「历史与新路径不匹配」。</summary>
        public string WorkspacePath { get; set; }

        public string HeadBranch { get; set; }

        public string HeadSnapshotId { get; set; }

        /// <summary>分支名 → 该分支最新版本 id。</summary>
        public Dictionary<string, string> Refs { get; set; }

        /// <summary>版本摘要（不含文件清单），按创建时间排序由调用方负责。</summary>
        public List<VersionSnapshot> Snapshots { get; set; }

        public DateTimeOffset UpdatedAt { get; set; }

        /// <summary>扫描 snapshots 目录时发现无法解析的清单数量。</summary>
        public int CorruptCount { get; set; }

        public VersionBranch[] ToBranches()
        {
            var branches = new List<VersionBranch>();
            string headBranch = string.IsNullOrEmpty(HeadBranch)
                ? VersionBranchNames.Main
                : HeadBranch;

            foreach (KeyValuePair<string, string> pair in Refs)
            {
                if (string.IsNullOrEmpty(pair.Value))
                {
                    // 空引用只表示「分支名已保留」，还没有版本可指向。
                    continue;
                }

                branches.Add(new VersionBranch
                {
                    Name = pair.Key,
                    HeadSnapshotId = pair.Value,
                    IsCurrent = string.Equals(pair.Key, headBranch, StringComparison.Ordinal)
                });
            }

            branches.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.Ordinal));
            return branches.ToArray();
        }

        public VersionSnapshot FindSnapshot(string snapshotId)
        {
            if (Snapshots == null || string.IsNullOrEmpty(snapshotId))
            {
                return null;
            }

            foreach (VersionSnapshot snapshot in Snapshots)
            {
                if (snapshot != null && string.Equals(snapshot.Id, snapshotId, StringComparison.Ordinal))
                {
                    return snapshot;
                }
            }

            return null;
        }

        public VersionBranch FindBranch(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return null;
            }

            string headBranch = string.IsNullOrEmpty(HeadBranch)
                ? VersionBranchNames.Main
                : HeadBranch;

            string head;
            if (Refs != null && Refs.TryGetValue(name, out head))
            {
                return new VersionBranch
                {
                    Name = name,
                    HeadSnapshotId = head,
                    IsCurrent = string.Equals(name, headBranch, StringComparison.Ordinal)
                };
            }

            return null;
        }

        public void RemoveSnapshot(string snapshotId)
        {
            if (Snapshots != null)
            {
                for (int i = Snapshots.Count - 1; i >= 0; i--)
                {
                    if (Snapshots[i] != null
                        && string.Equals(Snapshots[i].Id, snapshotId, StringComparison.Ordinal))
                    {
                        Snapshots.RemoveAt(i);
                    }
                }
            }

            if (Refs == null)
            {
                return;
            }

            var emptyBranches = new List<string>();
            foreach (KeyValuePair<string, string> pair in Refs)
            {
                if (string.Equals(pair.Value, snapshotId, StringComparison.Ordinal))
                {
                    emptyBranches.Add(pair.Key);
                }
            }

            foreach (string name in emptyBranches)
            {
                Refs.Remove(name);
            }

            if (string.Equals(HeadSnapshotId, snapshotId, StringComparison.Ordinal))
            {
                HeadSnapshotId = null;
            }

            // 删掉的可能正好是当前分支的最新版本：分支引用被移除后，HeadBranch 不能继续
            // 指向一个不存在的分支（分支列表会没有任何 IsCurrent，下一次快照还会把旧分支名
            // “复活”）。回落到 main，没有 main 时取剩下的第一个分支。
            if (!string.IsNullOrEmpty(HeadBranch) && (Refs == null || !Refs.ContainsKey(HeadBranch)))
            {
                HeadBranch = null;
                if (Refs != null && Refs.Count > 0)
                {
                    if (Refs.ContainsKey(VersionBranchNames.Main))
                    {
                        HeadBranch = VersionBranchNames.Main;
                    }
                    else
                    {
                        foreach (string name in Refs.Keys)
                        {
                            HeadBranch = name;
                            break;
                        }
                    }
                }

                HeadSnapshotId = HeadBranch == null ? null : Refs[HeadBranch];
            }
        }
    }
}
