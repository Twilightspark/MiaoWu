using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Abstractions;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.Settings;
using MiaoWu.Core.Versions;
using MiaoWu.Infrastructure.Json;
using MiaoWu.Infrastructure.Tools;

namespace MiaoWu.Infrastructure.Versions
{
    /// <summary>
    /// 工作区版本服务的实现：锁、扫描、提交、回退、分支、保留与 GC 的编排。
    /// </summary>
    /// <remarks>
    /// <para>所有写操作走同一把跨进程命名互斥锁（<c>Local\MiaoWu.Versions.&lt;路径哈希&gt;</c>）
    /// 加进程内门；拿不到锁立即返回「忙」，不排队。</para>
    /// <para>提交顺序固定：先写 blob，再写清单，最后原子写索引。崩溃只会留下没人引用的
    /// blob（GC 清理）或一个未被索引收录的清单（重建时收进列表）。</para>
    /// </remarks>
    public sealed class WorkspaceVersionService : IWorkspaceVersionService
    {
        private const string ReadmeText =
            "# MiaoWu 工作区版本历史\r\n"
            + "\r\n"
            + "- 本目录由 MiaoWu 自动维护；删除后历史不可恢复。\r\n"
            + "- `objects\\` 按 SHA-256 保存文件内容；`snapshots\\` 每个版本一份压缩清单；"
            + "`index.json` 是派生索引，损坏后会自动重建。\r\n"
            + "- 所有以 `.` 开头的文件与目录、证书 / 私钥与依赖目录不进入版本历史。\r\n"
            + "- 版本库保存的是明文副本，不是加密保险箱；需要加密请使用 BitLocker / EFS。\r\n";

        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        private readonly string _workspacePath;
        private readonly string _versionsRoot;
        private readonly IClock _clock;
        private readonly IAgentLogger _logger;
        private readonly Func<WorkspaceVersionSettings> _settingsProvider;
        private readonly VersionObjectStore _objects;
        private readonly VersionManifestStore _manifests;
        private readonly VersionIndexStore _indexes;
        private readonly VersionRestorer _restorer;
        private readonly VersionAuditLog _audit;
        private readonly object _gate = new object();
        private readonly string _mutexName;

        public WorkspaceVersionService(
            string workspacePath,
            IClock clock,
            IAgentLogger logger = null,
            Func<WorkspaceVersionSettings> settingsProvider = null,
            string logsDirectory = null)
        {
            if (string.IsNullOrWhiteSpace(workspacePath))
            {
                throw new ArgumentException("工作区路径不能为空。", nameof(workspacePath));
            }

            _workspacePath = Path.GetFullPath(workspacePath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            _versionsRoot = VersionStoreLayout.GetRoot(_workspacePath);
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
            _logger = logger ?? NullAgentLogger.Instance;
            _settingsProvider = settingsProvider ?? (() => new WorkspaceVersionSettings());

            _objects = new VersionObjectStore(_versionsRoot);
            _manifests = new VersionManifestStore(_versionsRoot);
            _indexes = new VersionIndexStore(_versionsRoot);
            _audit = string.IsNullOrWhiteSpace(logsDirectory) ? null : new VersionAuditLog(logsDirectory);

            var sandbox = new WorkspacePathSandbox(_workspacePath, FileSystemPathProbe.Instance);
            _restorer = new VersionRestorer(_workspacePath, sandbox, _objects);

            string key = VersionObjectStore.ComputeHash(
                Encoding.UTF8.GetBytes(_workspacePath.ToLowerInvariant()));
            _mutexName = @"Local\MiaoWu.Versions." + key.Substring(0, 16);
        }

        public string WorkspacePath
        {
            get { return _workspacePath; }
        }

        public string LibraryPath
        {
            get { return _versionsRoot; }
        }

        /// <summary>本进程里的版本库是否正忙（供 UI 显示忙碌条）。</summary>
        public bool IsBusy
        {
            get
            {
                using (MutexScope scope = TryAcquire())
                {
                    return scope == null;
                }
            }
        }

        public Task<VersionSnapshot> CreateSnapshotAsync(
            VersionSnapshotRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            VersionSnapshotRequest value = request ?? new VersionSnapshotRequest
            {
                Trigger = VersionTrigger.Manual
            };

            lock (_gate)
            {
                using (Acquire())
                {
                    VersionLibraryIndex index = LoadIndex();
                    ScanOutcome scan = Scan(index, false, true, cancellationToken);
                    VersionSnapshot snapshot = Commit(
                        index,
                        scan,
                        value.Trigger,
                        value.Label,
                        value.SessionId,
                        value.Turn,
                        value.AllowEmpty || value.Trigger == VersionTrigger.Manual,
                        null,
                        true);

                    if (snapshot == null)
                    {
                        _logger.Info(
                            "versions.snapshot",
                            "没有变化，未产生版本（" + VersionTriggerText.ToJson(value.Trigger) + "）。");
                    }

                    return Task.FromResult(snapshot);
                }
            }
        }

        public Task<IReadOnlyList<VersionSnapshot>> ListAsync(
            int limit,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                VersionLibraryIndex index = LoadIndex();
                var list = new List<VersionSnapshot>();
                List<VersionSnapshot> summaries = index.Snapshots == null
                    ? new List<VersionSnapshot>()
                    : new List<VersionSnapshot>(index.Snapshots);

                summaries.Sort((a, b) => b.CreatedAt.CompareTo(a.CreatedAt));
                int max = limit <= 0 ? 500 : limit;
                foreach (VersionSnapshot snapshot in summaries)
                {
                    if (list.Count >= max)
                    {
                        break;
                    }

                    list.Add(snapshot.ToSummary());
                }

                return Task.FromResult<IReadOnlyList<VersionSnapshot>>(list);
            }
        }

