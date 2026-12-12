using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using MiaoWu.App.Mvvm;
using MiaoWu.App.Resources;
using MiaoWu.App.Services;
using MiaoWu.Core.Abstractions;
using MiaoWu.Core.Agents;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.Conversations;
using MiaoWu.Core.ComputerUse;
using MiaoWu.Core.Documents;
using MiaoWu.Core.Layout;
using MiaoWu.Core.Markdown;
using MiaoWu.Core.Notifications;
using MiaoWu.Core.Sessions;
using MiaoWu.Core.Settings;
using MiaoWu.Core.Skills;
using MiaoWu.Core.Workspaces;
using MiaoWu.Infrastructure.Skills;

namespace MiaoWu.App.ViewModels
{
    /// <summary>
    /// 主窗口壳的状态与命令：布局、左栏、中栏问答、右栏文件/预览、浮层、通知与状态持久化。
    /// 窗口级行为（WindowChrome、DPI、最大化）仍在 MainWindow。
    /// </summary>
    public sealed class MainWindowViewModel : ObservableObject, IDisposable
    {
        private readonly ISettingsStore _settingsStore;
        private readonly IWorkspaceStore _workspaceStore;
        private readonly AppSettings _settings;
        private readonly AppServices _services;
        private readonly IDialogService _dialogs;
        private readonly IFolderPicker _folderPicker;
        private readonly IFileEditor _fileEditor;
        private readonly UpdateCoordinator _updates;
        private readonly ISystemNotificationService _systemNotifications;
        private readonly PaneLayoutPolicy _layoutPolicy;

        /// <summary>
        /// 最近一轮的收尾方式。旁路事件先记下来，Idle 汇总随后到达时才知道该说
        /// 「回答完成」还是「运行失败」——汇总事件本身不带结局。
        /// </summary>
        private readonly Dictionary<string, RunOutcome> _runOutcomes =
            new Dictionary<string, RunOutcome>(StringComparer.Ordinal);

        /// <summary>
        /// 会话行的状态提醒：运行中 / 已完成 / 已失败。审批与提问的优先级更高，
        /// 每次取值时现问服务，不在这里缓存（挂起数量会随时变化）。
        /// </summary>
        private readonly Dictionary<string, SessionActivityKind> _sessionActivity =
            new Dictionary<string, SessionActivityKind>(StringComparer.Ordinal);

        /// <summary>当前这份“可见弹窗”对应的会话；切换会话时整份重建。</summary>
        private string _visibleNotificationSessionId;

        /// <summary>上一次真正生效的会话选择；后台刷新重建行时 id 不变，不应当成用户切走。</summary>
        private string _lastSessionSelectionId;

        /// <summary>上一次生效的工作区；用于能力市场在切换工作区后重新扫描。</summary>
        private string _lastWorkspaceId;

        private readonly DispatcherTimer _refreshTimer;

        /// <summary>右下角轻提示的 5 秒计时器；每条提示一个，退出一并停掉。</summary>
        private readonly List<DispatcherTimer> _toastTimers = new List<DispatcherTimer>();
        private PaneLayout _layout;
        private double _windowWidth = 1440;
        private double _windowHeight = 900;
        private double _layoutWidth = 1440;
        private double _rightExpandedWidth = 580;
        private bool _isRightPaneCollapsed;
        private bool _isRightPaneFullScreen;
        private bool _isMaximized;
        private bool _isOnboarding;
        private bool _hasPendingApproval;
        private bool _isExiting;
        private bool _trayAvailable = true;
        private string _lastSaveError;

        /// <summary>一轮的收尾方式；由旁路事件写入，Idle 汇总时消费。</summary>
        private enum RunOutcome
        {
            Completed = 0,
            Failed = 1,
            Cancelled = 2
        }

        public MainWindowViewModel(
            ISettingsStore settingsStore,
            IWorkspaceStore workspaceStore,
            ISessionCatalog sessionCatalog,
            IFileCatalog fileCatalog,
            ISessionEditor sessionEditor,
            IFileEditor fileEditor,
            IFilePreviewService previewService,
            IFolderPicker folderPicker,
            IFilePicker filePicker,
            IDialogService dialogs,
            IClipboardService clipboard,
            Func<DateTime> clock = null,
            AppServices services = null,
            ConfirmPromptViewModel confirmPrompt = null,
            ISystemNotificationService systemNotifications = null)
        {
            _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
            _workspaceStore = workspaceStore ?? throw new ArgumentNullException(nameof(workspaceStore));
            if (sessionCatalog == null)
            {
                throw new ArgumentNullException(nameof(sessionCatalog));
            }

            if (fileCatalog == null)
            {
                throw new ArgumentNullException(nameof(fileCatalog));
            }

            if (sessionEditor == null)
            {
                throw new ArgumentNullException(nameof(sessionEditor));
            }

            if (fileEditor == null)
            {
                throw new ArgumentNullException(nameof(fileEditor));
            }

            if (previewService == null)
            {
                throw new ArgumentNullException(nameof(previewService));
            }

            if (folderPicker == null)
            {
                throw new ArgumentNullException(nameof(folderPicker));
            }

            if (filePicker == null)
            {
                throw new ArgumentNullException(nameof(filePicker));
            }

            if (dialogs == null)
            {
                throw new ArgumentNullException(nameof(dialogs));
            }

            if (clipboard == null)
            {
                throw new ArgumentNullException(nameof(clipboard));
            }

            Func<DateTime> now = clock ?? (() => DateTime.Now);
            _services = services;
            _dialogs = dialogs;
            _folderPicker = folderPicker;
            _fileEditor = fileEditor;
            _systemNotifications = systemNotifications;
            if (services != null)
            {
                Dispatcher dispatcher = Application.Current == null
                    ? Dispatcher.CurrentDispatcher
                    : Application.Current.Dispatcher;
                _updates = new UpdateCoordinator(services, dispatcher);
            }

            _settings = UiSettingsPolicy.Normalize(
                services != null ? services.Settings : (_settingsStore.Load() ?? new AppSettings()),
                new UiLimits());

            _isOnboarding = services != null && _settings.FirstLaunch;

            _windowWidth = _settings.Ui.WindowWidth;
            _windowHeight = _settings.Ui.WindowHeight;
            _layoutWidth = _windowWidth;

            // 数值与 Themes/Tokens.xaml 中的 Metric.* 保持一致。
            _layoutPolicy = new PaneLayoutPolicy(new PaneMetrics());
            _layoutPolicy.SetPreferred(_settings.Ui.RightPaneWidth);

            // 启动默认收起右栏（文件 / 预览），把中间问答放到最大；用户仍可用
            // Ctrl+J 或会话头按钮展开。这里不恢复上次的展开状态，避免冷启动又变成三栏挤在一起。
            _isRightPaneCollapsed = true;
            _layout = _layoutPolicy.Compute(_windowWidth, _isRightPaneCollapsed);

            WorkspaceCollection collection = LoadWorkspaces(_workspaceStore);

            // 确认浮层先于左栏创建：左栏的删除文件确认也走同一份浮层。
            ConfirmPrompt = confirmPrompt ?? new ConfirmPromptViewModel();

            // 知识库是固定入口，也是一块“隐式工作区”：会话与文件树都落在知识根下，
            // 不进 workspaces.json，只在这里建一个 Workspace 模型给左栏与中右栏复用。
            Workspace knowledgeWorkspace = CreateKnowledgeWorkspace(services);

            Left = new LeftPaneViewModel(
                sessionCatalog,
                fileCatalog,
                sessionEditor,
                fileEditor,
                folderPicker,
                filePicker,
                dialogs,
                collection,
                now(),
                _updates,
                knowledgeWorkspace);

            Canvas = new CanvasViewModel(
                previewService,
                clipboard,
                filePicker,
                new MarkdownAstCache(),
                _settings.Ui,
                now(),
                fileCatalog,
                _services,
                () => Left.ActiveWorkspace == null ? null : Left.ActiveWorkspace.Model,
                () => Conversation == null ? null : Conversation.SessionId,
                () => Conversation == null ? PermissionMode.WorkspaceWrite : Conversation.SelectedPermissionMode,
                (title, message, confirmText, cancelText, destructive) =>
                    ConfirmPrompt.Confirm(title, message, confirmText, cancelText, destructive),
                _services == null ? null : _services.TextFiles,
                _services == null ? null : _services.OfficePreviews,
                () => _services != null && _services.Settings.Ui.Editor.AutoSave);

            Overlay = new OverlayViewModel();
            ClosePrompt = new ClosePromptViewModel();
            Notifications = new ObservableCollection<NotificationViewModel>();
            VisibleNotifications = new ObservableCollection<NotificationViewModel>();
            Toasts = new ObservableCollection<ToastViewModel>();

            // 会话行状态提醒：行只读左栏，状态由主壳根据运行时事件与挂起请求汇总。
            Left.SessionActivityProvider = GetSessionActivity;

            ToggleRightPaneCommand = new RelayCommand(ToggleRightPane);
            ToggleRightPaneFullScreenCommand = new RelayCommand(ToggleRightPaneFullScreen);
            CollapseRightPaneCommand = new RelayCommand(CollapseRightPane);
            OpenSettingsCommand = new RelayCommand(ShowSettings);
            CloseSettingsCommand = new RelayCommand(CloseSettings);
            NewSessionCommand = new RelayCommand(RequestNewSession);
            ExportSessionCommand = new RelayCommand(() => ConversationCommand("export"));
            ExitCommand = new RelayCommand(RequestExit);

            Left.StateChanged += OnChildStateChanged;
            Left.FileOpenRequested += OnFileOpenRequested;
            Left.SettingsRequested += (sender, args) => ShowSettings();
            Left.ScheduledTasksRequested += (sender, args) => ToggleSchedules();
            Left.MarketplaceRequested += (sender, args) => ToggleMarket();
            Left.PersonalKnowledgeRequested += (sender, args) => ToggleKnowledge();
            Left.SessionRenamed += OnLeftSessionRenamed;
            Left.SessionDeleteRequested += OnLeftSessionDeleteRequested;
            Left.SessionExportRequested += OnLeftSessionExportRequested;
            Left.ClearSessionsRequested += OnLeftClearSessionsRequested;
            Left.WorkspaceDeleteRequested += OnLeftWorkspaceDeleteRequested;
            Left.FileRenamed += OnLeftFileRenamed;
            Left.FileDeleted += OnLeftFileDeleted;
            Canvas.StateChanged += OnChildStateChanged;
            Canvas.FileOpened += OnCanvasFileOpened;
            Canvas.FileClosed += OnCanvasFileClosed;

            // 启动恢复的文件标签也要在左栏文件树里显示为已打开。
            foreach (DocumentTabViewModel tab in Canvas.Tabs)
            {
                if (tab.IsFileTab)
                {
                    Left.MarkFileOpened(tab.FilePath);
                }
            }

            if (services != null)
            {
                Conversation = new ConversationViewModel(
                    services,
                    dialogs,
                    clipboard,
                    folderPicker,
                    filePicker,
                    now);

                Settings = new SettingsViewModel(services, _updates, dialogs, folderPicker);
                ComputerUse = new ComputerUseViewModel(services, StopComputerUse, ResumeComputerUse);
                Onboarding = new OnboardingViewModel(services, folderPicker);
                Onboarding.Completed += OnOnboardingCompleted;
                Onboarding.CloseRequested += OnOnboardingCloseRequested;

                Schedules = new SchedulesViewModel(
                    services.Schedules,
                    () => Conversation != null && Conversation.HasSession
                        ? Conversation.SessionId
                        : Left.ActiveSessionId,
                    () => Left.ActiveWorkspace == null ? null : Left.ActiveWorkspace.Id,
                    id => Left.FindWorkspaceName(id),
                    () => Left.Workspaces.Select(item => item.Model).ToList(),
                    () => services.Models.Models,
                    () => services.ResolveDefaultModel(),
                    action =>
                    {
                        Application app = Application.Current;
                        if (app == null)
                        {
                            action();
                        }
                        else
                        {
                            app.Dispatcher.BeginInvoke(action);
                        }
                    },
                    (title, message, confirmText, cancelText, destructive) =>
                        ConfirmPrompt.Confirm(title, message, confirmText, cancelText, destructive),
                    () => new DateTimeOffset(now()));

                Market = new MarketViewModel(
                    new SkillCatalogService(services.Paths.UserSkillsDirectory, services.Paths.SkillPoolDirectory),
                    () => Left.Workspaces
                        .Where(item => item.Model != null)
                        .Select(item => new SkillWorkspaceTarget(item.Id, item.Model.Name, item.Model.Path))
                        .ToList(),
                    folderPicker,
                    filePicker,
                    dialogs,
                    path => Process.Start(path),
                    folder => Process.Start("explorer.exe", "\"" + folder + "\""),
                    ShowToast);

                Conversation.SessionListChanged += OnConversationSessionListChanged;
                Schedules.PropertyChanged += OnPagePropertyChanged;
                Market.PropertyChanged += OnPagePropertyChanged;
                Conversation.SettingsRequested += (sender, args) => ShowSettings();
                Conversation.SessionPinRequested += OnConversationSessionPinRequested;
                Conversation.SessionArchiveRequested += OnConversationSessionArchiveRequested;
                Conversation.TurnChangesOpenRequested += OnConversationTurnChangesOpen;
                Conversation.FileOpenRequested += OnConversationFileOpenRequested;
                Conversation.SubagentOpenRequested += OnSubagentOpenRequested;
                Conversation.SubagentParentOpenRequested += OnSubagentOpenRequested;
                services.SubagentEventReceived += OnSubagentEventReceived;
                Left.SessionSelectionChanged += OnSessionSelectionChanged;
                Left.NewSessionRequested += (sender, args) => RequestNewSession();
                services.Runtime.SessionChanged += OnRuntimeSessionChanged;
                services.Approvals.Changed += OnApprovalChanged;
                services.Questions.Changed += OnQuestionChanged;
                services.ComputerUse.ConsentChanged += OnComputerConsentChanged;
                services.ComputerUseSettingsChanged += OnComputerUseSettingsChanged;
                Conversation.PropertyChanged += OnConversationPropertyChangedForComputerUse;
                // 旁路观察整轮开始 / 结束：左栏状态点靠它判定“已完成 / 出错或停止”。
                services.Activities.Activity += OnAgentActivity;
                services.KnowledgeSettingsChanged += OnKnowledgeSettingsChanged;
                Left.SetKnowledgeEnabled(services.Settings.Agent.Knowledge.Enabled);

                _refreshTimer = new DispatcherTimer(DispatcherPriority.Background)
                {
                    Interval = TimeSpan.FromMilliseconds(450)
                };
                _refreshTimer.Tick += OnRefreshTick;
                _refreshTimer.Start();

                if (!string.IsNullOrEmpty(_settings.Ui.ActiveSessionId))
                {
                    Left.SelectSession(_settings.Ui.ActiveSessionId);
                }

                OnSessionSelectionChanged(this, EventArgs.Empty);
            }

            ApplyLayout(_layoutWidth);
            OnPropertyChanged(nameof(Left));
            OnPropertyChanged(nameof(Canvas));
            OnPropertyChanged(nameof(Overlay));
            OnPropertyChanged(nameof(ClosePrompt));
            OnPropertyChanged(nameof(ConfirmPrompt));
            OnPropertyChanged(nameof(Conversation));
            OnPropertyChanged(nameof(Settings));
            OnPropertyChanged(nameof(ComputerUse));
            OnPropertyChanged(nameof(Schedules));
            OnPropertyChanged(nameof(Market));
            OnPropertyChanged(nameof(Onboarding));
            OnPropertyChanged(nameof(IsOnboarding));
            OnPropertyChanged(nameof(Notifications));
            SyncPageStates();

            // 启动时读一次体检摘要，左栏入口的琥珀点不必等用户展开知识库。
            RefreshKnowledgeAttention();
        }

