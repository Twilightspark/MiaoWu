using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Abstractions;
using MiaoWu.Core.ComputerUse;
using MiaoWu.Infrastructure.Json;

namespace MiaoWu.Infrastructure.ComputerUse
{
    /// <summary>
    /// 电脑操作宿主服务：全局串行锁、helper 生命周期、截图缓存、会话确认、操作状态与停止。
    /// 权限只有一层：用户在设置里打开开关后，某个会话第一次操作桌面时确认一次，
    /// 本次会话后续的观察与动作全部放行（不再逐应用审批）。
    /// </summary>
    public sealed class ComputerUseService :
        IComputerUseService,
        IComputerUseAuthorization,
        IComputerUseControl,
        IDisposable
    {
        private const string HelperFileName = "MiaoWu.ComputerUse.Helper.exe";
        private const int ObserveTimeoutMs = 20000;
        private const int ActTimeoutMs = 15000;
        private const int AppTimeoutMs = 25000;
        private const int EndTimeoutMs = 5000;

        private readonly IAppPaths _paths;
        private readonly Func<ComputerUseSettings> _settings;
        private readonly Action<string> _log;
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
        private readonly object _clientGate = new object();
        private readonly object _stateGate = new object();
        private readonly HashSet<string> _consentedSessions =
            new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, TaskCompletionSource<bool>> _pendingConsent =
            new Dictionary<string, TaskCompletionSource<bool>>(StringComparer.Ordinal);

        private ComputerUseClient _client;
        private ComputerUseActivity _activity;
        private bool _paused;
        private string _pausedReason;
        private bool _observedSinceResume = true;
        private bool _disposed;
        private DateTime _lastCleanup = DateTime.MinValue;

        public ComputerUseService(
            IAppPaths paths,
            Func<ComputerUseSettings> settings,
            Action<string> log)
        {
            _paths = paths ?? throw new ArgumentNullException(nameof(paths));
            _settings = settings ?? (() => new ComputerUseSettings());
            _log = log;
            CleanupScreenshots(false);
        }

        /// <summary>操作状态变化；UI 在构造时订阅。</summary>
        public event EventHandler<ComputerUseActivityEventArgs> ActivityChanged;

        /// <summary>会话确认卡请求 / 答复。</summary>
        public event EventHandler<ComputerUseConsentEventArgs> ConsentChanged;

        public bool IsEnabled
        {
            get { return Settings.Enabled; }
        }

        public ComputerUseSettings Settings
        {
            get { return ComputerUseSettings.Normalize(_settings()); }
        }

        public ComputerUseActivity Activity
        {
            get
            {
                lock (_stateGate)
                {
                    return _activity == null ? null : _activity.Clone();
                }
            }
        }

        /// <summary>一行状态：未启用 / helper 是否已连接。</summary>
        public string DescribeStatus()
        {
            if (!Settings.Enabled)
            {
                return "未启用（设置 → 代理 → 电脑操作）";
            }

            string helper = ResolveHelperPath();
            if (string.IsNullOrWhiteSpace(helper) || !File.Exists(helper))
            {
                return "已启用，但没有找到 helper：" + (helper ?? HelperFileName);
            }

            ComputerUseClient client;
            lock (_clientGate)
            {
                client = _client;
            }

            string state = client != null && client.IsRunning ? "helper 已连接" : "helper 未连接（首次调用时启动）";
            return state;
        }

        public async Task<ComputerObservation> ObserveAsync(
            ComputerObserveRequest request,
            string sessionId,
            CancellationToken cancellationToken)
        {
            EnsureEnabled();
            if (request == null)
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.InvalidArguments,
                    "缺少观察参数。");
            }

