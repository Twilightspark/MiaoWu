using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using MiaoWu.Core.Abstractions;
using MiaoWu.Core.Versions;

namespace MiaoWu.Infrastructure.Versions
{
    /// <summary>一次扫描的结果：收录的文件、跳过原因汇总与截断标记。</summary>
    public sealed class VersionScanResult
    {
        public VersionScanResult()
        {
            Entries = new List<VersionEntry>();
            Skipped = new List<VersionSkip>();
            Diagnostics = new List<string>();
        }

        public List<VersionEntry> Entries { get; set; }

        public List<VersionSkip> Skipped { get; set; }

        /// <summary>读不到但沿用上次哈希的文件数；这些文件仍然在清单里，不会被判成删除。</summary>
        public int Unstable { get; set; }

        /// <summary>条目数撞到上限，部分文件未纳入版本。</summary>
        public bool Truncated { get; set; }

        public long SkippedBytes { get; set; }

        /// <summary>本次扫描新写入对象库的字节数（内容已存在时不计）。</summary>
        public long NewBlobBytes { get; set; }

        public List<string> Diagnostics { get; set; }

        public long TotalBytes
        {
            get
            {
                long total = 0;
                foreach (VersionEntry entry in Entries)
                {
                    total += entry.Size;
                }

                return total;
            }
        }

        public void AddSkip(string reason, long size)
        {
            SkippedBytes += Math.Max(0, size);
            foreach (VersionSkip skip in Skipped)
            {
                if (string.Equals(skip.Reason, reason, StringComparison.Ordinal))
                {
                    skip.Count++;
                    skip.Size += Math.Max(0, size);
                    return;
                }
            }

            Skipped.Add(new VersionSkip { Reason = reason, Size = Math.Max(0, size), Count = 1 });
        }
    }

    /// <summary>
    /// 工作区扫描：排除规则 → stat 快路径 → 读取 / 哈希 → 写 blob。
    /// </summary>
    /// <remarks>
    /// <para>只信 <c>(size, lastWriteTimeUtc)</c> 会在「工具保留 mtime 改内容」时漏检，
    /// 因此提供 <paramref name="forceHash"/> 做深度校验（设置页的「重新扫描」）。</para>
    /// <para>FAT32 的 mtime 精度是 2 秒：落在「当前时间 ±3 秒」内的文件强制读内容哈希，
    /// 避免同一秒内改两次被漏掉。</para>
    /// <para>扫描是逐文件尽力而为，不承诺跨文件原子性；被独占的文件沿用上次哈希，
    /// 没有上次记录时记 <c>locked</c>，下个版本再试。</para>
    /// </remarks>
    public sealed class WorkspaceVersionScanner
    {
        private const int ReadRetries = 3;
        private const int ReadRetryDelayMs = 50;
        private static readonly TimeSpan FatWindow = TimeSpan.FromSeconds(3);

        private readonly string _root;
        private readonly WorkspaceScanPolicy _policy;
        private readonly int _maxFileBytes;
        private readonly IClock _clock;