        /// <summary>左栏、中栏或窗口状态变化时触发，由 MainWindow 做防抖保存。</summary>
        public event EventHandler StateChanged;

        /// <summary>真正退出（托盘退出或关闭且未启用托盘）时触发，由 App 统一关停运行时。</summary>
        public event EventHandler ExitRequested;

        /// <summary>窗口隐藏到托盘时触发一次，用于首次提示气泡。</summary>
        public event EventHandler HiddenToTray;

        /// <summary>
        /// 用户点了系统通知，参数是要打开的会话 id（可能为空）。由 AppHost 负责把窗口
        /// 拉回前台，本类负责切换会话并把审批 / 提问弹窗摆到眼前。
        /// </summary>
        public event EventHandler<string> NotificationActivated;

        public string Title
        {
            get { return Strings.AppName; }
        }

        public LeftPaneViewModel Left { get; }

        public CanvasViewModel Canvas { get; }

        public OverlayViewModel Overlay { get; }

        /// <summary>关闭确认浮层；仅当 CloseAction=Ask 时打开。</summary>
        public ClosePromptViewModel ClosePrompt { get; }

        /// <summary>通用二次确认浮层：删除会话 / 删除文件 / 清除会话 / 撤销写入 / 移除工作区。</summary>
        public ConfirmPromptViewModel ConfirmPrompt { get; }

        public ConversationViewModel Conversation { get; }

        public SettingsViewModel Settings { get; }

        /// <summary>电脑操作的顶部胶囊、用户接管与虚拟光标。</summary>
        public ComputerUseViewModel ComputerUse { get; }

        /// <summary>定时任务页面：左栏入口打开，占满中/右两张面板的原位置。</summary>
        public SchedulesViewModel Schedules { get; }

        /// <summary>能力市场页面：左栏入口打开，与定时任务页同一宿主位置。</summary>
        public MarketViewModel Market { get; }

        /// <summary>定时任务或能力市场页面打开；中/右栏原内容整体让位。</summary>
        public bool IsPageOpen
        {
            get
            {
                return (Schedules != null && Schedules.IsOpen)
                    || (Market != null && Market.IsOpen);
            }
        }

        public OnboardingViewModel Onboarding { get; }

        /// <summary>首次启动时主窗口客户区只显示引导页，完成后切换为三栏工作台。</summary>
        public bool IsOnboarding
        {
            get { return _isOnboarding; }
        }

        public ObservableCollection<NotificationViewModel> Notifications { get; }

        /// <summary>
        /// 只属于当前选中会话的弹窗。审批与提问仍然收在 <see cref="Notifications"/> 里等用户处理，
        /// 但后台会话的即使挂起也不该盖在当前会话的输入卡上——由左栏状态点提示去处理。
        /// </summary>
        public ObservableCollection<NotificationViewModel> VisibleNotifications { get; }

        /// <summary>窗口右下角的轻提示（导入失败等一次性操作结果），每条 5 秒后自动移除。</summary>
        public ObservableCollection<ToastViewModel> Toasts { get; }

        public RelayCommand ToggleRightPaneCommand { get; }

        /// <summary>右栏全屏 / 退出全屏：全屏时中栏整列收起，右栏占满中右两块位置。</summary>
        public RelayCommand ToggleRightPaneFullScreenCommand { get; }

        /// <summary>关闭右侧栏：右栏头部那枚按钮用；全屏时先退出全屏再收起。</summary>
        public RelayCommand CollapseRightPaneCommand { get; }

        public RelayCommand OpenSettingsCommand { get; }

        public RelayCommand CloseSettingsCommand { get; }

        public RelayCommand NewSessionCommand { get; }

        public RelayCommand ExportSessionCommand { get; }

        public RelayCommand ExitCommand { get; }

        public AppSettings SettingsModel
        {
            get { return _settings; }
        }

        public bool IsMaximized
        {
            get { return _isMaximized; }
            set { SetProperty(ref _isMaximized, value); }
        }

        public bool HasPendingApproval
        {
            get { return _hasPendingApproval; }
            set
            {
                if (SetProperty(ref _hasPendingApproval, value) && value)
                {
                    // 审批 / 提问弹窗覆盖在输入卡上，而全屏时中栏整列收起：
                    // 新弹窗一出现就退回普通三栏，别让用户面对一个看不见的阻塞提示。
                    IsRightPaneFullScreen = false;
                }
            }
        }

        public bool IsExiting
        {
            get { return _isExiting; }
            private set { SetProperty(ref _isExiting, value); }
        }

        public CloseWindowAction CloseAction
        {
            get
            {
                AgentSettings agent = _services != null ? _services.Settings.Agent : _settings.Agent;
                return agent == null ? CloseWindowAction.Ask : agent.CloseAction;
            }
        }

        /// <summary>
        /// 记住关闭选择并立即落盘。服务未装配（离屏快照）时只更新内存模型，
        /// 不写 config.json；设置页打开时同步刷新下拉选中项。
        /// </summary>
        public void RememberCloseAction(CloseWindowAction action)
        {
            if (action == CloseWindowAction.Ask)
            {
                return;
            }

            if (_services != null)
            {
                _services.Settings.Agent.CloseAction = action;
                try
                {
                    _services.SaveSettings();
                }
                catch (Exception exception)
                {
                    if (_services.Logger != null)
                    {
                        _services.Logger.Warn(
                            "app.closeAction",
                            "保存关闭行为失败：" + exception.Message);
                    }
                }
            }
            else
            {
                _settings.Agent.CloseAction = action;
            }

            if (Settings != null)
            {
                Settings.NotifyCloseActionChanged();
            }
        }

