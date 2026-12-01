using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Abstractions;
using MiaoWu.Core.Settings;
using MiaoWu.Core.Versions;

namespace MiaoWu.Infrastructure.Versions
{
    /// <summary>
    /// 自动保存的调度器：30 秒 tick 的状态机 + <see cref="FileSystemWatcher"/> 标脏。
    /// </summary>
    /// <remarks>
    /// <para>watcher 只负责「可能变了」，不直接触发快照；tick 时再判断安静期（45 秒）
    /// 与间隔（默认 10 分钟）。不依赖 <c>Schedules</c>——那是给会话投递用的。</para>
    /// <para>失败按 1 / 5 / 15 分钟退避，连续 3 次暂停自动保存，交给用户处理；
    /// 网络盘 / 空间不足只影响提示，真正的暂停判断在服务里。</para>
    /// </remarks>
    public sealed class VersionScheduler : IDisposable
    {
        private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan QuietPeriod = TimeSpan.FromSeconds(45);
        private static readonly TimeSpan ExitTimeout = TimeSpan.FromSeconds(3);

        private readonly string _workspacePath;
        private readonly IWorkspaceVersionService _service;
        private readonly Func<WorkspaceVersionSettings> _settingsProvider;
        private readonly IClock _clock;
        private readonly IAgentLogger _logger;
        private readonly object _gate = new object();

        private Timer _timer;
        private FileSystemWatcher _watcher;
        private DateTimeOffset _startedAt;
        private DateTimeOffset? _lastSnapshotAt;
        private DateTimeOffset? _lastChangeAt;
        private DateTimeOffset _backoffUntil;
        private int _failureStreak;
        private bool _dirty;
        private bool _startupPending;
        private bool _paused;
        private bool _ticking;
        private bool _started;
        private bool _disposed;

