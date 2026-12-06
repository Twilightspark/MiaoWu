using System;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Text;
using MiaoWu.Core.Versions;

namespace MiaoWu.Infrastructure.Versions
{
    /// <summary>
    /// 两版之间单文件 diff 的构建：只读清单 + 按哈希读 blob + 严格 UTF-8 解码 + 统一 diff。
    /// 每轮改动卡片的悬停预览与右栏版本页的按文件对比共用这一份，语义不会漂移。
    /// </summary>
    public static class VersionFileDiffBuilder
    {
        public static async Task<TurnFileDiff> BuildAsync(
            IWorkspaceVersionService versions,
            string afterSnapshotId,
            string baselineSnapshotId,
            string relativePath,
            int maxBytes,
            CancellationToken cancellationToken)
        {
            if (versions == null
                || string.IsNullOrEmpty(afterSnapshotId)
                || string.IsNullOrEmpty(baselineSnapshotId)
                || string.IsNullOrWhiteSpace(relativePath))
            {
                return TurnFileDiff.OfKind(TurnFileDiffKind.Unavailable);
            }

            int limit = maxBytes > 0 ? maxBytes : 2 * 1024 * 1024;

            VersionSnapshot after;
            VersionSnapshot baseline;
            try
            {
                after = await versions.GetAsync(afterSnapshotId, cancellationToken).ConfigureAwait(false);
                baseline = await versions.GetAsync(baselineSnapshotId, cancellationToken).ConfigureAwait(false);
            }
            catch (VersionStoreException)
            {
                return TurnFileDiff.OfKind(TurnFileDiffKind.Unavailable);
            }

            VersionEntry oldEntry = FindEntry(baseline, relativePath);
            VersionEntry newEntry = FindEntry(after, relativePath);
            if (oldEntry == null && newEntry == null)
            {
                return TurnFileDiff.OfKind(TurnFileDiffKind.Unavailable);
            }

            if ((oldEntry != null && oldEntry.Size > limit) || (newEntry != null && newEntry.Size > limit))
            {
                return TurnFileDiff.OfKind(TurnFileDiffKind.Oversized);
            }

            byte[] before = oldEntry == null
                ? null
                : await versions.ReadBlobAsync(oldEntry.Hash, limit, cancellationToken).ConfigureAwait(false);
            byte[] afterBytes = newEntry == null
                ? null
                : await versions.ReadBlobAsync(newEntry.Hash, limit, cancellationToken).ConfigureAwait(false);

            if ((oldEntry != null && before == null) || (newEntry != null && afterBytes == null))
            {
                return TurnFileDiff.OfKind(TurnFileDiffKind.Unavailable);
            }

            return BuildFromContents(before, afterBytes, relativePath, limit);
        }

        /// <summary>
        /// 两份内存内容的统一 diff。写工具捕获的前后内容走这条，不经过版本库：
        /// 轮末快照没生成（扫描认为没有变化）或被 GC 之后，卡片仍然看得到这一轮的改动。
        /// </summary>
        public static TurnFileDiff BuildFromContents(
            byte[] before,
            byte[] after,
            string relativePath,
            int maxBytes)
        {
            int limit = maxBytes > 0 ? maxBytes : 2 * 1024 * 1024;

            TurnFileCounts counts = TurnChangeCounter.Count(before, after, limit);
            if (counts.Binary)
            {
                return TurnFileDiff.OfKind(TurnFileDiffKind.Binary);
            }

            if (counts.Oversized)
            {
                return TurnFileDiff.OfKind(TurnFileDiffKind.Oversized);
            }

            UnifiedDiffResult diff = UnifiedDiffBuilder.Build(
                Decode(before),
                Decode(after),
                relativePath);

            return new TurnFileDiff
            {
                Kind = TurnFileDiffKind.Text,
                Text = diff.Text,
                Truncated = diff.Truncated
            };
        }

        private static string Decode(byte[] content)
        {
            if (content == null || content.Length == 0)
            {
                return string.Empty;
            }

            Utf8TextInfo info = Utf8Text.Read(content);
            return info.IsValid ? info.Text : string.Empty;
        }

        private static VersionEntry FindEntry(VersionSnapshot snapshot, string path)
        {
            if (snapshot == null || snapshot.Entries == null || string.IsNullOrEmpty(path))
            {
                return null;
            }

            foreach (VersionEntry entry in snapshot.Entries)
            {
                if (entry != null && string.Equals(entry.Path, path, StringComparison.OrdinalIgnoreCase))
                {
                    return entry;
                }
            }

            return null;
        }
    }
}