        public bool IsRightPaneCollapsed
        {
            get { return _isRightPaneCollapsed; }
            set
            {
                if (SetProperty(ref _isRightPaneCollapsed, value))
                {
                    // 收起右栏就回到普通三栏：全屏态不能跨过收起保留下来，
                    // 否则下次展开会直接占满中右两块、看不到中栏。
                    if (value && _isRightPaneFullScreen)
                    {
                        _isRightPaneFullScreen = false;
                    }

                    // 展开右栏时没有任何标签就先打开开始页；已有标签（含重启恢复的文件页）保持原选中。
                    if (!value && Canvas != null)
                    {
                        Canvas.OpenStartIfEmpty();
                    }

                    ApplyLayout(_layoutWidth);
                    RaiseRightPaneModeChanged();
                    RaiseStateChanged();
                }
            }
        }

        /// <summary>
        /// 右栏全屏：中栏整列收起，右栏占满中右两块位置；右栏头部按钮在同一位置显示退出全屏。
        /// 只在右栏展开时成立，收起右栏会把它复位。
        /// </summary>
        public bool IsRightPaneFullScreen
        {
            get { return _isRightPaneFullScreen; }
            set
            {
                bool next = value && !_isRightPaneCollapsed;
                if (SetProperty(ref _isRightPaneFullScreen, next))
                {
                    RaiseRightPaneModeChanged();
                    RaiseStateChanged();
                }
            }
        }

        public string ToggleRightPaneToolTip
        {
            get
            {
                return _isRightPaneCollapsed
                    ? Strings.ToggleRightPaneExpand
                    : Strings.ToggleRightPaneCollapse;
            }
        }

        /// <summary>全屏按钮的提示：全屏时变成“退出全屏”。</summary>
        public string ToggleRightPaneFullScreenToolTip
        {
            get
            {
                return _isRightPaneFullScreen
                    ? Strings.ToggleRightPaneExitFullScreen
                    : Strings.ToggleRightPaneFullScreen;
            }
        }

        /// <summary>
        /// 中栏收起时右栏要吃掉中、右两块位置：中栏整列归零、右栏改成星号列。
        /// 这些值直接喂给 ShellView 的三个 ColumnDefinition。
        /// </summary>
        public GridLength MiddleColumnWidth
        {
            get
            {
                return _isRightPaneFullScreen
                    ? new GridLength(0)
                    : new GridLength(1, GridUnitType.Star);
            }
        }

        /// <summary>中 / 右之间的分隔条列；全屏时归零，把宽度让给右栏。</summary>
        public GridLength SplitterColumnWidth
        {
            get
            {
                return _isRightPaneFullScreen
                    ? new GridLength(0)
                    : new GridLength(_layoutPolicy.SplitterWidth);
            }
        }

        public GridLength RightColumnWidth
        {
            get
            {
                return _isRightPaneFullScreen
                    ? new GridLength(1, GridUnitType.Star)
                    : GridLength.Auto;
            }
        }

        /// <summary>中栏头部的折叠按钮只在右栏收起时出现：展开后的关闭入口在右栏头部。</summary>
        public bool IsRightPaneToggleVisible
        {
            get { return _isRightPaneCollapsed; }
        }

        /// <summary>中 / 右之间的分隔条：右栏收起或全屏时都不该出现。</summary>
        public bool IsRightSplitterVisible
        {
            get { return !_isRightPaneCollapsed && !_isRightPaneFullScreen; }
        }

        /// <summary>左栏固定宽度，不提供拖动；中栏宽度由窗口宽度与右栏宽度的差额决定。</summary>
        public double LeftPaneWidth
        {
            get { return _layout.Left; }
        }

        public double MiddlePaneWidth
        {
            get { return _layout.Middle; }
        }

        /// <summary>右栏展开时的目标宽度；折叠时为 0 由 CollapsiblePane 动画控制。</summary>
        public double RightExpandedWidth
        {
            get { return _rightExpandedWidth; }
            set
            {
                if (Math.Abs(value - _rightExpandedWidth) < 0.1)
                {
                    return;
                }

                SetRightPreferred(value);
            }
        }

        public double RightPaneWidth
        {
            get { return _layout.Right; }
            set
            {
                if (Math.Abs(value - RightExpandedWidth) < 0.1)
                {
                    return;
                }

                SetRightPreferred(value);
            }
        }

        public double RightPaneMax { get; private set; }

        public double PreferredWindowWidth
        {
            get { return _windowWidth; }
        }

        public double PreferredWindowHeight
        {
            get { return _windowHeight; }
        }

        /// <summary>三栏内容设计决定的最小窗口宽度。</summary>
        public double MinimumWindowWidth
        {
            get { return _layoutPolicy.MinimumWindowWidth; }
        }

        /// <summary>三栏内容设计决定的最小窗口高度。</summary>
        public double MinimumWindowHeight
        {
            get { return _layoutPolicy.MinimumWindowHeight; }
        }

        /// <summary>
        /// 上次退出时是否已记录窗口尺寸。首次启动按默认尺寸收敛；
        /// 之后启动恢复记住的尺寸，并始终居中到主屏幕工作区。
        /// </summary>
        public bool HasSavedWindowPlacement
        {
            get { return _settings.Ui.WindowPlacementSaved; }
        }

        public string LastSaveError
        {
            get { return _lastSaveError; }
        }

        public void ApplyLayout(double contentWidth)
        {
            if (contentWidth <= 0)
            {
                return;
            }

            // 这是 Shell 客户区宽度；启动或引导切换时它可能与窗口实际宽度短暂不一致，
            // 不能写回 _windowWidth，否则持久化的窗口尺寸会被错误改写。
            _layoutWidth = contentWidth;

            PaneLayout expanded = _layoutPolicy.Compute(contentWidth, false);
            PaneLayout actual = _layoutPolicy.Compute(contentWidth, _isRightPaneCollapsed);
            _layout = actual;
            _rightExpandedWidth = expanded.Right;
            RightPaneMax = _layoutPolicy.GetRightMaximum(contentWidth);

            OnPropertyChanged(nameof(LeftPaneWidth));
            OnPropertyChanged(nameof(MiddlePaneWidth));
            OnPropertyChanged(nameof(RightPaneWidth));
            OnPropertyChanged(nameof(RightExpandedWidth));
            OnPropertyChanged(nameof(RightPaneMax));
        }

        public void UpdateWindowBounds(double width, double height, bool maximized)
        {
            _isMaximized = maximized;

            // 最大化时 ActualWidth/Height 是屏幕尺寸，不能覆盖上次的正常窗口尺寸。
            if (!maximized)
            {
                bool changed = false;
                if (width > 0 && Math.Abs(width - _windowWidth) > 0.1)
                {
                    _windowWidth = width;
                    changed = true;
                }

                if (height > 0 && Math.Abs(height - _windowHeight) > 0.1)
                {
                    _windowHeight = height;
                    changed = true;
                }

                if (width > 0 || height > 0)
                {
                    _settings.Ui.WindowPlacementSaved = true;
                }

                if (changed)
                {
                    OnPropertyChanged(nameof(PreferredWindowWidth));
                    OnPropertyChanged(nameof(PreferredWindowHeight));
                }
            }

            RaiseStateChanged();
        }

        /// <summary>只同步最大化状态，不触碰记忆中的正常窗口尺寸。</summary>
        public void SetWindowMaximized(bool maximized)
        {
            if (_isMaximized == maximized)
            {
                return;
            }

            _isMaximized = maximized;
            RaiseStateChanged();
        }

        /// <summary>把当前界面状态写入 config.json 与 workspaces.json。异常不外抛。</summary>
        public bool TrySaveState()
        {
            try
            {
                SaveStateCore();
                _lastSaveError = null;
                OnPropertyChanged(nameof(LastSaveError));
                return true;
            }
            catch (Exception ex)
            {
                _lastSaveError = ex.Message;
                OnPropertyChanged(nameof(LastSaveError));
                return false;
            }
        }

        public void ShowSettings()
        {            if (Settings == null)
            {
                Overlay.Show(Strings.SettingsPendingTitle, Strings.SettingsPendingBody);
                return;
            }

            Overlay.Close();
            Settings.Open();
        }

        public void CloseSettings()
        {
            if (Settings != null)
            {
                Settings.IsOpen = false;
            }
        }

        public void ShowMarketplacePlaceholder()
        {
            ToggleMarket();
        }

        /// <summary>
        /// 左栏「能力市场」入口：打开 / 收起页面态；与定时任务页互斥。
        /// 能力市场是全局页面，打开时先把左栏的工作区选中清掉，页面不再跟着当前工作区走。
        /// </summary>
        public void ToggleMarket()
        {
            if (Market == null)
            {
                Overlay.Show("能力市场不可用", "当前进程没有装载技能服务，无法打开能力市场。");
                return;
            }

            if (Market.IsOpen)
            {
                Market.Close();
                return;
            }

            if (Schedules != null && Schedules.IsOpen)
            {
                Schedules.Close();
            }

            CloseSettings();
            Overlay.Close();

            // 先清工作区选中再 Open：清理会触发一次会话选中变化，此时页面还没打开，
            // 不会反过来把刚打开的页面关掉。
            Left.ClearActiveWorkspace();
            Market.Open();
        }

        /// <summary>左栏「定时任务」入口：打开 / 收起页面态，不另外开窗口。</summary>
        public void ToggleSchedules()
        {
            if (Schedules == null)
            {
                Overlay.Show("定时任务不可用", "当前进程没有装载定时任务服务，无法打开定时任务页面。");
                return;
            }

            if (Schedules.IsOpen)
            {
                Schedules.Close();
                return;
            }

            if (Market != null && Market.IsOpen)
            {
                Market.Close();
            }

            CloseSettings();
            Overlay.Close();
            Left.ClearActiveWorkspace();
            Schedules.Open();
        }

        /// <summary>
        /// 知识库的隐式工作区：路径取知识根（不可用时退回数据目录下的 knowledge），
        /// 不写 workspaces.json；会话与文件树都按普通工作区的方式落在该目录下。
        /// </summary>
        private static Workspace CreateKnowledgeWorkspace(AppServices services)
        {
            if (services == null || services.Paths == null)
            {
                return null;
            }

            string root = null;
            try
            {
                var info = services.Knowledge == null ? null : services.Knowledge.GetInfo();
                root = info == null ? null : info.Root;
            }
            catch (Exception)
            {
                root = null;
            }

            if (string.IsNullOrWhiteSpace(root))
            {
                root = Path.Combine(services.Paths.DataDirectory, "knowledge");
            }

            return Workspace.Create("knowledge", Strings.PersonalKnowledge, root, int.MinValue);
        }