        public WorkspaceVersionScanner(
            string workspaceRoot,
            WorkspaceScanPolicy policy,
            int maxFileBytes,
            IClock clock)
        {
            if (string.IsNullOrWhiteSpace(workspaceRoot))
            {
                throw new ArgumentException("工作区根目录不能为空。", nameof(workspaceRoot));
            }

            _root = Path.GetFullPath(workspaceRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            _policy = policy ?? new WorkspaceScanPolicy();
            _maxFileBytes = maxFileBytes > 0 ? maxFileBytes : WorkspaceScanPolicy.DefaultMaxFileBytes;
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        }

        public string RootPath
        {
            get { return _root; }
        }

        /// <summary>
        /// 扫描工作区。<paramref name="previous"/> 是 HEAD 清单里的文件（路径 → 条目）；
        /// <paramref name="objects"/> 为 <c>null</c> 或 <paramref name="writeObjects"/> 为 false 时
        /// 只计算哈希、不写 blob（预演用）。
        /// </summary>
        public VersionScanResult Scan(
            IReadOnlyDictionary<string, VersionEntry> previous,
            VersionObjectStore objects,
            bool forceHash,
            bool writeObjects)
        {
            return Scan(previous, objects, forceHash, writeObjects, CancellationToken.None);
        }

        public VersionScanResult Scan(
            IReadOnlyDictionary<string, VersionEntry> previous,
            VersionObjectStore objects,
            bool forceHash,
            bool writeObjects,
            CancellationToken cancellationToken)
        {
            var result = new VersionScanResult();
            if (!Directory.Exists(_root))
            {
                result.Diagnostics.Add("工作区目录不存在。");
                return result;
            }

            var previousByPath = new Dictionary<string, VersionEntry>(StringComparer.OrdinalIgnoreCase);
            if (previous != null)
            {
                foreach (KeyValuePair<string, VersionEntry> pair in previous)
                {
                    if (pair.Value != null && !string.IsNullOrEmpty(pair.Key))
                    {
                        previousByPath[pair.Key] = pair.Value;
                    }
                }
            }

            var seen = new Dictionary<string, VersionEntry>(StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<DirectoryTask>();
            queue.Enqueue(new DirectoryTask(_root, string.Empty, 0));

            while (queue.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                DirectoryTask current = queue.Dequeue();

                FileSystemInfo[] children;
                try
                {
                    children = new DirectoryInfo(current.FullPath).GetFileSystemInfos();
                }
                catch (Exception exception)
                {
                    result.Diagnostics.Add(
                        "跳过目录 " + DisplayPath(current.RelativePath) + "：" + exception.GetType().Name);
                    continue;
                }

                foreach (FileSystemInfo child in children)
                {
                    if (result.Entries.Count >= WorkspaceScanPolicy.MaxEntries)
                    {
                        result.Truncated = true;
                        break;
                    }

                    FileAttributes attributes;
                    try
                    {
                        attributes = child.Attributes;
                    }
                    catch (Exception)
                    {
                        continue;
                    }

                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        result.AddSkip(VersionSkip.ReparsePoint, 0);
                        continue;
                    }

                    bool isDirectory = (attributes & FileAttributes.Directory) != 0;
                    string relative = string.IsNullOrEmpty(current.RelativePath)
                        ? child.Name
                        : current.RelativePath + "/" + child.Name;

                    if (_policy.IsExcluded(relative, child.Name, isDirectory)
                        || WorkspaceScanPolicy.IsVersionStorePath(relative))
                    {
                        continue;
                    }

                    if (isDirectory)
                    {
                        if (current.Depth + 1 > WorkspaceScanPolicy.MaxDepth)
                        {
                            result.AddSkip(VersionSkip.LongPath, 0);
                            continue;
                        }

                        queue.Enqueue(new DirectoryTask(child.FullName, relative, current.Depth + 1));
                        continue;
                    }

                    if (attributes.HasFlag(FileAttributes.System))
                    {
                        result.AddSkip(VersionSkip.SystemFile, 0);
                        continue;
                    }

                    if (relative.Length > WorkspaceScanPolicy.MaxRelativePathLength)
                    {
                        result.AddSkip(VersionSkip.LongPath, 0);
                        continue;
                    }

                    VersionEntry existing;
                    if (seen.TryGetValue(relative, out existing))
                    {
                        // Windows 上不应出现；清单可能来自别的机器。保留第一条，不静默覆盖。
                        if (!string.Equals(existing.Path, relative, StringComparison.Ordinal))
                        {
                            result.AddSkip(VersionSkip.CaseConflict, 0);
                        }

                        continue;
                    }

                    long size;
                    DateTimeOffset modifiedAt;
                    try
                    {
                        var info = (FileInfo)child;
                        size = info.Length;
                        modifiedAt = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
                    }
                    catch (Exception)
                    {
                        result.AddSkip(VersionSkip.ReadError, 0);
                        continue;
                    }

                    if (size > _maxFileBytes)
                    {
                        result.AddSkip(VersionSkip.TooLarge, size);
                        continue;
                    }

                    string flags = VersionFileFlags.FromAttributes(attributes);
                    VersionEntry previousEntry;
                    previousByPath.TryGetValue(relative, out previousEntry);

                    if (!forceHash
                        && previousEntry != null
                        && previousEntry.Size == size
                        && previousEntry.ModifiedAt == modifiedAt
                        && !IsInsideFatWindow(modifiedAt))
                    {
                        var reused = new VersionEntry
                        {
                            Path = relative,
                            Hash = previousEntry.Hash,
                            Size = size,
                            ModifiedAt = modifiedAt,
                            Flags = flags
                        };

                        seen[relative] = reused;
                        result.Entries.Add(reused);
                        continue;
                    }

                    byte[] content;
                    string error;
                    if (!TryReadFile(child.FullName, out content, out error))
                    {
                        result.Diagnostics.Add(
                            "读取失败 " + DisplayPath(relative) + "：" + error);
                        if (previousEntry != null && !string.IsNullOrEmpty(previousEntry.Hash))
                        {
                            // 暂时读不到的文件不能在清单里“消失”，否则回退会误判成删除。
                            var carried = new VersionEntry
                            {
                                Path = relative,
                                Hash = previousEntry.Hash,
                                Size = previousEntry.Size,
                                ModifiedAt = previousEntry.ModifiedAt,
                                Flags = flags
                            };

                            seen[relative] = carried;
                            result.Entries.Add(carried);
                            result.Unstable++;
                        }
                        else
                        {
                            result.AddSkip(VersionSkip.Locked, size);
                        }

                        continue;
                    }

                    string hash;
                    try
                    {
                        hash = VersionObjectStore.ComputeHash(content);
                        if (writeObjects && objects != null)
                        {
                            long storedBytes;
                            objects.Write(content, out storedBytes);
                            result.NewBlobBytes += storedBytes;
                        }
                    }
                    catch (VersionStoreException)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        throw new VersionStoreException(
                            VersionErrorKind.Io,
                            "写入版本内容失败：" + exception.Message,
                            "检查磁盘空间与目录权限后重试。",
                            exception);
                    }

                    var entry = new VersionEntry
                    {
                        Path = relative,
                        Hash = hash,
                        Size = size,
                        ModifiedAt = modifiedAt,
                        Flags = flags
                    };

                    seen[relative] = entry;
                    result.Entries.Add(entry);
                }

                if (result.Truncated)
                {
                    result.AddSkip(VersionSkip.EntryLimit, 0);
                    break;
                }
            }

            result.Entries.Sort((a, b) => WorkspaceScanPolicy.ComparePaths(a.Path, b.Path));
            return result;
        }

