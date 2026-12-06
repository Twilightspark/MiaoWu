using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Abstractions;
using MiaoWu.Core.Settings;
using MiaoWu.Core.Text;
using MiaoWu.Core.Versions;

namespace MiaoWu.Infrastructure.Versions
{
    /// <summary>
    /// 每轮改动统计：轮末拍 after 快照、与轮前基线求文件级差异，再合并写工具捕获的
    /// 「快照看不见的路径」，最后按文件计行（二进制 / 过大 / 护栏降级）。
    /// </summary>
    /// <remarks>
    /// <para>数据默认来自两个版本快照：<c>baseline</c> 是提问前的检查点，
    /// <c>after</c> 是轮末 <see cref="VersionTrigger.TurnEnd"/> 快照。版本历史关闭、
    /// 检查点失败或 <c>captureOnTurnEnd=false</c> 时退化为「只有写捕获」。</para>
    /// <para>统计可能超时留在后台跑：<see cref="WaitForIdleAsync"/> 让下一轮拍基线前
    /// 先等它收尾，避免 after 快照混进下一轮的写入。</para>
    /// </remarks>
    public sealed class TurnChangesRecorder : ITurnChangesService
    {
        /// <summary>单轮最多为多少个文件读 blob 算行数（护栏，超出的标「未统计」）。</summary>
        private const int MaxCountedFiles = 200;

        /// <summary>单轮累计读取的字节上限。</summary>
        private const long MaxCountedBytes = 64L * 1024 * 1024;

        /// <summary>单轮计行的软时间上限。</summary>
        private static readonly TimeSpan CountBudget = TimeSpan.FromSeconds(2);

        /// <summary>按需 diff 的内存缓存条数。</summary>
        private const int MaxCachedDiffs = 32;

        /// <summary>保留最近几轮的写捕获内容（供卡片按需 diff）。</summary>
        private const int MaxCapturedTurns = 8;

        /// <summary>保留的写捕获内容总字节上限。</summary>
        private const long MaxCapturedBytes = 32L * 1024 * 1024;

        /// <summary>单轮保留的写捕获内容上限；超出的文件预览退回快照。</summary>
        private const long MaxCapturedTurnBytes = 16L * 1024 * 1024;

        /// <summary>统计超时后下一轮最多等它多久。</summary>
        private static readonly TimeSpan IdleWait = TimeSpan.FromSeconds(5);

        private readonly string _workspacePath;
        private readonly IWorkspaceVersionService _versions;
        private readonly ITurnChangeCapture _capture;
        private readonly Func<WorkspaceVersionSettings> _versionSettings;
        private readonly Func<TurnChangesSettings> _settings;
        private readonly IAgentLogger _logger;
        private readonly IClock _clock;
        private readonly object _gate = new object();
        private readonly Dictionary<string, Task<TurnChanges>> _inflight =
            new Dictionary<string, Task<TurnChanges>>(StringComparer.Ordinal);
        private readonly Dictionary<string, TurnFileDiff> _diffCache =
            new Dictionary<string, TurnFileDiff>(StringComparer.Ordinal);
        private readonly List<string> _diffCacheOrder = new List<string>();
        private readonly Dictionary<string, CapturedTurn> _capturedContent =
            new Dictionary<string, CapturedTurn>(StringComparer.Ordinal);
        private readonly List<string> _capturedContentOrder = new List<string>();
        private long _capturedContentBytes;