        /// <summary>
        /// 左栏「个人知识」入口：展开知识库上下文（会话 / wiki 文件树），
        /// 中右栏继续用同一套问答与文档面板；再次点击收起。
        /// </summary>
        public void ToggleKnowledge()
        {
            if (_services == null || !_services.Settings.Agent.Knowledge.Enabled)
            {
                Overlay.Show("个人知识已关闭", "在 设置 → 通用 → 个人知识 里启用后再打开。");
                return;
            }

            if (Left.Knowledge == null)
            {
                Overlay.Show("个人知识不可用", "当前进程没有可用的知识库路径。");
                return;
            }

            if (Left.IsKnowledgeActive)
            {
                Left.CollapseKnowledge();
                return;
            }

            if (Schedules != null && Schedules.IsOpen)
            {
                Schedules.Close();
            }

            if (Market != null && Market.IsOpen)
            {
                Market.Close();
            }

            CloseSettings();
            Overlay.Close();

            // 取消普通工作区的选中：知识库作为独立上下文接管中右栏。
            WorkspacePolicy.ExpandOnly(Left.Workspaces.Select(w => w.Model), null);
            foreach (WorkspaceItemViewModel item in Left.Workspaces)
            {
                item.RefreshExpansion();
            }

            // 首次展开时补齐内置模板与 wiki 索引页：知识库没有整页后，这里是唯一会碰
            // 模板库的入口（同名模板已存在就不覆盖，用户改过的内容归用户）。
            SeedKnowledgeTemplates();

            Left.ActivateKnowledge();
            RefreshKnowledgeAttention();
        }

        /// <summary>
        /// 释放内置模板到 <c>template\</c> 并顺带对齐 <c>wiki/index.md</c>。
        /// 失败只记日志式吞掉：模板与索引都是锦上添花，不该挡住左栏展开。
        /// </summary>
        private void SeedKnowledgeTemplates()
        {
            if (_services == null || _services.Knowledge == null)
            {
                return;
            }

            try
            {
                _services.Knowledge.EnsureTemplates();
            }
            catch (Exception)
            {
                // 知识根不可写（只读盘 / 无权限）时保持安静，文件树照常展开。
            }
        }

        /// <summary>兼容离屏快照工具的旧入口：没有真实服务时退化为文本浮层。</summary>
        public void ShowSettingsPlaceholder()
        {
            ShowSettings();
        }

        public void RequestNewSession()
        {
            if (Conversation == null)
            {
                return;
            }

            FireAndForget(CreateNewSessionAsync());
        }

        /// <summary>新建后确保左栏选中新会话；右栏已经切过去，左栏不能还停在旧会话上。</summary>
        private async System.Threading.Tasks.Task CreateNewSessionAsync()
        {
            if (Conversation == null)
            {
                return;
            }

            await Conversation.NewSessionAsync();
            if (Conversation == null || !Conversation.HasSession)
            {
                return;
            }

            Left.SelectSession(Conversation.SessionId);
        }

        public void RequestExit()
        {
            if (IsExiting)
            {
                return;
            }

            IsExiting = true;
            TrySaveState();
            ExitRequested?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// 进入主界面后由 AppHost 调用：自动更新开启时安排第一次后台检查。
        /// 离屏快照不调用，避免快照触发真实网络请求。
        /// </summary>
        public void StartAutoUpdate()
        {
            if (_updates != null)
            {
                _updates.Start();
            }
        }

        /// <summary>退出或窗口关闭时停止自动更新计时器。</summary>
        public void StopAutoUpdate()
        {
            if (_updates != null)
            {
                _updates.Stop();
            }
        }

        /// <summary>由 AppHost.ShutdownAsync 调用：不再弹关闭确认，直接落盘。</summary>
        public void PrepareExit()
        {
            IsExiting = true;
            TrySaveState();
            SuspendConversation();
            StopAutoUpdate();
        }

        public void NotifyHiddenToTray()
        {
            HiddenToTray?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>托盘图标是否可用；低完整性进程由 AppHost 置为 false。</summary>
        public bool TrayAvailable
        {
            get { return _trayAvailable; }
        }

        public void SetTrayAvailability(bool available)
        {
            _trayAvailable = available;
            OnPropertyChanged(nameof(TrayAvailable));
            ClosePrompt.SetTrayAvailability(available);
        }

        /// <summary>窗口隐藏时断开重量级订阅，只保留左栏由 SessionChanged 更新。</summary>
        public void SuspendConversation()
        {
            if (Conversation != null)
            {
                Conversation.Detach();
            }
        }

        /// <summary>窗口重新显示时按当前选中会话重挂订阅。</summary>
        public void ResumeConversation()
        {
            OnSessionSelectionChanged(this, EventArgs.Empty);
        }

        public void RequestExportSession()
        {
            ConversationCommand("export");
        }

        public void ReloadWorkspacesFromDisk()
        {
            WorkspaceCollection collection = _workspaceStore.Load() ?? new WorkspaceCollection();
            Left.Reload(collection);
            OnSessionSelectionChanged(this, EventArgs.Empty);
        }

        public void Dispose()
        {
            if (_refreshTimer != null)
            {
                _refreshTimer.Stop();
                _refreshTimer.Tick -= OnRefreshTick;
            }

            if (_updates != null)
            {
                _updates.Dispose();
            }

            if (_services != null)
            {
                _services.Runtime.SessionChanged -= OnRuntimeSessionChanged;
                _services.Approvals.Changed -= OnApprovalChanged;
                _services.Questions.Changed -= OnQuestionChanged;
                _services.ComputerUse.ConsentChanged -= OnComputerConsentChanged;
                _services.ComputerUseSettingsChanged -= OnComputerUseSettingsChanged;
                if (Conversation != null)
                {
                    Conversation.PropertyChanged -= OnConversationPropertyChangedForComputerUse;
                }

                _services.Activities.Activity -= OnAgentActivity;
                _services.KnowledgeSettingsChanged -= OnKnowledgeSettingsChanged;
            }

            if (Schedules != null)
            {
                Schedules.PropertyChanged -= OnPagePropertyChanged;
                Schedules.Dispose();
            }

            if (Settings != null)
            {
                Settings.Detach();
            }

            if (ComputerUse != null)
            {
                ComputerUse.Dispose();
            }

            if (Market != null)
            {
                Market.PropertyChanged -= OnPagePropertyChanged;
                Market.Dispose();
            }

            if (Conversation != null)
            {
                Conversation.SessionPinRequested -= OnConversationSessionPinRequested;
                Conversation.SessionArchiveRequested -= OnConversationSessionArchiveRequested;
                Conversation.TurnChangesOpenRequested -= OnConversationTurnChangesOpen;
                Conversation.FileOpenRequested -= OnConversationFileOpenRequested;
                Conversation.Dispose();
            }

            for (int i = 0; i < _toastTimers.Count; i++)
            {
                _toastTimers[i].Stop();
            }

            _toastTimers.Clear();
            Toasts.Clear();

            foreach (NotificationViewModel notification in Notifications)
            {
                notification.MarkResolved();
            }

            Notifications.Clear();
            VisibleNotifications.Clear();
        }

        private void SaveStateCore()
        {
            UiSettings ui = _settings.Ui;
            ui.WindowWidth = _windowWidth;
            ui.WindowHeight = _windowHeight;
            ui.WindowMaximized = _isMaximized;
            ui.LeftPaneWidth = _layoutPolicy.LeftPreferred;
            ui.RightPaneWidth = _layoutPolicy.RightPreferred;
            ui.IsRightPaneCollapsed = _isRightPaneCollapsed;

            WorkspaceItemViewModel active = Left.ActiveWorkspace;
            bool knowledgeActive = Left.IsKnowledgeActive;
            ui.ActiveWorkspaceId = active == null || knowledgeActive ? null : active.Id;
            ui.ActiveSessionId = active == null || knowledgeActive ? null : active.Model.SelectedSessionId;
            ui.ActiveFilePath = active == null || knowledgeActive ? null : active.Model.SelectedFilePath;

            Canvas.Save(ui);

            _settingsStore.Save(_settings);
            _workspaceStore.Save(Left.GetCollection());
        }

        private void OnFileOpenRequested(object sender, FileOpenRequestedEventArgs e)
        {
            Canvas.OpenFile(e.FilePath, e.DisplayName);
        }

        private void OnLeftSessionRenamed(object sender, SessionRenamedEventArgs e)
        {
            if (Conversation != null)
            {
                Conversation.ApplySessionTitle(e.SessionId, e.Title);
            }
        }

        private void OnLeftSessionDeleteRequested(object sender, SessionActionRequestedEventArgs e)
        {
            FireAndForget(DeleteSessionAsync(e));
        }

        private void OnLeftSessionExportRequested(object sender, SessionActionRequestedEventArgs e)
        {
            FireAndForget(ExportSessionAsync(e));
        }

        /// <summary>
        /// 左栏 / 右栏会话菜单共用：先让用户挑一个文件夹，再把这一条会话导出成那份目录里的
        /// 单个 Markdown 文件（不再写 JSON 与附件目录），完成后在资源管理器里选中它。
        /// </summary>
        private async System.Threading.Tasks.Task ExportSessionAsync(SessionActionRequestedEventArgs e)
        {
            if (_services == null || e == null || e.Workspace == null)
            {
                return;
            }

            string workspacePath = e.Workspace.Model.Path;
            string target = _folderPicker.PickFolder("选择导出文件夹", workspacePath);
            if (string.IsNullOrWhiteSpace(target))
            {
                return;
            }

            try
            {
                ConversationTranscript transcript = await _services
                    .GetStore(e.Workspace.Model)
                    .LoadAsync(e.SessionId, System.Threading.CancellationToken.None);

                if (transcript == null)
                {
                    Overlay.Show("导出失败", "会话内容为空，无法导出。");
                    return;
                }

                string file = _services.Exporter.ExportSessionMarkdown(transcript, workspacePath, target);
                Process.Start("explorer.exe", "/select,\"" + file + "\"");
            }
            catch (Exception exception)
            {
                Overlay.Show("导出失败", exception.Message);
            }
        }

        private void OnLeftClearSessionsRequested(object sender, WorkspaceActionRequestedEventArgs e)
        {
            FireAndForget(ClearWorkspaceSessionsAsync(e.Workspace));
        }

        private void OnLeftFileRenamed(object sender, FileRenamedEventArgs e)
        {
            Canvas.HandleFileRenamed(e.OldPath, e.NewPath);
        }

        private void OnLeftFileDeleted(object sender, FileDeletedEventArgs e)
        {
            Canvas.HandleFileDeleted(e.FilePath);
        }

        /// <summary>左栏删除会话：先关停运行中的会话，再删 JSONL 与索引项。</summary>
        private async System.Threading.Tasks.Task DeleteSessionAsync(SessionActionRequestedEventArgs e)
        {
            if (_services == null || e == null || e.Workspace == null)
            {
                return;
            }

            string title = string.IsNullOrWhiteSpace(e.Title) ? Strings.NewSession : e.Title;
            if (!_dialogs.Confirm(
                Strings.DeleteSession,
                "删除“" + title + "”后，本会话的 JSONL 记录会从工作区移除，无法恢复。",
                Strings.Delete,
                Strings.Cancel))
            {
                return;
            }

            try
            {
                // 子智能体树先停稳再删：删除会连整棵子树一起删（docs/01 §16），
                // 运行中的子级必须先取消，否则它们的收尾会写到已经被删掉的文件上。
                await _services.Subagents.DrainAsync(
                    e.SessionId,
                    System.Threading.CancellationToken.None);

                await _services.Runtime.CloseAsync(e.SessionId, System.Threading.CancellationToken.None);

                if (Conversation != null
                    && string.Equals(Conversation.SessionId, e.SessionId, StringComparison.Ordinal))
                {
                    Conversation.Detach();
                }

                await _services.GetStore(e.Workspace.Model).DeleteAsync(
                    e.SessionId,
                    System.Threading.CancellationToken.None);

                // 文件已经删掉：把子级会话从运行时摘掉，别留下指向不存在文件的实例。
                await _services.Subagents.CloseSubtreeAsync(
                    e.SessionId,
                    System.Threading.CancellationToken.None);

                Left.RefreshSessions();
                OnSessionSelectionChanged(this, EventArgs.Empty);
            }
            catch (Exception exception)
            {
                Overlay.Show("删除失败", exception.Message);
            }
        }

        /// <summary>清空工作区会话：先关停该工作区所有会话，再删除记录文件。</summary>
        private async System.Threading.Tasks.Task ClearWorkspaceSessionsAsync(
            WorkspaceItemViewModel workspace)
        {
            if (_services == null || workspace == null)
            {
                return;
            }

            if (!_dialogs.Confirm(
                Strings.ClearWorkspaceSessions,
                "将清除“" + workspace.Name + "”下的全部会话记录，无法恢复；工作区文件不受影响。",
                Strings.ClearWorkspaceSessions,
                Strings.Cancel))
            {
                return;
            }

            try
            {
                var sessions = _services.SessionCatalog.GetSessions(workspace.Model);
                foreach (SessionSummary session in sessions)
                {
                    await _services.Runtime.CloseAsync(
                        session.Id,
                        System.Threading.CancellationToken.None);
                }

                if (Conversation != null && workspace.Model != null
                    && ReferenceEquals(Conversation.Workspace, workspace.Model))
                {
                    Conversation.Detach();
                }

                await _services.SessionCatalog.ClearAsync(
                    workspace.Model,
                    System.Threading.CancellationToken.None);

                workspace.RefreshSessions();
                Left.RefreshSessions();
                OnSessionSelectionChanged(this, EventArgs.Empty);
            }
            catch (Exception exception)
            {
                Overlay.Show("清除失败", exception.Message);
            }
        }

        private void OnLeftWorkspaceDeleteRequested(object sender, WorkspaceActionRequestedEventArgs e)
        {
            if (e == null)
            {
                return;
            }

            FireAndForget(DeleteWorkspaceAsync(e.Workspace));
        }

        /// <summary>
        /// 删除工作区：先关停该工作区里运行中的会话，再把整个工作区文件夹移到回收站，
        /// 移动成功后才从左栏列表里收掉。失败时保留工作区并在浮层里说明原因——
        /// 文件夹还在，列表却没了，会让用户以为文件被删了。
        /// </summary>
        private async System.Threading.Tasks.Task DeleteWorkspaceAsync(WorkspaceItemViewModel workspace)
        {
            if (workspace == null)
            {
                return;
            }

            try
            {
                if (_services != null)
                {
                    var sessions = _services.SessionCatalog.GetSessions(workspace.Model);
                    foreach (SessionSummary session in sessions)
                    {
                        await _services.Runtime.CloseAsync(
                            session.Id,
                            System.Threading.CancellationToken.None);
                    }
                }

                if (Conversation != null && workspace.Model != null
                    && ReferenceEquals(Conversation.Workspace, workspace.Model))
                {
                    Conversation.Detach();
                }

                try
                {
                    _fileEditor.DeleteDirectory(workspace.Path);
                }
                catch (DirectoryNotFoundException)
                {
                    // 文件夹已经不在磁盘上（用户先在资源管理器里删掉了）：没有东西可搬，
                    // 照样把列表里那条记录收掉。
                }

                Left.CompleteWorkspaceRemoval(workspace);
            }
            catch (Exception exception)
            {
                Overlay.Show("删除工作区失败", exception.Message);
            }
        }

        private void OnCanvasFileOpened(object sender, FileOpenedEventArgs e)
        {
            Left.MarkFileOpened(e.FilePath);
        }

        private void OnCanvasFileClosed(object sender, FileOpenedEventArgs e)
        {
            Left.UnmarkFileOpened(e.FilePath);
        }

        private void OnChildStateChanged(object sender, EventArgs e)
        {
            SyncConversationSessionState();
            RaiseStateChanged();
        }

        private void OnPagePropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e != null && string.Equals(e.PropertyName, "IsOpen", StringComparison.Ordinal))
            {
                OnPropertyChanged(nameof(IsPageOpen));
                SyncPageStates();
            }
        }

