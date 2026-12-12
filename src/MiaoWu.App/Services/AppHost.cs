using System;
using System.ComponentModel;
using System.Threading.Tasks;
using System.Windows;
using MiaoWu.App.ViewModels;
using MiaoWu.App.Views;
using MiaoWu.Core.Abstractions;
using MiaoWu.Core.Agents;
using MiaoWu.Core.Workspaces;
using MiaoWu.Infrastructure;
using MiaoWu.Infrastructure.Storage;
using MiaoWu.Infrastructure.Versions;

namespace MiaoWu.App.Services
{
    /// <summary>
    /// 应用组合根：装配服务、主窗口与托盘，并统一关停顺序。
    /// App.xaml.cs 只负责启动、单实例与全局异常。
    /// </summary>
    public sealed class AppHost : IDisposable
    {
        private const string TrayTooltipRunning = "MiaoWu · 本地智能体工作台";
        private const string TrayTooltipBackground = "MiaoWu · 后台运行中";

        private readonly AppServices _services;
        private readonly AccessibilityService _accessibility;
        private readonly SystemNotificationService _systemNotifications;
        private MainWindow _mainWindow;
        private TrayService _tray;
        private Pet.PetHost _pet;
        private VersionScheduler _versionScheduler;
        private GlobalHotkeyService _hotkeys;
        private bool _hiddenNoticeShown;
        private bool _disposed;

        public AppHost(IAppPaths paths)
        {
            if (paths == null)
            {
                throw new ArgumentNullException(nameof(paths));
            }

            Paths = paths;
            _services = new AppServices(paths);
            _accessibility = new AccessibilityService();
            _accessibility.Apply();
            _systemNotifications = new SystemNotificationService(IsMainWindowInForeground);

            // 确认浮层与对话框服务共用同一份 ViewModel：删除会话等二次确认
            // 走主窗口内的卡片浮层，而不是系统 MessageBox。
            var confirmPrompt = new ConfirmPromptViewModel();

            MainViewModel = new MainWindowViewModel(
                _services.SettingsStore,
                _services.WorkspaceStore,
                _services.SessionCatalog,
                _services.FileCatalog,
                _services.SessionCatalog,
                _services.FileCatalog,
                _services.PreviewService,
                new WindowsFolderPicker(),
                new WindowsFilePicker(),
                new ConfirmDialogService(confirmPrompt),
                new SystemClipboardService(),
                null,
                _services,
                confirmPrompt,
                _systemNotifications);

            MainViewModel.ExitRequested += OnMainViewModelExitRequested;
            MainViewModel.HiddenToTray += OnHiddenToTray;
            MainViewModel.NotificationActivated += OnNotificationActivated;
            MainViewModel.Left.PropertyChanged += OnLeftPaneChanged;
        }

        public event EventHandler ExitRequested;

        public IAppPaths Paths { get; }

        public MainWindowViewModel MainViewModel { get; }

        public AppServices Services
        {
            get { return _services; }
        }

        public void Start()
        {
            _services.CleanupToolOutputCache();
            CreateTray();

            bool trayAvailable = _tray != null && _tray.IsAvailable;
            MainViewModel.SetTrayAvailability(trayAvailable);
            if (!trayAvailable)
            {
                _services.Logger.Warn(
                    "app.tray",
                    "当前进程完整性低于 Medium（常见于 VS Code/沙箱/受限终端），"
                    + "Windows 不注册托盘图标；关闭窗口将降级为最小化到任务栏。"
                    + "请从资源管理器直接运行 MiaoWu.exe 以获得托盘图标。");
            }
            else
            {
                _services.Logger.Info(
                    "app.tray",
                    "托盘图标已创建（进程完整性 Medium 及以上）。");
            }

            // 首次启动即使配置了“只显示托盘”也先显示主窗口的引导页。
            // 托盘不可用时也不能静默隐藏，否则窗口没有可见入口。
            if (!_services.Settings.FirstLaunch
                && _services.Settings.Agent.StartMinimized
                && trayAvailable)
            {
                UpdateTrayTooltip(true);
                _tray.ShowBalloon("MiaoWu 正在后台运行", "双击托盘图标打开主窗口。");
            }
            else
            {
                ShowMainWindow();
            }

            // 启动后在后台补齐各供应商最新的 /models 列表；不阻塞窗口，失败只写日志。
            _services.RefreshProviderModelsInBackground();

            // 桌面宠物：默认关闭；config.json 里开着才建窗口。失败只写日志。
            _pet = new Pet.PetHost(
                _services,
                () => MainViewModel.Conversation != null && MainViewModel.Conversation.HasSession
                    ? MainViewModel.Conversation.SessionId
                    : null);
            _pet.OpenRequested += OnPetOpenRequested;
            _pet.CloseRequested += OnPetCloseRequested;
            if (MainViewModel.Conversation != null)
            {
                MainViewModel.Conversation.PropertyChanged += OnPetSessionChanged;
            }

            _pet.Apply();
            if (_tray != null)
            {
                _tray.UpdatePetChecked(_services.Settings.Ui.Pet.Enabled);
            }

            // 自动更新默认开启：先等两分钟再检查，之后每四小时一次；设置里关掉即停止。
            MainViewModel.StartAutoUpdate();

            // 电脑操作：全局停止快捷键 + 托盘停止入口（与胶囊等价）。
            InitializeComputerUseHotkey();

            // 工作区版本历史：当前工作区有路径就启动自动保存（开关在设置里，默认开）。
            RestartVersionScheduler();
        }