        private bool IsInsideFatWindow(DateTimeOffset modifiedAt)
        {
            double seconds = Math.Abs((_clock.UtcNow - modifiedAt).TotalSeconds);
            return seconds <= FatWindow.TotalSeconds;
        }

        private static bool TryReadFile(string path, out byte[] content, out string error)
        {
            content = null;
            error = null;

            for (int attempt = 0; attempt < ReadRetries; attempt++)
            {
                try
                {
                    using (var stream = new FileStream(
                        path,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete,
                        81920,
                        FileOptions.SequentialScan))
                    using (var copy = new MemoryStream())
                    {
                        stream.CopyTo(copy);
                        content = copy.ToArray();
                        return true;
                    }
                }
                catch (Exception exception) when (
                    exception is IOException
                    || exception is UnauthorizedAccessException)
                {
                    error = exception.Message;
                    if (attempt + 1 < ReadRetries)
                    {
                        Thread.Sleep(ReadRetryDelayMs);
                    }
                }
                catch (Exception exception)
                {
                    error = exception.Message;
                    return false;
                }
            }

            return false;
        }

        private static string DisplayPath(string relative)
        {
            if (string.IsNullOrEmpty(relative))
            {
                return ".";
            }

            return relative.Length <= 120 ? relative : relative.Substring(0, 120) + "…";
        }

        private struct DirectoryTask
        {
            public DirectoryTask(string fullPath, string relativePath, int depth)
            {
                FullPath = fullPath;
                RelativePath = relativePath;
                Depth = depth;
            }

            public string FullPath { get; }

            public string RelativePath { get; }

            public int Depth { get; }
        }
    }
}