        private void SyncPageStates()
        {
            Left.SetPageStates(
                Schedules != null && Schedules.IsOpen,
                Market != null && Market.IsOpen);
        }

        /// <summary>
        /// 左栏入口的琥珀点：体检还有未处理的错误 / 警告时点亮。知识库不再有整页，
        /// 所以这里直接读一次统计（页面缓存 + 一份 lint 摘要），由启动、开关切换、
        /// 每轮结束与展开知识库上下文这几种时机触发，不做定时轮询。
        /// </summary>
        private void RefreshKnowledgeAttention()
        {
            if (_services == null || _services.Knowledge == null)
            {
                Left.SetKnowledgeAttention(false);
                return;
            }

            AgentSettings agent = _services.Settings == null ? null : _services.Settings.Agent;
            if (agent == null || agent.Knowledge == null || !agent.Knowledge.Enabled)
            {
                Left.SetKnowledgeAttention(false);
                return;
            }

            try
            {
                Left.SetKnowledgeAttention(_services.Knowledge.GetStats().HasUnresolvedLint);
            }
            catch (Exception)
            {
                // 读不到统计时宁可不提醒，也不要一直亮着一个点。
                Left.SetKnowledgeAttention(false);
            }
        }

        private void OnConversationSessionPinRequested(object sender, EventArgs e)
        {
            ToggleActiveSessionFlag(false);
        }

        private void OnConversationSessionArchiveRequested(object sender, EventArgs e)
        {
            ToggleActiveSessionFlag(true);
        }

        /// <summary>
        /// 改动卡片点行：展开右栏并打开「版本」页，定位到该轮 after 快照的目标文件。
        /// 右栏默认收起，所以这里先把折叠打开再切页。
        /// </summary>
        private void OnConversationTurnChangesOpen(object sender, TurnChangesOpenRequestedEventArgs e)
        {
            if (e == null || string.IsNullOrEmpty(e.SnapshotId) || Left.ActiveWorkspace == null)
            {
                return;
            }

            if (IsRightPaneCollapsed)
            {
                IsRightPaneCollapsed = false;
            }

            Canvas.OpenVersions();
            VersionsDocumentViewModel versions = Canvas.FindVersionsDocument();
            if (versions != null)
            {
                if (e.HasAfterSnapshot)
                {
                    _ = versions.OpenFileDiffAsync(e.SnapshotId, e.RelativePath);
                }
                else
                {
                    // 老卡片没有轮末快照：退到当前 HEAD 的版本详情里定位这个文件。
                    _ = versions.OpenLatestFileDiffAsync(e.RelativePath);
                }
            }
        }

        /// <summary>
        /// 回答里的文件索引 / 图片行点了以后在右栏打开：右栏默认收起，先把折叠打开再开标签。
        /// </summary>
        private void OnConversationFileOpenRequested(object sender, FileOpenRequestedEventArgs e)
        {
            if (e == null || string.IsNullOrEmpty(e.FilePath))
            {
                return;
            }

            if (IsRightPaneCollapsed)
            {
                IsRightPaneCollapsed = false;
            }

            Canvas.OpenFile(e.FilePath, e.DisplayName);
        }

        /// <summary>右侧“更多”菜单与左栏会话菜单共用同一组动作；这里只转发到当前会话行。</summary>
        private void ToggleActiveSessionFlag(bool archive)
        {
            if (Conversation == null || !Conversation.HasSession || Left.ActiveWorkspace == null)
            {
                return;
            }

            SessionRowViewModel row = Left.ActiveWorkspace.SelectedSession;
            if (row == null || row.Session == null
                || !string.Equals(row.Session.Id, Conversation.SessionId, StringComparison.Ordinal))
            {
                return;
            }

            if (archive)
            {
                Left.ActiveWorkspace.ToggleSessionArchive(row);
            }
            else
            {
                Left.ActiveWorkspace.ToggleSessionPin(row);
            }

            SyncConversationSessionState();
        }

        /// <summary>把左栏当前会话行的置顶 / 归档状态同步给右侧菜单文案。</summary>
        private void SyncConversationSessionState()
        {
            if (Conversation == null)
            {
                return;
            }

            SessionRowViewModel row = Left.ActiveWorkspace == null
                ? null
                : Left.ActiveWorkspace.SelectedSession;

            bool matches = row != null
                && row.Session != null
                && string.Equals(row.Session.Id, Conversation.SessionId, StringComparison.Ordinal);

            Conversation.ApplySessionFlags(
                matches && row.IsPinned,
                matches && row.IsArchived);
        }

        private void RaiseStateChanged()
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        private void SetRightPreferred(double value)
        {
            double clamped = Math.Max(0, Math.Min(value, RightPaneMax));
            _layoutPolicy.SetPreferred(clamped);
            ApplyLayout(_layoutWidth);
            RaiseStateChanged();
        }

        private void ToggleRightPane()
        {
            // Ctrl+J 与中栏折叠按钮：右栏收起 / 打开。全屏时按一次先退回普通三栏并收起右栏。
            IsRightPaneCollapsed = !IsRightPaneCollapsed;
        }