        public VersionScheduler(
            string workspacePath,
            IWorkspaceVersionService service,
            Func<WorkspaceVersionSettings> settingsProvider,
            IClock clock,
            IAgentLogger logger = null)
        {
            if (string.IsNullOrWhiteSpace(workspacePath))
            {
                throw new ArgumentException("工作区路径不能为空。", nameof(workspacePath));
            }

            _workspacePath = Path.GetFullPath(workspacePath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            _service = service ?? throw new ArgumentNullException(nameof(service));
            _settingsProvider = settingsProvider ?? (() => new WorkspaceVersionSettings());
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
            _logger = logger ?? NullAgentLogger.Instance;
        }

        /// <summary>自动保存因为连续失败被暂停；用户手动保存成功后恢复。</summary>
        public bool IsPaused
        {
            get
            {
                lock (_gate)
                {
                    return _paused;
                }
            }
        }

        public string LastError { get; private set; }

        public void Start()
        {
            lock (_gate)
            {
                if (_started || _disposed)
                {
                    return;
                }

                _started = true;
                _startedAt = _clock.UtcNow;
                _startupPending = true;
                _timer = new Timer(OnTimer, null, TickInterval, TickInterval);
            }

            StartWatcher();
            _logger.Info("versions.scheduler", "自动保存已启动：" + _workspacePath);
        }

        public void Stop()
        {
            Timer timer;
            FileSystemWatcher watcher;
            lock (_gate)
            {
                if (!_started)
                {
                    return;
                }

                _started = false;
                timer = _timer;
                _timer = null;
                watcher = _watcher;
                _watcher = null;
            }

            if (timer != null)
            {
                timer.Dispose();
            }

            DisposeWatcher(watcher);
            _logger.Info("versions.scheduler", "自动保存已停止：" + _workspacePath);
        }

        /// <summary>watcher 之外的变化来源（例如回退后）也可以显式标脏。</summary>
        public void MarkDirty()
        {
            lock (_gate)
            {
                _dirty = true;
                _lastChangeAt = _clock.UtcNow;
            }
        }

        /// <summary>测试与「立即检查」用：同步跑一次 tick。</summary>
        public Task TickAsync()
        {
            return Task.Run(() => Tick());
        }

        /// <summary>
        /// 退出应用时尝试保存一次：只给 3 秒，失败只记日志，不阻塞退出。
        /// </summary>
        public Task FlushAsync()
        {
            WorkspaceVersionSettings settings = GetSettings();
            if (!settings.Enabled || _disposed)
            {
                return Task.CompletedTask;
            }

            bool hasChanges;
            lock (_gate)
            {
                hasChanges = _dirty;
            }

            if (!hasChanges)
            {
                return Task.CompletedTask;
            }

            Task<VersionSnapshot> capture = Task.Run(() =>
                _service.CreateSnapshotAsync(
                    new VersionSnapshotRequest { Trigger = VersionTrigger.Exit },
                    CancellationToken.None));

            try
            {
                if (!capture.Wait(ExitTimeout))
                {
                    _logger.Warn("versions.exit", "退出前保存超时（3 秒），已跳过。");
                    return Task.CompletedTask;
                }
            }
            catch (Exception exception)
            {
                _logger.Warn("versions.exit", "退出前保存失败：" + exception.Message);
                return Task.CompletedTask;
            }

            lock (_gate)
            {
                _dirty = false;
                _lastSnapshotAt = _clock.UtcNow;
            }

            return Task.CompletedTask;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Stop();
        }

        private void OnTimer(object state)
        {
            Tick();
        }

        private void Tick()
        {
            lock (_gate)
            {
                if (!_started || _disposed || _ticking)
                {
                    return;
                }

                _ticking = true;
            }

            try
            {
                WorkspaceVersionSettings settings = GetSettings();
                if (!settings.Enabled)
                {
                    return;
                }

                DateTimeOffset now = _clock.UtcNow;
                bool startupPending;
                DateTimeOffset? lastSnapshotAt;
                DateTimeOffset? lastChangeAt;
                bool dirty;
                lock (_gate)
                {
                    if (_paused || now < _backoffUntil)
                    {
                        return;
                    }

                    startupPending = _startupPending && now - _startedAt >= StartupDelay;
                    lastSnapshotAt = _lastSnapshotAt;
                    lastChangeAt = _lastChangeAt;
                    dirty = _dirty || startupPending;
                }

                if (!dirty)
                {
                    // 没有 watcher 事件也要按间隔兜底（网络盘 / 缓冲区溢出时会丢事件）。
                    if (!lastSnapshotAt.HasValue
                        || now - lastSnapshotAt.Value >= TimeSpan.FromMinutes(settings.IntervalMinutes))
                    {
                        dirty = true;
                    }
                }

                if (!dirty)
                {
                    return;
                }

                bool quiet = startupPending
                    || !lastChangeAt.HasValue
                    || now - lastChangeAt.Value >= QuietPeriod;
                if (!quiet)
                {
                    return;
                }

                if (!startupPending
                    && lastSnapshotAt.HasValue
                    && now - lastSnapshotAt.Value < TimeSpan.FromMinutes(settings.IntervalMinutes)
                    && !_dirty)
                {
                    return;
                }

                VersionTrigger trigger = startupPending ? VersionTrigger.Startup : VersionTrigger.Auto;
                try
                {
                    VersionSnapshot snapshot = _service
                        .CreateSnapshotAsync(
                            new VersionSnapshotRequest { Trigger = trigger },
                            CancellationToken.None)
                        .GetAwaiter()
                        .GetResult();

                    lock (_gate)
                    {
                        _dirty = false;
                        _startupPending = false;
                        _lastSnapshotAt = _clock.UtcNow;
                        _failureStreak = 0;
                        _backoffUntil = default(DateTimeOffset);
                        _paused = false;
                        LastError = null;
                    }

                    if (snapshot != null)
                    {
                        _logger.Info(
                            "versions.scheduler",
                            "自动保存 " + snapshot.Id + "（" + snapshot.FileCount + " 个文件）。");
                    }
                }
                catch (VersionStoreException exception) when (exception.Kind == VersionErrorKind.Busy)
                {
                    // 另一个操作正在跑：不算失败，下个 tick 再试。
                }
                catch (Exception exception)
                {
                    HandleFailure(exception);
                }
            }
            catch (Exception exception)
            {
                _logger.Warn("versions.scheduler", "自动保存 tick 失败：" + exception.Message);
            }
            finally
            {
                lock (_gate)
                {
                    _ticking = false;
                }
            }
        }

        private void HandleFailure(Exception exception)
        {
            int streak;
            lock (_gate)
            {
                _failureStreak++;
                streak = _failureStreak;
                int minutes = streak <= 1 ? 1 : (streak == 2 ? 5 : 15);
                _backoffUntil = _clock.UtcNow.AddMinutes(minutes);
                _paused = streak >= 3;
                LastError = exception.Message;
            }

            _logger.Warn(
                "versions.scheduler",
                "自动保存失败（第 " + streak + " 次）：" + exception.Message);
            if (streak >= 3)
            {
                _logger.Warn("versions.scheduler", "连续失败 3 次，已暂停自动保存；手动保存成功后恢复。");
            }
        }

        private WorkspaceVersionSettings GetSettings()
        {
            return WorkspaceVersionSettings.Normalize(_settingsProvider());
        }

        private void StartWatcher()
        {
            if (!Directory.Exists(_workspacePath))
            {
                return;
            }

            try
            {
                var watcher = new FileSystemWatcher(_workspacePath)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName
                        | NotifyFilters.DirectoryName
                        | NotifyFilters.LastWrite
                        | NotifyFilters.Size,
                    InternalBufferSize = 32 * 1024
                };

                watcher.Changed += OnFileChanged;
                watcher.Created += OnFileChanged;
                watcher.Deleted += OnFileChanged;
                watcher.Renamed += OnFileRenamed;
                watcher.Error += OnWatcherError;
                watcher.EnableRaisingEvents = true;

                lock (_gate)
                {
                    _watcher = watcher;
                }
            }
            catch (Exception exception)
            {
                // 网络盘 / 权限不足：watcher 不可用，靠间隔兜底。
                _logger.Warn("versions.scheduler", "文件监视不可用，改为定时扫描：" + exception.Message);
            }
        }