        public void ShowMainWindow()
        {
            UpdateTrayTooltip(false);

            if (_mainWindow != null && _mainWindow.IsVisible)
            {
                if (_mainWindow.WindowState == WindowState.Minimized)
                {
                    _mainWindow.WindowState = WindowState.Normal;
                }

                _mainWindow.Activate();
                return;
            }

            if (_mainWindow == null)
            {
                _mainWindow = new MainWindow(MainViewModel);
            }

            _mainWindow.Show();
            _mainWindow.Activate();
            MainViewModel.ResumeConversation();
        }

        public void HideMainWindow()
        {
            if (_mainWindow != null && _mainWindow.IsVisible)
            {
                _mainWindow.Hide();
            }
        }

        /// <summary>
        /// 退出收尾。UI 亲和部分在调用线程同步完成，异步收尾不捕获调用方的同步上下文：
        /// 退出路径（<see cref="Dispose"/> / <see cref="ShutdownSync"/>）是同步等待，
        /// 只要有一个 await 回到被阻塞的 UI 上下文就会死锁。
        /// </summary>
        public Task ShutdownAsync()
        {
            if (_disposed)
            {
                return Task.CompletedTask;
            }

            _disposed = true;
            ShutdownUiAffineParts();
            return ShutdownCoreAsync();
        }

        private void ShutdownUiAffineParts()
        {
            MainViewModel.PrepareExit();
            MainViewModel.Left.PropertyChanged -= OnLeftPaneChanged;

            try
            {
                if (_mainWindow != null)
                {
                    _mainWindow.Close();
                    _mainWindow = null;
                }
            }
            catch (Exception)
            {
            }

            DisposeTray();

            if (_hotkeys != null)
            {
                _services.ComputerUseSettingsChanged -= OnComputerUseSettingsChanged;
                _hotkeys.Dispose();
                _hotkeys = null;
            }

            if (_pet != null)
            {
                if (MainViewModel.Conversation != null)
                {
                    MainViewModel.Conversation.PropertyChanged -= OnPetSessionChanged;
                }

                _pet.Dispose();
                _pet = null;
            }

            try
            {
                _accessibility.Dispose();
            }
            catch (Exception)
            {
            }
        }

        private async Task ShutdownCoreAsync()
        {
            try
            {
                await PauseRunningSessionsAsync().ConfigureAwait(false);

                // 先停子智能体树（取消全部成员、等停稳最多 3 秒），再关运行时：
                // 反过来的话子级自己的收尾（补工具结果、写暂停）来不及落盘。
                await _services.Subagents.ShutdownAsync().ConfigureAwait(false);
                await _services.Runtime.ShutdownAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }

            if (_versionScheduler != null)
            {
                try
                {
                    await _versionScheduler.FlushAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                }

                _versionScheduler.Dispose();
                _versionScheduler = null;
            }

            _services.Dispose();
        }

        /// <summary>
        /// 切换工作区：版本库跟着工作区走，停掉旧的自动保存、按新工作区重建。
        /// 开关关闭时也保持调度器（tick 自己看设置），这样设置里重新打开不需要重启。
        /// </summary>
        private void RestartVersionScheduler()
        {
            if (_versionScheduler != null)
            {
                try
                {
                    _versionScheduler.Dispose();
                }
                catch (Exception)
                {
                }

                _versionScheduler = null;
            }

            Workspace workspace = MainViewModel.Left == null
                || MainViewModel.Left.ActiveWorkspace == null
                ? null
                : MainViewModel.Left.ActiveWorkspace.Model;

            if (workspace == null || string.IsNullOrWhiteSpace(workspace.Path))
            {
                return;
            }

            try
            {
                _versionScheduler = new VersionScheduler(
                    workspace.Path,
                    _services.GetVersionService(workspace),
                    () => _services.Settings.Agent.Versions,
                    SystemClock.Instance,
                    _services.Logger);
                _versionScheduler.Start();
            }
            catch (Exception exception)
            {
                _services.Logger.Warn(
                    "versions.scheduler",
                    "自动保存启动失败：" + exception.Message);
            }
        }