        private void ToggleRightPaneFullScreen()
        {
            if (IsRightPaneCollapsed)
            {
                // 全屏按钮只存在于右栏头部，正常路径不会走到这里；保留兜底，别让隐藏状态下的命令空转。
                IsRightPaneCollapsed = false;
                IsRightPaneFullScreen = true;
                return;
            }

            IsRightPaneFullScreen = !IsRightPaneFullScreen;
        }

        private void CollapseRightPane()
        {
            // 全屏时关闭右栏 = 先退出全屏、再收起；收起后中栏自然恢复。
            IsRightPaneCollapsed = true;
        }

        private void RaiseRightPaneModeChanged()
        {
            OnPropertyChanged(nameof(ToggleRightPaneToolTip));
            OnPropertyChanged(nameof(ToggleRightPaneFullScreenToolTip));
            OnPropertyChanged(nameof(IsRightPaneFullScreen));
            OnPropertyChanged(nameof(IsRightPaneToggleVisible));
            OnPropertyChanged(nameof(IsRightSplitterVisible));
            OnPropertyChanged(nameof(MiddleColumnWidth));
            OnPropertyChanged(nameof(SplitterColumnWidth));
            OnPropertyChanged(nameof(RightColumnWidth));
        }

        /// <summary>
        /// 子智能体生命周期事件（后台线程）：左栏要重画父行下面的子树与状态点。
        /// 只刷新会话活动，不整表重读索引——catalog 已经由父会话的刷新覆盖。
        /// </summary>
        private void OnSubagentEventReceived(object sender, MiaoWu.App.Services.SubagentEventArgs args)
        {
            if (args == null || args.Event == null)
            {
                return;
            }

            Action refresh = () =>
            {
                try
                {
                    Left.RefreshSessionActivity();
                    Left.ActiveWorkspace?.RefreshSessions();
                }
                catch (Exception)
                {
                }
            };

            System.Windows.Threading.Dispatcher dispatcher = System.Windows.Application.Current == null
                ? System.Windows.Threading.Dispatcher.CurrentDispatcher
                : System.Windows.Application.Current.Dispatcher;
            if (dispatcher.CheckAccess())
            {
                refresh();
                return;
            }

            dispatcher.BeginInvoke(refresh);
        }

        /// <summary>点左栏子行 / 通知行名字 / 面包屑返回：选中对应会话（子会话按只读渲染）。</summary>
        private void OnSubagentOpenRequested(object sender, SubagentOpenRequestedEventArgs args)
        {
            if (args == null || string.IsNullOrWhiteSpace(args.SessionId))
            {
                return;
            }

            if (!Left.SelectSessionAcrossWorkspaces(args.SessionId))
            {
                Left.SelectSession(args.SessionId);
            }
        }

        private void OnSessionSelectionChanged(object sender, EventArgs e)
        {            if (Conversation == null)
            {
                return;
            }

            // 用户切到另一个会话意味着离开整页（定时任务 / 能力市场）；后台刷新会重建左栏会话行，
            // 即使 id 没变也会触发一次 SelectedSession 变更，不能把它当成用户切走。
            string activeSessionId = Left.ActiveSessionId;
            bool sessionChanged = !string.Equals(
                _lastSessionSelectionId,
                activeSessionId,
                StringComparison.Ordinal);
            _lastSessionSelectionId = activeSessionId;
            if (sessionChanged)
            {
                if (Schedules != null && Schedules.IsOpen)
                {
                    Schedules.Close();
                }

                if (Market != null && Market.IsOpen)
                {
                    Market.Close();
                }

            }

            WorkspaceItemViewModel workspace = Left.ActiveWorkspace;
            Workspace model = workspace == null ? null : workspace.Model;
            string sessionId = Left.ActiveSessionId;
            string workspaceId = model == null ? null : model.Id;
            bool workspaceChanged = !string.Equals(_lastWorkspaceId, workspaceId, StringComparison.Ordinal);
            _lastWorkspaceId = workspaceId;

            // 切到哪个会话，就只显示那个会话的审批 / 提问；离开的会话保留状态点提醒。
            AcknowledgeSessionOutcome(sessionId);
            SyncVisibleNotifications();
            UpdatePendingPromptFlag();
            Left.RefreshSessionActivity();

            if (workspaceChanged && Canvas != null)
            {
                Canvas.OnWorkspaceChanged();
            }

            if (model == null)
            {
                // 没有活动工作区时必须把右栏的工作区也清掉，否则 CanSend 仍为 true。
                Conversation.SetWorkspace(null);
                DiscardPendingNewSession();
                SyncConversationSessionState();
                return;
            }

            Conversation.SetWorkspace(model);

            if (string.IsNullOrEmpty(sessionId))
            {
                DiscardPendingNewSession();
                SyncConversationSessionState();
                return;
            }

            if (!string.Equals(Conversation.SessionId, sessionId, StringComparison.Ordinal))
            {
                FireAndForget(SwitchSessionAsync(model, sessionId));
            }

            SyncConversationSessionState();
        }

        /// <summary>
        /// 切到另一个会话 / 工作区：先丢弃上一个“新建但还没发消息”的空白会话，再打开目标，
        /// 最后刷新左栏把空记录移出列表。
        /// </summary>
        private async System.Threading.Tasks.Task SwitchSessionAsync(Workspace model, string sessionId)
        {
            if (Conversation == null)
            {
                return;
            }

            Workspace discarded = await Conversation.DiscardPendingNewSessionAsync();
            if (Conversation == null)
            {
                return;
            }

            await Conversation.AttachAsync(model, sessionId);
            if (discarded != null)
            {
                Left.RefreshSessions(discarded);
            }
        }

        private void DiscardPendingNewSession()
        {
            if (Conversation == null || !Conversation.HasPendingNewSession)
            {
                return;
            }

            FireAndForget(DiscardPendingNewSessionAsync());
        }

        private async System.Threading.Tasks.Task DiscardPendingNewSessionAsync()
        {
            if (Conversation == null)
            {
                return;
            }

            Workspace discarded = await Conversation.DiscardPendingNewSessionAsync();
            if (discarded != null)
            {
                Left.RefreshSessions(discarded);
            }
        }

        private void OnConversationSessionListChanged(object sender, EventArgs e)
        {
            // 先把左栏模型选中项对齐到右栏会话，再刷新；否则 RefreshSessions 会按旧 id
            // 重新选中旧会话，触发一次假的“切走”，把刚新建的空白会话丢掉。
            if (Conversation != null
                && !string.IsNullOrEmpty(Conversation.SessionId)
                && Left.ActiveWorkspace != null
                && ReferenceEquals(Left.ActiveWorkspace.Model, Conversation.Workspace))
            {
                Left.AlignSelectedSession(Conversation.SessionId);
            }

            Left.RefreshSessions();
            if (Conversation != null && !string.IsNullOrEmpty(Conversation.SessionId))
            {
                Left.SelectSession(Conversation.SessionId);
            }
            else
            {
                OnSessionSelectionChanged(this, EventArgs.Empty);
            }

            SyncConversationSessionState();
        }

        private void OnRuntimeSessionChanged(object sender, AgentSessionSummaryEventArgs args)
        {
            if (args == null)
            {
                return;
            }

            if (!Application.Current.Dispatcher.CheckAccess())
            {
                Application.Current.Dispatcher.BeginInvoke(new Action(() => OnRuntimeSessionChanged(sender, args)));
                return;
            }

            if (args.State == AgentSessionState.Running)
            {
                SetSessionActivity(args.SessionId, SessionActivityKind.Running);
            }
            else if (GetStoredSessionActivity(args.SessionId) == SessionActivityKind.Running)
            {
                _sessionActivity.Remove(args.SessionId);
                Left.RefreshSessionActivity();
            }

            if (args.State == AgentSessionState.Idle)
            {
                NotifyTurnFinished(args);
            }

            if (_refreshTimer != null)
            {
                _refreshTimer.Stop();
                _refreshTimer.Start();
            }
        }

        /// <summary>
        /// 一轮收尾时补系统通知：窗口在后台 / 最小化，或者结束的不是当前会话。
        /// 标题取汇总里最新的会话标题；失败与用户主动停止分开，只有失败才提醒。
        /// </summary>
        private void NotifyTurnFinished(AgentSessionSummaryEventArgs args)
        {
            RunOutcome outcome;
            if (!_runOutcomes.TryGetValue(args.SessionId, out outcome))
            {
                // 打开会话、暂停等也会抬 Idle 汇总；没有旁路记录的 Idle 不是一轮结束。
                return;
            }

            _runOutcomes.Remove(args.SessionId);
            if (args.IsPaused || outcome == RunOutcome.Cancelled)
            {
                return;
            }

            bool failed = outcome == RunOutcome.Failed;
            RaiseSystemNotice(
                failed ? "运行失败" : "回答完成",
                string.IsNullOrWhiteSpace(args.Title)
                    ? (failed ? "会话执行出错，打开查看。" : "会话已完成，打开查看。")
                    : args.Title,
                failed ? SystemNotificationKind.Attention : SystemNotificationKind.Info,
                args.SessionId);
        }

        private void OnRefreshTick(object sender, EventArgs e)
        {
            if (_refreshTimer != null)
            {
                _refreshTimer.Stop();
            }

            Left.RefreshSessions();
            Left.RefreshSessionActivity();
        }

        /// <summary>设置页切换「启用个人知识」后同步左栏入口与提醒点。</summary>
        private void OnKnowledgeSettingsChanged(object sender, EventArgs e)
        {
            if (_services == null)
            {
                return;
            }

            Dispatcher dispatcher = Application.Current == null
                ? Dispatcher.CurrentDispatcher
                : Application.Current.Dispatcher;
            if (!dispatcher.CheckAccess())
            {
                // settings_set 在工具线程里跑；切回 UI 线程再改左栏绑定。
                dispatcher.BeginInvoke(new Action(() => OnKnowledgeSettingsChanged(sender, e)));
                return;
            }

            bool enabled = _services.Settings.Agent.Knowledge.Enabled;
            Left.SetKnowledgeEnabled(enabled);
            if (!enabled)
            {
                Left.CollapseKnowledge();
            }

            RefreshKnowledgeAttention();
        }