        private void OnFileChanged(object sender, FileSystemEventArgs e)
        {
            if (!IsRelevantPath(e.FullPath))
            {
                return;
            }

            MarkDirty();
        }

        private void OnFileRenamed(object sender, RenamedEventArgs e)
        {
            if (!IsRelevantPath(e.FullPath) && !IsRelevantPath(e.OldFullPath))
            {
                return;
            }

            MarkDirty();
        }

        private void OnWatcherError(object sender, ErrorEventArgs e)
        {
            // 缓冲区溢出：丢掉的事件无法补，直接标脏并等下一次全量扫描。
            _logger.Warn(
                "versions.scheduler",
                "文件监视出错，下一次按全量扫描处理：" + (e.GetException() == null ? "未知" : e.GetException().Message));
            MarkDirty();
        }

        private bool IsRelevantPath(string fullPath)
        {
            if (string.IsNullOrEmpty(fullPath))
            {
                return false;
            }

            string relative = WorkspaceScanPolicy.ToRelativePath(_workspacePath, fullPath);
            if (relative == null || relative.Length == 0)
            {
                return false;
            }

            string[] segments = relative.Split('/');
            for (int i = 0; i < segments.Length; i++)
            {
                string segment = segments[i];
                if (WorkspaceScanPolicy.IsHiddenEntry(segment))
                {
                    return false;
                }

                if (i < segments.Length - 1 && WorkspaceScanPolicy.IsExcludedDirectory(segment))
                {
                    return false;
                }
            }

            if (WorkspaceScanPolicy.IsAtomicTempFile(segments[segments.Length - 1]))
            {
                return false;
            }

            return true;
        }

        private static void DisposeWatcher(FileSystemWatcher watcher)
        {
            if (watcher == null)
            {
                return;
            }

            try
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }
            catch (Exception)
            {
            }
        }
    }
}