        public TurnChangesRecorder(
            string workspacePath,
            IWorkspaceVersionService versions,
            ITurnChangeCapture capture,
            Func<WorkspaceVersionSettings> versionSettings,
            Func<TurnChangesSettings> settings,
            IAgentLogger logger,
            IClock clock)
        {
            if (string.IsNullOrWhiteSpace(workspacePath))
            {
                throw new ArgumentException("工作区路径不能为空。", nameof(workspacePath));
            }

            _workspacePath = Path.GetFullPath(workspacePath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            _versions = versions;
            _capture = capture;
            _versionSettings = versionSettings ?? (() => new WorkspaceVersionSettings());
            _settings = settings ?? (() => new TurnChangesSettings());
            _logger = logger ?? NullAgentLogger.Instance;
            _clock = clock ?? SystemClock.Instance;
        }

        public async Task<TurnChanges> RecordAsync(
            TurnChangesRequest request,
            CancellationToken cancellationToken)
        {
            if (request == null
                || string.IsNullOrWhiteSpace(request.SessionId)
                || request.Turn <= 0)
            {
                return null;
            }

            Task<TurnChanges> work = RecordCoreAsync(request, cancellationToken);
            lock (_gate)
            {
                _inflight[request.SessionId] = work;
            }

            try
            {
                return await work.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (Exception exception)
            {
                _logger.Warn(
                    "turnChanges.record",
                    "轮末改动统计失败（不阻塞本轮）：" + exception.Message);
                return null;
            }
        }

        /// <summary>等这一会话的统计收尾；没有在跑的统计时立即返回。</summary>
        public async Task WaitForIdleAsync(string sessionId, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                return;
            }

            Task<TurnChanges> pending;
            lock (_gate)
            {
                _inflight.TryGetValue(sessionId, out pending);
            }

            if (pending == null || pending.IsCompleted)
            {
                return;
            }

            try
            {
                await Task
                    .WhenAny(pending, Task.Delay(IdleWait, cancellationToken))
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        private async Task<TurnChanges> RecordCoreAsync(
            TurnChangesRequest request,
            CancellationToken cancellationToken)
        {
            TurnChangesSettings limits = TurnChangesSettings.Normalize(_settings());
            var items = new Dictionary<string, WorkItem>(StringComparer.OrdinalIgnoreCase);
            string afterSnapshotId = null;

            // 同一轮重试会再统计一次：先丢掉上一次留下的捕获内容，避免预览混进旧版本。
            ForgetCapturedContent(request.SessionId, request.Turn);

            cancellationToken.ThrowIfCancellationRequested();

            if (ShouldCaptureOnTurnEnd()
                && !string.IsNullOrEmpty(request.BaselineSnapshotId)
                && _versions != null)
            {
                afterSnapshotId = await CaptureAfterSnapshotAsync(request, cancellationToken)
                    .ConfigureAwait(false);
                if (!string.IsNullOrEmpty(afterSnapshotId))
                {
                    try
                    {
                        VersionDiff diff = await _versions.DiffAsync(
                            afterSnapshotId,
                            request.BaselineSnapshotId,
                            cancellationToken).ConfigureAwait(false);

                        if (diff != null && diff.Changes != null)
                        {
                            foreach (VersionChange change in diff.Changes)
                            {
                                if (change == null || string.IsNullOrWhiteSpace(change.Path))
                                {
                                    continue;
                                }

                                items[change.Path] = new WorkItem
                                {
                                    Path = NormalizeRelative(change.Path),
                                    OldHash = change.OldHash,
                                    NewHash = change.NewHash,
                                    OldSize = change.OldSize,
                                    NewSize = change.NewSize,
                                    Kind = change.Kind,
                                    FromSnapshot = true
                                };
                            }
                        }
                    }
                    catch (VersionStoreException exception)
                    {
                        _logger.Warn(
                            "turnChanges.diff",
                            "轮末差异不可用，退化为只列写捕获：" + exception.Message);
                    }
                }
            }

            MergeCapturedWrites(request, items, afterSnapshotId, limits, cancellationToken);

            if (items.Count == 0)
            {
                return null;
            }

            if (string.IsNullOrEmpty(afterSnapshotId)
                && !string.IsNullOrEmpty(request.BaselineSnapshotId)
                && ShouldCaptureOnTurnEnd())
            {
                // 轮末扫描认为「没有变化」时服务不产出新版本，但那一刻的工作区状态
                // 正是当前 HEAD：把它当成轮末快照，卡片才点得开、重放后也还能 diff。
                string head = await ResolveHeadSnapshotIdAsync(cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(head)
                    && !string.Equals(head, request.BaselineSnapshotId, StringComparison.Ordinal))
                {
                    afterSnapshotId = head;
                }
            }

            List<WorkItem> ordered = new List<WorkItem>(items.Values);
            ordered.Sort((a, b) => string.Compare(a.Path, b.Path, StringComparison.Ordinal));

            var changes = new TurnChanges
            {
                SessionId = request.SessionId,
                Turn = request.Turn,
                BaselineSnapshotId = request.BaselineSnapshotId,
                AfterSnapshotId = afterSnapshotId,
                Status = request.Status,
                Total = ordered.Count,
                At = _clock.UtcNow
            };

            int counted = 0;
            long readBytes = 0;
            Stopwatch budget = Stopwatch.StartNew();

            foreach (WorkItem item in ordered)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var file = new TurnChangedFile
                {
                    Path = item.Path,
                    Display = item.Path,
                    Kind = item.Kind
                };

                bool overBudget = counted >= MaxCountedFiles
                    || readBytes >= MaxCountedBytes
                    || budget.Elapsed > CountBudget;

                if (overBudget)
                {
                    file.CountsSkipped = true;
                }
                else
                {
                    counted++;
                    await CountItemAsync(item, limits, file, bytes => readBytes += bytes, cancellationToken)
                        .ConfigureAwait(false);
                }

                // 两侧字节完全相同（写回原内容）不算改动：只在写捕获侧出现，
                // 快照差异不会给出相同哈希的 Modified。
                if (!item.FromSnapshot && item.Unchanged)
                {
                    changes.Total--;
                    continue;
                }

                changes.Added += file.Added;
                changes.Deleted += file.Deleted;
                changes.Files.Add(file);
            }

            if (changes.Files.Count > limits.MaxFiles)
            {
                changes.Files.RemoveRange(limits.MaxFiles, changes.Files.Count - limits.MaxFiles);
            }

            return changes.Files.Count == 0 && changes.Total <= 0 ? null : changes;
        }

        private bool ShouldCaptureOnTurnEnd()
        {
            WorkspaceVersionSettings settings = _versionSettings();
            return settings == null || (settings.Enabled && settings.CaptureOnTurnEnd);
        }

        private async Task<string> CaptureAfterSnapshotAsync(
            TurnChangesRequest request,
            CancellationToken cancellationToken)
        {
            try
            {
                VersionSnapshot after = await _versions.CreateSnapshotAsync(
                    new VersionSnapshotRequest
                    {
                        Trigger = VersionTrigger.TurnEnd,
                        SessionId = request.SessionId,
                        Turn = request.Turn
                    },
                    cancellationToken).ConfigureAwait(false);

                return after == null ? null : after.Id;
            }
            catch (VersionStoreException exception)
            {
                _logger.Warn("turnChanges.snapshot", "轮末快照失败：" + exception.Message);
                return null;
            }
        }

        private void MergeCapturedWrites(
            TurnChangesRequest request,
            Dictionary<string, WorkItem> items,
            string afterSnapshotId,
            TurnChangesSettings limits,
            CancellationToken cancellationToken)
        {
            if (_capture == null)
            {
                return;
            }

            IReadOnlyList<CapturedWrite> captured = _capture.Take(request.SessionId, request.Turn);
            if (captured == null || captured.Count == 0)
            {
                return;
            }

            foreach (CapturedWrite write in captured)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (write == null || string.IsNullOrWhiteSpace(write.Path))
                {
                    continue;
                }

                string relative = ToRelative(write.Path);
                if (relative == null)
                {
                    continue;
                }

                // 快照已经列出这条路径时以快照为准（行数来自真实内容差异）。
                if (items.ContainsKey(relative))
                {
                    continue;
                }

                byte[] before = write.Before ?? new byte[0];
                byte[] after = write.After ?? new byte[0];
                bool unchanged = BytesEqual(before, after);

                items[relative] = new WorkItem
                {
                    Path = relative,
                    Kind = write.Existed ? VersionChangeKind.Modified : VersionChangeKind.Added,
                    BeforeBytes = before,
                    AfterBytes = after,
                    Unchanged = unchanged,
                    FromSnapshot = false
                };

                if (!unchanged)
                {
                    RememberCapturedContent(request.SessionId, request.Turn, relative, before, after, limits);
                }
            }
        }

        /// <summary>
        /// 记住本轮写捕获的前后内容：卡片悬停预览与右栏按文件对比直接拿它拼统一 diff，
        /// 不再依赖轮末快照（快照没生成、被 GC 或版本历史关闭时也看得到这一轮改了什么）。
        /// </summary>
        private void RememberCapturedContent(
            string sessionId,
            int turn,
            string relativePath,
            byte[] before,
            byte[] after,
            TurnChangesSettings limits)
        {
            int limit = limits == null || limits.MaxFileBytes <= 0
                ? TurnChangesSettings.DefaultMaxFileBytes
                : limits.MaxFileBytes;
            long size = (before == null ? 0 : before.LongLength)
                + (after == null ? 0 : after.LongLength);
            if (size > limit)
            {
                return;
            }

            string key = ContentKey(sessionId, turn);
            lock (_gate)
            {
                CapturedTurn turnContent;
                if (!_capturedContent.TryGetValue(key, out turnContent))
                {
                    turnContent = new CapturedTurn();
                    _capturedContent[key] = turnContent;
                    _capturedContentOrder.Add(key);
                }

                if (turnContent.Files.ContainsKey(relativePath)
                    || turnContent.Size + size > MaxCapturedTurnBytes)
                {
                    return;
                }

                turnContent.Files[relativePath] = new CapturedContent
                {
                    Before = before,
                    After = after
                };
                turnContent.Size += size;
                _capturedContentBytes += size;

                while (_capturedContentOrder.Count > MaxCapturedTurns)
                {
                    EvictOldestCapturedContentUnsafe();
                }

                while (_capturedContentBytes > MaxCapturedBytes && _capturedContentOrder.Count > 1)
                {
                    EvictOldestCapturedContentUnsafe();
                }
            }
        }

        private void EvictOldestCapturedContentUnsafe()
        {
            string oldest = _capturedContentOrder[0];
            _capturedContentOrder.RemoveAt(0);
            CapturedTurn turn;
            if (_capturedContent.TryGetValue(oldest, out turn))
            {
                _capturedContent.Remove(oldest);
                _capturedContentBytes -= turn.Size;
            }
        }

        private static string ContentKey(string sessionId, int turn)
        {
            return (sessionId ?? string.Empty) + "|" + turn.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>丢掉某一轮留下的捕获内容（同一轮重新统计时先清干净）。</summary>
        private void ForgetCapturedContent(string sessionId, int turn)
        {
            string key = ContentKey(sessionId, turn);
            lock (_gate)
            {
                CapturedTurn content;
                if (_capturedContent.TryGetValue(key, out content))
                {
                    _capturedContent.Remove(key);
                    _capturedContentOrder.Remove(key);
                    _capturedContentBytes -= content.Size;
                }
            }
        }

        private async Task CountItemAsync(
            WorkItem item,
            TurnChangesSettings limits,
            TurnChangedFile file,
            Action<long> addReadBytes,
            CancellationToken cancellationToken)
        {
            byte[] before;
            byte[] after;

            if (item.FromSnapshot)
            {
                if (item.OldSize > limits.MaxFileBytes || item.NewSize > limits.MaxFileBytes)
                {
                    file.Oversized = true;
                    return;
                }

                before = await ReadSnapshotBlobAsync(item.OldHash, limits.MaxFileBytes, addReadBytes, cancellationToken)
                    .ConfigureAwait(false);
                after = await ReadSnapshotBlobAsync(item.NewHash, limits.MaxFileBytes, addReadBytes, cancellationToken)
                    .ConfigureAwait(false);

                bool needsOld = item.Kind == VersionChangeKind.Deleted || item.Kind == VersionChangeKind.Modified;
                bool needsNew = item.Kind == VersionChangeKind.Added || item.Kind == VersionChangeKind.Modified;
                if ((needsOld && before == null) || (needsNew && after == null))
                {
                    // 对象已被 GC 或版本库不可用：只留路径，不猜行数。
                    file.CountsSkipped = true;
                    return;
                }
            }
            else
            {
                before = item.BeforeBytes;
                after = item.AfterBytes;
            }

            TurnFileCounts counts = TurnChangeCounter.Count(before, after, limits.MaxFileBytes);
            file.Binary = counts.Binary;
            file.Oversized = counts.Oversized;
            if (counts.HasCounts)
            {
                file.Added = counts.Added;
                file.Deleted = counts.Deleted;
            }
        }

        private async Task<byte[]> ReadSnapshotBlobAsync(
            string hash,
            int maxBytes,
            Action<long> addReadBytes,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(hash) || _versions == null)
            {
                return null;
            }

            byte[] content = await _versions
                .ReadBlobAsync(hash, maxBytes, cancellationToken)
                .ConfigureAwait(false);
            if (content != null)
            {
                addReadBytes(content.LongLength);
            }

            return content;
        }

        public async Task<TurnFileDiff> GetFileDiffAsync(
            TurnChanges changes,
            int index,
            CancellationToken cancellationToken)
        {
            if (changes == null
                || changes.Files == null
                || index < 0
                || index >= changes.Files.Count)
            {
                return TurnFileDiff.OfKind(TurnFileDiffKind.Unavailable);
            }

            TurnChangedFile file = changes.Files[index];
            if (file == null)
            {
                return TurnFileDiff.OfKind(TurnFileDiffKind.Unavailable);
            }

            if (file.Binary)
            {
                return TurnFileDiff.OfKind(TurnFileDiffKind.Binary);
            }

            if (file.Oversized)
            {
                return TurnFileDiff.OfKind(TurnFileDiffKind.Oversized);
            }

            string key = changes.SessionId + "|" + changes.Turn + "|" + index;
            lock (_gate)
            {
                TurnFileDiff cached;
                if (_diffCache.TryGetValue(key, out cached))
                {
                    return cached.Clone();
                }
            }

            TurnChangesSettings limits = TurnChangesSettings.Normalize(_settings());
            TurnFileDiff result;
            try
            {
                // 写捕获是本轮真实的前后内容，与卡片行数同源：优先用它，快照只做兜底。
                TurnFileDiff captured = BuildCapturedDiff(changes, file, limits);
                result = captured ?? await BuildDiffAsync(changes, file, limits, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                _logger.Warn("turnChanges.preview", "读取改动预览失败：" + exception.Message);
                result = TurnFileDiff.OfKind(TurnFileDiffKind.Unavailable);
            }

            lock (_gate)
            {
                if (!_diffCache.ContainsKey(key))
                {
                    if (_diffCacheOrder.Count >= MaxCachedDiffs)
                    {
                        _diffCache.Remove(_diffCacheOrder[0]);
                        _diffCacheOrder.RemoveAt(0);
                    }

                    _diffCacheOrder.Add(key);
                }

                _diffCache[key] = result;
            }

            return result.Clone();
        }

        /// <summary>
        /// 写捕获里的这一轮内容 → 统一 diff；没有捕获（快照列出的路径）时返回 <c>null</c>，
        /// 由调用方退到快照对比。
        /// </summary>
        private TurnFileDiff BuildCapturedDiff(
            TurnChanges changes,
            TurnChangedFile file,
            TurnChangesSettings limits)
        {
            if (string.IsNullOrEmpty(file.Path))
            {
                return null;
            }

            CapturedContent content;
            lock (_gate)
            {
                CapturedTurn turn;
                if (!_capturedContent.TryGetValue(ContentKey(changes.SessionId, changes.Turn), out turn)
                    || !turn.Files.TryGetValue(file.Path, out content))
                {
                    return null;
                }
            }

            return VersionFileDiffBuilder.BuildFromContents(
                content.Before,
                content.After,
                file.Path,
                limits.MaxFileBytes);
        }

        private async Task<TurnFileDiff> BuildDiffAsync(
            TurnChanges changes,
            TurnChangedFile file,
            TurnChangesSettings limits,
            CancellationToken cancellationToken)
        {
            if (_versions == null || string.IsNullOrEmpty(changes.BaselineSnapshotId))
            {
                return TurnFileDiff.OfKind(TurnFileDiffKind.Unavailable);
            }

            string after = changes.AfterSnapshotId;
            if (string.IsNullOrEmpty(after))
            {
                // 老卡片（落盘时轮末快照没生成）：退到最新版本，至少还能看内容。
                after = await ResolveHeadSnapshotIdAsync(cancellationToken).ConfigureAwait(false);
            }

            if (string.IsNullOrEmpty(after)
                || string.Equals(after, changes.BaselineSnapshotId, StringComparison.Ordinal))
            {
                return TurnFileDiff.OfKind(TurnFileDiffKind.Unavailable);
            }

            return await VersionFileDiffBuilder.BuildAsync(
                _versions,
                after,
                changes.BaselineSnapshotId,
                file.Path,
                limits.MaxFileBytes,
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>最新版本（HEAD）的 id；读不到索引时返回 <c>null</c>。</summary>
        private async Task<string> ResolveHeadSnapshotIdAsync(CancellationToken cancellationToken)
        {
            if (_versions == null)
            {
                return null;
            }

            try
            {
                IReadOnlyList<VersionSnapshot> list = await _versions
                    .ListAsync(1, cancellationToken)
                    .ConfigureAwait(false);
                return list != null && list.Count > 0 ? list[0].Id : null;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                _logger.Warn("turnChanges.preview", "读取最新版本失败：" + exception.Message);
                return null;
            }
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            byte[] a = left ?? new byte[0];
            byte[] b = right ?? new byte[0];
            if (a.Length != b.Length)
            {
                return false;
            }

            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i])
                {
                    return false;
                }
            }

            return true;
        }

        private static string NormalizeRelative(string path)
        {
            return (path ?? string.Empty).Replace('\\', '/').TrimStart('/');
        }

        /// <summary>绝对路径 → 相对工作区路径；越界返回 <c>null</c>。</summary>
        private string ToRelative(string absolutePath)
        {
            string full;
            try
            {
                full = Path.GetFullPath(absolutePath);
            }
            catch (Exception exception) when (
                exception is ArgumentException
                || exception is NotSupportedException
                || exception is PathTooLongException)
            {
                return null;
            }

            if (!full.StartsWith(_workspacePath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(full, _workspacePath, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            string relative = full.Substring(_workspacePath.Length).TrimStart(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar);
            return relative.Length == 0 ? null : NormalizeRelative(relative);
        }

        /// <summary>一轮写捕获的内容：相对路径 → 前后字节，附带这一轮的总字节数。</summary>
        private sealed class CapturedTurn
        {
            public CapturedTurn()
            {
                Files = new Dictionary<string, CapturedContent>(StringComparer.OrdinalIgnoreCase);
            }

            public Dictionary<string, CapturedContent> Files { get; private set; }

            public long Size { get; set; }
        }

        private sealed class CapturedContent
        {
            public byte[] Before;

            public byte[] After;
        }

        private sealed class WorkItem
        {
            public string Path;

            public VersionChangeKind Kind;

            public string OldHash;

            public string NewHash;

            public long OldSize;

            public long NewSize;

            public byte[] BeforeBytes;

            public byte[] AfterBytes;

            /// <summary>写捕获的前后字节完全相同（写回原内容）。</summary>
            public bool Unchanged;

            public bool FromSnapshot;
        }
    }
}