        /// <summary>
        /// 旁路观察整轮生命周期：运行中、正常完成、失败或停止。后台会话结束后在左栏留一个状态点，
        /// 切回该会话即视为已读；正在看的会话不显示（没有要提醒的）。
        /// </summary>
        private void OnAgentActivity(AgentEvent evt)
        {
            if (evt == null || string.IsNullOrEmpty(evt.SessionId))
            {
                return;
            }

            // 旁路事件包含每个 token 的 MessageDelta：先筛类型再切 UI 线程，
            // 否则每生成一个 delta 都会往 Dispatcher 排一次空操作。
            if (!(evt is RunStartedEvent)
                && !(evt is RunCompletedEvent)
                && !(evt is RunFailedEvent)
                && !(evt is RunCancelledEvent))
            {
                return;
            }

            if (!Application.Current.Dispatcher.CheckAccess())
            {
                Application.Current.Dispatcher.BeginInvoke(new Action(() => OnAgentActivity(evt)));
                return;
            }

            if (evt is RunStartedEvent)
            {
                _runOutcomes.Remove(evt.SessionId);
                SetSessionActivity(evt.SessionId, SessionActivityKind.Running);
                return;
            }

            // 走到这里说明这一轮已经结束；体检只可能在轮次里被工具跑掉，
            // 顺手对齐左栏琥珀点（读的是页面缓存 + 一份 lint 摘要，很便宜）。
            RefreshKnowledgeAttention();

            if (evt is RunCompletedEvent)
            {
                _runOutcomes[evt.SessionId] = RunOutcome.Completed;
                SetSessionOutcome(evt.SessionId, SessionActivityKind.Completed);
                return;
            }

            if (evt is RunFailedEvent)
            {
                _runOutcomes[evt.SessionId] = RunOutcome.Failed;
                SetSessionOutcome(evt.SessionId, SessionActivityKind.Failed);
                return;
            }

            if (evt is RunCancelledEvent)
            {
                // 用户自己停的一轮不弹系统通知，只在左栏留状态点。
                _runOutcomes[evt.SessionId] = RunOutcome.Cancelled;
                SetSessionOutcome(evt.SessionId, SessionActivityKind.Failed);
            }
        }

        /// <summary>行绑定用：挂起中的审批 / 提问优先于运行与结局。</summary>
        private SessionActivityKind GetSessionActivity(string sessionId)
        {
            if (string.IsNullOrEmpty(sessionId))
            {
                return SessionActivityKind.None;
            }

            if (HasPendingPrompt(sessionId))
            {
                return SessionActivityKind.NeedsAttention;
            }

            return GetStoredSessionActivity(sessionId);
        }

        private SessionActivityKind GetStoredSessionActivity(string sessionId)
        {
            SessionActivityKind kind;
            return sessionId != null && _sessionActivity.TryGetValue(sessionId, out kind)
                ? kind
                : SessionActivityKind.None;
        }

        private void SetSessionActivity(string sessionId, SessionActivityKind kind)
        {
            if (string.IsNullOrEmpty(sessionId) || kind == SessionActivityKind.None)
            {
                return;
            }

            _sessionActivity[sessionId] = kind;
            Left.RefreshSessionActivity();
        }

        /// <summary>一轮结束的结局：当前会话不提醒，后台会话留状态点等切换过去时消掉。</summary>
        private void SetSessionOutcome(string sessionId, SessionActivityKind kind)
        {
            if (string.IsNullOrEmpty(sessionId))
            {
                return;
            }

            if (string.Equals(sessionId, Left.ActiveSessionId, StringComparison.Ordinal))
            {
                _sessionActivity.Remove(sessionId);
            }
            else
            {
                _sessionActivity[sessionId] = kind;
            }

            Left.RefreshSessionActivity();
        }

        /// <summary>激活会话即视为已读：清掉“已完成 / 已失败”，运行中与挂起状态保持。</summary>
        private void AcknowledgeSessionOutcome(string sessionId)
        {
            if (string.IsNullOrEmpty(sessionId))
            {
                return;
            }

            SessionActivityKind kind = GetStoredSessionActivity(sessionId);
            if (kind == SessionActivityKind.Completed || kind == SessionActivityKind.Failed)
            {
                _sessionActivity.Remove(sessionId);
            }
        }

        private bool HasPendingPrompt(string sessionId)
        {
            if (_services == null || string.IsNullOrEmpty(sessionId))
            {
                return false;
            }

            return _services.Approvals.GetPending(sessionId).Count > 0
                || _services.Questions.GetPending(sessionId).Count > 0
                || _services.ComputerUse.HasPendingConsent(sessionId);
        }

        /// <summary>只把当前会话的弹窗放进可见集合；其他会话的留在总表里等切过去。</summary>
        private void SyncVisibleNotifications()
        {
            string activeSessionId = Left.ActiveSessionId;
            if (string.Equals(activeSessionId, _visibleNotificationSessionId, StringComparison.Ordinal))
            {
                return;
            }

            _visibleNotificationSessionId = activeSessionId;
            VisibleNotifications.Clear();
            foreach (NotificationViewModel notification in Notifications)
            {
                if (IsNotificationForSession(notification, activeSessionId))
                {
                    VisibleNotifications.Add(notification);
                }
            }
        }

        private static bool IsNotificationForSession(NotificationViewModel notification, string sessionId)
        {
            return notification != null
                && !string.IsNullOrEmpty(sessionId)
                && string.Equals(notification.SessionId, sessionId, StringComparison.Ordinal);
        }

        /// <summary>会话标题栏的提醒点：只反映当前会话还有没有待处理弹窗。</summary>
        private void UpdatePendingPromptFlag()
        {
            HasPendingApproval = HasPendingPrompt(Left.ActiveSessionId);
        }

        /// <summary>
        /// 电脑操作会话确认卡：服务在第一次操作桌面时挂起请求，这里把它作为独立弹窗
        /// 叠在输入卡上方（不走工具审批票据）。答复后服务继续或让工具返回 cu_no_consent。
        /// </summary>
        private void OnComputerConsentChanged(object sender, ComputerUseConsentEventArgs args)
        {
            if (args == null)
            {
                return;
            }

            if (Application.Current != null && !Application.Current.Dispatcher.CheckAccess())
            {
                Application.Current.Dispatcher.BeginInvoke(
                    new Action(() => OnComputerConsentChanged(sender, args)));
                return;
            }

            if (args.Kind == ComputerUseConsentChangeKind.Requested)
            {
                AddNotification(NotificationViewModel.CreateComputerConsent(
                    args.SessionId,
                    ResolveComputerConsent));
                UpdatePendingPromptFlag();
                RaiseSystemNotice(
                    "允许本会话操作桌面？",
                    "电脑操作需要你确认一次；本次会话后续不再逐次询问。",
                    SystemNotificationKind.Attention,
                    args.SessionId);
                return;
            }

            for (int i = Notifications.Count - 1; i >= 0; i--)
            {
                NotificationViewModel notification = Notifications[i];
                if (notification.IsComputerConsent
                    && string.Equals(notification.SessionId, args.SessionId, StringComparison.Ordinal))
                {
                    RemoveNotification(notification);
                }
            }

            UpdatePendingPromptFlag();
            Left.RefreshSessionActivity();
        }

        private void ResolveComputerConsent(string sessionId, bool allow)
        {
            if (_services == null || _services.ComputerUse == null)
            {
                return;
            }

            _services.ComputerUse.ResolveConsent(sessionId, allow);
        }

        private void OnComputerUseSettingsChanged(object sender, EventArgs args)
        {
            if (Application.Current != null && !Application.Current.Dispatcher.CheckAccess())
            {
                Application.Current.Dispatcher.BeginInvoke(
                    new Action(() => OnComputerUseSettingsChanged(sender, args)));
                return;
            }

            if (ComputerUse != null && !_services.Settings.Agent.ComputerUse.Enabled)
            {
                ComputerUse.Apply(null);
            }

            UpdatePendingPromptFlag();
        }

        private void OnConversationPropertyChangedForComputerUse(object sender, PropertyChangedEventArgs args)
        {
            if (ComputerUse == null || Conversation == null)
            {
                return;
            }

            if (string.Equals(args.PropertyName, nameof(ConversationViewModel.IsRunning), StringComparison.Ordinal))
            {
                ComputerUse.SetRunActive(Conversation.IsRunning);
            }
            else if (string.Equals(args.PropertyName, nameof(ConversationViewModel.SessionId), StringComparison.Ordinal))
            {
                // 胶囊是会话级控制：切会话时只显示本会话的桌面操作状态。
                ComputerUse.SetSession(Conversation.SessionId);
            }
        }

        /// <summary>胶囊 / 托盘 / 全局快捷键三处共用的停止：释放桌面输入，再停当前一轮。</summary>
        public void StopComputerUseFromShell()
        {
            StopComputerUse();
        }

        private void StopComputerUse()
        {
            FireAndForget(StopComputerUseAsync());
        }

        private async Task StopComputerUseAsync()
        {
            string sessionId = Conversation != null && Conversation.HasSession
                ? Conversation.SessionId
                : Left.ActiveSessionId;
            if (_services != null && _services.ComputerUse != null)
            {
                try
                {
                    await _services.ComputerUse.StopAsync(CancellationToken.None).ConfigureAwait(true);
                }
                catch (Exception)
                {
                }

                // 停止同时收回本会话的确认：模型下次再想操作桌面必须重新征得同意。
                _services.ComputerUse.ClearSessionConsent(sessionId);
            }

            if (ComputerUse != null)
            {
                ComputerUse.Apply(null);
            }

            if (Conversation != null && Conversation.IsRunning)
            {
                await Conversation.StopAsync().ConfigureAwait(true);
            }
        }

        /// <summary>用户接管后的「继续」：清暂停并强制模型重新观察。</summary>
        private void ResumeComputerUse()
        {
            FireAndForget(ResumeComputerUseAsync());
        }

        private async Task ResumeComputerUseAsync()
        {
            if (_services == null || _services.ComputerUse == null)
            {
                return;
            }

            string sessionId = Conversation != null && Conversation.HasSession
                ? Conversation.SessionId
                : Left.ActiveSessionId;
            await _services.ComputerUse
                .ResumeAsync(sessionId, CancellationToken.None)
                .ConfigureAwait(true);
        }

        private void OnApprovalChanged(object sender, ToolApprovalEventArgs args)
        {
            if (args == null || args.Ticket == null)
            {
                return;
            }

            if (!Application.Current.Dispatcher.CheckAccess())
            {
                Application.Current.Dispatcher.BeginInvoke(new Action(() => OnApprovalChanged(sender, args)));
                return;
            }

            ToolApprovalRequest request = args.Ticket.Request;
            UpdatePendingPromptFlag();

            if (args.Kind == ToolApprovalChangeKind.Requested)
            {
                AddNotification(new NotificationViewModel(
                    BuildApprovalTitle(request),
                    request.Target + (string.IsNullOrWhiteSpace(request.Summary) ? string.Empty : "\n" + request.Summary),
                    true,
                    ResolveApproval,
                    request.SessionId,
                    request.RequestId,
                    request.CanApproveForSession,
                    request.Diff,
                    request.CanShowDiff,
                    null,
                    false,
                    null,
                    null,
                    null,
                    null,
                    false));

                // 窗口在后台 / 最小化时，审批不会自己跳到眼前，必须由系统通知叫人。
                RaiseSystemNotice(
                    BuildApprovalTitle(request),
                    BuildApprovalBody(request),
                    SystemNotificationKind.Attention,
                    request.SessionId);
                return;
            }

            for (int i = Notifications.Count - 1; i >= 0; i--)
            {
                NotificationViewModel notification = Notifications[i];
                if (notification.IsApproval
                    && string.Equals(notification.RequestId, request.RequestId, StringComparison.Ordinal))
                {
                    RemoveNotification(notification);
                }
            }

            UpdatePendingPromptFlag();
            Left.RefreshSessionActivity();
        }