        public Task<VersionSnapshot> GetAsync(string snapshotId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                VersionLibraryIndex index = LoadIndex();
                VersionSnapshot summary = index.FindSnapshot(snapshotId);
                if (summary != null && summary.IsCorrupt)
                {
                    throw new VersionStoreException(
                        VersionErrorKind.Corrupt,
                        "这个版本的清单已损坏，无法查看。",
                        "可以删除它；其他版本不受影响。");
                }

                VersionSnapshot snapshot = _manifests.Read(snapshotId);
                if (summary != null)
                {
                    snapshot.IsPinned = summary.IsPinned;
                    snapshot.LibraryBytes = summary.LibraryBytes;
                }

                return Task.FromResult(snapshot);
            }
        }

        public Task<byte[]> ReadBlobAsync(
            string hash,
            long maxBytes,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(hash) || !VersionStoreLayout.IsValidHash(hash))
            {
                return Task.FromResult<byte[]>(null);
            }

            // maxBytes <= 0 表示不额外限制，由对象库自己的硬上限兜底。
            long limit = maxBytes > 0 ? maxBytes : 0;
            lock (_gate)
            {
                try
                {
                    byte[] content = _objects.Read(hash, limit);
                    if (maxBytes > 0 && content.LongLength > maxBytes)
                    {
                        return Task.FromResult<byte[]>(null);
                    }

                    return Task.FromResult(content);
                }
                catch (VersionStoreException)
                {
                    // 对象已被 GC 或内容损坏：按「不可用」返回，预览显示无法读取。
                    return Task.FromResult<byte[]>(null);
                }
                catch (Exception exception) when (
                    exception is IOException || exception is UnauthorizedAccessException)
                {
                    return Task.FromResult<byte[]>(null);
                }
            }
        }

        public Task<VersionDiff> DiffAsync(
            string snapshotId,
            string parentId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                VersionSnapshot snapshot = _manifests.Read(snapshotId);
                string parent = string.IsNullOrWhiteSpace(parentId)
                    ? snapshot.ParentId
                    : parentId;

                var diff = new VersionDiff
                {
                    SnapshotId = snapshot.Id,
                    ParentId = parent
                };

                List<VersionEntry> previous = new List<VersionEntry>();
                if (!string.IsNullOrEmpty(parent) && VersionIds.IsValid(parent))
                {
                    try
                    {
                        previous = _manifests.Read(parent).Entries;
                    }
                    catch (VersionStoreException)
                    {
                        // 父版本已被清理：按新增全部处理，不阻断查看。
                        previous = new List<VersionEntry>();
                    }
                }

                var previousByPath = new Dictionary<string, VersionEntry>(StringComparer.OrdinalIgnoreCase);
                if (previous != null)
                {
                    foreach (VersionEntry entry in previous)
                    {
                        if (entry != null)
                        {
                            previousByPath[entry.Path] = entry;
                        }
                    }
                }

                var currentPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (VersionEntry entry in snapshot.Entries)
                {
                    if (entry == null)
                    {
                        continue;
                    }

                    currentPaths.Add(entry.Path);
                    VersionEntry old;
                    if (!previousByPath.TryGetValue(entry.Path, out old))
                    {
                        diff.Changes.Add(new VersionChange
                        {
                            Path = entry.Path,
                            Kind = VersionChangeKind.Added,
                            NewSize = entry.Size,
                            NewHash = entry.Hash
                        });
                    }
                    else if (!string.Equals(old.Hash, entry.Hash, StringComparison.Ordinal))
                    {
                        diff.Changes.Add(new VersionChange
                        {
                            Path = entry.Path,
                            Kind = VersionChangeKind.Modified,
                            OldSize = old.Size,
                            NewSize = entry.Size,
                            OldHash = old.Hash,
                            NewHash = entry.Hash
                        });
                    }
                }

                foreach (VersionEntry old in previousByPath.Values)
                {
                    if (!currentPaths.Contains(old.Path))
                    {
                        diff.Changes.Add(new VersionChange
                        {
                            Path = old.Path,
                            Kind = VersionChangeKind.Deleted,
                            OldSize = old.Size,
                            OldHash = old.Hash
                        });
                    }
                }

                diff.Changes.Sort((a, b) => WorkspaceScanPolicy.ComparePaths(a.Path, b.Path));
                return Task.FromResult(diff);
            }
        }

        public Task<RestorePlan> PlanRestoreAsync(
            string snapshotId,
            RestoreMode mode,
            string relativePath,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                using (Acquire())
                {
                    VersionLibraryIndex index = LoadIndex();
                    VersionSnapshot target = ReadRestorableSnapshot(index, snapshotId);
                    ScanOutcome scan = Scan(index, false, false, cancellationToken);
                    RestorePlan plan = _restorer.BuildPlan(
                        target,
                        ToDictionary(scan.Scan.Entries),
                        mode,
                        relativePath);

                    return Task.FromResult(plan);
                }
            }
        }

        public Task<RestoreResult> RestoreAsync(
            VersionRestoreRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request == null || string.IsNullOrWhiteSpace(request.SnapshotId))
            {
                throw new VersionStoreException(
                    VersionErrorKind.NotFound,
                    "没有指定要恢复到的版本。",
                    "在版本列表里选择一个版本后重试。");
            }

            lock (_gate)
            {
                using (Acquire())
                {
                    VersionLibraryIndex index = LoadIndex();
                    VersionSnapshot target = ReadRestorableSnapshot(index, request.SnapshotId);

                    // 1. 扫描当前磁盘，并把它保存成 S0（没有变化就沿用 HEAD）。
                    ScanOutcome before = Scan(index, false, true, cancellationToken);
                    VersionSnapshot pre = before.Head;
                    if (before.Head == null || HasChanges(before))
                    {
                        pre = Commit(
                            index,
                            before,
                            VersionTrigger.PreRestore,
                            "回退前",
                            request.SessionId,
                            request.Turn,
                            before.Head != null,
                            null,
                            false);
                    }

                    // 2. 生成回退计划（只读），路径非法会整次拒绝。
                    RestorePlan plan = _restorer.BuildPlan(
                        target,
                        ToDictionary(before.Scan.Entries),
                        request.Mode,
                        request.RelativePath);

                    // 3. 执行写盘；回收区目录名提前用 S1 的 id，便于追溯。
                    string nextId = NextSnapshotId();
                    string trashDirectory = VersionStoreLayout.GetTrashPath(_workspacePath, nextId, null);
                    RestoreResult result = _restorer.Apply(
                        plan,
                        target,
                        trashDirectory,
                        cancellationToken);

                    // 4. 重新扫描实际磁盘，把结果拍成 S1（可再次回退）。
                    ScanOutcome after = Scan(index, true, true, cancellationToken);
                    VersionSnapshot restored = Commit(
                        index,
                        after,
                        request.Trigger,
                        BuildRestoreLabel(target, request.Mode),
                        request.SessionId,
                        request.Turn,
                        true,
                        nextId,
                        false);

                    if (restored != null)
                    {
                        restored.RestoredFrom = target.Id;
                        restored.Stats.Restored = result.Restored;
                        restored.Stats.Modified = result.Modified;
                        restored.Stats.Moved = result.Moved;
                        restored.Stats.Failed = result.Failed;
                        if (result.Partial)
                        {
                            restored.Label = string.IsNullOrEmpty(restored.Label)
                                ? "回退（部分失败）"
                                : restored.Label + "（部分失败）";
                        }

                        // 回退统计要补进同一份清单：先把库体积迭代到不动点，再一次写出。
                        restored.LibraryBytes = after.Scan.NewBlobBytes;
                        for (int i = 0; i < 4; i++)
                        {
                            long total = after.Scan.NewBlobBytes + _manifests.Measure(restored);
                            if (total == restored.LibraryBytes)
                            {
                                break;
                            }

                            restored.LibraryBytes = total;
                        }

                        _manifests.Write(restored);

                        VersionSnapshot summary = restored.ToSummary();
                        index.Snapshots.RemoveAll(s => s != null && string.Equals(s.Id, restored.Id, StringComparison.Ordinal));
                        index.Snapshots.Add(summary);
                        index.Refs[restored.Branch] = restored.Id;
                        index.HeadBranch = restored.Branch;
                        index.HeadSnapshotId = restored.Id;
                        index.UpdatedAt = _clock.UtcNow;
                        _indexes.Save(index);

                        result.SnapshotId = restored.Id;
                    }

                    result.PreSnapshotId = pre == null ? null : pre.Id;
                    result.TargetSnapshotId = target.Id;

                    _logger.Info(
                        "versions.restore",
                        "回退到 " + target.Id + "：恢复 " + result.Restored
                        + "、修改 " + result.Modified + "、移动 " + result.Moved
                        + "、失败 " + result.Failed + "。");

                    WriteAudit("versions.restore", audit =>
                    {
                        audit["target"] = JsonValue.From(target.Id);
                        audit["pre"] = JsonValue.From(result.PreSnapshotId);
                        audit["post"] = JsonValue.From(result.SnapshotId);
                        audit["mode"] = JsonValue.From(request.Mode == RestoreMode.Exact ? "exact" : "keep");
                        audit["restored"] = JsonValue.From(result.Restored);
                        audit["modified"] = JsonValue.From(result.Modified);
                        audit["moved"] = JsonValue.From(result.Moved);
                        audit["failed"] = JsonValue.From(result.Failed);
                        audit["partial"] = JsonValue.From(result.Partial);
                    });

                    return Task.FromResult(result);
                }
            }
        }

        public Task DeleteAsync(string snapshotId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                using (Acquire())
                {
                    VersionLibraryIndex index = LoadIndex();
                    VersionSnapshot summary = index.FindSnapshot(snapshotId);
                    if (summary == null)
                    {
                        throw new VersionStoreException(
                            VersionErrorKind.NotFound,
                            "找不到要删除的版本。",
                            "刷新版本列表后重试。");
                    }

                    foreach (VersionSnapshot other in index.Snapshots)
                    {
                        if (other != null
                            && string.Equals(other.ParentId, snapshotId, StringComparison.Ordinal))
                        {
                            throw new VersionStoreException(
                                VersionErrorKind.DeleteBlocked,
                                "这个版本后面还有更新的版本，不能单独删除。",
                                "从最新的版本开始删，或先清理自动版本。");
                        }
                    }

                    bool deletedBranchHead = false;
                    string headBranch = index.HeadBranch;
                    if (index.Refs != null && index.Refs.ContainsKey(headBranch)
                        && string.Equals(index.Refs[headBranch], snapshotId, StringComparison.Ordinal))
                    {
                        deletedBranchHead = true;
                    }

                    _manifests.Delete(snapshotId);
                    index.RemoveSnapshot(snapshotId);
                    index.UpdatedAt = _clock.UtcNow;
                    _indexes.Save(index);

                    _logger.Info("versions.delete", "已删除版本 " + snapshotId + "。");
                    WriteAudit("versions.delete", audit =>
                    {
                        audit["snapshot"] = JsonValue.From(snapshotId);
                        audit["branchHead"] = JsonValue.From(deletedBranchHead);
                    });

                    return Task.CompletedTask;
                }
            }
        }

        public Task SetPinnedAsync(
            string snapshotId,
            bool pinned,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                VersionLibraryIndex index = LoadIndex();
                VersionSnapshot summary = index.FindSnapshot(snapshotId);
                if (summary == null)
                {
                    throw new VersionStoreException(
                        VersionErrorKind.NotFound,
                        "找不到这个版本。",
                        "刷新版本列表后重试。");
                }

                summary.IsPinned = pinned;
                index.UpdatedAt = _clock.UtcNow;
                _indexes.Save(index);
                return Task.CompletedTask;
            }
        }

        public Task<IReadOnlyList<VersionBranch>> ListBranchesAsync(
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                VersionLibraryIndex index = LoadIndex();
                return Task.FromResult<IReadOnlyList<VersionBranch>>(index.ToBranches());
            }
        }

        public Task<VersionBranch> CreateBranchAsync(
            string name,
            string fromSnapshotId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                using (Acquire())
                {
                    if (!VersionBranchNames.IsValid(name))
                    {
                        throw new VersionStoreException(
                            VersionErrorKind.InvalidId,
                            "分支名只能用字母、数字、下划线与 /，长度不超过 60。",
                            "换一个名字后重试。");
                    }

                    VersionLibraryIndex index = LoadIndex();
                    if (index.Refs != null && index.Refs.ContainsKey(name))
                    {
                        throw new VersionStoreException(
                            VersionErrorKind.DuplicateBranch,
                            "已经存在同名分支：" + name,
                            "换一个名字。");
                    }

                    if (index.FindSnapshot(fromSnapshotId) == null)
                    {
                        throw new VersionStoreException(
                            VersionErrorKind.NotFound,
                            "找不到分支要指向的版本。",
                            "刷新版本列表后重试。");
                    }

                    index.Refs[name] = fromSnapshotId;
                    index.UpdatedAt = _clock.UtcNow;
                    _indexes.Save(index);

                    _logger.Info("versions.branch", "新建分支 " + name + " → " + fromSnapshotId + "。");
                    WriteAudit("versions.branch.create", audit =>
                    {
                        audit["branch"] = JsonValue.From(name);
                        audit["from"] = JsonValue.From(fromSnapshotId);
                    });

                    return Task.FromResult(index.FindBranch(name));
                }
            }
        }

        public Task SwitchBranchAsync(string name, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                using (Acquire())
                {
                    VersionLibraryIndex index = LoadIndex();
                    if (index.Refs == null || !index.Refs.ContainsKey(name))
                    {
                        throw new VersionStoreException(
                            VersionErrorKind.NotFound,
                            "找不到分支：" + name,
                            "刷新分支列表后重试。");
                    }

                    string targetId = index.Refs[name];
                    if (string.Equals(index.HeadBranch, name, StringComparison.Ordinal))
                    {
                        return Task.CompletedTask;
                    }

                    VersionSnapshot target = ReadRestorableSnapshot(index, targetId);

                    // 先强制拍当前状态；拍失败就不切换，宁可不动也不丢现场。
                    ScanOutcome before = Scan(index, false, true, cancellationToken);
                    if (before.Head == null || HasChanges(before))
                    {
                        Commit(
                            index,
                            before,
                            VersionTrigger.SessionStart,
                            "切换分支前",
                            null,
                            0,
                            before.Head != null,
                            null,
                            false);
                    }

                    RestorePlan plan = _restorer.BuildPlan(
                        target,
                        ToDictionary(before.Scan.Entries),
                        RestoreMode.KeepNewFiles,
                        null);
                    string trashDirectory = VersionStoreLayout.GetTrashPath(_workspacePath, NextSnapshotId(), null);
                    RestoreResult result = _restorer.Apply(
                        plan,
                        target,
                        trashDirectory,
                        cancellationToken);
                    if (result.Failed > 0)
                    {
                        throw new VersionStoreException(
                            VersionErrorKind.Io,
                            "切换分支时有 " + result.Failed + " 个文件写回失败。",
                            "关闭占用文件的程序后重试；当前分支的位置没有改变。");
                    }

                    index.HeadBranch = name;
                    index.HeadSnapshotId = targetId;
                    index.UpdatedAt = _clock.UtcNow;
                    _indexes.Save(index);

                    _logger.Info("versions.branch", "已切换到分支 " + name + "。");
                    WriteAudit("versions.branch.switch", audit =>
                    {
                        audit["branch"] = JsonValue.From(name);
                        audit["head"] = JsonValue.From(targetId);
                    });

                    return Task.CompletedTask;
                }
            }
        }

        public Task DeleteBranchAsync(string name, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                using (Acquire())
                {
                    VersionLibraryIndex index = LoadIndex();
                    if (string.IsNullOrEmpty(name)
                        || index.Refs == null
                        || !index.Refs.ContainsKey(name))
                    {
                        throw new VersionStoreException(
                            VersionErrorKind.NotFound,
                            "找不到分支：" + name,
                            "刷新分支列表后重试。");
                    }

                    string headBranch = string.IsNullOrEmpty(index.HeadBranch)
                        ? VersionBranchNames.Main
                        : index.HeadBranch;
                    if (string.Equals(name, headBranch, StringComparison.Ordinal))
                    {
                        throw new VersionStoreException(
                            VersionErrorKind.DeleteBlocked,
                            "不能删除当前分支。",
                            "先切换到其它分支，再删除这一条。");
                    }

                    if (string.Equals(name, VersionBranchNames.Main, StringComparison.Ordinal))
                    {
                        throw new VersionStoreException(
                            VersionErrorKind.DeleteBlocked,
                            "主干分支不能删除。",
                            "可以删除它上面的版本，或新建分支继续。");
                    }

                    index.Refs.Remove(name);
                    index.UpdatedAt = _clock.UtcNow;
                    _indexes.Save(index);

                    _logger.Info("versions.branch", "已删除分支 " + name + "。");
                    WriteAudit("versions.branch.delete", audit =>
                    {
                        audit["branch"] = JsonValue.From(name);
                    });

                    return Task.CompletedTask;
                }
            }
        }

        public Task<VersionsStatus> GetStatusAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            WorkspaceVersionSettings settings = GetSettings();
            var status = new VersionsStatus
            {
                Enabled = settings.Enabled,
                CaptureOnTurnStart = settings.CaptureOnTurnStart,
                IntervalMinutes = settings.IntervalMinutes,
                LibraryPath = _versionsRoot,
                MaxBytes = settings.MaxBytes
            };

            lock (_gate)
            {
                VersionLibraryIndex index = LoadIndex();
                status.SnapshotCount = index.Snapshots == null ? 0 : index.Snapshots.Count;
                status.BranchCount = index.Refs == null ? 0 : index.Refs.Count;
                status.HeadBranch = string.IsNullOrEmpty(index.HeadBranch)
                    ? VersionBranchNames.Main
                    : index.HeadBranch;
                status.HeadSnapshotId = index.HeadSnapshotId;
                status.CorruptCount = index.CorruptCount;
                status.Branches = new List<VersionBranch>(index.ToBranches());
                status.LibraryBytes = MeasureLibraryBytes();

                VersionSnapshot head = null;
                for (int i = index.Snapshots.Count - 1; i >= 0; i--)
                {
                    VersionSnapshot snapshot = index.Snapshots[i];
                    if (snapshot != null && !snapshot.IsCorrupt)
                    {
                        head = snapshot;
                        break;
                    }
                }

                if (head != null)
                {
                    status.LastSavedAt = head.CreatedAt;
                    status.FileCount = head.FileCount;
                }

                string pauseReason = EvaluatePauseReason();
                status.AutoSavePaused = pauseReason != null;
                status.PauseReason = pauseReason;
                status.IsBusy = IsBusy;
            }

            return Task.FromResult(status);
        }

        public Task<int> GcAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                using (Acquire())
                {
                    VersionLibraryIndex index = LoadIndex();
                    var reachable = new HashSet<string>(StringComparer.Ordinal);
                    foreach (VersionSnapshot snapshot in index.Snapshots)
                    {
                        if (snapshot != null && !string.IsNullOrEmpty(snapshot.Id))
                        {
                            reachable.Add(snapshot.Id);
                        }
                    }

                    // 已被索引删除但清单还留在磁盘上的孤儿（崩溃残留）：超过宽限期就清掉。
                    DateTimeOffset now = _clock.UtcNow;
                    foreach (string id in _manifests.ListSnapshotIds())
                    {
                        if (reachable.Contains(id))
                        {
                            continue;
                        }

                        try
                        {
                            var info = new FileInfo(_manifests.GetManifestPath(id));
                            if (now - new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero) > TimeSpan.FromHours(24))
                            {
                                _manifests.Delete(id);
                            }
                        }
                        catch (Exception)
                        {
                        }
                    }

                    var usedHashes = new HashSet<string>(StringComparer.Ordinal);
                    foreach (VersionSnapshot summary in index.Snapshots)
                    {
                        if (summary == null || summary.IsCorrupt)
                        {
                            continue;
                        }

                        try
                        {
                            VersionSnapshot full = _manifests.Read(summary.Id);
                            foreach (VersionEntry entry in full.Entries)
                            {
                                if (entry != null)
                                {
                                    usedHashes.Add(entry.Hash);
                                }
                            }
                        }
                        catch (VersionStoreException)
                        {
                            // 清单损坏：它的 blob 下个版本再清。
                            continue;
                        }
                    }

                    int deleted = 0;
                    long freed = 0;
                    foreach (VersionObjectInfo info in _objects.Enumerate())
                    {
                        if (usedHashes.Contains(info.Hash))
                        {
                            continue;
                        }

                        if (now - info.LastWriteUtc <= TimeSpan.FromHours(24))
                        {
                            // 正在进行的快照可能刚写完 blob、还没写清单。
                            continue;
                        }

                        if (_objects.Delete(info.Hash))
                        {
                            deleted++;
                            freed += info.StoredBytes;
                        }
                    }

                    _objects.CleanTemp();
                    CleanTrash(now);

                    _logger.Info(
                        "versions.gc",
                        "清理 " + deleted + " 个未引用对象，释放 " + freed + " 字节。");
                    WriteAudit("versions.gc", audit =>
                    {
                        audit["objects"] = JsonValue.From(deleted);
                        audit["bytes"] = JsonValue.From(freed);
                    });

                    return Task.FromResult(deleted);
                }
            }
        }

        public Task<TurnCheckpoint> CaptureTurnCheckpointAsync(
            string sessionId,
            int turn,
            CancellationToken cancellationToken)
        {
            WorkspaceVersionSettings settings = GetSettings();
            if (!settings.Enabled || !settings.CaptureOnTurnStart)
            {
                return Task.FromResult<TurnCheckpoint>(null);
            }

            VersionSnapshot snapshot = CreateSnapshotAsync(
                new VersionSnapshotRequest
                {
                    Trigger = VersionTrigger.SessionStart,
                    SessionId = sessionId,
                    Turn = turn
                },
                cancellationToken).GetAwaiter().GetResult();

            string snapshotId = snapshot == null ? null : snapshot.Id;
            if (snapshotId == null)
            {
                // 没有变化就不重复拍；当前 HEAD 已经描述了这一刻的状态，直接绑定它。
                lock (_gate)
                {
                    VersionLibraryIndex index = LoadIndex();
                    snapshotId = index.HeadSnapshotId;
                }
            }

            if (string.IsNullOrEmpty(snapshotId))
            {
                return Task.FromResult<TurnCheckpoint>(null);
            }

            return Task.FromResult(new TurnCheckpoint
            {
                SnapshotId = snapshotId,
                Turn = turn,
                At = _clock.UtcNow
            });
        }

        private sealed class ScanOutcome
        {
            public VersionScanResult Scan { get; set; }

            public VersionSnapshot Head { get; set; }
        }

        private sealed class MutexScope : IDisposable
        {
            private readonly Mutex _mutex;
            private bool _released;

            public MutexScope(Mutex mutex)
            {
                _mutex = mutex;
            }

            public void Dispose()
            {
                if (_released)
                {
                    return;
                }

                _released = true;
                try
                {
                    _mutex.ReleaseMutex();
                }
                catch (Exception)
                {
                }
                finally
                {
                    _mutex.Dispose();
                }
            }
        }

        private MutexScope Acquire()
        {
            MutexScope scope = TryAcquire();
            if (scope == null)
            {
                throw new VersionStoreException(
                    VersionErrorKind.Busy,
                    "版本库正在保存或回退，请稍后再试。",
                    "等当前操作结束；如果长时间没动静，重启应用后重试。");
            }

            return scope;
        }

        private MutexScope TryAcquire()
        {
            Mutex mutex;
            try
            {
                mutex = new Mutex(false, _mutexName);
            }
            catch (Exception)
            {
                // 命名互斥锁不可用（受限环境）：退化为进程内门，至少不并发写。
                return new MutexScope(new Mutex(false));
            }

            bool acquired;
            try
            {
                acquired = mutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }
            catch (Exception)
            {
                mutex.Dispose();
                return new MutexScope(new Mutex(false));
            }

            if (!acquired)
            {
                mutex.Dispose();
                return null;
            }

            return new MutexScope(mutex);
        }

        private WorkspaceVersionSettings GetSettings()
        {
            WorkspaceVersionSettings settings = _settingsProvider();
            return WorkspaceVersionSettings.Normalize(settings);
        }

        private VersionLibraryIndex LoadIndex()
        {
            return _indexes.LoadOrRebuild(_workspacePath);
        }

        private ScanOutcome Scan(
            VersionLibraryIndex index,
            bool forceHash,
            bool writeObjects,
            CancellationToken cancellationToken)
        {
            VersionSnapshot head = null;
            if (!string.IsNullOrEmpty(index.HeadSnapshotId))
            {
                try
                {
                    head = _manifests.Read(index.HeadSnapshotId);
                }
                catch (VersionStoreException exception)
                {
                    _logger.Warn(
                        "versions.head",
                        "HEAD 清单不可用（" + exception.Kind + "），本次按空历史快照：" + exception.Message);
                }
            }

            var previous = new Dictionary<string, VersionEntry>(StringComparer.OrdinalIgnoreCase);
            if (head != null && head.Entries != null)
            {
                foreach (VersionEntry entry in head.Entries)
                {
                    if (entry != null)
                    {
                        previous[entry.Path] = entry;
                    }
                }
            }

            // 设置可能刚被改动：每次扫描都按当前排除规则与单文件上限建扫描器。
            WorkspaceVersionSettings settings = GetSettings();
            var policy = new WorkspaceScanPolicy(settings.SensitiveExcludes, settings.Excludes);
            var scanner = new WorkspaceVersionScanner(
                _workspacePath,
                policy,
                settings.MaxFileBytes,
                _clock);

            VersionScanResult scan = scanner.Scan(
                previous,
                _objects,
                forceHash,
                writeObjects,
                cancellationToken);

            return new ScanOutcome { Scan = scan, Head = head };
        }

        private VersionSnapshot Commit(
            VersionLibraryIndex index,
            ScanOutcome outcome,
            VersionTrigger trigger,
            string label,
            string sessionId,
            int turn,
            bool allowEmpty,
            string forcedId,
            bool prune)
        {
            var previous = new Dictionary<string, VersionEntry>(StringComparer.OrdinalIgnoreCase);
            if (outcome.Head != null && outcome.Head.Entries != null)
            {
                foreach (VersionEntry entry in outcome.Head.Entries)
                {
                    if (entry != null)
                    {
                        previous[entry.Path] = entry;
                    }
                }
            }

            var currentPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int added = 0;
            int modified = 0;
            foreach (VersionEntry entry in outcome.Scan.Entries)
            {
                currentPaths.Add(entry.Path);
                VersionEntry old;
                if (!previous.TryGetValue(entry.Path, out old))
                {
                    added++;
                }
                else if (!string.Equals(old.Hash, entry.Hash, StringComparison.Ordinal))
                {
                    modified++;
                }
            }

            int deleted = 0;
            foreach (VersionEntry old in previous.Values)
            {
                if (!currentPaths.Contains(old.Path))
                {
                    deleted++;
                }
            }

            bool hasChanges = added > 0 || modified > 0 || deleted > 0;
            if (!hasChanges && outcome.Head != null && !allowEmpty)
            {
                return null;
            }

            var stats = new VersionStats
            {
                Files = outcome.Scan.Entries.Count,
                Bytes = outcome.Scan.TotalBytes,
                Added = added,
                Modified = modified,
                Deleted = deleted,
                Skipped = CountSkips(outcome.Scan),
                Unstable = outcome.Scan.Unstable
            };

            string id = string.IsNullOrEmpty(forcedId) ? NextSnapshotId() : forcedId;
            string branch = string.IsNullOrEmpty(index.HeadBranch)
                ? VersionBranchNames.Main
                : index.HeadBranch;

            var snapshot = new VersionSnapshot
            {
                Id = id,
                ParentId = outcome.Head == null ? null : outcome.Head.Id,
                Branch = branch,
                CreatedAt = _clock.UtcNow,
                Trigger = trigger,
                Label = string.IsNullOrWhiteSpace(label) ? null : label.Trim(),
                SessionId = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId,
                Turn = turn,
                Stats = stats,
                Skipped = outcome.Scan.Skipped,
                Entries = outcome.Scan.Entries,
                LibraryBytes = outcome.Scan.NewBlobBytes
            };

            // 清单头记录「含清单」的库体积，而清单体积又取决于这个数字的位数：
            // 先按 blob 体积测一次，再迭代到不动点，最后只写一遍（不靠写两次取大小）。
            snapshot.LibraryBytes = outcome.Scan.NewBlobBytes;
            for (int i = 0; i < 4; i++)
            {
                long total = outcome.Scan.NewBlobBytes + _manifests.Measure(snapshot);
                if (total == snapshot.LibraryBytes)
                {
                    break;
                }

                snapshot.LibraryBytes = total;
            }

            long manifestBytes = _manifests.Write(snapshot);

            if (index.Refs == null)
            {
                index.Refs = new Dictionary<string, string>(StringComparer.Ordinal);
            }

            index.Snapshots.RemoveAll(s => s != null && string.Equals(s.Id, id, StringComparison.Ordinal));
            index.Snapshots.Add(snapshot.ToSummary());
            index.Refs[branch] = id;
            index.HeadBranch = branch;
            index.HeadSnapshotId = id;
            index.WorkspacePath = _workspacePath;
            index.UpdatedAt = _clock.UtcNow;
            _indexes.Save(index);

            _logger.Info(
                "versions.snapshot",
                "版本 " + id + "（" + VersionTriggerText.ToJson(trigger) + "）："
                + stats.Files + " 个文件，+" + added + " ~" + modified + " −" + deleted
                + "，清单 " + manifestBytes + " 字节。");

            if (trigger == VersionTrigger.Manual)
            {
                WriteAudit("versions.snapshot.manual", audit =>
                {
                    audit["snapshot"] = JsonValue.From(id);
                    audit["label"] = JsonValue.From(snapshot.Label);
                    audit["files"] = JsonValue.From(stats.Files);
                    audit["bytes"] = JsonValue.From(stats.Bytes);
                });
            }

            if (prune)
            {
                Prune(index);
            }

            return snapshot;
        }

        private void Prune(VersionLibraryIndex index)
        {
            WorkspaceVersionSettings settings = GetSettings();
            VersionRetentionResult result = VersionRetentionPolicy.SelectPrunable(
                index.Snapshots,
                index.ToBranches(),
                index.HeadSnapshotId,
                _clock.UtcNow,
                settings.MaxSnapshots,
                settings.MaxBytes);

            if (result.RemovedIds.Count == 0)
            {
                return;
            }

            var removed = new HashSet<string>(result.RemovedIds, StringComparer.Ordinal);
            foreach (string id in result.RemovedIds)
            {
                try
                {
                    _manifests.Delete(id);
                }
                catch (VersionStoreException exception)
                {
                    _logger.Warn("versions.prune", "删除版本清单失败：" + exception.Message);
                }

                index.Snapshots.RemoveAll(s => s != null && string.Equals(s.Id, id, StringComparison.Ordinal));
            }

            foreach (VersionSnapshot snapshot in index.Snapshots)
            {
                if (snapshot != null && !string.IsNullOrEmpty(snapshot.ParentId)
                    && removed.Contains(snapshot.ParentId))
                {
                    snapshot.ParentId = null;
                }
            }

            if (!string.IsNullOrEmpty(index.HeadSnapshotId) && removed.Contains(index.HeadSnapshotId))
            {
                index.HeadSnapshotId = null;
            }

            index.UpdatedAt = _clock.UtcNow;
            _indexes.Save(index);
            _logger.Info("versions.prune", "保留策略清理了 " + result.RemovedIds.Count + " 个自动版本。");
        }

        private VersionSnapshot ReadRestorableSnapshot(VersionLibraryIndex index, string snapshotId)
        {
            VersionSnapshot summary = index.FindSnapshot(snapshotId);
            if (summary != null && summary.IsCorrupt)
            {
                throw new VersionStoreException(
                    VersionErrorKind.Corrupt,
                    "这个版本的清单已损坏，无法回退。",
                    "选择其他版本；损坏的版本可以删除。");
            }

            VersionSnapshot snapshot = _manifests.Read(snapshotId);
            snapshot.IsPinned = summary != null && summary.IsPinned;
            return snapshot;
        }

        private bool HasChanges(ScanOutcome outcome)
        {
            var previous = new Dictionary<string, VersionEntry>(StringComparer.OrdinalIgnoreCase);
            if (outcome.Head != null && outcome.Head.Entries != null)
            {
                foreach (VersionEntry entry in outcome.Head.Entries)
                {
                    if (entry != null)
                    {
                        previous[entry.Path] = entry;
                    }
                }
            }

            var current = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (VersionEntry entry in outcome.Scan.Entries)
            {
                current.Add(entry.Path);
                VersionEntry old;
                if (!previous.TryGetValue(entry.Path, out old)
                    || !string.Equals(old.Hash, entry.Hash, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            foreach (VersionEntry old in previous.Values)
            {
                if (!current.Contains(old.Path))
                {
                    return true;
                }
            }

            return false;
        }

        private static Dictionary<string, VersionEntry> ToDictionary(List<VersionEntry> entries)
        {
            var map = new Dictionary<string, VersionEntry>(StringComparer.OrdinalIgnoreCase);
            if (entries != null)
            {
                foreach (VersionEntry entry in entries)
                {
                    if (entry != null)
                    {
                        map[entry.Path] = entry;
                    }
                }
            }

            return map;
        }

        private static int CountSkips(VersionScanResult scan)
        {
            int total = 0;
            if (scan.Skipped != null)
            {
                foreach (VersionSkip skip in scan.Skipped)
                {
                    if (skip != null)
                    {
                        total += skip.Count;
                    }
                }
            }

            return total;
        }

        private string NextSnapshotId()
        {
            for (int attempt = 0; attempt < 8; attempt++)
            {
                string id = VersionIds.Create(_clock.UtcNow);
                if (!File.Exists(_manifests.GetManifestPath(id)))
                {
                    return id;
                }
            }

            return VersionIds.Create(_clock.UtcNow.AddMilliseconds(1));
        }

        private long MeasureLibraryBytes()
        {
            long total = 0;
            foreach (string directory in new[] { _objects.ObjectsDirectory, _manifests.SnapshotsDirectory })
            {
                if (!Directory.Exists(directory))
                {
                    continue;
                }

                try
                {
                    foreach (string file in Directory.GetFiles(directory, "*", SearchOption.AllDirectories))
                    {
                        try
                        {
                            total += new FileInfo(file).Length;
                        }
                        catch (Exception)
                        {
                        }
                    }
                }
                catch (Exception)
                {
                }
            }

            try
            {
                if (File.Exists(_indexes.IndexFilePath))
                {
                    total += new FileInfo(_indexes.IndexFilePath).Length;
                }
            }
            catch (Exception)
            {
            }

            return total;
        }

        private string EvaluatePauseReason()
        {
            try
            {
                string root = Path.GetPathRoot(_workspacePath);
                if (string.IsNullOrEmpty(root))
                {
                    return null;
                }

                var drive = new DriveInfo(root);
                if (drive.DriveType == DriveType.Network)
                {
                    return "工作区在网络盘上，自动保存已暂停；可以手动保存。";
                }

                if (drive.IsReady && drive.AvailableFreeSpace < 500L * 1024 * 1024)
                {
                    return "磁盘剩余空间不足 500 MB，自动保存已暂停。";
                }
            }
            catch (Exception)
            {
            }

            return null;
        }

        private void CleanTrash(DateTimeOffset now)
        {
            string trash = VersionStoreLayout.GetTrashDirectory(_workspacePath);
            if (!Directory.Exists(trash))
            {
                return;
            }

            try
            {
                foreach (string directory in Directory.GetDirectories(trash))
                {
                    try
                    {
                        if (now - new DateTimeOffset(Directory.GetLastWriteTimeUtc(directory), TimeSpan.Zero)
                            > TimeSpan.FromDays(30))
                        {
                            Directory.Delete(directory, true);
                        }
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            catch (Exception)
            {
            }
        }

        private void WriteAudit(string eventName, Action<JsonValue> fill)
        {
            if (_audit == null)
            {
                return;
            }

            JsonValue payload = JsonValue.NewObject();
            payload["workspace"] = JsonValue.From(_workspacePath);
            fill?.Invoke(payload);
            _audit.Write(_clock.UtcNow, eventName, payload);
        }

        private static string BuildRestoreLabel(VersionSnapshot target, RestoreMode mode)
        {
            string when = target.CreatedAt.ToLocalTime().ToString("M月d日 HH:mm");
            return "回退到 " + when + (mode == RestoreMode.Exact ? "（精确还原）" : string.Empty);
        }
    }
}