        private void OnLeftPaneChanged(object sender, PropertyChangedEventArgs e)
        {
            if (string.Equals(e.PropertyName, "ActiveWorkspace", StringComparison.Ordinal))
            {
                RestartVersionScheduler();
            }
        }

        /// <summary>
        /// 退出前把仍在跑（含正在取消）的会话落成“暂停”：正常退出也不会让重启后的
        /// 输入框停在普通发送态，而是给出「继续」。崩溃路径由存储重放兜底。
        /// </summary>
        private async Task PauseRunningSessionsAsync()
        {
            try
            {
                foreach (AgentSessionSnapshot snapshot in _services.Runtime.GetActiveSnapshots())
                {
                    if (snapshot == null
                        || (snapshot.State != AgentSessionState.Running
                            && snapshot.State != AgentSessionState.Cancelling))
                    {
                        continue;
                    }

                    IAgentSession session = _services.Runtime.Find(snapshot.SessionId);
                    if (session == null)
                    {
                        continue;
                    }

                    // 退出收尾不是用户主动暂停：reason 记成 shutdown，尾轮其实已完成时
                    // 下次打开会自动清掉，不会留下“回答结束了还显示暂停”。
                    await session
                        .PauseAsync(true, "shutdown", System.Threading.CancellationToken.None)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception exception)
            {
                _services.Logger.Warn("app.shutdown", "退出前暂停运行中会话失败：" + exception.Message);
            }
        }

        public void ShutdownSync()
        {
            try
            {
                // ShutdownCoreAsync 的每个 await 都 ConfigureAwait(false)，所以在这里
                // 同步等待不会把完成回调排回被阻塞的 UI 队列。
                ShutdownAsync().Wait(TimeSpan.FromSeconds(5));
            }
            catch (Exception)
            {
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            ShutdownAsync().GetAwaiter().GetResult();
        }

        private void OnMainViewModelExitRequested(object sender, EventArgs e)
        {
            EventHandler handler = ExitRequested;
            if (handler != null)
            {
                handler(this, EventArgs.Empty);
            }
        }

        /// <summary>
        /// 点系统通知：把主窗口拉回前台，并切到出事的那个会话——审批弹窗与这一轮的回答
        /// 都挂在该会话上，只显示窗口不切会话的话用户看到的还是原来的对话。
        /// </summary>
        private void OnNotificationActivated(object sender, string sessionId)
        {
            ShowMainWindow();
            MainViewModel.ActivateSession(sessionId);
        }

        private void OnHiddenToTray(object sender, EventArgs e)
        {
            UpdateTrayTooltip(true);

            if (_hiddenNoticeShown || _tray == null)
            {
                return;
            }

            _hiddenNoticeShown = true;
            _tray.ShowBalloon(
                "MiaoWu 仍在后台运行",
                "关闭窗口不会中断正在生成的回答；若任务栏未显示图标，请点击 ^ 并固定 MiaoWu。");
        }

        private void UpdateTrayTooltip(bool background)
        {
            if (_tray != null)
            {
                _tray.UpdateTooltip(background ? TrayTooltipBackground : TrayTooltipRunning);
            }
        }

        /// <summary>窗口是否在前台：只有不在前台时才发系统通知，避免和应用内可见状态重复。</summary>
        private bool IsMainWindowInForeground()
        {
            return _mainWindow != null
                && _mainWindow.IsVisible
                && _mainWindow.WindowState != WindowState.Minimized
                && _mainWindow.IsActive;
        }

        private void CreateTray()
        {
            if (_tray != null)
            {
                return;
            }

            _tray = new TrayService(TrayTooltipRunning);
            _systemNotifications.Attach(_tray);
            _tray.OpenRequested += (sender, args) => ShowMainWindow();
            _tray.NewSessionRequested += (sender, args) =>
            {
                ShowMainWindow();
                MainViewModel.RequestNewSession();
            };
            _tray.CheckUpdateRequested += (sender, args) =>
            {
                ShowMainWindow();
                MainViewModel.ShowSettings();
                if (MainViewModel.Settings != null)
                {
                    MainViewModel.Settings.SelectPage(SettingsPage.About);
                    if (!MainViewModel.Left.HasUpdateReady)
                    {
                        // 已经下载好时只把「安装更新」按钮摆出来，别从托盘菜单直接拉起安装程序。
                        MainViewModel.Settings.CheckUpdateCommand.Execute(null);
                    }
                }
            };
            _tray.ExitRequested += (sender, args) =>
            {
                MainViewModel.PrepareExit();
                ShutdownAsync().ContinueWith(_ =>
                {
                    Application.Current.Dispatcher.BeginInvoke(new Action(() => Application.Current.Shutdown()));
                });
            };
            _tray.PetToggleRequested += OnPetToggleRequested;
            _tray.StopComputerUseRequested += (sender, args) => MainViewModel.StopComputerUseFromShell();
            _tray.UpdatePetChecked(_services.Settings.Ui.Pet.Enabled);
            _tray.UpdateComputerUseEnabled(_services.Settings.Agent.ComputerUse.Enabled);
        }

        /// <summary>切换会话时清掉桌宠的工作档位，避免停在上一轮的「思考」直到下次发消息。</summary>
        private void OnPetSessionChanged(object sender, PropertyChangedEventArgs e)
        {
            if (_pet == null || !string.Equals(e.PropertyName, "SessionId", StringComparison.Ordinal))
            {
                return;
            }

            _pet.ResetWork();
        }

        /// <summary>桌宠右键菜单「打开窗口」：和托盘「打开主窗口」走同一条路径。</summary>
        private void OnPetOpenRequested(object sender, EventArgs e)
        {
            ShowMainWindow();
        }

        /// <summary>桌宠右键菜单「关闭桌宠」：写回 <c>ui.pet.enabled=false</c> 并立刻收起。</summary>
        private void OnPetCloseRequested(object sender, EventArgs e)
        {
            SetPetEnabled(false);
        }

        /// <summary>托盘切桌宠开/关：写回 config.json 后立即生效，不需要打开设置页。</summary>
        private void OnPetToggleRequested(object sender, EventArgs e)
        {
            SetPetEnabled(!_services.Settings.Ui.Pet.Enabled);
        }

        /// <summary>
        /// 托盘勾选、设置页开关与右键菜单「关闭桌宠」共用的一条落盘路径：
        /// 写 <c>ui.pet.enabled</c>、同步托盘勾选、通知 <see cref="Pet.PetHost"/> 应用。
        /// </summary>
        private void SetPetEnabled(bool enabled)
        {
            Core.Settings.PetSettings pet = _services.Settings.Ui.Pet;
            if (pet.Enabled == enabled)
            {
                return;
            }

            pet.Enabled = enabled;
            try
            {
                _services.SaveSettings();
            }
            catch (Exception exception)
            {
                _services.Logger.Warn("pet.toggle", "桌宠开关保存失败：" + exception.Message);
            }

            if (_tray != null)
            {
                _tray.UpdatePetChecked(enabled);
            }

            _services.NotifyPetSettingsChanged();
            _services.Logger.Info("pet.toggle", enabled ? "桌宠已开启。" : "桌宠已关闭。");

            // 素材缺失时开关会「打开但不出现」，这里补一次说明，避免以为功能坏了。
            if (enabled && _pet != null && !_pet.HasAssets && _tray != null)
            {
                _tray.ShowBalloon(
                    "桌宠没有素材",
                    "exe 旁边缺少 pet 目录。请先运行 tools/pet/pet_pipeline.py build 生成素材。");
            }
        }

        /// <summary>
        /// 注册全局停止快捷键（固定 Ctrl+Alt+Shift+Q）与托盘「停止电脑操作」：
        /// 设置页不再提供改写入口，这两个入口就是胶囊之外的兜底。
        /// </summary>
        private void InitializeComputerUseHotkey()
        {
            if (_hotkeys != null)
            {
                return;
            }

            _hotkeys = new GlobalHotkeyService();
            _hotkeys.Pressed += (sender, args) => MainViewModel.StopComputerUseFromShell();

            string error;
            if (!_hotkeys.TryRegister(_services.Settings.Agent.ComputerUse.StopHotkey, out error)
                && !string.IsNullOrWhiteSpace(error))
            {
                _services.Logger.Warn("computer-use.hotkey", error);
            }

            _services.ComputerUseSettingsChanged += OnComputerUseSettingsChanged;
        }

        private void OnComputerUseSettingsChanged(object sender, EventArgs args)
        {
            // settings_set 可能在后台线程改配置；托盘菜单必须回到 UI 线程改。
            Application dispatcherApp = Application.Current;
            if (dispatcherApp == null)
            {
                ApplyComputerUseSettings();
                return;
            }

            if (!dispatcherApp.Dispatcher.CheckAccess())
            {
                dispatcherApp.Dispatcher.BeginInvoke(new Action(ApplyComputerUseSettings));
                return;
            }

            ApplyComputerUseSettings();
        }

        private void ApplyComputerUseSettings()
        {
            if (_tray != null)
            {
                _tray.UpdateComputerUseEnabled(_services.Settings.Agent.ComputerUse.Enabled);
            }
        }

        private void DisposeTray()
        {
            if (_tray != null)
            {
                _tray.Dispose();
                _tray = null;
            }
        }
    }
}