        /// <summary>
        /// 提问与审批共用覆盖输入卡的弹窗：提问是选择题，也可以自己写一句或跳过；
        /// 弹窗本身承担答复入口，消息流里只留工具结果。
        /// </summary>
        private void OnQuestionChanged(object sender, UserQuestionEventArgs args)
        {
            if (args == null || args.Request == null)
            {
                return;
            }

            if (!Application.Current.Dispatcher.CheckAccess())
            {
                Application.Current.Dispatcher.BeginInvoke(
                    new Action(() => OnQuestionChanged(sender, args)));
                return;
            }

            UserQuestionRequest request = args.Request;
            if (args.Kind == UserQuestionChangeKind.Requested)
            {
                NotificationViewModel notification = NotificationViewModel.CreateQuestion(
                    request,
                    AnswerQuestion,
                    SkipQuestion,
                    AnswerQuestionText);
                AddNotification(notification);
                UpdatePendingPromptFlag();

                // 提问同样只能在这个窗口里回答，后台时补一条系统通知。
                RaiseSystemNotice(
                    notification.Title,
                    request.Question,
                    SystemNotificationKind.Attention,
                    request.SessionId);
                return;
            }

            for (int i = Notifications.Count - 1; i >= 0; i--)
            {
                NotificationViewModel notification = Notifications[i];
                if (notification.IsQuestion
                    && string.Equals(notification.RequestId, request.RequestId, StringComparison.Ordinal))
                {
                    RemoveNotification(notification);
                }
            }

            UpdatePendingPromptFlag();
            Left.RefreshSessionActivity();
        }

        private void AnswerQuestion(string requestId, IReadOnlyList<string> optionIds)
        {
            if (_services == null)
            {
                return;
            }

            _services.Questions.TryAnswer(requestId, optionIds);
        }

        private void SkipQuestion(string requestId)
        {
            if (_services == null)
            {
                return;
            }

            _services.Questions.TryCancel(requestId);
        }

        /// <summary>自由文本回答；服务端会再次校验“是否允许自由文本”。</summary>
        private void AnswerQuestionText(string requestId, string text)
        {
            if (_services == null)
            {
                return;
            }

            _services.Questions.TryAnswerText(requestId, text);
        }

        /// <summary>审批标题带上风险级别：通知是审批的唯一入口，风险要和动作放在一起。</summary>
        private static string BuildApprovalTitle(ToolApprovalRequest request)
        {
            string risk = request.Risk == ToolRisk.High
                ? "高风险"
                : (request.Risk == ToolRisk.Medium ? "中风险" : null);
            return string.IsNullOrEmpty(risk)
                ? "需要审批 · " + request.Title
                : "需要审批 · " + request.Title + " · " + risk;
        }

        /// <summary>系统通知正文：目标与影响摘要压成一行，长度由托盘层按 Shell 上限截断。</summary>
        private static string BuildApprovalBody(ToolApprovalRequest request)
        {
            string target = CollapseToSingleLine(request.Target);
            string summary = CollapseToSingleLine(request.Summary);
            if (string.IsNullOrEmpty(summary))
            {
                return target;
            }

            return string.IsNullOrEmpty(target) ? summary : target + " · " + summary;
        }

        private static string CollapseToSingleLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return string.Empty;
            }

            return text
                .Replace("\r\n", " ")
                .Replace('\r', ' ')
                .Replace('\n', ' ')
                .Trim();
        }

        /// <summary>
        /// 发一条系统通知，但只发用户此刻看不到的那一份：窗口在前台、提醒的又正是
        /// 摆在他眼前的当前会话时，弹窗 / 回答已经在屏幕上，再弹气泡只会重复打扰。
        /// 低完整性进程没有托盘图标，这里静默跳过。
        /// </summary>
        private void RaiseSystemNotice(
            string title,
            string text,
            SystemNotificationKind kind,
            string sessionId)
        {
            if (_systemNotifications == null || !_systemNotifications.IsAvailable)
            {
                return;
            }

            if (!SystemNotificationPolicy.ShouldRaiseSystemNotice(
                _systemNotifications.IsWindowInForeground,
                IsActiveSessionOnScreen(sessionId)))
            {
                return;
            }

            _systemNotifications.Notify(title, text, kind, () => RaiseNotificationActivated(sessionId));
        }

        private bool IsActiveSession(string sessionId)
        {
            return !string.IsNullOrEmpty(sessionId)
                && string.Equals(sessionId, Left.ActiveSessionId, StringComparison.Ordinal);
        }

        /// <summary>
        /// 会话是否真的摆在用户眼前：是当前会话，而且没有被设置浮层或确认卡片挡住。
        /// 设置页是盖住整个内容面板的浮层，这时审批弹窗虽然已经挂上，用户却看不见。
        /// </summary>
        private bool IsActiveSessionOnScreen(string sessionId)
        {
            if (!IsActiveSession(sessionId))
            {
                return false;
            }

            return (Settings == null || !Settings.IsOpen)
                && (Overlay == null || !Overlay.IsOpen)
                && (ClosePrompt == null || !ClosePrompt.IsOpen)
                && (ConfirmPrompt == null || !ConfirmPrompt.IsOpen);
        }

        /// <summary>气泡的点击动作来自 WinForms 的消息循环，先切回 UI 线程再动窗口与绑定。</summary>
        private void RaiseNotificationActivated(string sessionId)
        {
            Dispatcher dispatcher = Application.Current == null
                ? Dispatcher.CurrentDispatcher
                : Application.Current.Dispatcher;
            if (!dispatcher.CheckAccess())
            {
                dispatcher.BeginInvoke(new Action(() => RaiseNotificationActivated(sessionId)));
                return;
            }

            EventHandler<string> handler = NotificationActivated;
            if (handler != null)
            {
                handler(this, sessionId);
            }
        }

        /// <summary>
        /// 点系统通知后切到对应会话：先收起设置浮层与整页，再在左栏选中它（跨工作区也能跳）。
        /// </summary>
        public void ActivateSession(string sessionId)
        {
            if (string.IsNullOrEmpty(sessionId))
            {
                return;
            }

            CloseSettings();
            if (Schedules != null && Schedules.IsOpen)
            {
                Schedules.Close();
            }

            if (Market != null && Market.IsOpen)
            {
                Market.Close();
            }

            Left.SelectSessionAcrossWorkspaces(sessionId);
        }

        /// <summary>
        /// 在窗口右下角弹一条轻提示，5 秒后自动消失。导入失败这类一次性操作结果走这里，
        /// 不再弹需要点「知道了」的对话框；审批 / 提问仍走 <see cref="Notifications"/>。
        /// </summary>
        public void ShowToast(string title, string message)
        {
            if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(message))
            {
                return;
            }

            Application app = Application.Current;
            if (app != null && !app.Dispatcher.CheckAccess())
            {
                app.Dispatcher.BeginInvoke(new Action(() => ShowToast(title, message)));
                return;
            }

            // 右下角最多同时保留 3 条；新的挤掉最旧的，旧计时器到点后只是空删一次。
            while (Toasts.Count >= 3)
            {
                Toasts.RemoveAt(0);
            }

            var toast = new ToastViewModel(title, message);
            Toasts.Add(toast);

            var timer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromSeconds(5)
            };
            timer.Tick += (sender, args) =>
            {
                timer.Stop();
                Toasts.Remove(toast);
                _toastTimers.Remove(timer);
            };
            _toastTimers.Add(timer);
            timer.Start();
        }

        private void AddNotification(NotificationViewModel notification)
        {
            if (notification == null)
            {
                return;
            }

            // 审批与提问都必须显式处理，不能因为栈满被挤掉；多了就整栈滚动。
            Notifications.Add(notification);
            if (IsNotificationForSession(notification, Left.ActiveSessionId))
            {
                VisibleNotifications.Add(notification);
            }

            UpdatePendingPromptFlag();
            Left.RefreshSessionActivity();
        }

        private void RemoveNotification(NotificationViewModel notification)
        {
            if (notification == null)
            {
                return;
            }

            notification.MarkResolved();
            Notifications.Remove(notification);
            VisibleNotifications.Remove(notification);
            UpdatePendingPromptFlag();
            Left.RefreshSessionActivity();
        }

        private void ResolveApproval(string requestId, ToolApprovalOutcome outcome)
        {
            if (_services == null)
            {
                return;
            }

            _services.Approvals.TryResolve(
                requestId,
                outcome,
                outcome == ToolApprovalOutcome.Deny ? "用户拒绝。" : null);
            UpdatePendingPromptFlag();
            Left.RefreshSessionActivity();
        }

        private void ConversationCommand(string command)
        {
            if (Conversation == null)
            {
                return;
            }

            if (string.Equals(command, "export", StringComparison.OrdinalIgnoreCase))
            {
                FireAndForget(Conversation.ExportAsync());
            }
        }

        private void OnOnboardingCompleted(object sender, EventArgs e)
        {
            _isOnboarding = false;
            OnPropertyChanged(nameof(IsOnboarding));
            ReloadWorkspacesFromDisk();
            ApplyLayout(_layoutWidth);

            // 引导刚写入供应商与密钥：立刻按 /models 补齐该供应商的完整模型列表。
            if (_services != null)
            {
                _services.RefreshProviderModelsInBackground();
            }
        }

        private void OnOnboardingCloseRequested(object sender, EventArgs e)
        {
            RequestExit();
        }

        private void FireAndForget(System.Threading.Tasks.Task task)
        {
            MiaoWu.App.Mvvm.FireAndForgetHelper.Run(
                task,
                Application.Current == null ? null : Application.Current.Dispatcher,
                exception => Overlay.Show("操作失败", exception.Message));
        }

        private static WorkspaceCollection LoadWorkspaces(IWorkspaceStore store)
        {
            WorkspaceCollection collection = store.Load() ?? new WorkspaceCollection();
            if (collection.Workspaces == null)
            {
                collection.Workspaces = new List<Workspace>();
            }

            // 不再自动把当前目录/环境变量塞成默认工作区：首个工作区由首次向导或用户手动添加。
            return collection;
        }
    }
}