            if (!string.IsNullOrWhiteSpace(request.WindowId)
                && !request.IncludeScreenshot
                && !request.IncludeTree)
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.InvalidArguments,
                    "观察窗口时 include_screenshot 与 include_tree 至少要有一个为 true。");
            }

            await EnterAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                UpdateActivity(sessionId, request.WindowId, null, "background", true, true, null, null);
                JsonValue parameters = BuildCommonParameters();
                parameters["windowId"] = StringOrNull(request.WindowId);
                parameters["includeScreenshot"] = JsonValue.From(request.IncludeScreenshot);
                parameters["includeTree"] = JsonValue.From(request.IncludeTree);
                parameters["includeMenus"] = JsonValue.From(request.IncludeMenus);
                parameters["fullScreen"] = JsonValue.From(request.FullScreen);
                parameters["maxElements"] = JsonValue.From(request.MaxElements);
                parameters["maxDepth"] = JsonValue.From(request.MaxDepth);
                if (request.IncludeScreenshot)
                {
                    parameters["imagePath"] = JsonValue.From(CreateScreenshotPath(sessionId));
                }

                JsonValue result = await Client()
                    .CallAsync("state", parameters, ObserveTimeoutMs, cancellationToken)
                    .ConfigureAwait(false);
                ComputerObservation observation = ComputerUseJson.ParseObservation(result);
                lock (_stateGate)
                {
                    _observedSinceResume = true;
                }

                string title = observation.Snapshot == null ? null : observation.Snapshot.WindowTitle;
                UpdateActivity(
                    sessionId,
                    request.WindowId,
                    title,
                    "background",
                    false,
                    request.IncludeScreenshot,
                    null,
                    null);
                return observation;
            }
            finally
            {
                EndCapture();
                _gate.Release();
            }
        }

        public async Task<ComputerActionResult> ActAsync(
            ComputerUseActionRequest request,
            string sessionId,
            CancellationToken cancellationToken)
        {
            EnsureEnabled();
            if (request == null || string.IsNullOrWhiteSpace(request.Action))
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.InvalidArguments,
                    "缺少 action。");
            }

            EnsureNotPaused();
            lock (_stateGate)
            {
                if (!_observedSinceResume)
                {
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.StaleSnapshot,
                        "用户接管后或停止后还没有重新观察；先 computer_state 再动作。");
                }
            }

            await EnterAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // 排队期间用户可能接管或停止：拿到执行权后再核一次。
                EnsureNotPaused();
                lock (_stateGate)
                {
                    if (!_observedSinceResume)
                    {
                        throw new ComputerUseException(
                            ComputerUseErrorCodes.StaleSnapshot,
                            "用户接管后或停止后还没有重新观察；先 computer_state 再动作。");
                    }
                }

                string mode = string.IsNullOrWhiteSpace(request.Mode) ? "auto" : request.Mode;
                UpdateActivity(
                    sessionId,
                    request.WindowId,
                    null,
                    string.Equals(mode, "foreground", StringComparison.OrdinalIgnoreCase)
                        ? "foreground"
                        : "background",
                    true,
                    false,
                    null,
                    null);

                JsonValue parameters = BuildCommonParameters();
                parameters["windowId"] = StringOrNull(request.WindowId);
                parameters["action"] = JsonValue.From(request.Action ?? string.Empty);
                parameters["elementId"] = StringOrNull(request.ElementId);
                parameters["coordinate"] = JsonValue.From(
                    string.IsNullOrWhiteSpace(request.Coordinate) ? "relative" : request.Coordinate);
                parameters["button"] = JsonValue.From(
                    string.IsNullOrWhiteSpace(request.Button) ? "left" : request.Button);
                parameters["clickCount"] = JsonValue.From(request.ClickCount);
                parameters["holdMs"] = JsonValue.From(request.HoldMs);
                parameters["deltaX"] = JsonValue.From(request.DeltaX);
                parameters["deltaY"] = JsonValue.From(request.DeltaY);
                parameters["text"] = StringOrNull(request.Text);
                parameters["key"] = StringOrNull(request.Key);
                parameters["value"] = StringOrNull(request.Value);
                parameters["actionName"] = StringOrNull(request.ActionName);
                parameters["mode"] = JsonValue.From(
                    string.IsNullOrWhiteSpace(request.Mode) ? "auto" : request.Mode);
                parameters["waitMs"] = JsonValue.From(request.WaitMs);
                parameters["snapshotId"] = StringOrNull(request.SnapshotId);
                if (request.X.HasValue)
                {
                    parameters["x"] = JsonValue.From(request.X.Value);
                }

                if (request.Y.HasValue)
                {
                    parameters["y"] = JsonValue.From(request.Y.Value);
                }

                if (request.FromX.HasValue)
                {
                    parameters["fromX"] = JsonValue.From(request.FromX.Value);
                }

                if (request.FromY.HasValue)
                {
                    parameters["fromY"] = JsonValue.From(request.FromY.Value);
                }

                if (request.ToX.HasValue)
                {
                    parameters["toX"] = JsonValue.From(request.ToX.Value);
                }

                if (request.ToY.HasValue)
                {
                    parameters["toY"] = JsonValue.From(request.ToY.Value);
                }

                var modifiers = JsonValue.NewArray();
                if (request.Modifiers != null)
                {
                    foreach (string modifier in request.Modifiers)
                    {
                        if (!string.IsNullOrWhiteSpace(modifier))
                        {
                            modifiers.Add(JsonValue.From(modifier));
                        }
                    }
                }

                parameters["modifiers"] = modifiers;

                JsonValue result = await Client()
                    .CallAsync("act", parameters, ActTimeoutMs, cancellationToken)
                    .ConfigureAwait(false);
                ComputerActionResult action = ComputerUseJson.ParseAction(result);
                UpdateActivity(
                    sessionId,
                    request.WindowId,
                    null,
                    action.Mode,
                    false,
                    false,
                    action.CursorX,
                    action.CursorY);
                return action;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<ComputerAppResult> AppAsync(
            ComputerAppRequest request,
            string sessionId,
            CancellationToken cancellationToken)
        {
            EnsureEnabled();
            if (request == null || string.IsNullOrWhiteSpace(request.Action))
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.InvalidArguments,
                    "缺少 action。");
            }

            EnsureNotPaused();
            await EnterAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                EnsureNotPaused();
                string appName = string.Equals(request.Action, "launch", StringComparison.OrdinalIgnoreCase)
                    ? SafeFileName(request.App)
                    : ProcessNameOf(request.WindowId);
                UpdateActivity(sessionId, request.WindowId, null, "background", true, false, null, null);
                JsonValue parameters = BuildCommonParameters();
                parameters["action"] = JsonValue.From(request.Action ?? string.Empty);
                parameters["app"] = StringOrNull(request.App);
                parameters["windowId"] = StringOrNull(request.WindowId);
                JsonValue result = await Client()
                    .CallAsync("app", parameters, AppTimeoutMs, cancellationToken)
                    .ConfigureAwait(false);
                ComputerAppResult app = ComputerUseJson.ParseApp(result);
                UpdateActivity(
                    sessionId,
                    request.WindowId,
                    null,
                    "background",
                    false,
                    false,
                    null,
                    null,
                    string.IsNullOrWhiteSpace(app.ProcessName) ? appName : app.ProcessName);
                return app;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task EndAsync(string sessionId, CancellationToken cancellationToken)
        {
            // 结束也要排在正在执行的动作之后，避免把别人的一次调用从中间掐断。
            if (!await _gate.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            try
            {
                ComputerUseClient client = TakeClient();
                if (client == null)
                {
                    ClearActivity();
                    return;
                }

                try
                {
                    await client
                        .CallAsync("end", JsonValue.NewObject(), EndTimeoutMs, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    _log?.Invoke("computer-use.end: " + exception.Message);
                }
                finally
                {
                    client.Dispose();
                }

                ClearActivity();
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            lock (_stateGate)
            {
                _paused = false;
                _pausedReason = null;
                _observedSinceResume = false;
            }

            // 停止必须立即生效：不等正在执行的调用释放 _gate。先尽量发 end 释放按键，
            // 800ms 内没有响应就直接杀掉 helper；UI 立刻收到活动清空去隐藏光标。
            ComputerUseClient client = TakeClient();
            if (client != null)
            {
                try
                {
                    using (var timeout = new CancellationTokenSource(800))
                    {
                        await client
                            .CallAsync("end", JsonValue.NewObject(), 800, timeout.Token)
                            .ConfigureAwait(false);
                    }
                }
                catch (Exception)
                {
                }
                finally
                {
                    client.Dispose();
                }
            }

            ClearActivity();
        }

        public Task PauseAsync(string reason, CancellationToken cancellationToken)
        {
            lock (_stateGate)
            {
                _paused = true;
                _pausedReason = string.IsNullOrWhiteSpace(reason) ? "用户接管" : reason.Trim();
                _observedSinceResume = false;
                if (_activity != null)
                {
                    _activity.IsPaused = true;
                    _activity.PausedReason = _pausedReason;
                    _activity.CursorVisible = false;
                }

                ComputerUseActivity snapshot = _activity == null ? null : _activity.Clone();
                RaiseActivity(snapshot);
            }

            return Task.CompletedTask;
        }

        public Task ResumeAsync(string sessionId, CancellationToken cancellationToken)
        {
            lock (_stateGate)
            {
                _paused = false;
                _pausedReason = null;
                _observedSinceResume = false;
                if (_activity != null)
                {
                    _activity.IsPaused = false;
                    _activity.PausedReason = null;
                    _activity.IsActive = true;
                    _activity.LastActionAt = DateTimeOffset.Now;
                }

                ComputerUseActivity snapshot = _activity == null ? null : _activity.Clone();
                RaiseActivity(snapshot);
            }

            return Task.CompletedTask;
        }

        public async Task<bool> EnsureConsentAsync(
            string sessionId,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                return true;
            }

            TaskCompletionSource<bool> pending;
            lock (_stateGate)
            {
                if (_consentedSessions.Contains(sessionId))
                {
                    return true;
                }

                // 没有 UI 订阅者（测试 / 无头宿主）时不阻塞；有 UI 才要求确认。
                if (ConsentChanged == null)
                {
                    return true;
                }

                if (_pendingConsent.TryGetValue(sessionId, out pending))
                {
                    // 同一会话的并发调用共用一张确认卡。
                }
                else
                {
                    pending = new TaskCompletionSource<bool>(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    _pendingConsent[sessionId] = pending;
                }
            }

            RaiseConsent(new ComputerUseConsentEventArgs(
                ComputerUseConsentChangeKind.Requested,
                sessionId,
                false));

            using (cancellationToken.Register(() =>
            {
                bool removed;
                lock (_stateGate)
                {
                    removed = _pendingConsent.Remove(sessionId);
                }

                if (removed)
                {
                    pending.TrySetResult(false);
                }
            }))
            {
                return await pending.Task.ConfigureAwait(false);
            }
        }

        public bool IsConsentGranted(string sessionId)
        {
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                return false;
            }

            lock (_stateGate)
            {
                return _consentedSessions.Contains(sessionId);
            }
        }

        public bool HasPendingConsent(string sessionId)
        {
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                return false;
            }

            lock (_stateGate)
            {
                return _pendingConsent.ContainsKey(sessionId);
            }
        }

        public void ResolveConsent(string sessionId, bool allow)
        {
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                return;
            }

            TaskCompletionSource<bool> pending = null;
            lock (_stateGate)
            {
                if (_pendingConsent.TryGetValue(sessionId, out pending))
                {
                    _pendingConsent.Remove(sessionId);
                }

                if (allow)
                {
                    _consentedSessions.Add(sessionId);
                }
            }

            RaiseConsent(new ComputerUseConsentEventArgs(
                ComputerUseConsentChangeKind.Resolved,
                sessionId,
                allow));

            if (pending != null)
            {
                pending.TrySetResult(allow);
            }
        }

        public void ClearSessionConsent(string sessionId)
        {
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                return;
            }

            TaskCompletionSource<bool> pending = null;
            lock (_stateGate)
            {
                _consentedSessions.Remove(sessionId);
                if (_pendingConsent.TryGetValue(sessionId, out pending))
                {
                    _pendingConsent.Remove(sessionId);
                }
            }

            if (pending != null)
            {
                pending.TrySetResult(false);
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            List<TaskCompletionSource<bool>> pending;
            lock (_stateGate)
            {
                pending = new List<TaskCompletionSource<bool>>(_pendingConsent.Values);
                _pendingConsent.Clear();
                _consentedSessions.Clear();
            }

            foreach (TaskCompletionSource<bool> completion in pending)
            {
                completion.TrySetResult(false);
            }

            ComputerUseClient client = TakeClient();
            if (client != null)
            {
                try
                {
                    client.CallAsync("end", JsonValue.NewObject(), 1500, CancellationToken.None)
                        .GetAwaiter()
                        .GetResult();
                }
                catch (Exception)
                {
                }

                client.Dispose();
            }

            // 0 小时 = 仅本次运行：退出时清掉本次留下的截图。
            if (Settings.RetentionHours == 0)
            {
                CleanupScreenshots(true);
            }

            _gate.Dispose();
        }

        private void EnsureNotPaused()
        {
            lock (_stateGate)
            {
                if (_paused)
                {
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.Paused,
                        "用户接管了桌面，电脑操作已暂停"
                            + (string.IsNullOrWhiteSpace(_pausedReason) ? "。" : "（" + _pausedReason + "）。")
                            + "请用户点「继续」，然后重新 computer_state。");
                }
            }
        }

        private async Task EnterAsync(CancellationToken cancellationToken)
        {
            if (!await _gate.WaitAsync(TimeSpan.FromSeconds(25), cancellationToken).ConfigureAwait(false))
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.Busy,
                    "另一个电脑操作请求还在执行；等它结束或先 computer_end。");
            }
        }

        private void EnsureEnabled()
        {
            if (!Settings.Enabled)
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.Disabled,
                    "电脑操作没有启用。请用户在设置 → 代理 → 电脑操作里打开。");
            }

            if (Environment.OSVersion.Platform != PlatformID.Win32NT)
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.Unsupported,
                    "电脑操作只支持 Windows。");
            }
        }

        private JsonValue BuildCommonParameters()
        {
            ComputerUseSettings settings = Settings;
            JsonValue parameters = JsonValue.NewObject();
            parameters["inputMode"] = JsonValue.From(settings.InputMode);
            parameters["imageLongEdge"] = JsonValue.From(settings.ScreenshotLongEdge);
            parameters["includeScreenshotByDefault"] = JsonValue.From(settings.IncludeScreenshotByDefault);
            var blocked = JsonValue.NewArray();
            if (settings.ExtraBlockedApps != null)
            {
                foreach (string app in settings.ExtraBlockedApps)
                {
                    if (!string.IsNullOrWhiteSpace(app))
                    {
                        blocked.Add(JsonValue.From(app));
                    }
                }
            }

            parameters["blockedApps"] = blocked;
            return parameters;
        }

        private ComputerUseClient Client()
        {
            lock (_clientGate)
            {
                if (_client != null)
                {
                    return _client;
                }

                string path = ResolveHelperPath();
                _client = new ComputerUseClient(path, _log);
                return _client;
            }
        }

        private ComputerUseClient TakeClient()
        {
            lock (_clientGate)
            {
                ComputerUseClient client = _client;
                _client = null;
                return client;
            }
        }

        /// <summary>
        /// helper 位置：优先环境变量（测试 / 诊断），再找应用目录，最后找用户级预设技能目录。
        /// </summary>
        public static string ResolveHelperPath()
        {
            string overridePath = Environment.GetEnvironmentVariable("MIAOWU_COMPUTER_USE_HELPER");
            if (!string.IsNullOrWhiteSpace(overridePath))
            {
                return overridePath;
            }

            string beside = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, HelperFileName);
            if (File.Exists(beside))
            {
                return beside;
            }

            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string skill = Path.Combine(
                profile,
                ".miaowu",
                "skills",
                "computer-use",
                "bin",
                HelperFileName);
            return File.Exists(skill) ? skill : beside;
        }

        private string CreateScreenshotPath(string sessionId)
        {
            // 长跑进程里也要清理过期截图；最多每小时扫一次缓存目录。
            if (DateTime.UtcNow - _lastCleanup > TimeSpan.FromHours(1))
            {
                _lastCleanup = DateTime.UtcNow;
                CleanupScreenshots(false);
            }

            string root = Path.Combine(_paths.CacheDirectory, "computer-use");
            string safeSession = Sanitize(sessionId);
            string directory = Path.Combine(root, safeSession);
            Directory.CreateDirectory(directory);
            string name = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture) + ".jpg";
            return Path.Combine(directory, name);
        }

        private static string Sanitize(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return "default";
            }

            var builder = new StringBuilder(value.Length);
            foreach (char character in value)
            {
                builder.Append(char.IsLetterOrDigit(character) || character == '-' || character == '_'
                    ? character
                    : '_');
            }

            return builder.Length == 0 ? "default" : builder.ToString();
        }

        /// <summary>
        /// 启动 / 定期清一次过期截图。<paramref name="onlyCurrentRun"/> 为 true 时清空整个
        /// 缓存（保留 0 小时 = 仅本次运行，退出时调用）。清理失败只记日志。
        /// </summary>
        private void CleanupScreenshots(bool onlyCurrentRun)
        {
            try
            {
                string root = Path.Combine(_paths.CacheDirectory, "computer-use");
                if (!Directory.Exists(root))
                {
                    return;
                }

                if (!onlyCurrentRun)
                {
                    int hours = Settings.RetentionHours;
                    if (hours <= 0)
                    {
                        return;
                    }

                    DateTime cutoff = DateTime.Now.AddHours(-hours);
                    foreach (string file in Directory.GetFiles(root, "*.jpg", SearchOption.AllDirectories))
                    {
                        try
                        {
                            if (File.GetLastWriteTime(file) < cutoff)
                            {
                                File.Delete(file);
                            }
                        }
                        catch (Exception)
                        {
                        }
                    }

                    return;
                }

                foreach (string file in Directory.GetFiles(root, "*.jpg", SearchOption.AllDirectories))
                {
                    try
                    {
                        File.Delete(file);
                    }
                    catch (Exception)
                    {
                    }
                }

                foreach (string directory in Directory.GetDirectories(root))
                {
                    try
                    {
                        if (Directory.GetFiles(directory).Length == 0
                            && Directory.GetDirectories(directory).Length == 0)
                        {
                            Directory.Delete(directory);
                        }
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            catch (Exception exception)
            {
                _log?.Invoke("computer-use.cleanup: " + exception.Message);
            }
        }

        private void UpdateActivity(
            string sessionId,
            string windowId,
            string title,
            string mode,
            bool capture,
            bool cursorVisible,
            int? cursorX,
            int? cursorY,
            string appName = null)
        {
            string app = string.IsNullOrWhiteSpace(appName) ? ProcessNameOf(windowId) : appName;
            ComputerUseActivity snapshot;
            lock (_stateGate)
            {
                if (_activity == null)
                {
                    _activity = new ComputerUseActivity();
                }

                _activity.IsActive = true;
                _activity.SessionId = sessionId;
                if (!string.IsNullOrWhiteSpace(app))
                {
                    _activity.AppName = app;
                }

                if (!string.IsNullOrWhiteSpace(title))
                {
                    _activity.WindowTitle = title;
                }

                _activity.IsForeground = string.Equals(mode, "foreground", StringComparison.OrdinalIgnoreCase);
                _activity.CaptureInProgress = capture;
                _activity.CursorX = cursorX ?? (capture ? null : _activity.CursorX);
                _activity.CursorY = cursorY ?? (capture ? null : _activity.CursorY);
                _activity.CursorVisible = !capture && (cursorVisible || _activity.CursorVisible);
                _activity.LastActionAt = DateTimeOffset.Now;
                _activity.IsPaused = _paused;
                _activity.PausedReason = _pausedReason;
                snapshot = _activity.Clone();
            }

            RaiseActivity(snapshot);
        }

        private void EndCapture()
        {
            ComputerUseActivity snapshot;
            lock (_stateGate)
            {
                if (_activity == null)
                {
                    return;
                }

                _activity.CaptureInProgress = false;
                snapshot = _activity.Clone();
            }

            RaiseActivity(snapshot);
        }

        private void ClearActivity()
        {
            lock (_stateGate)
            {
                _activity = null;
            }

            RaiseActivity(null);
        }

        private void RaiseActivity(ComputerUseActivity activity)
        {
            EventHandler<ComputerUseActivityEventArgs> handler = ActivityChanged;
            if (handler == null)
            {
                return;
            }

            try
            {
                handler(this, new ComputerUseActivityEventArgs(activity));
            }
            catch (Exception)
            {
            }
        }

        private void RaiseConsent(ComputerUseConsentEventArgs args)
        {
            EventHandler<ComputerUseConsentEventArgs> handler = ConsentChanged;
            if (handler == null)
            {
                return;
            }

            try
            {
                handler(this, args);
            }
            catch (Exception)
            {
            }
        }

        private static string ProcessNameOf(string windowId)
        {
            int pid;
            long startTicks;
            long hwnd;
            if (!ComputerUsePolicy.TryParseWindowId(windowId, out pid, out startTicks, out hwnd))
            {
                return null;
            }

            try
            {
                using (Process process = Process.GetProcessById(pid))
                {
                    return process.ProcessName + ".exe";
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string SafeFileName(string value)
        {
            try
            {
                return string.IsNullOrWhiteSpace(value) ? null : Path.GetFileName(value.Trim());
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static JsonValue StringOrNull(string value)
        {
            return string.IsNullOrWhiteSpace(value) ? JsonValue.Null : JsonValue.From(value);
        }
    }
}
