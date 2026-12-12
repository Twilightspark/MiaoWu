using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using MiaoWu.App.Mvvm;
using MiaoWu.App.Services;
using MiaoWu.Core.ComputerUse;

namespace MiaoWu.App.ViewModels
{
    /// <summary>
    /// 顶部操作胶囊 + 用户接管 + 虚拟光标。服务只发布活动状态，这里负责：
    /// <list type="bullet">
    /// <item>把 <c>notepad.exe</c> 这类进程名换成「记事本」并显示在胶囊里；</item>
    /// <item>前台操作时用 <c>GetLastInputInfo</c> 判断用户是否接管，接管后暂停并要求重新观察；</item>
    /// <item>动作坐标驱动虚拟光标，10 秒空闲或截图期间隐藏。</item>
    /// </list>
    /// 不装低级键鼠钩子：只读「上一次系统输入时间」，不读键值、不扫内容。
    /// </summary>
    public sealed class ComputerUseViewModel : ObservableObject, IDisposable
    {
        private const int CursorIdleMilliseconds = 10000;
        private const int CapsuleIdleMilliseconds = 60000;
        private const int SelfInputSuppressMilliseconds = 1500;

        private readonly AppServices _services;
        private readonly Action _stopAll;
        private readonly Action _resume;
        private readonly DispatcherTimer _timer;
        private readonly ComputerCursorWindow _cursor;
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        private ComputerUseActivity _activity;
        private uint _lastInputTick;
        private long _lastCursorTick;
        private bool _runActive;
        private bool _isVisible;
        private bool _isPaused;
        private bool _isForeground;
        private string _appName;
        private string _sessionId;
        private bool _disposed;

        public ComputerUseViewModel(AppServices services, Action stopAll, Action resume)
        {
            _services = services ?? throw new ArgumentNullException(nameof(services));
            _stopAll = stopAll;
            _resume = resume;

            StopCommand = new RelayCommand(() => _stopAll());
            ResumeCommand = new RelayCommand(() => _resume());

            _cursor = new ComputerCursorWindow();

            _timer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(500)
            };
            _timer.Tick += OnTick;

            if (services.ComputerUse != null)
            {
                services.ComputerUse.ActivityChanged += OnActivityChanged;
            }

            services.ComputerUseSettingsChanged += OnSettingsChanged;
            _lastInputTick = ReadLastInputTick();
            _timer.Start();
        }

        /// <summary>胶囊是否可见。</summary>
        public bool IsVisible
        {
            get { return _isVisible; }
            private set { SetProperty(ref _isVisible, value); }
        }

        /// <summary>用户接管后暂停；胶囊显示「已暂停 · 你正在操作」与「继续」。</summary>
        public bool IsPaused
        {
            get { return _isPaused; }
            private set
            {
                if (SetProperty(ref _isPaused, value))
                {
                    OnPropertyChanged(nameof(ShowResume));
                    OnPropertyChanged(nameof(CapsuleText));
                    OnPropertyChanged(nameof(HintText));
                }
            }
        }

        public bool IsForeground
        {
            get { return _isForeground; }
            private set
            {
                if (SetProperty(ref _isForeground, value))
                {
                    OnPropertyChanged(nameof(HintText));
                }
            }
        }

        public bool ShowResume
        {
            get { return _isPaused; }
        }

        public string AppName
        {
            get { return _appName; }
            private set
            {
                if (SetProperty(ref _appName, value))
                {
                    OnPropertyChanged(nameof(CapsuleText));
                }
            }
        }

        public string CapsuleText
        {
            get
            {
                if (_isPaused)
                {
                    return "已暂停 · 你正在操作";
                }

                string app = FriendlyName(_appName);
                return string.IsNullOrWhiteSpace(app)
                    ? "MiaoWu 正在操作桌面"
                    : "MiaoWu 正在操作 " + app;
            }
        }

        public string HintText
        {
            get
            {
                if (_isPaused)
                {
                    return "点「继续」后会要求重新观察再动作";
                }

                return _isForeground
                    ? "前台接管中，移动鼠标可暂停"
                    : string.Empty;
            }
        }

        public RelayCommand StopCommand { get; }

        public RelayCommand ResumeCommand { get; }

        /// <summary>当前会话是否在跑一轮；轮次结束后胶囊可以更早收起。</summary>
        public void SetRunActive(bool active)
        {
            _runActive = active;
            if (active)
            {
                _lastCursorTick = _clock.ElapsedMilliseconds;
            }
        }

        /// <summary>
        /// 切换当前会话：胶囊与虚拟光标只跟随本会话的操作状态。
        /// 别的会话正在操作桌面时不在这里显示，切回来时再读一次快照。
        /// </summary>
        public void SetSession(string sessionId)
        {
            string next = sessionId ?? string.Empty;
            if (string.Equals(_sessionId, next, StringComparison.Ordinal))
            {
                return;
            }

            _sessionId = next;
            ComputerUseActivity activity = _services.ComputerUse == null
                ? null
                : _services.ComputerUse.Activity;
            Apply(IsForCurrentSession(activity) ? activity : null);
        }

        private bool IsForCurrentSession(ComputerUseActivity activity)
        {
            return activity != null
                && (string.IsNullOrEmpty(_sessionId)
                    || string.IsNullOrEmpty(activity.SessionId)
                    || string.Equals(activity.SessionId, _sessionId, StringComparison.Ordinal));
        }

