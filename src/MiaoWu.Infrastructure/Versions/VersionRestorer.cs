using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.Versions;

namespace MiaoWu.Infrastructure.Versions
{
    /// <summary>
    /// 回退的执行器：预演计划 → 逐文件写回 / 移动 → 收集失败。
    /// 只依赖 <see cref="WorkspacePathSandbox"/> 与对象库，不做锁与索引更新（那在服务里）。
    /// </summary>
    public sealed class VersionRestorer
    {
        private const string RestoreTempSuffix = ".miaowu-restore-";

        private readonly string _workspaceRoot;
        private readonly WorkspacePathSandbox _sandbox;
        private readonly VersionObjectStore _objects;

        public VersionRestorer(
            string workspaceRoot,
            WorkspacePathSandbox sandbox,
            VersionObjectStore objects)
        {
            if (string.IsNullOrWhiteSpace(workspaceRoot))
            {
                throw new ArgumentException("工作区根目录不能为空。", nameof(workspaceRoot));
            }

            _workspaceRoot = Path.GetFullPath(workspaceRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            _sandbox = sandbox ?? throw new ArgumentNullException(nameof(sandbox));
            _objects = objects ?? throw new ArgumentNullException(nameof(objects));
        }

        /// <summary>
        /// 生成回退计划。任何一条路径非法都整次拒绝（抛 <see cref="VersionStoreException"/>），
        /// 不写盘。
        /// </summary>
        public RestorePlan BuildPlan(
            VersionSnapshot target,
            IReadOnlyDictionary<string, VersionEntry> current,
            RestoreMode mode,
            string relativePath)
        {
            if (target == null || target.Entries == null)
            {
                throw new VersionStoreException(
                    VersionErrorKind.NotFound,
                    "目标版本没有可用的文件清单。",
                    "重新选择版本；如果清单已损坏，请删除它。");
            }

            if (current == null)
            {
                throw new ArgumentNullException(nameof(current));
            }

            var plan = new RestorePlan
            {
                SnapshotId = target.Id,
                Mode = mode,
                RelativePath = string.IsNullOrWhiteSpace(relativePath)
                    ? null
                    : WorkspaceScanPolicy.NormalizeRelative(relativePath)
            };

            foreach (VersionEntry entry in target.Entries)
            {
                if (entry == null)
                {
                    continue;
                }

                string path = WorkspaceScanPolicy.NormalizeRelative(entry.Path);
                if (plan.RelativePath != null && !string.Equals(path, plan.RelativePath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                Validate(path, plan);

                VersionEntry existing;
                current.TryGetValue(path, out existing);
                if (existing != null && string.Equals(existing.Hash, entry.Hash, StringComparison.Ordinal))
                {
                    continue;
                }

                plan.Changes.Add(new VersionChange
                {
                    Path = path,
                    Kind = existing == null ? VersionChangeKind.Added : VersionChangeKind.Modified,
                    OldSize = existing == null ? 0 : existing.Size,
                    NewSize = entry.Size,
                    OldHash = existing == null ? null : existing.Hash,
                    NewHash = entry.Hash
                });
            }

            foreach (KeyValuePair<string, VersionEntry> pair in current)
            {
                if (pair.Value == null)
                {
                    continue;
                }

                string path = WorkspaceScanPolicy.NormalizeRelative(pair.Key);
                if (plan.RelativePath != null
                    && !string.Equals(path, plan.RelativePath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (ContainsPath(target.Entries, path))
                {
                    continue;
                }

                Validate(path, plan);
                plan.Changes.Add(new VersionChange
                {
                    Path = path,
                    Kind = VersionChangeKind.Deleted,
                    OldSize = pair.Value.Size,
                    NewSize = 0,
                    OldHash = pair.Value.Hash
                });
            }

            plan.Changes.Sort((a, b) => WorkspaceScanPolicy.ComparePaths(a.Path, b.Path));
            plan.Adds = Count(plan.Changes, VersionChangeKind.Added);
            plan.Modifies = Count(plan.Changes, VersionChangeKind.Modified);
            plan.Restores = plan.Adds + plan.Modifies;
            plan.ExtraFiles = Count(plan.Changes, VersionChangeKind.Deleted);

            return plan;
        }

        /// <summary>
        /// 按计划写盘：先写新增 / 修改，再把「精确还原」要移走的文件移进回收区。
        /// 任何单文件失败都记下来继续，最后汇总成 <see cref="RestoreResult"/>。
        /// </summary>
        public RestoreResult Apply(
            RestorePlan plan,
            VersionSnapshot target,
            string trashDirectory,
            CancellationToken cancellationToken)
        {
            if (plan == null)
            {
                throw new ArgumentNullException(nameof(plan));
            }

            var result = new RestoreResult
            {
                TargetSnapshotId = plan.SnapshotId,
                Mode = plan.Mode
            };

            var targetEntries = new Dictionary<string, VersionEntry>(StringComparer.OrdinalIgnoreCase);
            if (target != null && target.Entries != null)
            {
                foreach (VersionEntry entry in target.Entries)
                {
                    if (entry != null)
                    {
                        targetEntries[WorkspaceScanPolicy.NormalizeRelative(entry.Path)] = entry;
                    }
                }
            }

            foreach (VersionChange change in plan.Changes)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    result.Cancelled = true;
                    result.Partial = true;
                    break;
                }

                if (change.Kind == VersionChangeKind.Deleted)
                {
                    continue;
                }

                VersionEntry entry;
                if (!targetEntries.TryGetValue(change.Path, out entry))
                {
                    result.Failures.Add(new VersionFailure
                    {
                        Path = change.Path,
                        Reason = "目标版本里找不到这个文件"
                    });
                    continue;
                }

                try
                {
                    byte[] content = _objects.Read(entry.Hash, entry.Size);
                    string fullPath = ResolveForWrite(change.Path);
                    WriteAtomically(fullPath, content, entry);
                    if (change.Kind == VersionChangeKind.Added)
                    {
                        result.Restored++;
                    }
                    else
                    {
                        result.Modified++;
                    }
                }
                catch (VersionStoreException exception)
                {
                    result.Failures.Add(new VersionFailure { Path = change.Path, Reason = exception.Message });
                }
                catch (Exception exception)
                {
                    result.Failures.Add(new VersionFailure
                    {
                        Path = change.Path,
                        Reason = exception.Message
                    });
                }
            }

            if (plan.Mode == RestoreMode.Exact && !result.Cancelled)
            {
                foreach (VersionChange change in plan.Changes)
                {
                    if (change.Kind != VersionChangeKind.Deleted)
                    {
                        continue;
                    }

                    if (cancellationToken.IsCancellationRequested)
                    {
                        result.Cancelled = true;
                        result.Partial = true;
                        break;
                    }

                    try
                    {
                        string fullPath = ResolveForWrite(change.Path);
                        if (!File.Exists(fullPath))
                        {
                            continue;
                        }

                        string destination = GetUniqueTrashPath(trashDirectory, change.Path);
                        Directory.CreateDirectory(Path.GetDirectoryName(destination));
                        File.Move(fullPath, destination);
                        result.Moved++;
                    }
                    catch (Exception exception)
                    {
                        result.Failures.Add(new VersionFailure
                        {
                            Path = change.Path,
                            Reason = "移入回收区失败：" + exception.Message
                        });
                    }
                }
            }

            result.Failed = result.Failures.Count;
            result.Partial = result.Partial || result.Failures.Count > 0;
            return result;
        }

        private void Validate(string relativePath, RestorePlan plan)
        {
            if (string.IsNullOrWhiteSpace(relativePath)
                || WorkspaceScanPolicy.IsVersionStorePath(relativePath))
            {
                plan.InvalidPaths.Add(relativePath ?? string.Empty);
                throw new VersionStoreException(
                    VersionErrorKind.InvalidPath,
                    "版本清单包含不允许回退的路径，整次回退已取消。",
                    "该版本可能被篡改或损坏，删除它后重新保存。");
            }

            PathSandboxResult sandbox = _sandbox.Resolve(relativePath, PathAccessKind.File, true);
            if (!sandbox.IsAllowed)
            {
                plan.InvalidPaths.Add(relativePath);
                throw new VersionStoreException(
                    VersionErrorKind.InvalidPath,
                    "版本清单里的路径不合法（" + sandbox.Detail + "），整次回退已取消。",
                    "该版本可能被篡改或损坏，删除它后重新保存。");
            }
        }

        private string ResolveForWrite(string relativePath)
        {
            PathSandboxResult sandbox = _sandbox.Resolve(relativePath, PathAccessKind.File, true);
            if (!sandbox.IsAllowed)
            {
                throw new VersionStoreException(
                    VersionErrorKind.InvalidPath,
                    sandbox.Detail,
                    "检查目标路径后重试。");
            }

            return sandbox.NormalizedPath;
        }

        private static void WriteAtomically(string path, byte[] content, VersionEntry entry)
        {
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            if (Directory.Exists(path))
            {
                throw new VersionStoreException(
                    VersionErrorKind.Io,
                    "目标路径现在是目录，无法写入文件。",
                    "先移走该目录，再重试回退。");
            }

            string tempPath = path + RestoreTempSuffix + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(content, 0, content.Length);
                    stream.Flush(true);
                }

                if (File.Exists(path))
                {
                    // 只读文件先清属性，写完再按清单恢复。
                    FileAttributes existing = File.GetAttributes(path);
                    if ((existing & FileAttributes.ReadOnly) != 0)
                    {
                        File.SetAttributes(path, existing & ~FileAttributes.ReadOnly);
                    }

                    try
                    {
                        File.Replace(tempPath, path, null, true);
                    }
                    catch (Exception exception) when (
                        exception is IOException
                        || exception is PlatformNotSupportedException
                        || exception is UnauthorizedAccessException)
                    {
                        // FAT32 / 目标被占用：先把原文件改名让位，再把新文件放进去；
                        // 失败还能改回来。以前是 Delete + Move，原文件已删、新文件未就位时
                        // 断电会永久丢掉用户文件。
                        string displaced = path + RestoreTempSuffix + Guid.NewGuid().ToString("N") + ".bak";
                        File.Move(path, displaced);
                        try
                        {
                            File.Move(tempPath, path);
                        }
                        catch (Exception)
                        {
                            try
                            {
                                if (File.Exists(path))
                                {
                                    File.Delete(path);
                                }

                                File.Move(displaced, path);
                            }
                            catch (Exception)
                            {
                            }

                            throw;
                        }

                        TryDelete(displaced);
                    }
                }
                else
                {
                    File.Move(tempPath, path);
                }
            }
            finally
            {
                TryDelete(tempPath);
            }

            ApplyMetadata(path, entry);
        }

        private static void ApplyMetadata(string path, VersionEntry entry)
        {
            try
            {
                if (entry.ModifiedAt != DateTimeOffset.MinValue)
                {
                    File.SetLastWriteTimeUtc(path, entry.ModifiedAt.UtcDateTime);
                }

                FileAttributes attributes = File.GetAttributes(path);
                if (entry.IsReadOnly)
                {
                    attributes |= FileAttributes.ReadOnly;
                }
                else
                {
                    attributes &= ~FileAttributes.ReadOnly;
                }

                if (entry.IsHidden)
                {
                    attributes |= FileAttributes.Hidden;
                }

                if (entry.IsSystem)
                {
                    attributes |= FileAttributes.System;
                }

                File.SetAttributes(path, attributes);
            }
            catch (Exception)
            {
                // 属性 / 时间写不进去不影响内容已恢复。
            }
        }

        private static string GetUniqueTrashPath(string trashDirectory, string relativePath)
        {
            string destination = Path.Combine(
                trashDirectory,
                relativePath.Replace('/', Path.DirectorySeparatorChar));

            if (!File.Exists(destination) && !Directory.Exists(destination))
            {
                return destination;
            }

            for (int index = 1; index < 1000; index++)
            {
                string candidate = destination + "." + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (!File.Exists(candidate) && !Directory.Exists(candidate))
                {
                    return candidate;
                }
            }

            return destination + "." + Guid.NewGuid().ToString("N").Substring(0, 6);
        }

        private static bool ContainsPath(List<VersionEntry> entries, string path)
        {
            if (entries == null)
            {
                return false;
            }

            foreach (VersionEntry entry in entries)
            {
                if (entry != null
                    && string.Equals(
                        WorkspaceScanPolicy.NormalizeRelative(entry.Path),
                        path,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static int Count(List<VersionChange> changes, VersionChangeKind kind)
        {
            int total = 0;
            foreach (VersionChange change in changes)
            {
                if (change != null && change.Kind == kind)
                {
                    total++;
                }
            }

            return total;
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception)
            {
            }
        }
    }
}