        /// <summary>服务状态变化：更新胶囊文案与虚拟光标。</summary>
        public void Apply(ComputerUseActivity activity)
        {
            _activity = activity == null || !IsForCurrentSession(activity) ? null : activity.Clone();
            if (_activity == null)
            {
                IsPaused = false;
                IsForeground = false;
                AppName = null;
                IsVisible = false;
                _cursor.HideCursor();
                return;
            }

            IsPaused = _activity.IsPaused;
            IsForeground = _activity.IsForeground;
            AppName = _activity.AppName;
            _lastCursorTick = _clock.ElapsedMilliseconds;
            if (_activity.CursorVisible
                && _activity.CursorX.HasValue
                && _activity.CursorY.HasValue
                && !_activity.IsPaused)
            {
                try
                {
                    _cursor.ShowAt(_activity.CursorX.Value, _activity.CursorY.Value);
                }
                catch (Exception)
                {
                }
            }
            else
            {
                _cursor.HideCursor();
            }

            RefreshVisibility();
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _timer.Stop();
            _timer.Tick -= OnTick;
            if (_services.ComputerUse != null)
            {
                _services.ComputerUse.ActivityChanged -= OnActivityChanged;
            }

            _services.ComputerUseSettingsChanged -= OnSettingsChanged;
            try
            {
                _cursor.Close();
            }
            catch (Exception)
            {
            }
        }

        private void OnActivityChanged(object sender, ComputerUseActivityEventArgs args)
        {
            Dispatcher dispatcher = Application.Current == null
                ? Dispatcher.CurrentDispatcher
                : Application.Current.Dispatcher;
            ComputerUseActivity activity = args == null ? null : args.Activity;
            if (!dispatcher.CheckAccess())
            {
                // 截图开始必须同步隐藏光标，否则全屏 BitBlt 可能把它截进画面；
                // 其他状态异步更新即可，不阻塞 helper 调用。
                if (activity != null && activity.CaptureInProgress)
                {
                    dispatcher.Invoke(new Action(() => Apply(activity)));
                }
                else
                {
                    dispatcher.BeginInvoke(new Action(() => Apply(activity)));
                }

                return;
            }

            Apply(activity);
        }

        private void OnSettingsChanged(object sender, EventArgs args)
        {
            if (!_services.Settings.Agent.ComputerUse.Enabled)
            {
                Apply(null);
            }
        }

        private void OnTick(object sender, EventArgs args)
        {
            long now = _clock.ElapsedMilliseconds;
            if (!_services.Settings.Agent.ComputerUse.Enabled)
            {
                if (IsVisible)
                {
                    Apply(null);
                }

                return;
            }

            DetectTakeover(now);

            if (_activity == null)
            {
                return;
            }

            if (now - _lastCursorTick > CursorIdleMilliseconds)
            {
                _cursor.HideCursor();
            }

            RefreshVisibility();
        }

        private void RefreshVisibility()
        {
            if (_activity == null)
            {
                IsVisible = false;
                return;
            }

            long idle = _clock.ElapsedMilliseconds - _lastCursorTick;
            bool visible = _activity.IsPaused
                || _runActive
                || idle < CapsuleIdleMilliseconds;
            IsVisible = visible && _services.Settings.Agent.ComputerUse.Enabled;
            if (!IsVisible)
            {
                _cursor.HideCursor();
            }
        }

        /// <summary>
        /// 用户接管检测：前台操作期间，如果没有我们自己的输入在抑制窗口内，
        /// 系统级输入时间变化就认为用户动了键鼠，立刻暂停。
        /// </summary>
        private void DetectTakeover(long now)
        {
            uint tick = ReadLastInputTick();
            if (tick == 0)
            {
                return;
            }

            bool changed = tick != _lastInputTick;
            _lastInputTick = tick;
            if (!changed
                || _activity == null
                || _activity.IsPaused
                || !_activity.IsForeground
                || (!_runActive && !_activity.IsActive))
            {
                return;
            }

            // 我们自己的 SendInput 也会更新这个时间戳；动作后 1.5 秒内的输入不算接管。
            if (now - _lastCursorTick < SelfInputSuppressMilliseconds)
            {
                return;
            }

            try
            {
                _services.ComputerUse.PauseAsync("用户接管", System.Threading.CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();
            }
            catch (Exception)
            {
            }
        }

        private static uint ReadLastInputTick()
        {
            var info = new LastInputInfo();
            info.Size = (uint)Marshal.SizeOf(typeof(LastInputInfo));
            try
            {
                return GetLastInputInfo(ref info) ? info.Time : 0u;
            }
            catch (Exception)
            {
                return 0u;
            }
        }

        /// <summary>把常见进程名换成用户认得的应用名；未知进程去掉 .exe。</summary>
        public static string FriendlyName(string processName)
        {
            if (string.IsNullOrWhiteSpace(processName))
            {
                return string.Empty;
            }

            string name = processName.Trim();
            switch (name.ToLowerInvariant())
            {
                case "notepad.exe": return "记事本";
                case "winword.exe": return "Word";
                case "excel.exe": return "Excel";
                case "powerpnt.exe": return "PowerPoint";
                case "wps.exe": return "WPS 文字";
                case "et.exe": return "WPS 表格";
                case "wpp.exe": return "WPS 演示";
                case "explorer.exe": return "资源管理器";
                case "chrome.exe": return "Chrome";
                case "msedge.exe": return "Edge";
                case "firefox.exe": return "Firefox";
                case "mspaint.exe": return "画图";
                case "calc.exe": return "计算器";
                case "acrobat.exe": return "Acrobat";
                case "acrord32.exe": return "Acrobat Reader";
                default:
                    return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                        ? name.Substring(0, name.Length - 4)
                        : name;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LastInputInfo
        {
            public uint Size;

            public uint Time;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetLastInputInfo(ref LastInputInfo info);
    }
}
