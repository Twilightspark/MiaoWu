using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using MiaoWu.App.Mvvm;
using MiaoWu.App.Resources;
using MiaoWu.App.Services;
using MiaoWu.Core.Agents;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.Conversations;
using MiaoWu.Core.Errors;
using MiaoWu.Core.Input;
using MiaoWu.Core.Models;
using MiaoWu.Core.Settings;
using MiaoWu.Core.Text;
using MiaoWu.Core.Versions;
using MiaoWu.Core.Workspaces;
using MiaoWu.Infrastructure.Json;
using MiaoWu.Infrastructure.Tools;
using MiaoWu.Infrastructure.Versions;
using MiaoWu.Infrastructure.Workspaces;

namespace MiaoWu.App.ViewModels
{
    /// <summary>输入框右下角的模型入口：菜单第一级只显示模型名，第二级才是候选列表。</summary>
    public sealed class ModelOption
    {
        public ModelOption(
            string providerId,
            string modelId,
            string displayName,
            string providerName,
            bool isDefault,
            bool supportsReasoning = false)
        {
            ProviderId = providerId;
            ModelId = modelId;
            DisplayName = displayName;
            ProviderName = providerName;
            IsDefault = isDefault;
            SupportsReasoning = supportsReasoning;
        }

        public string ProviderId { get; }

        public string ModelId { get; }

        public string Key
        {
            get { return ProviderId + "/" + ModelId; }
        }

        public string DisplayName { get; }

        public string ProviderName { get; }

        public bool IsDefault { get; }

        /// <summary>模型带思考通道时才把推理等级发给 Provider。</summary>
        public bool SupportsReasoning { get; }

        /// <summary>下拉行右侧只标「默认」；供应商与模型 ID 放进行的 tooltip。</summary>
        public string Badge
        {
            get { return IsDefault ? "默认" : string.Empty; }
        }

        public string Detail
        {
            get { return ProviderName + " · " + ModelId; }
        }

        public override string ToString()
        {
            return DisplayName;
        }
    }

    /// <summary>模型下拉里按提供商分区的一组模型。</summary>
    public sealed class ModelGroup
    {
        public ModelGroup(string providerId, string providerName)
        {
            ProviderId = providerId;
            ProviderName = providerName;
            Models = new List<ModelOption>();
        }

        public string ProviderId { get; }

        public string ProviderName { get; }

        public List<ModelOption> Models { get; }
    }

    /// <summary>
    /// 模型菜单第二级的推理等级。Id 为空表示“不指定”，请求里不带 reasoning_effort，
    /// 由 Provider 用模型自己的默认思考预算。等级值对齐 OpenAI 的 reasoning_effort。
    /// </summary>
    public sealed class ReasoningLevel : ObservableObject
    {
        private bool _isSelected;

        public ReasoningLevel(string id, string displayName, string description)
        {
            Id = id;
            DisplayName = displayName;
            Description = description;
        }

        /// <summary>"low" | "medium" | "high"；默认档为 null。</summary>
        public string Id { get; }

        public string DisplayName { get; }

        public string Description { get; }

        public bool IsDefault
        {
            get { return string.IsNullOrEmpty(Id); }
        }

        public bool IsSelected
        {
            get { return _isSelected; }
            set { SetProperty(ref _isSelected, value); }
        }

        public string Badge
        {
            get { return _isSelected ? "当前" : string.Empty; }
        }

        internal void SetSelected(bool selected)
        {
            if (_isSelected == selected)
            {
                return;
            }

            _isSelected = selected;
            OnPropertyChanged(nameof(IsSelected));
            OnPropertyChanged(nameof(Badge));
        }

        public override string ToString()
        {
            return DisplayName;
        }
    }

    /// <summary>
    /// 输入框权限选择器的一档。默认权限 / 完全权限只在当前会话内生效，不写 config.json；
    /// 「计划模式」借用同一份菜单，但它不是权限档位，而是“只读调研 + 只给方案”的运行方式。
    /// </summary>
    public sealed class PermissionChoice : ObservableObject
    {
        private bool _isSelected;

        public PermissionChoice(PermissionMode mode, string label, string description)
            : this(mode, label, description, false)
        {
        }

        /// <summary>计划模式行：没有权限档位，进入后工具清单只剩只读工具。</summary>
        public PermissionChoice(string label, string description)
            : this(PermissionMode.WorkspaceWrite, label, description, true)
        {
        }

        private PermissionChoice(PermissionMode mode, string label, string description, bool isPlanMode)
        {
            Mode = mode;
            Label = label;
            Description = description;
            IsPlanMode = isPlanMode;
        }

        public PermissionMode Mode { get; }

        /// <summary>计划模式行不是权限档位，菜单里与两档互斥。</summary>
        public bool IsPlanMode { get; }

        /// <summary>胶囊与菜单行的短标签：默认权限 / 完全权限 / 计划模式。</summary>
        public string Label { get; }

        /// <summary>档位的悬停说明：写清这一档允许什么、还会不会弹审批。菜单里不再显示这段文字。</summary>
        public string Description { get; }

        public bool IsSelected
        {
            get { return _isSelected; }
            set { SetProperty(ref _isSelected, value); }
        }

        public string Badge
        {
            get { return _isSelected ? "当前" : string.Empty; }
        }

        internal void SetSelected(bool selected)
        {
            if (_isSelected == selected)
            {
                return;
            }

            _isSelected = selected;
            OnPropertyChanged(nameof(IsSelected));
            OnPropertyChanged(nameof(Badge));
        }

        public override string ToString()
        {
            return Label;
        }
    }

    /// <summary>
    /// 右栏会话：订阅一个 AgentSession、渲染消息/工具卡/审批卡、承载输入框。
    /// 切换会话只换订阅，不打断后台正在生成的会话。
    /// </summary>
    public sealed class ConversationViewModel : ObservableObject, IDisposable, IRichContentHost
    {
        /// <summary>模型菜单第一级：模型 / 推理等级两行。</summary>
        public const string ModelMenuRoot = "root";

        /// <summary>模型菜单第二级：模型列表。</summary>
        public const string ModelMenuModels = "models";

        /// <summary>模型菜单第二级：推理等级列表。</summary>
        public const string ModelMenuReasoning = "reasoning";

        private readonly AppServices _app;
        private readonly IDialogService _dialogs;
        private readonly IClipboardService _clipboard;
        private readonly IFolderPicker _folderPicker;
        private readonly IFilePicker _filePicker;
        private readonly Dispatcher _dispatcher;
        private readonly Func<DateTime> _clock;

        private readonly Dictionary<string, UserChatItemViewModel> _userItems =
            new Dictionary<string, UserChatItemViewModel>(StringComparer.Ordinal);

        /// <summary>已经画成通知行的用户消息 id（子智能体结算通知 / relay），避免重复插入。</summary>
        private readonly HashSet<string> _noticeMessages = new HashSet<string>(StringComparer.Ordinal);

        // ---- 子会话（docs/02 §20.2）：只读、面包屑 ----
        private bool _isSubagentSession;
        private string _subagentParentSessionId;
        private string _subagentBreadcrumb;
        private string _subagentDisplayName;
        private readonly Dictionary<string, AssistantChatItemViewModel> _assistantItems =
            new Dictionary<string, AssistantChatItemViewModel>(StringComparer.Ordinal);
        private readonly Dictionary<string, ToolCardViewModel> _toolCards =
            new Dictionary<string, ToolCardViewModel>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<ChatItemViewModel, ProcessGroupViewModel> _groupOf =
            new Dictionary<ChatItemViewModel, ProcessGroupViewModel>();
        private readonly Dictionary<AssistantChatItemViewModel, ProcessThinkingViewModel> _thinkingRows =
            new Dictionary<AssistantChatItemViewModel, ProcessThinkingViewModel>();

        /// <summary>按轮号索引的改动卡片：重试 / 快照重放时同一轮只留一张。</summary>
        private readonly Dictionary<int, TurnChangesChatItemViewModel> _turnChangeCards =
            new Dictionary<int, TurnChangesChatItemViewModel>();
        private readonly DispatcherTimer _markdownTimer;
        private readonly DispatcherTimer _clockTimer;

        /// <summary>标题栏后台任务：当前会话的任务投影，每秒与注册表对齐。</summary>
        private readonly ObservableCollection<JobChipItemViewModel> _jobs =
            new ObservableCollection<JobChipItemViewModel>();

        /// <summary>输入卡上方在等的排队消息；运行中发送不再直接插进消息流。</summary>
        private readonly ObservableCollection<QueuedPromptViewModel> _queuedPrompts =
            new ObservableCollection<QueuedPromptViewModel>();

        /// <summary>多条排队时默认收起，只显示「N 条排队消息」；单条直接显示内容。</summary>
        private bool _isQueueExpanded;

        private bool _isJobsOpen;
        private string _selectedJobId;
        private string _selectedJobOutput;
        private string _jobChipText;
        private string _jobToolTip;
        private int _jobCount;
        private int _jobRunningCount;
        private int _jobSettledCount;

        private ProcessGroupViewModel _openGroup;
        private UserChatItemViewModel _turnUser;

        private SessionEventPump _pump;
        private Workspace _workspace;
        private string _sessionId;
        private string _title;
        private bool _pendingPlanMode;
        private string _draft;
        private string _statusText;
        private ModelOption _selectedModel;
        private ReasoningLevel _reasoningLevel;
        private PermissionMode _permissionMode = PermissionMode.WorkspaceWrite;
        private string _modelMenuLevel = ModelMenuRoot;
        private bool _isRunning;
        private bool _isPaused;
        private bool _isRenaming;
        private string _renameDraft;
        private bool _isAttached;
        private bool _isBusy;
        private bool _isPinned;
        private bool _isArchived;
        private int _attachVersion;

        /// <summary>发送过程中忽略“草稿被清空”导致的引用回收。</summary>
        private bool _isSending;

        /// <summary>“新建会话”刚创建、还没有发送任何消息的会话；离开时自动删除。</summary>
        private string _pendingNewSessionId;

        private Workspace _pendingNewWorkspace;

        public ConversationViewModel(
            AppServices app,
            IDialogService dialogs,
            IClipboardService clipboard,
            IFolderPicker folderPicker,
            IFilePicker filePicker,
            Func<DateTime> clock = null)
        {
            _app = app ?? throw new ArgumentNullException(nameof(app));
            _dialogs = dialogs;
            _clipboard = clipboard;
            _folderPicker = folderPicker;
            _filePicker = filePicker;
            _dispatcher = Application.Current == null
                ? Dispatcher.CurrentDispatcher
                : Application.Current.Dispatcher;
            _clock = clock ?? (() => DateTime.Now);

            Items = new ObservableCollection<ChatItemViewModel>();
            TurnRailItems = new ObservableCollection<TurnRailItemViewModel>();
            ModelOptions = new ObservableCollection<ModelOption>();
            ModelGroups = new ObservableCollection<ModelGroup>();
            ComposerImages = new ObservableCollection<ComposerImageAttachment>();

            ComposerTriggers = new ComposerTriggerViewModel(
                () => Items.OfType<UserChatItemViewModel>().Any(),
                () => _workspace == null ? null : _workspace.Path);

            ComposerDock = new ComposerDockViewModel();

            ReasoningLevels = new ObservableCollection<ReasoningLevel>
            {
                new ReasoningLevel(null, "Default", "跟随模型默认的思考预算"),
                new ReasoningLevel("low", "Low", "少想一点，响应更快"),
                new ReasoningLevel("medium", "Medium", "思考深度与速度折中"),
                new ReasoningLevel("high", "High", "想得更久，适合复杂任务")
            };
            _reasoningLevel = FindReasoningLevel(_app.Settings.Agent.ReasoningEffort);
            foreach (ReasoningLevel level in ReasoningLevels)
            {
                level.SetSelected(ReferenceEquals(level, _reasoningLevel));
            }

            PermissionChoices = new ObservableCollection<PermissionChoice>
            {
                new PermissionChoice(
                    "计划模式",
                    "只调研并给出方案：只读工具，不编辑、不修改任何内容"),
                new PermissionChoice(
                    PermissionMode.WorkspaceWrite,
                    "默认权限",
                    "工作区内写文件与命令自动放行；越界写入由沙箱拒绝"),
                new PermissionChoice(
                    PermissionMode.FullAccess,
                    "完全权限",
                    "跳过审批；命令可以访问工作区之外")
            };
            SyncPermissionChoiceSelection();

            SendCommand = new RelayCommand(() => FireAndForget(SendAsync()), () => CanSend);
            StopCommand = new RelayCommand(() => FireAndForget(StopAsync()), () => IsRunning);
            SteerQueuedPromptCommand = new RelayCommand(
                parameter => FireAndForget(SteerQueuedPromptAsync(parameter as QueuedPromptViewModel)),
                parameter => IsRunning && parameter is QueuedPromptViewModel);
            EditQueuedPromptCommand = new RelayCommand(
                parameter => BeginQueuedPromptEdit(parameter as QueuedPromptViewModel),
                parameter => parameter is QueuedPromptViewModel);
            SaveQueuedPromptEditCommand = new RelayCommand(
                parameter => FireAndForget(SaveQueuedPromptEditAsync(parameter as QueuedPromptViewModel)),
                parameter => parameter is QueuedPromptViewModel);
            CancelQueuedPromptEditCommand = new RelayCommand(
                parameter => CancelQueuedPromptEdit(parameter as QueuedPromptViewModel),
                parameter => parameter is QueuedPromptViewModel);
            RemoveQueuedPromptCommand = new RelayCommand(
                parameter => FireAndForget(RemoveQueuedPromptAsync(parameter as QueuedPromptViewModel)),
                parameter =>
                {
                    var item = parameter as QueuedPromptViewModel;
                    return item != null && item.CanAct;
                });
            ToggleQueueCommand = new RelayCommand(ToggleQueue, () => QueuedPromptCount > 1);
            PauseSessionCommand = new RelayCommand(
                () => FireAndForget(PauseSessionAsync()),
                () => CanPauseSession);
            TogglePlanModeCommand = new RelayCommand(TogglePlanMode, () => HasWorkspace);
            NewSessionCommand = new RelayCommand(() => FireAndForget(NewSessionAsync()), () => _workspace != null);
            RetryCommand = new RelayCommand(() => FireAndForget(RetryLastAsync()), () => HasRetryTarget);
            RenameCommand = new RelayCommand(BeginRename, () => HasSession);
            CommitRenameCommand = new RelayCommand(() => FireAndForget(CommitRenameAsync()));
            CancelRenameCommand = new RelayCommand(() => IsRenaming = false);
            TogglePinCommand = new RelayCommand(
                () => SessionPinRequested?.Invoke(this, EventArgs.Empty),
                () => HasSession);
            ToggleArchiveCommand = new RelayCommand(
                () => SessionArchiveRequested?.Invoke(this, EventArgs.Empty),
                () => HasSession);
            DeleteCommand = new RelayCommand(() => FireAndForget(DeleteAsync()), () => HasSession);
            ExportCommand = new RelayCommand(() => FireAndForget(ExportAsync()), () => HasSession);
            OpenSettingsCommand = new RelayCommand(() => SettingsRequested?.Invoke(this, EventArgs.Empty));
            ClearCommand = new RelayCommand(ClearTranscript, () => HasSession);
            AttachFilesCommand = new RelayCommand(
                () => FireAndForget(AttachFilesAsync()),
                () => HasWorkspace);
            ToggleJobsCommand = new RelayCommand(ToggleJobs, () => HasJobs);
            StopJobCommand = new RelayCommand(StopJob);
            ShowJobOutputCommand = new RelayCommand(ShowJobOutput);
            CloseJobOutputCommand = new RelayCommand(CloseJobOutput);
            ClearFinishedJobsCommand = new RelayCommand(ClearFinishedJobs, () => HasSettledJobs);

            _markdownTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(160)
            };
            _markdownTimer.Tick += OnMarkdownTick;
            _markdownTimer.Start();

            _clockTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _clockTimer.Tick += OnClockTick;
            _clockTimer.Start();

            _app.ProvidersChanged += OnProvidersChanged;
            RefreshModelOptions();
        }

        public event EventHandler SessionListChanged;

        public event EventHandler SettingsRequested;

        /// <summary>请求主窗口对当前会话执行置顶；状态与左栏会话行保持一致。</summary>
        public event EventHandler SessionPinRequested;

        /// <summary>请求主窗口对当前会话执行归档；状态与左栏会话行保持一致。</summary>
        public event EventHandler SessionArchiveRequested;

        /// <summary>
        /// 点改动卡片 / 文件行：请主窗口展开右栏「版本」页并定位到该快照（有路径时定位到文件）。
        /// </summary>
        public event EventHandler<TurnChangesOpenRequestedEventArgs> TurnChangesOpenRequested;

        /// <summary>点通知行行尾的子智能体名字：请主窗口打开那个子会话。</summary>
        public event EventHandler<SubagentOpenRequestedEventArgs> SubagentOpenRequested;

        /// <summary>点回答里的文件索引行：请主窗口在右栏打开这个工作区文件。</summary>
        public event EventHandler<FileOpenRequestedEventArgs> FileOpenRequested;

        /// <summary>富内容块解析路径用的工作区根；没有工作区时为 null。</summary>
        string IRichContentHost.WorkspaceRoot
        {
            get { return _workspace == null ? null : _workspace.Path; }
        }

        /// <summary>
        /// 把工作区相对路径解析成绝对路径：越界、通配 / 设备名之外的形式、非文件都返回 null，
        /// 富内容块据此决定是显示图片 / 可点行，还是给一行“不在工作区”的说明。
        /// </summary>
        string IRichContentHost.ResolveFile(string relativePath)
        {
            return ResolveWorkspaceFile(relativePath);
        }

        /// <summary>在右栏打开文件：路径先过一遍工作区校验，再交给主窗口（右栏收起时会展开）。</summary>
        void IRichContentHost.OpenFile(string relativePath, string displayName)
        {
            string full = ResolveWorkspaceFile(relativePath);
            if (full == null)
            {
                return;
            }

            EventHandler<FileOpenRequestedEventArgs> handler = FileOpenRequested;
            if (handler != null)
            {
                handler(
                    this,
                    new FileOpenRequestedEventArgs(
                        full,
                        string.IsNullOrWhiteSpace(displayName) ? System.IO.Path.GetFileName(full) : displayName));
            }
        }

        /// <summary>工作区相对路径 → 绝对路径；只接受工作区内的既有文件。</summary>
        private string ResolveWorkspaceFile(string relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath) || _workspace == null)
            {
                return null;
            }

            try
            {
                string root = System.IO.Path.GetFullPath(_workspace.Path)
                    .TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
                string combined = System.IO.Path.IsPathRooted(relativePath)
                    ? relativePath
                    : System.IO.Path.Combine(root, relativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));
                string full = System.IO.Path.GetFullPath(combined);
                if (!full.StartsWith(root + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    || !System.IO.File.Exists(full))
                {
                    return null;
                }

                return full;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>点子会话面包屑的返回箭头：请主窗口回到父会话。</summary>
        public event EventHandler<SubagentOpenRequestedEventArgs> SubagentParentOpenRequested;

        /// <summary>点通知行行尾的子智能体名字：转成 <see cref="SubagentOpenRequested"/>。</summary>
        private void OnNoticeOpenSender(object sender, EventArgs e)
        {
            var item = sender as SubagentNoticeChatItemViewModel;
            if (item == null || string.IsNullOrEmpty(item.SenderSessionId))
            {
                return;
            }

            EventHandler<SubagentOpenRequestedEventArgs> handler = SubagentOpenRequested;
            if (handler != null)
            {
                handler(this, new SubagentOpenRequestedEventArgs(item.SenderSessionId));
            }
        }

        /// <summary>消息来源是不是运行时生成的子智能体通知 / relay（不是用户说的话）。</summary>
        private static bool IsSubagentSource(string source)
        {
            return string.Equals(source, AgentMessageSources.SubagentSettled, StringComparison.Ordinal)
                || string.Equals(source, AgentMessageSources.AgentMessage, StringComparison.Ordinal);
        }

        /// <summary>通知行行尾显示的名字：优先会话目录里的子级名字，否则用会话 id。</summary>
        private string ResolveSenderName(AgentMessage message)
        {
            string senderId = message == null ? null : message.SenderSessionId;
            if (!string.IsNullOrEmpty(senderId) && _workspace != null)
            {
                try
                {
                    foreach (MiaoWu.Core.Sessions.SessionSummary summary in _app.SessionCatalog
                        .GetSessions(_workspace))
                    {
                        if (summary != null && string.Equals(summary.Id, senderId, StringComparison.Ordinal))
                        {
                            return string.IsNullOrWhiteSpace(summary.SubagentName)
                                ? summary.GetSubagentDisplayLabel()
                                : summary.SubagentName;
                        }
                    }
                }
                catch (Exception)
                {
                }
            }

            return senderId ?? string.Empty;
        }

        /// <summary>
        /// 重新判定当前会话是不是子智能体会话，并把面包屑的两个名字解析出来
        /// （父会话标题 › 子级标签）。子会话只读，输入卡换成一行提示条。
        /// </summary>
        private void RefreshSubagentFacts()
        {
            _isSubagentSession = false;
            _subagentParentSessionId = null;
            _subagentBreadcrumb = null;
            _subagentDisplayName = null;

            if (_workspace == null || string.IsNullOrEmpty(_sessionId))
            {
                return;
            }

            try
            {
                MiaoWu.Core.Sessions.SessionSummary self = null;
                MiaoWu.Core.Sessions.SessionSummary parent = null;
                foreach (MiaoWu.Core.Sessions.SessionSummary summary in _app.SessionCatalog
                    .GetSessions(_workspace))
                {
                    if (summary != null && string.Equals(summary.Id, _sessionId, StringComparison.Ordinal))
                    {
                        self = summary;
                        break;
                    }
                }

                if (self == null || self.Kind != MiaoWu.Core.Conversations.ConversationKind.Subagent)
                {
                    return;
                }

                _isSubagentSession = true;
                _subagentParentSessionId = self.SubagentParentSessionId;
                _subagentDisplayName = self.GetSubagentDisplayLabel();
                string parentTitle = "父会话";
                if (!string.IsNullOrEmpty(_subagentParentSessionId))
                {
                    foreach (MiaoWu.Core.Sessions.SessionSummary summary in _app.SessionCatalog
                        .GetSessions(_workspace))
                    {
                        if (summary != null
                            && string.Equals(summary.Id, _subagentParentSessionId, StringComparison.Ordinal))
                        {
                            parent = summary;
                            break;
                        }
                    }
                }

                if (parent != null && !string.IsNullOrWhiteSpace(parent.Title))
                {
                    parentTitle = parent.Title;
                }

                _subagentBreadcrumb = parentTitle + " › " + _subagentDisplayName;
            }
            catch (Exception exception)
            {
                _app.Logger.Warn("conversation.subagent", "读取子会话信息失败：" + exception.Message);
            }
        }

        /// <summary>这个会话是不是子智能体会话（只读）。</summary>
        public bool IsSubagentSession
        {
            get { return _isSubagentSession; }
        }

        /// <summary>子智能体会话只读：输入卡换成一行提示条，没有「继续」入口。</summary>
        public bool IsReadOnlySubagent
        {
            get { return _isSubagentSession; }
        }

        /// <summary>子会话标题行的面包屑（`父会话 › 子级标签`）；普通会话为空。</summary>
        public string SubagentBreadcrumb
        {
            get { return _subagentBreadcrumb; }
        }

        /// <summary>子会话的显示名（面包屑右段与读屏名）。</summary>
        public string SubagentDisplayName
        {
            get { return _subagentDisplayName; }
        }

        public string SubagentReadOnlyHint
        {
            get
            {
                return "子智能体会话为只读；要给子智能体发消息，请在父会话里让它调用 send_message。";
            }
        }

        /// <summary>子会话面包屑的返回箭头：回到父会话。</summary>
        public RelayCommand OpenParentSessionCommand
        {
            get
            {
                return new RelayCommand(
                    () =>
                    {
                        EventHandler<SubagentOpenRequestedEventArgs> handler = SubagentParentOpenRequested;
                        if (handler != null && !string.IsNullOrEmpty(_subagentParentSessionId))
                        {
                            handler(this, new SubagentOpenRequestedEventArgs(_subagentParentSessionId));
                        }
                    },
                    () => _isSubagentSession);
            }
        }

        public ObservableCollection<ChatItemViewModel> Items { get; }

        /// <summary>
        /// 消息流右缘「历史问答定位轨」：每条用户提问一枚短横（对齐 DSH 的 TurnNavigator）。
        /// 只由 <see cref="RefreshTurnRail"/> 从 <see cref="Items"/> 派生，不参与模型请求与会话落盘。
        /// </summary>
        public ObservableCollection<TurnRailItemViewModel> TurnRailItems { get; }

        /// <summary>两条以上提问才值得给定位轨；只有一轮时它就是噪声。</summary>
        public bool HasTurnRail
        {
            get { return TurnRailItems.Count > 1; }
        }

        public ObservableCollection<ModelOption> ModelOptions { get; }

        /// <summary>模型下拉的数据源：按提供商分区，区内按模型目录顺序。</summary>
        public ObservableCollection<ModelGroup> ModelGroups { get; }

        /// <summary>模型菜单第二级的推理等级（Default / Low / Medium / High）。</summary>
        public ObservableCollection<ReasoningLevel> ReasoningLevels { get; }

        /// <summary>输入框权限菜单的三行：计划模式 / 默认权限 / 完全权限（计划模式排第一，它不是权限档位）。</summary>
        public ObservableCollection<PermissionChoice> PermissionChoices { get; }

        public RelayCommand SendCommand { get; }

        public RelayCommand TogglePlanModeCommand { get; }

        public RelayCommand StopCommand { get; }

        /// <summary>当前轮次组头右侧的「暂停」：取消本轮但不丢历史，输入框随后给出「继续」。</summary>
        public RelayCommand PauseSessionCommand { get; }

        public RelayCommand NewSessionCommand { get; }

        public RelayCommand RetryCommand { get; }

        public RelayCommand RenameCommand { get; }

        /// <summary>与左栏会话菜单同名，供共享菜单模板绑定。</summary>
        public RelayCommand BeginRenameCommand
        {
            get { return RenameCommand; }
        }

        public RelayCommand TogglePinCommand { get; }

        public RelayCommand ToggleArchiveCommand { get; }

        public RelayCommand CommitRenameCommand { get; }

        public RelayCommand CancelRenameCommand { get; }

        public RelayCommand DeleteCommand { get; }

        public RelayCommand ExportCommand { get; }

        public RelayCommand OpenSettingsCommand { get; }

        public RelayCommand ClearCommand { get; }

        /// <summary>输入框左侧 `+`：选择文件 / 图片插入草稿。</summary>
        public RelayCommand AttachFilesCommand { get; }

        /// <summary>标题栏「N 个任务」：展开 / 收起任务下拉。</summary>
        public RelayCommand ToggleJobsCommand { get; }

        /// <summary>任务行右侧「停止」：参数是 <see cref="JobChipItemViewModel"/>。</summary>
        public RelayCommand StopJobCommand { get; }

        /// <summary>任务行右侧「输出」：展开 / 收起该任务的实时输出。</summary>
        public RelayCommand ShowJobOutputCommand { get; }

        /// <summary>输出面板右上角的关闭。</summary>
        public RelayCommand CloseJobOutputCommand { get; }

        /// <summary>任务菜单底部的「清空已结束」。</summary>
        public RelayCommand ClearFinishedJobsCommand { get; }

        /// <summary>`/` 与 `@` 触发菜单；每个会话一个控制器。</summary>
        public ComposerTriggerViewModel ComposerTriggers { get; }

        /// <summary>输入框下方三个读数：会话统计 / Token 用量 / 上下文已用。</summary>
        public ComposerDockViewModel ComposerDock { get; }

        /// <summary>输入卡上方的队列条：运行中继续发送的消息先在这里等。</summary>
        public ObservableCollection<QueuedPromptViewModel> QueuedPrompts
        {
            get { return _queuedPrompts; }
        }

        /// <summary>排队条右侧「撤回」：参数是 <see cref="QueuedPromptViewModel"/>。</summary>
        public RelayCommand RemoveQueuedPromptCommand { get; }

        /// <summary>排队条右侧「插入」：把这条消息插到当前轮次的下一步。</summary>
        public RelayCommand SteerQueuedPromptCommand { get; }

        /// <summary>排队条右侧「编辑」：行内改文字，保存后仍是同一条排队消息。</summary>
        public RelayCommand EditQueuedPromptCommand { get; }

        /// <summary>行内编辑的保存 / 取消；参数都是 <see cref="QueuedPromptViewModel"/>。</summary>
        public RelayCommand SaveQueuedPromptEditCommand { get; }

        public RelayCommand CancelQueuedPromptEditCommand { get; }

        /// <summary>多条排队时的展开 / 收起。</summary>
        public RelayCommand ToggleQueueCommand { get; }

        public bool HasQueuedPrompts
        {
            get { return _queuedPrompts.Count > 0; }
        }

        /// <summary>多条排队时显示可折叠的数量头；单条直接显示内容行。</summary>
        public bool HasMultipleQueuedPrompts
        {
            get { return _queuedPrompts.Count > 1; }
        }

        public int QueuedPromptCount
        {
            get { return _queuedPrompts.Count; }
        }

        /// <summary>单条时直接显示内容；多条时默认只显示数量，点开才展开列表。</summary>
        public bool ShowQueuedPromptRows
        {
            get { return _queuedPrompts.Count == 1 || _isQueueExpanded; }
        }

        public bool IsQueueExpanded
        {
            get { return _isQueueExpanded; }
            private set
            {
                if (SetProperty(ref _isQueueExpanded, value))
                {
                    OnPropertyChanged(nameof(ShowQueuedPromptRows));
                }
            }
        }

        public string QueuedPromptsHeader
        {
            get { return _queuedPrompts.Count + " 条排队消息"; }
        }

        /// <summary>队列条的读屏名：单条也报内容，多条报数量与状态。</summary>
        public string QueuedPromptsAutomationName
        {
            get
            {
                if (_queuedPrompts.Count == 0)
                {
                    return "没有排队消息";
                }

                int steering = 0;
                foreach (QueuedPromptViewModel item in _queuedPrompts)
                {
                    if (item.IsSteering)
                    {
                        steering++;
                    }
                }

                string name = _queuedPrompts.Count + " 条排队消息";
                if (steering > 0)
                {
                    name += "，" + steering + " 条已插入当前会话";
                }

                return name;
            }
        }

        /// <summary>标题栏「后台任务」下拉的行：运行中在前，已结束在后。</summary>
        public ObservableCollection<JobChipItemViewModel> Jobs
        {
            get { return _jobs; }
        }

        /// <summary>没有任务时整枚 chip 不渲染（不要显示「0 个任务」）。</summary>
        public bool HasJobs
        {
            get { return _jobCount > 0; }
        }

        public bool IsAnyJobRunning
        {
            get { return _jobRunningCount > 0; }
        }

        public bool HasSettledJobs
        {
            get { return _jobSettledCount > 0; }
        }

        /// <summary>与 DSH 一致：有任务在跑时只报运行数，全部结束后才报总数。</summary>
        public string JobChipText
        {
            get { return _jobChipText; }
        }

        public string JobChipAutomationName
        {
            get
            {
                if (_jobCount <= 0)
                {
                    return "没有后台任务";
                }

                return _jobRunningCount > 0
                    ? _jobCount + " 个后台任务，" + _jobRunningCount + " 个运行中"
                    : _jobCount + " 个后台任务";
            }
        }

        public string JobToolTip
        {
            get { return _jobToolTip; }
        }

        /// <summary>下拉是否展开；点击外部由 Popup 自己写回 false。</summary>
        public bool IsJobsOpen
        {
            get { return _isJobsOpen; }
            set
            {
                if (SetProperty(ref _isJobsOpen, value) && value)
                {
                    RefreshJobs();
                }
            }
        }

        /// <summary>任务菜单里是否正在看某个任务的输出。</summary>
        public bool HasSelectedJobOutput
        {
            get { return !string.IsNullOrEmpty(_selectedJobId); }
        }

        public string SelectedJobTitle
        {
            get
            {
                JobChipItemViewModel item = FindJob(_selectedJobId);
                return item == null ? string.Empty : item.Title;
            }
        }

        public string SelectedJobOutput
        {
            get { return _selectedJobOutput; }
        }

        /// <summary>当前草稿里的图片附件（base64），发送成功即清空。</summary>
        public ObservableCollection<ComposerImageAttachment> ComposerImages { get; }

        public bool HasComposerImages
        {
            get { return ComposerImages.Count > 0; }
        }

        public string AttachFilesToolTip
        {
            get { return "添加文件或图片（也可以直接输入 @ 引用，或把文件拖进来）"; }
        }

        public Workspace Workspace
        {
            get { return _workspace; }
        }

        public string SessionId
        {
            get { return _sessionId; }
        }

        public string Title
        {
            get
            {
                if (string.IsNullOrWhiteSpace(_title))
                {
                    return HasSession ? "新会话" : "对话";
                }

                return _title;
            }
        }

        public string Draft
        {
            get { return _draft; }
            set
            {
                if (SetProperty(ref _draft, value))
                {
                    OnPropertyChanged(nameof(CanSend));
                    OnPropertyChanged(nameof(IsContinueMode));
                    OnPropertyChanged(nameof(ShowSendButton));
                    OnPropertyChanged(nameof(IsEmpty));
                    CommandManager.InvalidateRequerySuggested();
                }
            }
        }

        public string StatusText
        {
            get { return _statusText; }
            private set
            {
                if (SetProperty(ref _statusText, value))
                {
                    OnPropertyChanged(nameof(HeaderText));
                }
            }
        }

        /// <summary>
        /// 临时状态文案（重试 / 压缩 / 停止 / 失败说明等），显示在会话标题行右端；
        /// 输入卡内部不再承载任何提示文字，上下文用量由下方读数行负责。
        /// </summary>
        public string HeaderText
        {
            get { return _statusText; }
        }

        public bool IsPinned
        {
            get { return _isPinned; }
        }

        public bool IsArchived
        {
            get { return _isArchived; }
        }

        /// <summary>菜单文案与左栏会话菜单一致，随当前状态切换。</summary>
        public string PinActionText
        {
            get { return _isPinned ? Strings.UnpinSession : Strings.PinSession; }
        }

        public string ArchiveActionText
        {
            get { return _isArchived ? Strings.UnarchiveSession : Strings.ArchiveSession; }
        }

        public string ComposerPlaceholder
        {
            get
            {
                if (_workspace == null)
                {
                    return "先在左栏选择工作区";
                }

                if (_isPaused)
                {
                    return "会话已暂停：点「继续」接着做，或输入新的问题";
                }

                return "发送问题或任务，/调用指令，@引用文件";
            }
        }

        /// <summary>
        /// 新会话欢迎态的标题。没有工作区时提示先选择工作区；有工作区时邀请开始探索。
        /// 两种状态共用同一版式，输入卡都居中放在标题下面。
        /// </summary>
        public string EmptyTitle
        {
            get { return _workspace == null ? "请选择或新建一个工作区再开始" : "开始新的探索"; }
        }

        /// <summary>欢迎态的一句话副标题：低彩度、只做定位，不喊口号。</summary>
        public string EmptySubtitle
        {
            get { return "本地优先的智能体工作台"; }
        }

        public bool CanPickModel
        {
            get { return ModelOptions.Count > 0; }
        }

        public bool HasModelGroups
        {
            get { return ModelGroups.Count > 0; }
        }

        public string SelectedModelName
        {
            get { return _selectedModel == null ? "选择模型" : _selectedModel.DisplayName; }
        }

        /// <summary>输入框模型 pill 的第二段：当前推理等级；默认档也显示，宽度不跳。</summary>
        public string SelectedReasoningName
        {
            get { return _reasoningLevel == null ? "Default" : _reasoningLevel.DisplayName; }
        }

        public ReasoningLevel SelectedReasoning
        {
            get { return _reasoningLevel; }
        }

        /// <summary>菜单第一级（模型 / 推理等级两行）。</summary>
        public bool IsModelMenuRoot
        {
            get { return string.Equals(_modelMenuLevel, ModelMenuRoot, StringComparison.Ordinal); }
        }

        public bool IsModelMenuModels
        {
            get { return string.Equals(_modelMenuLevel, ModelMenuModels, StringComparison.Ordinal); }
        }

        public bool IsModelMenuReasoning
        {
            get { return string.Equals(_modelMenuLevel, ModelMenuReasoning, StringComparison.Ordinal); }
        }

        /// <summary>第二级菜单的返回行文字：告出当前在哪一级。</summary>
        public string ModelMenuTitle
        {
            get
            {
                if (IsModelMenuModels)
                {
                    return "模型";
                }

                return IsModelMenuReasoning ? "推理等级" : string.Empty;
            }
        }

        public string ModelEmptyText
        {
            get { return "还没有配置模型。打开“功能设置 > 模型”添加供应商和模型。"; }
        }

        public string ModelToolTip
        {
            get
            {
                return HasModelGroups
                    ? "选择模型与推理等级（所有会话共用）"
                    : "还没有配置模型，点击查看设置";
            }
        }

        /// <summary>当前会话权限档位；新会话默认“默认权限”。</summary>
        public PermissionMode SelectedPermissionMode
        {
            get { return _permissionMode; }
        }

        /// <summary>输入框权限胶囊上的短标签：计划模式优先于权限档位。</summary>
        public string SelectedPermissionLabel
        {
            get { return IsPlanMode ? "计划模式" : FindPermissionChoice(_permissionMode).Label; }
        }

        /// <summary>权限胶囊左侧图标：默认档铅笔、完全权限警告、计划模式放大镜（只调研、不动手）。</summary>
        public string SelectedPermissionIconKey
        {
            get
            {
                if (IsPlanMode)
                {
                    return "Ico.Search";
                }

                switch (_permissionMode)
                {
                    case PermissionMode.FullAccess:
                        return "Ico.Warning";
                    default:
                        return "Ico.Edit";
                }
            }
        }

        /// <summary>完全权限用危险色提示，避免用户忘记当前档位；计划模式不转危险色。</summary>
        public bool IsFullAccess
        {
            get { return !IsPlanMode && _permissionMode == PermissionMode.FullAccess; }
        }

        public string PermissionToolTip
        {
            get
            {
                if (IsPlanMode)
                {
                    return "计划模式：只调研并给出方案，不编辑、不修改任何内容。点击切换";
                }

                switch (_permissionMode)
                {
                    case PermissionMode.FullAccess:
                        return "完全权限：跳过审批；危险命令黑名单仍会拦截。点击切换权限";
                    default:
                        return "默认权限：工作区内写文件与命令自动放行，越界写入由沙箱拒绝。点击切换权限";
                }
            }
        }

        /// <summary>
        /// 切换权限档位。切到完全权限必须先经过重要提示二次确认；
        /// 取消时返回 false，档位保持不变。仅作用于当前会话。
        /// </summary>
        public bool SelectPermissionMode(PermissionMode mode)
        {
            PermissionMode next = PermissionPolicy.Normalize(mode);
            if (next == _permissionMode)
            {
                return true;
            }

            if (next == PermissionMode.FullAccess)
            {
                bool confirmed = _dialogs != null && _dialogs.Confirm(
                    "切换到完全权限？",
                    "完全权限下不再弹出工具审批：命令可以直接读写工作区之外的文件、删除文件或访问网络。"
                        + Environment.NewLine + Environment.NewLine
                        + "只在确认当前任务与内容来源可信时使用；切换后可以随时在输入框切回“默认权限”。",
                    "仍要切换",
                    "取消",
                    true);
                if (!confirmed)
                {
                    return false;
                }
            }

            SetPermissionModeState(next, true);
            return true;
        }

        private PermissionChoice FindPermissionChoice(PermissionMode mode)
        {
            PermissionChoice fallback = null;
            foreach (PermissionChoice choice in PermissionChoices)
            {
                if (choice.IsPlanMode)
                {
                    continue;
                }

                if (fallback == null)
                {
                    fallback = choice;
                }

                if (choice.Mode == mode)
                {
                    return choice;
                }
            }

            return fallback;
        }

        /// <summary>
        /// 权限菜单的勾选：计划模式与两档互斥——进了计划模式就不再标权限档位。
        /// 任一状态变化后都调它，菜单下次展开就是正确的。
        /// </summary>
        private void SyncPermissionChoiceSelection()
        {
            bool plan = IsPlanMode;
            PermissionMode mode = PermissionPolicy.Normalize(_permissionMode);
            foreach (PermissionChoice choice in PermissionChoices)
            {
                bool selected = choice.IsPlanMode
                    ? plan
                    : (!plan && choice.Mode == mode);
                choice.SetSelected(selected);
            }
        }

        /// <summary>
        /// 只同步状态与选择标记；<paramref name="updateSession"/> 为 true 时才写回会话。
        /// 会话自己的事件 / 快照回到 UI 时用 false，避免又触发一次 SetPermissionMode。
        /// </summary>
        private void SetPermissionModeState(PermissionMode mode, bool updateSession)
        {
            PermissionMode next = PermissionPolicy.Normalize(mode);
            bool changed = _permissionMode != next;
            _permissionMode = next;

            SyncPermissionChoiceSelection();

            if (updateSession)
            {
                IAgentSession session = CurrentSession;
                if (session != null)
                {
                    try
                    {
                        session.SetPermissionMode(next);
                    }
                    catch (Exception exception)
                    {
                        _app.Logger.Warn("conversation.permission", "切换权限档位失败：" + exception.Message);
                    }
                }
            }

            if (changed)
            {
                OnPropertyChanged(nameof(SelectedPermissionMode));
                OnPropertyChanged(nameof(SelectedPermissionLabel));
                OnPropertyChanged(nameof(SelectedPermissionIconKey));
                OnPropertyChanged(nameof(IsFullAccess));
                OnPropertyChanged(nameof(PermissionToolTip));
            }
        }

        public string SendToolTip
        {
            get
            {
                if (_workspace == null)
                {
                    return "请先在左栏选择工作区";
                }

                if (ModelOptions.Count == 0)
                {
                    return "尚未配置模型，请在“功能设置 > 模型”中添加";
                }

                if (IsContinueMode)
                {
                    return "继续会话（Enter）";
                }

                return IsRunning ? "发送（排队）" : "发送（Enter）";
            }
        }

        public ModelOption SelectedModel
        {
            get { return _selectedModel; }
            set
            {
                if (ReferenceEquals(_selectedModel, value))
                {
                    return;
                }

                SelectModel(value);
            }
        }

        /// <summary>
        /// 模型下拉行点击后调用。模型是全局配置：这里改的是所有会话共用的默认模型
        /// （同时写回 config.json），其它会话的下一条消息也跟着用这个模型。
        /// </summary>
        public void SelectModel(ModelOption option)
        {
            if (option == null)
            {
                return;
            }

            _selectedModel = option;
            OnPropertyChanged(nameof(SelectedModel));
            OnPropertyChanged(nameof(SelectedModelName));

            try
            {
                _app.SetDefaultModel(option.ProviderId, option.ModelId);
            }
            catch (Exception exception)
            {
                _app.Logger.Warn("conversation.model", "切换默认模型失败：" + exception.Message);
            }

            // “默认”角标跟着换到新选中的模型；等弹出菜单关掉再重建列表，
            // 避免在菜单行的 Click 里搬运它自己的 ItemsSource。
            _dispatcher.BeginInvoke(new Action(RefreshModelOptions), DispatcherPriority.Background);
        }

        /// <summary>每次点开模型菜单都从第一级开始，不要停在上次翻到的那一层。</summary>
        public void ResetModelMenu()
        {
            SetModelMenuLevel(ModelMenuRoot);
        }

        /// <summary>第一级「模型」行：进入按提供商分区的模型列表。</summary>
        public void ShowModelList()
        {
            SetModelMenuLevel(ModelMenuModels);
        }

        /// <summary>第一级「推理等级」行：进入 Default / Low / Medium / High 列表。</summary>
        public void ShowReasoningList()
        {
            SetModelMenuLevel(ModelMenuReasoning);
        }

        /// <summary>第二级顶部的返回行：回到第一级。</summary>
        public void BackToModelRoot()
        {
            SetModelMenuLevel(ModelMenuRoot);
        }

        private void SetModelMenuLevel(string level)
        {
            string next = level ?? ModelMenuRoot;
            if (string.Equals(_modelMenuLevel, next, StringComparison.Ordinal))
            {
                return;
            }

            _modelMenuLevel = next;
            OnPropertyChanged(nameof(IsModelMenuRoot));
            OnPropertyChanged(nameof(IsModelMenuModels));
            OnPropertyChanged(nameof(IsModelMenuReasoning));
            OnPropertyChanged(nameof(ModelMenuTitle));
        }

        /// <summary>
        /// 推理等级行点击后调用。等级是全局配置（写回 config.json），
        /// 下一轮请求按它带 <c>reasoning_effort</c>；模型不支持思考时不会发出去。
        /// </summary>
        public void SelectReasoning(ReasoningLevel level)
        {
            if (level == null || ReferenceEquals(level, _reasoningLevel))
            {
                return;
            }

            _reasoningLevel = level;
            foreach (ReasoningLevel item in ReasoningLevels)
            {
                item.SetSelected(ReferenceEquals(item, level));
            }

            OnPropertyChanged(nameof(SelectedReasoning));
            OnPropertyChanged(nameof(SelectedReasoningName));

            try
            {
                _app.SetReasoningEffort(level.Id);
            }
            catch (Exception exception)
            {
                _app.Logger.Warn("conversation.reasoning", "保存推理等级失败：" + exception.Message);
            }
        }

        private ReasoningLevel FindReasoningLevel(string effort)
        {
            if (string.IsNullOrWhiteSpace(effort))
            {
                return ReasoningLevels[0];
            }

            foreach (ReasoningLevel level in ReasoningLevels)
            {
                if (string.Equals(level.Id, effort, StringComparison.OrdinalIgnoreCase))
                {
                    return level;
                }
            }

            return ReasoningLevels[0];
        }

        /// <summary>由主窗口同步左栏当前会话行的置顶 / 归档状态，保证两处菜单文案一致。</summary>
        public void ApplySessionFlags(bool pinned, bool archived)
        {
            if (_isPinned == pinned && _isArchived == archived)
            {
                return;
            }

            _isPinned = pinned;
            _isArchived = archived;
            OnPropertyChanged(nameof(IsPinned));
            OnPropertyChanged(nameof(IsArchived));
            OnPropertyChanged(nameof(PinActionText));
            OnPropertyChanged(nameof(ArchiveActionText));
        }

        public bool IsRunning
        {
            get { return _isRunning; }
            private set
            {
                if (SetProperty(ref _isRunning, value))
                {
                    OnPropertyChanged(nameof(CanSend));
                    OnPropertyChanged(nameof(IsIdle));
                    OnPropertyChanged(nameof(IsContinueMode));
                    OnPropertyChanged(nameof(ShowSendButton));
                    OnPropertyChanged(nameof(CanPauseSession));
                    OnPropertyChanged(nameof(SendToolTip));
                    CommandManager.InvalidateRequerySuggested();
                }
            }
        }

        /// <summary>
        /// 「探索展开」：运行中新建的执行过程组是否默认展开（设置 → 通用 → 智能体，默认开）。
        /// 每次开组都重读配置，改档在下一轮立即生效；已开的组保持用户当前的手动状态。
        /// </summary>
        private bool ExploreExpanded
        {
            get { return _app.Settings.Agent.ExploreExpanded; }
        }

        public bool IsIdle
        {
            get { return !_isRunning; }
        }

        /// <summary>会话是否处于暂停态；跨重启从快照恢复。</summary>
        public bool IsPaused
        {
            get { return _isPaused; }
        }

        /// <summary>
        /// 暂停且输入框为空时，发送键变成「继续」；一旦输入了别的文字 / 图片就恢复成发送。
        /// </summary>
        public bool IsContinueMode
        {
            get
            {
                return _isPaused
                    && !_isRunning
                    && string.IsNullOrWhiteSpace(_draft)
                    && ComposerImages.Count == 0;
            }
        }

        /// <summary>空闲且不是继续态时显示普通发送键；暂停空输入时让位给「继续」。</summary>
        public bool ShowSendButton
        {
            get { return !_isRunning && !IsContinueMode; }
        }

        /// <summary>当前轮次正在跑、且尚未暂停时，组头右侧给出暂停按钮。</summary>
        public bool CanPauseSession
        {
            get { return _isRunning && HasSession && !_isPaused; }
        }

        private void SetPausedState(bool paused)
        {
            if (_isPaused == paused)
            {
                return;
            }

            _isPaused = paused;
            OnPropertyChanged(nameof(IsPaused));
            OnPropertyChanged(nameof(IsContinueMode));
            OnPropertyChanged(nameof(ShowSendButton));
            OnPropertyChanged(nameof(CanPauseSession));
            OnPropertyChanged(nameof(CanSend));
            OnPropertyChanged(nameof(ComposerPlaceholder));
            OnPropertyChanged(nameof(SendToolTip));
            CommandManager.InvalidateRequerySuggested();
        }

        public bool HasSession
        {
            get { return !string.IsNullOrEmpty(_sessionId); }
        }

        /// <summary>
        /// 计划模式：开启后只暴露只读工具，模型只调研并给出计划方案。
        /// 入口是权限菜单里的「计划模式」一行，不再是 `/` 命令；退出也只能由权限菜单切换。
        /// </summary>
        public bool IsPlanMode
        {
            get
            {
                IAgentSession session = CurrentSession;
                return session == null ? _pendingPlanMode : session.PlanMode;
            }
        }

        /// <summary>计划模式行的常驻文案；状态靠勾选与胶囊文字表达。</summary>
        public string PlanModeLabel
        {
            get { return "计划模式"; }
        }

        public string PlanModeToolTip
        {
            get
            {
                return IsPlanMode
                    ? "计划模式已开启：模型只读调研并给出计划方案，不会编辑或修改任何内容；再选一档权限即可回到可写"
                    : "开启计划模式：只调研并给出计划方案，不编辑文件、不修改任何内容";
            }
        }

        public bool HasWorkspace
        {
            get { return _workspace != null; }
        }

        /// <summary>
        /// 还没有消息时进入欢迎态；欢迎态的输入卡居中，发出一条消息后才落回底部。
        /// 这里不看草稿：开始输入时输入卡不能从中间跳到栏底。
        /// </summary>
        public bool IsEmpty
        {
            get { return Items.Count == 0; }
        }

        /// <summary>
        /// 重建「历史问答定位轨」：每条用户提问一枚短横，集合变化后由视图合并调用。
        /// 同一轮里答案正文继续流式增长不重建，悬停时用 <see cref="DescribeTurnResponse"/> 现取。
        /// 重建后按提问对象保留原来的高亮，滚动位置没动时短横不会闪。
        /// </summary>
        public void RefreshTurnRail()
        {
            UserChatItemViewModel activeUser = null;
            foreach (TurnRailItemViewModel previous in TurnRailItems)
            {
                if (previous.IsActive)
                {
                    activeUser = previous.User;
                    break;
                }
            }

            var rebuilt = new List<TurnRailItemViewModel>();
            foreach (ChatItemViewModel item in Items)
            {
                UserChatItemViewModel user = item as UserChatItemViewModel;
                if (user != null)
                {
                    rebuilt.Add(new TurnRailItemViewModel(user, rebuilt.Count + 1));
                }
            }

            bool sameShape = rebuilt.Count == TurnRailItems.Count;
            if (sameShape)
            {
                for (int index = 0; index < rebuilt.Count; index++)
                {
                    if (!ReferenceEquals(TurnRailItems[index].User, rebuilt[index].User))
                    {
                        sameShape = false;
                        break;
                    }
                }
            }

            if (!sameShape)
            {
                TurnRailItems.Clear();
                foreach (TurnRailItemViewModel item in rebuilt)
                {
                    TurnRailItems.Add(item);
                }
            }

            if (activeUser != null)
            {
                SetActiveTurn(activeUser);
            }

            OnPropertyChanged(nameof(HasTurnRail));
        }

        /// <summary>高亮某一轮提问：定位轨上只有一枚短横是 active；传 null 清掉高亮。</summary>
        public void SetActiveTurn(UserChatItemViewModel user)
        {
            foreach (TurnRailItemViewModel item in TurnRailItems)
            {
                item.IsActive = user != null && ReferenceEquals(item.User, user);
            }
        }

        /// <summary>定位轨悬停预览的提问文本：压成一行，继续请求显示「继续」。</summary>
        public string DescribeTurnPrompt(UserChatItemViewModel user)
        {
            if (user == null)
            {
                return string.Empty;
            }

            if (user.IsContinuation)
            {
                return "继续";
            }

            string text = Summarize(user.Text, 80);
            return text.Length == 0 ? "（空消息）" : text;
        }

        /// <summary>定位轨悬停预览的答案摘要：这一轮里最后一条有正文的助手消息。</summary>
        public string DescribeTurnResponse(UserChatItemViewModel user)
        {
            if (user == null)
            {
                return string.Empty;
            }

            int start = Items.IndexOf(user);
            if (start < 0)
            {
                return string.Empty;
            }

            string text = string.Empty;
            for (int index = start + 1; index < Items.Count; index++)
            {
                ChatItemViewModel item = Items[index];
                if (item is UserChatItemViewModel)
                {
                    break;
                }

                AssistantChatItemViewModel assistant = item as AssistantChatItemViewModel;
                if (assistant != null && assistant.HasVisibleText)
                {
                    text = assistant.Text;
                }
            }

            return Summarize(text, 180);
        }

        /// <summary>把多行文本压成一行摘要：空白折叠、按字符数截断并补省略号。</summary>
        private static string Summarize(string text, int max)
        {
            if (string.IsNullOrEmpty(text) || max <= 0)
            {
                return string.Empty;
            }

            var builder = new StringBuilder(Math.Min(text.Length, max + 8));
            bool pendingSpace = false;
            foreach (char c in text)
            {
                if (char.IsWhiteSpace(c))
                {
                    pendingSpace = builder.Length > 0;
                    continue;
                }

                if (pendingSpace)
                {
                    builder.Append(' ');
                    pendingSpace = false;
                }

                builder.Append(c);
                if (builder.Length > max)
                {
                    break;
                }
            }

            if (builder.Length > max)
            {
                return builder.ToString(0, max).TrimEnd() + "…";
            }

            return builder.ToString();
        }

        public bool IsRenaming
        {
            get { return _isRenaming; }
            private set { SetProperty(ref _isRenaming, value); }
        }

        public string RenameDraft
        {
            get { return _renameDraft; }
            set { SetProperty(ref _renameDraft, value); }
        }

        /// <summary>
        /// 新会话没有 <c>_sessionId</c> 也可以发送：首次发送会先创建并挂载会话。
        /// 只有当没有工作区或正在创建 / 发送时才禁用。
        /// </summary>
        public bool CanSend
        {
            get
            {
                // 子智能体会话只读：没有输入卡，也不能从这里发消息（docs/02 §20.2）。
                return _workspace != null
                    && !_isSubagentSession
                    && !_isBusy
                    && (_isPaused
                        || !string.IsNullOrWhiteSpace(_draft)
                        || ComposerImages.Count > 0);
            }
        }

        public bool HasRetryTarget
        {
            get
            {
                AssistantChatItemViewModel last = Items.OfType<AssistantChatItemViewModel>().LastOrDefault();
                return last != null && (last.IsFailed || last.IsInterrupted);
            }
        }

        public string ComposerHint
        {
            get { return "Enter 发送 · Shift+Enter 换行"; }
        }

        public string SessionSubtitle
        {
            get
            {
                if (!HasSession)
                {
                    return "从左栏选择会话，或新建一个";
                }

                return _workspace == null ? null : _workspace.Name;
            }
        }

        private IAgentSession CurrentSession
        {
            get
            {
                return _sessionId == null ? null : _app.Runtime.Find(_sessionId);
            }
        }

        /// <summary>
        /// 切换计划模式：已挂载的会话直接改运行时状态；还没发过消息的新会话先记住，
        /// 等首次发送创建会话时再应用。
        /// </summary>
        private void TogglePlanMode()
        {
            SetPlanMode(!IsPlanMode);
        }

        /// <summary>
        /// 权限菜单里的「计划模式」一行：已挂载的会话直接改运行时状态；还没发过消息的新会话先记住，
        /// 等首次发送创建会话时再应用。胶囊文字、图标与菜单勾选一起同步。
        /// </summary>
        public void SetPlanMode(bool active)
        {
            IAgentSession session = CurrentSession;
            if (session == null)
            {
                _pendingPlanMode = active;
            }
            else
            {
                session.SetPlanMode(active);
            }

            // 计划模式的状态只由输入卡的权限胶囊表达（图标 + 文字 + 勾选），
            // 标题行不再写“已进入计划模式 / 已回到工作模式”这类说明。
            SyncPlanModeSurface();
        }

        /// <summary>
        /// 计划模式的全部投影：开关文案、权限胶囊与菜单勾选。
        /// 切换会话、新建会话与收到 <see cref="PlanModeChangedEvent"/> 都走这里。
        /// </summary>
        private void SyncPlanModeSurface()
        {
            OnPropertyChanged(nameof(IsPlanMode));
            OnPropertyChanged(nameof(PlanModeLabel));
            OnPropertyChanged(nameof(PlanModeToolTip));
            OnPropertyChanged(nameof(SelectedPermissionLabel));
            OnPropertyChanged(nameof(SelectedPermissionIconKey));
            OnPropertyChanged(nameof(IsFullAccess));
            OnPropertyChanged(nameof(PermissionToolTip));
            SyncPermissionChoiceSelection();
            CommandManager.InvalidateRequerySuggested();
        }

        public void SetWorkspace(Workspace workspace)
        {
            bool sameWorkspace = ReferenceEquals(_workspace, workspace)
                || (_workspace != null
                    && workspace != null
                    && string.Equals(_workspace.Id, workspace.Id, StringComparison.Ordinal));
            if (sameWorkspace)
            {
                _workspace = workspace;
                OnPropertyChanged(nameof(ComposerPlaceholder));
                OnPropertyChanged(nameof(EmptyTitle));
                OnPropertyChanged(nameof(SendToolTip));
                return;
            }

            // 切换工作区时必须先断开旧会话；否则右栏还会挂着上一个工作区的 session，
            // 新工作区没有选中会话时看起来就像“新会话不能输入”。
            Detach();
            _workspace = workspace;
            ComposerTriggers.ResetWorkspace();

            // 换工作区时草稿里的引用可能指向旧工作区，连同图片附件一起清掉；
            // 只是切换会话则保留（同一工作区内的引用仍然有效）。
            Draft = string.Empty;
            ComposerImages.Clear();
            OnPropertyChanged(nameof(HasComposerImages));
            OnPropertyChanged(nameof(IsContinueMode));
            OnPropertyChanged(nameof(ShowSendButton));
            OnPropertyChanged(nameof(CanSend));
            OnPropertyChanged(nameof(Workspace));
            OnPropertyChanged(nameof(HasWorkspace));
            OnPropertyChanged(nameof(SessionSubtitle));
            OnPropertyChanged(nameof(ComposerPlaceholder));
            OnPropertyChanged(nameof(EmptyTitle));
            OnPropertyChanged(nameof(CanSend));
            OnPropertyChanged(nameof(SendToolTip));
            CommandManager.InvalidateRequerySuggested();
        }

        public async Task AttachAsync(Workspace workspace, string sessionId)
        {
            if (workspace == null || string.IsNullOrWhiteSpace(sessionId))
            {
                Detach();
                return;
            }

            if (_isAttached
                && ReferenceEquals(_workspace, workspace)
                && string.Equals(_sessionId, sessionId, StringComparison.Ordinal))
            {
                return;
            }

            int version = ++_attachVersion;
            DetachCore();
            _workspace = workspace;
            _sessionId = sessionId;
            RefreshSubagentFacts();

            try
            {
                AgentSessionOptions options = _app.CreateSessionOptions(
                    workspace,
                    sessionId,
                    _selectedModel == null ? null : _selectedModel.ProviderId,
                    _selectedModel == null ? null : _selectedModel.ModelId);
                options.PermissionMode = _permissionMode;
                IAgentSession session = await _app.Runtime.GetOrCreateAsync(options, CancellationToken.None);
                if (version != _attachVersion)
                {
                    return;
                }

                _pump = new SessionEventPump(session, _dispatcher, ApplyEvent, ApplySnapshot);
                AgentSessionSnapshot snapshot = _pump.Start();
                _isAttached = true;

                // 已存在的会话保留自己的权限档位；新会话按 options 的默认值创建。
                SetPermissionModeState(session.PermissionMode, false);

                // 新会话在“首次发送”前就打开了计划模式：会话创建后补上。
                if (_pendingPlanMode && !session.PlanMode)
                {
                    session.SetPlanMode(true);
                }

                _pendingPlanMode = false;
                SyncPlanModeSurface();

                // Start() 返回的就是它已经应用过的那份快照：这里只补标题 / 模型等附加字段，
                // 不再 Snapshot() 一次并把全部消息与 Markdown 重建第二遍。
                if (snapshot != null)
                {
                    SyncModelSelection(snapshot);
                }

                RefreshJobs();
            }
            catch (Exception exception)
            {
                if (version != _attachVersion)
                {
                    return;
                }

                _sessionId = null;
                _isAttached = false;
                if (_pump != null)
                {
                    _pump.Dispose();
                    _pump = null;
                }

                Items.Clear();
                _assistantItems.Clear();
                _toolCards.Clear();
                _groupOf.Clear();
                _thinkingRows.Clear();
                _openGroup = null;
                _turnUser = null;
                ApplySessionFlags(false, false);
                StatusText = "打开会话失败：" + exception.Message;
                _app.Logger.Error("conversation.attach", "打开会话失败。", exception);
            }

            OnPropertyChanged(nameof(Workspace));
            OnPropertyChanged(nameof(HasWorkspace));
            OnPropertyChanged(nameof(SessionId));
            OnPropertyChanged(nameof(HasSession));
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(IsSubagentSession));
            OnPropertyChanged(nameof(IsReadOnlySubagent));
            OnPropertyChanged(nameof(SubagentBreadcrumb));
            OnPropertyChanged(nameof(SubagentDisplayName));
            OnPropertyChanged(nameof(SessionSubtitle));
            OnPropertyChanged(nameof(CanSend));
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(ComposerPlaceholder));
            OnPropertyChanged(nameof(EmptyTitle));
            OnPropertyChanged(nameof(SendToolTip));
            CommandManager.InvalidateRequerySuggested();
        }

        public void Detach()
        {
            _attachVersion++;
            _pendingPlanMode = false;
            DetachCore();
        }

        private void DetachCore()
        {
            if (_pump != null)
            {
                _pump.Dispose();
                _pump = null;
            }

            _isAttached = false;
            _sessionId = null;
            _title = null;
            _isSubagentSession = false;
            _subagentParentSessionId = null;
            _subagentBreadcrumb = null;
            _subagentDisplayName = null;
            _noticeMessages.Clear();
            ClearJobs();
            Items.Clear();
            _userItems.Clear();
            _noticeMessages.Clear();
            _assistantItems.Clear();
            _toolCards.Clear();
            _groupOf.Clear();
            _thinkingRows.Clear();
            _turnChangeCards.Clear();
            _openGroup = null;
            _turnUser = null;
            IsRunning = false;
            SetPausedState(false);
            StatusText = null;
            ApplyQueue(null);
            // 权限是会话级状态：离开会话就回到安全默认，避免下一段新会话继承完全权限。
            SetPermissionModeState(PermissionMode.WorkspaceWrite, false);
            ComposerDock.Reset();
            ComposerTriggers.Reset();
            ApplySessionFlags(false, false);
            OnPropertyChanged(nameof(SessionId));
            OnPropertyChanged(nameof(HasSession));
            SyncPlanModeSurface();
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(CanSend));
            OnPropertyChanged(nameof(IsContinueMode));
            OnPropertyChanged(nameof(ShowSendButton));
            OnPropertyChanged(nameof(SendToolTip));
        }

        public async Task NewSessionAsync()
        {
            if (_isBusy)
            {
                return;
            }

            if (_workspace == null)
            {
                StatusText = "请先在左栏新建或选择工作区。";
                return;
            }

            // 已经站在一个空会话上时，新建只会制造重复空记录；把焦点交还输入框。
            if (HasSession && Items.Count == 0 && !IsRunning)
            {
                FocusComposer();
                return;
            }

            _isBusy = true;
            OnPropertyChanged(nameof(CanSend));
            CommandManager.InvalidateRequerySuggested();
            try
            {
                string sessionId = NewSessionId();
                await AttachAsync(_workspace, sessionId);
                if (!HasSession)
                {
                    return;
                }

                // 记下这个空白会话：没发消息就切走时自动丢弃，不再留下“新会话”空记录。
                _pendingNewSessionId = sessionId;
                _pendingNewWorkspace = _workspace;

                // 新建会话不播状态：欢迎态本身就是“已经建好了”，输入卡里不该出现任何提示。
                SessionListChanged?.Invoke(this, EventArgs.Empty);
                FocusComposer();
            }
            finally
            {
                _isBusy = false;
                OnPropertyChanged(nameof(CanSend));
                CommandManager.InvalidateRequerySuggested();
            }
        }

        /// <summary>“新建会话”创建、还没有发送过消息的当前会话。</summary>
        public bool HasPendingNewSession
        {
            get { return _pendingNewSessionId != null; }
        }

        /// <summary>
        /// 丢弃由“新建会话”创建、还没发送任何消息的会话（关停运行时并删除 JSONL 与索引项）。
        /// 发送第一条消息后不再丢弃；调用方负责在切换完成后刷新该工作区的会话列表。
        /// </summary>
        /// <returns>被删除空白会话所属的工作区；没有删除时返回 null。</returns>
        public async Task<Workspace> DiscardPendingNewSessionAsync()
        {
            string pendingId = _pendingNewSessionId;
            Workspace pendingWorkspace = _pendingNewWorkspace;
            ClearPendingNewSession();

            if (string.IsNullOrEmpty(pendingId) || pendingWorkspace == null)
            {
                return null;
            }

            try
            {
                IAgentSession pending = _app.Runtime.Find(pendingId);
                if (pending != null)
                {
                    await pending.CancelAsync(true, CancellationToken.None);
                    using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
                    {
                        try
                        {
                            await pending.WaitForIdleAsync(timeout.Token);
                        }
                        catch (OperationCanceledException)
                        {
                        }
                    }
                }

                await _app.Runtime.CloseAsync(pendingId, CancellationToken.None);
                await _app.GetStore(pendingWorkspace).DeleteAsync(pendingId, CancellationToken.None);

                if (string.Equals(_sessionId, pendingId, StringComparison.Ordinal))
                {
                    Detach();
                }

                return pendingWorkspace;
            }
            catch (Exception exception)
            {
                _app.Logger.Error("conversation.pending-session", "丢弃空白新会话失败。", exception);
                return null;
            }
        }

        private void ClearPendingNewSession()
        {
            _pendingNewSessionId = null;
            _pendingNewWorkspace = null;
        }

        /// <summary>
        /// 用会话排队区的权威快照重绘队列条。按消息 id 复用行对象，状态变化（普通排队 → 已插入）
        /// 不会让整行重新解码图片；条数变化只在数量文案与展开态上体现。
        /// </summary>
        public void ApplyQueue(IReadOnlyList<AgentQueuedInput> inputs)
        {
            List<AgentQueuedInput> items = inputs == null
                ? new List<AgentQueuedInput>()
                : new List<AgentQueuedInput>(inputs);

            var existing = new Dictionary<string, QueuedPromptViewModel>(StringComparer.Ordinal);
            foreach (QueuedPromptViewModel item in _queuedPrompts)
            {
                existing[item.MessageId] = item;
            }

            _queuedPrompts.Clear();

            foreach (AgentQueuedInput input in items)
            {
                if (input == null || string.IsNullOrEmpty(input.MessageId))
                {
                    continue;
                }

                QueuedPromptViewModel row;
                if (existing.TryGetValue(input.MessageId, out row))
                {
                    existing.Remove(input.MessageId);
                    row.Apply(input);
                }
                else
                {
                    row = new QueuedPromptViewModel(input);
                }

                row.ShowSeparator = _queuedPrompts.Count > 0;
                _queuedPrompts.Add(row);
            }

            // 排队从多条变成一条 / 空时自动收起，避免留下一个没有列表的展开头。
            if (_queuedPrompts.Count <= 1)
            {
                IsQueueExpanded = false;
            }

            bool single = _queuedPrompts.Count == 1;
            foreach (QueuedPromptViewModel row in _queuedPrompts)
            {
                row.ShowLead = single;
            }

            OnPropertyChanged(nameof(HasQueuedPrompts));
            OnPropertyChanged(nameof(HasMultipleQueuedPrompts));
            OnPropertyChanged(nameof(QueuedPromptCount));
            OnPropertyChanged(nameof(QueuedPromptsHeader));
            OnPropertyChanged(nameof(QueuedPromptsAutomationName));
            OnPropertyChanged(nameof(ShowQueuedPromptRows));
            CommandManager.InvalidateRequerySuggested();
        }

        private void ToggleQueue()
        {
            if (_queuedPrompts.Count <= 1)
            {
                IsQueueExpanded = false;
                return;
            }

            IsQueueExpanded = !_isQueueExpanded;
        }

        /// <summary>时间线已经拿到这条用户消息：队列条上的回执行同步移除。</summary>
        private void RemoveQueuedRow(string messageId)
        {
            if (string.IsNullOrEmpty(messageId))
            {
                return;
            }

            for (int i = _queuedPrompts.Count - 1; i >= 0; i--)
            {
                if (!string.Equals(_queuedPrompts[i].MessageId, messageId, StringComparison.Ordinal))
                {
                    continue;
                }

                _queuedPrompts.RemoveAt(i);
                bool single = _queuedPrompts.Count == 1;
                for (int j = 0; j < _queuedPrompts.Count; j++)
                {
                    _queuedPrompts[j].ShowSeparator = j > 0;
                    _queuedPrompts[j].ShowLead = single;
                }

                if (_queuedPrompts.Count <= 1)
                {
                    IsQueueExpanded = false;
                }

                OnPropertyChanged(nameof(HasQueuedPrompts));
                OnPropertyChanged(nameof(HasMultipleQueuedPrompts));
                OnPropertyChanged(nameof(QueuedPromptCount));
                OnPropertyChanged(nameof(QueuedPromptsHeader));
                OnPropertyChanged(nameof(QueuedPromptsAutomationName));
                OnPropertyChanged(nameof(ShowQueuedPromptRows));
                CommandManager.InvalidateRequerySuggested();
                return;
            }
        }

        /// <summary>进入某条排队消息的行内编辑；同一时刻只允许编辑一行。</summary>
        public void BeginQueuedPromptEdit(QueuedPromptViewModel item)
        {
            if (item == null)
            {
                return;
            }

            foreach (QueuedPromptViewModel row in _queuedPrompts)
            {
                if (!ReferenceEquals(row, item))
                {
                    row.CancelEdit();
                }
            }

            item.BeginEdit();
        }

        /// <summary>保存排队消息的新文字；失败时留在编辑态并给出提示。</summary>
        public Task SaveQueuedPromptEditAsync(QueuedPromptViewModel item)
        {
            IAgentSession session = CurrentSession;
            if (item == null || session == null)
            {
                return Task.CompletedTask;
            }

            string text = (item.EditText ?? string.Empty).Trim();
            if (text.Length == 0)
            {
                StatusText = "排队消息不能为空。";
                return Task.CompletedTask;
            }

            try
            {
                if (!session.UpdateQueuedInput(item.MessageId, text))
                {
                    StatusText = "这条消息已经开始执行，无法编辑。";
                    item.CancelEdit();
                }
                else
                {
                    item.EndEdit();
                }

                ApplyQueue(session.GetQueuedInputs());
            }
            catch (Exception exception)
            {
                AddNotice("修改失败", exception.Message, true);
            }

            return Task.CompletedTask;
        }

        public void CancelQueuedPromptEdit(QueuedPromptViewModel item)
        {
            if (item != null)
            {
                item.CancelEdit();
            }
        }

        /// <summary>撤回一条还没开始执行的排队消息；会话侧会把它从收件箱移除。</summary>
        public Task RemoveQueuedPromptAsync(QueuedPromptViewModel item)
        {
            IAgentSession session = CurrentSession;
            if (item == null || session == null || item.IsSteering)
            {
                return Task.CompletedTask;
            }

            try
            {
                if (!session.RemoveQueuedInput(item.MessageId))
                {
                    StatusText = "这条消息已经开始执行，无法撤回。";
                }

                ApplyQueue(session.GetQueuedInputs());
            }
            catch (Exception exception)
            {
                AddNotice("撤回失败", exception.Message, true);
            }

            return Task.CompletedTask;
        }

        /// <summary>把排队消息人工插到当前轮次的下一步（DSH 的 steer）。</summary>
        public Task SteerQueuedPromptAsync(QueuedPromptViewModel item)
        {
            IAgentSession session = CurrentSession;
            if (item == null || session == null || item.IsSteering)
            {
                return Task.CompletedTask;
            }

            if (!IsRunning)
            {
                StatusText = "当前没有正在执行的轮次，消息会按普通排队依次发送。";
                return Task.CompletedTask;
            }

            try
            {
                if (!session.SteerQueuedInput(item.MessageId))
                {
                    StatusText = "这条消息已经开始执行，无法插入。";
                }

                ApplyQueue(session.GetQueuedInputs());
            }
            catch (Exception exception)
            {
                AddNotice("插入失败", exception.Message, true);
            }

            return Task.CompletedTask;
        }

        private AgentInput BuildInput(
            string clientId,
            string text,
            IReadOnlyList<ComposerImageAttachment> images,
            bool isContinuation = false)
        {
            var blocks = new List<AgentContentBlock>();
            if (!isContinuation)
            {
                blocks.Add(new AgentContentBlock { Type = "text", Text = text });
            }

            if (images != null)
            {
                foreach (ComposerImageAttachment image in images)
                {
                    blocks.Add(new AgentContentBlock
                    {
                        Type = "image",
                        MimeType = image.MimeType,
                        Data = image.Base64Data
                    });
                }
            }

            return new AgentInput
            {
                ClientMessageId = clientId,
                IsContinuation = isContinuation,
                Blocks = blocks,
                ProviderId = _selectedModel == null ? null : _selectedModel.ProviderId,
                ModelId = _selectedModel == null ? null : _selectedModel.ModelId
            };
        }

        public async Task SendAsync()
        {
            if (_isBusy)
            {
                return;
            }

            string text = (_draft ?? string.Empty).Trim();
            bool continueSession = IsContinueMode;

            // 「继续」不写任何文字：DSH 的手动继续也是发一条空 user/message，
            // 由它开新一轮，模型看到的上下文与暂停前一致。
            if (continueSession)
            {
                text = string.Empty;
            }

            if (text.Length == 0 && ComposerImages.Count == 0 && !continueSession)
            {
                return;
            }

            if (_workspace == null)
            {
                StatusText = "请先在左栏新建或选择工作区。";
                return;
            }

            if (_app.Models.Models.Count == 0)
            {
                StatusText = "尚未配置模型，请在“功能设置 > 模型”中添加供应商和模型。";
                return;
            }

            // 正在执行时发送不再把气泡直接插进消息流：先进入会话收件箱，在输入卡上方等。
            IAgentSession running = CurrentSession;
            bool queueWhileRunning = running != null && IsRunning && !IsPaused;
            if (queueWhileRunning && QueuedPromptCount >= 4)
            {
                StatusText = "最多排队 4 条消息，先停止当前回答。";
                return;
            }

            _isBusy = true;
            _isSending = true;
            OnPropertyChanged(nameof(CanSend));
            CommandManager.InvalidateRequerySuggested();

            // 发送前把附件钉住：清空草稿会连带清掉 ComposerImages，回调里不能再读集合。
            var outgoingImages = ComposerImages.ToList();
            UserChatItemViewModel optimistic = null;
            string clientId = null;

            try
            {
                // 新会话：先创建并挂载，成功后才清空草稿。创建失败时保留用户输入。
                if (_sessionId == null)
                {
                    string sessionId = NewSessionId();
                    await AttachAsync(_workspace, sessionId);
                    if (_sessionId == null)
                    {
                        return;
                    }

                    SessionListChanged?.Invoke(this, EventArgs.Empty);
                }

                IAgentSession session = CurrentSession;
                if (session == null)
                {
                    StatusText = "会话尚未就绪，请重试。";
                    return;
                }

                clientId = "m_" + Guid.NewGuid().ToString("N").Substring(0, 12);
                AgentInput input = BuildInput(clientId, text, outgoingImages, continueSession);

                if (queueWhileRunning)
                {
                    // 排队：气泡不出现、执行过程组不在这里收尾；等轮次结束（或人工插入后
                    // 到步骤边界）时由会话发布 MessageStarted，消息才会按落盘顺序进入消息流。
                    ComposerTriggers.Close(false);
                    Draft = string.Empty;
                    await session.SendAsync(input, AgentSendMode.Queue, CancellationToken.None);
                    ApplyQueue(session.GetQueuedInputs());

                    ComposerImages.Clear();
                    OnPropertyChanged(nameof(HasComposerImages));
                    OnPropertyChanged(nameof(IsContinueMode));
                    OnPropertyChanged(nameof(ShowSendButton));
                    OnPropertyChanged(nameof(CanSend));
                    FocusComposer();
                    return;
                }

                if (continueSession)
                {
                    // 继续同样不插气泡：这一轮由会话落下的空用户消息当锚点，
                    // 消息流里只出现一行轻量的继续记录与新的执行过程组。
                    ComposerTriggers.Close(false);
                    Draft = string.Empty;
                    await session.SendAsync(input, AgentSendMode.Queue, CancellationToken.None);
                    IsRunning = true;
                    SetPausedState(false);

                    ComposerImages.Clear();
                    OnPropertyChanged(nameof(HasComposerImages));
                    OnPropertyChanged(nameof(IsContinueMode));
                    OnPropertyChanged(nameof(ShowSendButton));
                    OnPropertyChanged(nameof(CanSend));
                    FocusComposer();
                    return;
                }

                optimistic = new UserChatItemViewModel(clientId, text, _clock(), _clipboard);
                optimistic.SetImages(outgoingImages);
                CloseProcessGroup(true, optimistic.Timestamp);
                Items.Add(optimistic);
                _userItems[clientId] = optimistic;
                ComposerTriggers.Close(false);
                Draft = string.Empty;
                OnPropertyChanged(nameof(IsEmpty));

                await session.SendAsync(input, AgentSendMode.Queue, CancellationToken.None);
                IsRunning = true;
                SetPausedState(false);

                ComposerImages.Clear();
                OnPropertyChanged(nameof(HasComposerImages));
                OnPropertyChanged(nameof(IsContinueMode));
                OnPropertyChanged(nameof(ShowSendButton));
                OnPropertyChanged(nameof(CanSend));

                // 已经发出消息，这个会话不再是“还没操作的空白新会话”。
                if (string.Equals(_pendingNewSessionId, _sessionId, StringComparison.Ordinal))
                {
                    ClearPendingNewSession();
                }

                FocusComposer();
            }
            catch (AgentRunException exception)
            {
                RollbackOptimistic(optimistic, clientId);
                RestoreDraft(text);
                AddNotice("发送失败", exception.Error == null ? exception.Message : exception.Error.Message, true);
            }
            catch (Exception exception)
            {
                RollbackOptimistic(optimistic, clientId);
                RestoreDraft(text);
                AddNotice("发送失败", exception.Message, true);
            }
            finally
            {
                _isBusy = false;
                _isSending = false;
                OnPropertyChanged(nameof(CanSend));
                OnPropertyChanged(nameof(IsEmpty));
                CommandManager.InvalidateRequerySuggested();
            }
        }

        private void RollbackOptimistic(UserChatItemViewModel optimistic, string clientId)
        {
            if (optimistic == null)
            {
                return;
            }

            Items.Remove(optimistic);
            if (clientId != null)
            {
                _userItems.Remove(clientId);
            }
        }

        /// <summary>失败时只在用户没有继续输入时还原草稿，避免覆盖刚敲的内容。</summary>
        private void RestoreDraft(string text)
        {
            if (string.IsNullOrWhiteSpace(Draft))
            {
                Draft = text;
            }
        }

        // ---------------------------------------------------------------
        // 输入框触发（/ 与 @）与引用附件
        // ---------------------------------------------------------------

        /// <summary>用户把文件拖进输入框 / 选完 `+` 之后要求把引用 chip 插进编辑器。</summary>
        public event EventHandler<ComposerMentionsEventArgs> MentionInsertRequested;

        /// <summary>草稿或光标变化：重新跑一次触发检测。</summary>
        public void TrackComposer(string text, int caret)
        {
            ComposerTriggers.Track(text, caret);
        }

        /// <summary>
        /// 编辑器内容变化后同步引用集合：删掉 chip 的图片不再随消息发送。
        /// 发送期间不清，避免清空草稿时把还没交付的附件一起丢掉。
        /// </summary>
        public void SyncComposerMentions(IReadOnlyList<ComposerMention> mentions)
        {
            if (_isSending || ComposerImages.Count == 0)
            {
                return;
            }

            var live = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (mentions != null)
            {
                foreach (ComposerMention mention in mentions)
                {
                    if (mention != null && !string.IsNullOrEmpty(mention.RelativePath))
                    {
                        live.Add(mention.RelativePath);
                    }
                }
            }

            bool changed = false;
            for (int i = ComposerImages.Count - 1; i >= 0; i--)
            {
                if (!live.Contains(ComposerImages[i].RelativePath))
                {
                    ComposerImages.RemoveAt(i);
                    changed = true;
                }
            }

            if (changed)
            {
                OnPropertyChanged(nameof(HasComposerImages));
                OnPropertyChanged(nameof(IsContinueMode));
                OnPropertyChanged(nameof(ShowSendButton));
                OnPropertyChanged(nameof(CanSend));
                CommandManager.InvalidateRequerySuggested();
            }
        }

        /// <summary>
        /// 把磁盘路径变成可插入的引用。图片会同时读成附件；工作区外的路径直接拒绝。
        /// </summary>
        public bool TryCreateComposerMention(
            string fullPath,
            out ComposerMention mention,
            out string error)
        {
            mention = null;
            error = null;

            if (string.IsNullOrWhiteSpace(fullPath))
            {
                error = "路径为空。";
                return false;
            }

            string root = _workspace == null ? null : _workspace.Path;
            if (string.IsNullOrWhiteSpace(root))
            {
                error = "还没有选择工作区。";
                return false;
            }

            string full;
            string rootFull;
            try
            {
                full = System.IO.Path.GetFullPath(fullPath);
                rootFull = System.IO.Path.GetFullPath(root)
                    .TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
            }
            catch (Exception exception)
            {
                error = "路径不合法：" + exception.Message;
                return false;
            }

            if (!full.StartsWith(rootFull + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                error = "只能引用当前工作区内的文件。";
                return false;
            }

            string relative = full.Substring(rootFull.Length + 1).Replace('\\', '/');
            bool isDirectory = System.IO.Directory.Exists(full);
            if (!isDirectory && !System.IO.File.Exists(full))
            {
                error = "文件不存在或已被移动。";
                return false;
            }

            if (MentionFormatter.Format(relative, isDirectory, false) == null)
            {
                error = "这个路径含有无法在输入框里表达的字符。";
                return false;
            }

            ComposerMentionKind kind = isDirectory
                ? ComposerMentionKind.Folder
                : (MentionFormatter.IsImagePath(relative) ? ComposerMentionKind.Image : ComposerMentionKind.File);

            if (kind == ComposerMentionKind.Image)
            {
                if (ComposerImages.Count >= ImageAttachmentPolicy.MaxImagesPerMessage)
                {
                    error = "一条消息最多携带 " + ImageAttachmentPolicy.MaxImagesPerMessage + " 张图片。";
                    return false;
                }

                ComposerImageAttachment attachment;
                if (!ImageAttachmentLoader.TryLoad(full, relative, out attachment, out error))
                {
                    return false;
                }

                AddComposerImage(attachment);
            }

            mention = new ComposerMention
            {
                RelativePath = relative,
                FullPath = full,
                DisplayName = MentionFormatter.GetDisplayName(relative, isDirectory),
                ParentPath = MentionFormatter.GetParentPath(relative),
                Kind = kind
            };

            return true;
        }

        /// <summary>加入一张图片附件；同一 SHA-256 只保留一份。</summary>
        public void AddComposerImage(ComposerImageAttachment image)
        {
            if (image == null)
            {
                return;
            }

            foreach (ComposerImageAttachment existing in ComposerImages)
            {
                if (!string.IsNullOrEmpty(existing.Sha256)
                    && string.Equals(existing.Sha256, image.Sha256, StringComparison.Ordinal))
                {
                    return;
                }
            }

            ComposerImages.Add(image);
            OnPropertyChanged(nameof(HasComposerImages));
            OnPropertyChanged(nameof(IsContinueMode));
            OnPropertyChanged(nameof(ShowSendButton));
            OnPropertyChanged(nameof(CanSend));
            CommandManager.InvalidateRequerySuggested();
        }

        /// <summary>`@` 选中图片文件后把内容读成附件；失败只提示，引用 chip 仍可保留。</summary>
        public bool AttachImageForMention(ComposerMention mention)
        {
            if (mention == null || mention.Kind != ComposerMentionKind.Image)
            {
                return false;
            }

            if (ComposerImages.Count >= ImageAttachmentPolicy.MaxImagesPerMessage)
            {
                AddNotice(
                    "无法添加图片",
                    "一条消息最多携带 " + ImageAttachmentPolicy.MaxImagesPerMessage + " 张图片。",
                    true);
                return false;
            }

            string full = mention.FullPath;
            if (string.IsNullOrEmpty(full) && _workspace != null)
            {
                full = System.IO.Path.Combine(
                    _workspace.Path,
                    mention.RelativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));
            }

            ComposerImageAttachment attachment;
            string error;
            if (!ImageAttachmentLoader.TryLoad(full, mention.RelativePath, out attachment, out error))
            {
                AddNotice("无法添加图片", error, true);
                return false;
            }

            mention.FullPath = full;
            AddComposerImage(attachment);
            return true;
        }

        /// <summary>`+` 按钮：系统文件选择器 → 逐个插入引用 chip。</summary>
        public async Task AttachFilesAsync()
        {
            if (_workspace == null)
            {
                StatusText = "请先在左栏选择工作区。";
                return;
            }

            if (_filePicker == null)
            {
                return;
            }

            IReadOnlyList<string> paths = _filePicker.PickFiles(
                "添加文件或图片",
                _workspace.Path,
                "所有文件|*.*");

            if (paths == null || paths.Count == 0)
            {
                return;
            }

            var mentions = new List<ComposerMention>();
            foreach (string path in paths)
            {
                ComposerMention mention;
                string error;
                if (TryCreateComposerMention(path, out mention, out error))
                {
                    mentions.Add(mention);
                }
                else if (!string.IsNullOrEmpty(error))
                {
                    AddNotice("无法添加", error, true);
                }
            }

            await Task.Yield();

            EventHandler<ComposerMentionsEventArgs> handler = MentionInsertRequested;
            if (mentions.Count > 0 && handler != null)
            {
                handler(this, new ComposerMentionsEventArgs(mentions));
            }
        }

        /// <summary>视图在菜单选中命令后调用；计划模式不在这里。</summary>
        public void ExecuteComposerCommand(ComposerCommand command)
        {
            if (command == null)
            {
                return;
            }

            switch (command.Kind)
            {
                case ComposerCommandKind.Compact:
                    FireAndForget(CompactConversationAsync());
                    break;
            }
        }

        /// <summary>
        /// `/compact`：请当前模型把较早的对话压成摘要，之后只把摘要与最近消息送进上下文。
        /// 运行中不允许压缩，避免和正在进行的轮次抢历史。
        /// </summary>
        public async Task CompactConversationAsync()
        {
            IAgentSession session = CurrentSession;
            if (session == null)
            {
                AddNotice("无法压缩", "这个会话还没有任何对话。", true);
                return;
            }

            if (IsRunning)
            {
                AddNotice("无法压缩", "请等这一轮回答结束，或在停止后再压缩。", true);
                return;
            }

            StatusText = "正在压缩对话…";
            try
            {
                AgentCompactionResult result = await session.CompactAsync(CancellationToken.None);
                if (result != null && result.Succeeded)
                {
                    string body = "已把较早的 " + result.CoveredMessages + " 条消息收进摘要。";
                    if (!string.IsNullOrWhiteSpace(result.Summary))
                    {
                        body += Environment.NewLine + SummarizeForNotice(result.Summary);
                    }

                    AddNotice("已压缩对话", body, false);
                }
                else
                {
                    AddNotice(
                        "压缩失败",
                        result == null ? "模型没有返回摘要。" : result.Error,
                        true);
                }
            }
            catch (Exception exception)
            {
                AddNotice("压缩失败", exception.Message, true);
            }
            finally
            {
                StatusText = null;
            }
        }

        private static string SummarizeForNotice(string summary)
        {
            string text = (summary ?? string.Empty).Trim();
            if (text.Length > 180)
            {
                text = text.Substring(0, 180).TrimEnd() + "…";
            }

            return text;
        }

        public sealed class ComposerMentionsEventArgs : EventArgs
        {
            public ComposerMentionsEventArgs(IReadOnlyList<ComposerMention> mentions)
            {
                Mentions = mentions ?? new List<ComposerMention>();
            }

            public IReadOnlyList<ComposerMention> Mentions { get; private set; }
        }

        private static string NewSessionId()
        {
            return "s_" + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "_"
                + Guid.NewGuid().ToString("N").Substring(0, 6);
        }

        private void FocusComposer()
        {
            _dispatcher.BeginInvoke(new Action(FocusComposerRequested), DispatcherPriority.Input);
        }

        public async Task StopAsync()
        {
            IAgentSession session = CurrentSession;
            if (session == null)
            {
                IsRunning = false;
                ApplyQueue(null);
                return;
            }

            try
            {
                await session.CancelAsync(true, CancellationToken.None);
            }
            catch (Exception)
            {
            }

            IsRunning = false;
            ApplyQueue(null);
            StatusText = "已停止";
        }

        /// <summary>
        /// 组头右侧的「暂停」：取消当前轮次并把会话落成暂停态。与「停止」的区别是
        /// 暂停会保留「继续」入口，下一次发送（或点继续）自动恢复。
        /// </summary>
        public async Task PauseSessionAsync()
        {
            IAgentSession session = CurrentSession;
            if (session == null)
            {
                return;
            }

            try
            {
                await session.PauseAsync(true, CancellationToken.None);
                SetPausedState(true);
                ApplyQueue(null);
            }
            catch (Exception exception)
            {
                AddNotice("暂停失败", exception.Message, true);
            }
        }

        public async Task RetryLastAsync()
        {
            IAgentSession session = CurrentSession;
            if (session == null)
            {
                return;
            }

            AssistantChatItemViewModel assistant = Items.OfType<AssistantChatItemViewModel>().LastOrDefault();
            if (assistant == null)
            {
                return;
            }

            await RetryAsync(assistant);
        }

        public async Task RetryAsync(AssistantChatItemViewModel assistant)
        {
            IAgentSession session = CurrentSession;
            if (session == null || assistant == null)
            {
                return;
            }

            int index = Items.IndexOf(assistant);
            ProcessThinkingViewModel thinkingRow;
            if (index > 0 && _thinkingRows.TryGetValue(assistant, out thinkingRow))
            {
                int thinkingIndex = Items.IndexOf(thinkingRow);
                if (thinkingIndex >= 0 && thinkingIndex < index)
                {
                    index = thinkingIndex;
                }
            }

            if (index >= 0)
            {
                // 过程组可能在删除成员时同步移除组头；每轮重算目标下标，别按旧 count 删到别人。
                while (index >= 0 && Items.Count > index)
                {
                    ChatItemViewModel item = Items[Items.Count - 1];
                    Items.RemoveAt(Items.Count - 1);
                    Untrack(item);
                    index = Items.IndexOf(assistant);
                }
            }

            try
            {
                await session.RetryAsync(assistant.Id, CancellationToken.None);
                IsRunning = true;
                StatusText = "正在重试…";
            }
            catch (Exception exception)
            {
                AddNotice("重试失败", exception.Message, true);
            }

            OnPropertyChanged(nameof(IsEmpty));
        }

        public async Task CommitRenameAsync()
        {
            IsRenaming = false;
            string title = (_renameDraft ?? string.Empty).Trim();
            if (title.Length == 0 || _sessionId == null)
            {
                return;
            }

            IAgentSession session = CurrentSession;
            if (session == null)
            {
                return;
            }

            try
            {
                await session.RenameAsync(title, CancellationToken.None);
                _title = title;
                OnPropertyChanged(nameof(Title));
                SessionListChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception exception)
            {
                StatusText = "重命名失败：" + exception.Message;
            }
        }

        public async Task DeleteAsync()
        {
            if (_sessionId == null || _workspace == null)
            {
                return;
            }

            if (_dialogs != null && !_dialogs.Confirm(
                "删除会话",
                "删除后本会话的 JSONL 记录会从工作区移除，无法恢复。",
                "删除",
                "取消"))
            {
                return;
            }

            string sessionId = _sessionId;
            try
            {
                IAgentSession session = CurrentSession;
                if (session != null)
                {
                    await session.CancelAsync(true, CancellationToken.None);
                    using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
                    {
                        try
                        {
                            await session.WaitForIdleAsync(timeout.Token);
                        }
                        catch (OperationCanceledException)
                        {
                        }
                    }
                }

                await _app.Runtime.CloseAsync(sessionId, CancellationToken.None);
                await _app.GetStore(_workspace).DeleteAsync(sessionId, CancellationToken.None);
                if (string.Equals(_pendingNewSessionId, sessionId, StringComparison.Ordinal))
                {
                    ClearPendingNewSession();
                }

                Detach();
                SessionListChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception exception)
            {
                AddNotice("删除失败", exception.Message, true);
            }
        }

        public async Task ExportAsync()
        {
            if (_sessionId == null || _workspace == null)
            {
                return;
            }

            string target = _folderPicker.PickFolder("选择导出文件夹", _workspace.Path);
            if (string.IsNullOrWhiteSpace(target))
            {
                return;
            }

            try
            {
                ConversationTranscript transcript = await _app.GetStore(_workspace)
                    .LoadAsync(_sessionId, CancellationToken.None);

                if (transcript == null)
                {
                    StatusText = "会话内容为空，无法导出。";
                    return;
                }

                string file = _app.Exporter.ExportSessionMarkdown(transcript, _workspace.Path, target);
                StatusText = "已导出 " + System.IO.Path.GetFileName(file);
                Process.Start("explorer.exe", "/select,\"" + file + "\"");
            }
            catch (Exception exception)
            {
                AddNotice("导出失败", exception.Message, true);
            }
        }

        /// <summary>左栏重命名后同步右栏标题；只处理当前会话。</summary>
        public void ApplySessionTitle(string sessionId, string title)
        {
            if (string.IsNullOrEmpty(sessionId)
                || !string.Equals(_sessionId, sessionId, StringComparison.Ordinal))
            {
                return;
            }

            _title = title;
            OnPropertyChanged(nameof(Title));

            // 左栏直接改的是存储；同步给运行中的会话，避免首条消息自动标题覆盖。
            IAgentSession session = CurrentSession;
            if (session == null)
            {
                return;
            }

            try
            {
                session.RenameAsync(title, CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (Exception exception)
            {
                StatusText = "重命名保存失败：" + exception.Message;
            }
        }

        public void FocusComposerRequested()
        {
            ComposerFocusRequested?.Invoke(this, EventArgs.Empty);
        }

        public event EventHandler ComposerFocusRequested;

        public void Dispose()
        {
            _markdownTimer.Stop();
            _markdownTimer.Tick -= OnMarkdownTick;
            _clockTimer.Stop();
            _clockTimer.Tick -= OnClockTick;
            _app.ProvidersChanged -= OnProvidersChanged;
            Detach();
        }

        // ---------------------------------------------------------------
        // 事件应用
        // ---------------------------------------------------------------

        /// <summary>压缩边界落在第几条消息之后：优先按 id 定位，旧记录退回条数。</summary>
        private static int ResolveCompactionBoundary(
            AgentCompaction compaction,
            IReadOnlyList<AgentMessage> messages)
        {
            if (compaction == null)
            {
                return -1;
            }

            if (!string.IsNullOrEmpty(compaction.LastCoveredMessageId))
            {
                for (int i = 0; i < messages.Count; i++)
                {
                    if (messages[i] != null
                        && string.Equals(messages[i].Id, compaction.LastCoveredMessageId, StringComparison.Ordinal))
                    {
                        return i + 1;
                    }
                }
            }

            int covered = compaction.CoveredMessages;
            if (covered <= 0)
            {
                return 0;
            }

            return covered > messages.Count ? messages.Count : covered;
        }

        private void AddCompactionItem(AgentCompaction compaction)
        {
            if (compaction == null)
            {
                return;
            }

            DateTimeOffset at = compaction.CompactedAt == default(DateTimeOffset)
                ? DateTimeOffset.Now
                : compaction.CompactedAt;
            Items.Add(new CompactionChatItemViewModel(compaction.CoveredMessages, compaction.Summary, at));
            OnPropertyChanged(nameof(IsEmpty));
        }

        private static Dictionary<int, TurnChanges> IndexTurnChanges(IReadOnlyList<TurnChanges> source)
        {
            var map = new Dictionary<int, TurnChanges>();
            if (source == null)
            {
                return map;
            }

            foreach (TurnChanges changes in source)
            {
                if (changes != null && changes.Turn > 0 && changes.Total > 0)
                {
                    map[changes.Turn] = changes;
                }
            }

            return map;
        }

        /// <summary>
        /// 插一张改动卡片。同一轮已经有卡片时原地替换（重试后会再统计一次），
        /// 没有时接在消息流末尾。
        /// </summary>
        private void AddTurnChangesCard(TurnChanges changes)
        {
            if (changes == null || changes.Total <= 0)
            {
                return;
            }

            int index = -1;
            TurnChangesChatItemViewModel existing;
            if (_turnChangeCards.TryGetValue(changes.Turn, out existing))
            {
                index = Items.IndexOf(existing);
                existing.OpenRequested -= OnTurnChangeOpenRequested;
                existing.RevealRequested -= OnTurnChangeRevealRequested;
                if (index >= 0)
                {
                    Items.RemoveAt(index);
                }
            }

            TurnChangesChatItemViewModel card = CreateTurnChangesCard(changes);
            _turnChangeCards[changes.Turn] = card;

            if (index >= 0 && index <= Items.Count)
            {
                Items.Insert(index, card);
            }
            else
            {
                Items.Add(card);
            }

            OnPropertyChanged(nameof(IsEmpty));
        }

        private TurnChangesChatItemViewModel CreateTurnChangesCard(TurnChanges changes)
        {
            TurnChangesRecorder recorder = _workspace == null
                ? null
                : _app.GetTurnChangesRecorder(_workspace);

            DateTimeOffset at = changes.At == default(DateTimeOffset)
                ? new DateTimeOffset(_clock())
                : changes.At;

            var card = new TurnChangesChatItemViewModel(
                changes,
                recorder == null
                    ? null
                    : (Func<TurnChanges, int, CancellationToken, Task<TurnFileDiff>>)recorder.GetFileDiffAsync,
                () =>
                {
                    TurnChangesSettings settings = _app.Settings.Agent.TurnChanges;
                    return settings == null
                        ? TurnChangesSettings.DefaultPreviewMaxLines
                        : settings.PreviewMaxLines;
                },
                at);

            card.OpenRequested += OnTurnChangeOpenRequested;
            card.RevealRequested += OnTurnChangeRevealRequested;
            return card;
        }

        private void OnTurnChangeOpenRequested(object sender, TurnChangesOpenRequestedEventArgs e)
        {
            EventHandler<TurnChangesOpenRequestedEventArgs> handler = TurnChangesOpenRequested;
            if (handler != null)
            {
                handler(this, e);
            }
        }

        /// <summary>右键「在资源管理器中显示」：不阻塞 UI，失败只写日志。</summary>
        private void OnTurnChangeRevealRequested(object sender, TurnChangesRevealRequestedEventArgs e)
        {
            if (_workspace == null || string.IsNullOrWhiteSpace(e.RelativePath))
            {
                return;
            }

            string full = System.IO.Path.Combine(
                _workspace.Path,
                e.RelativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + full + "\"")
                {
                    UseShellExecute = true
                });
            }
            catch (Exception exception)
            {
                _app.Logger.Warn("conversation.turn-changes", "打开资源管理器失败：" + exception.Message);
            }
        }

        private void ApplySnapshot(AgentSessionSnapshot snapshot)
        {
            if (snapshot == null || !string.Equals(snapshot.SessionId, _sessionId, StringComparison.Ordinal))
            {
                return;
            }

            Items.Clear();
            _userItems.Clear();
            _noticeMessages.Clear();
            _assistantItems.Clear();
            _toolCards.Clear();
            _groupOf.Clear();
            _thinkingRows.Clear();
            _turnChangeCards.Clear();
            _openGroup = null;
            _turnUser = null;

            _title = snapshot.Title;
            SetPausedState(snapshot.IsPaused);
            IsRunning = snapshot.State == AgentSessionState.Running || snapshot.State == AgentSessionState.Cancelling;
            SetPermissionModeState(snapshot.PermissionMode, false);
            UpdateMeter(snapshot.Meter);
            ApplyQueue(snapshot.QueuedInputs);

            var snapshotMessages = snapshot.Messages ?? new List<AgentMessage>();
            int compactionBoundary = snapshot.Compaction == null
                ? -1
                : ResolveCompactionBoundary(snapshot.Compaction, snapshotMessages);

            // 改动卡片按轮号插回该轮末尾：第 N 轮提问后的所有消息都渲染完，才轮到第 N+1 条用户消息。
            Dictionary<int, TurnChanges> changesByTurn = IndexTurnChanges(snapshot.TurnChanges);
            var placedTurns = new HashSet<int>();
            int userTurn = 0;

            for (int i = 0; i < snapshotMessages.Count; i++)
            {
                if (compactionBoundary == i)
                {
                    AddCompactionItem(snapshot.Compaction);
                }

                AgentMessage message = snapshotMessages[i];
                if (message != null && message.Role == AgentMessageRole.User)
                {
                    userTurn++;
                    TurnChanges finished;
                    if (userTurn > 1
                        && changesByTurn.TryGetValue(userTurn - 1, out finished)
                        && placedTurns.Add(userTurn - 1))
                    {
                        AddTurnChangesCard(finished);
                    }
                }

                ApplyMessage(message, false);
            }

            // 最后一个还没有下一条用户消息的轮次，以及轮号对不上（消息被裁掉）的旧卡片，补在末尾。
            var leftovers = new List<int>();
            foreach (int turn in changesByTurn.Keys)
            {
                if (!placedTurns.Contains(turn))
                {
                    leftovers.Add(turn);
                }
            }

            leftovers.Sort();
            foreach (int turn in leftovers)
            {
                AddTurnChangesCard(changesByTurn[turn]);
            }

            // 压缩边界：按“被覆盖的最后一条消息”定位，插在它后面；重启回放也保留同一条分隔行。
            if (snapshot.Compaction != null && (compactionBoundary < 0 || compactionBoundary >= snapshotMessages.Count))
            {
                AddCompactionItem(snapshot.Compaction);
            }

            foreach (ToolExecution execution in snapshot.ToolExecutions ?? new List<ToolExecution>())
            {
                ApplyToolExecution(execution);
            }

            // 快照末尾如果还挂着过程组（例如中途取消、工具后没有最终答案），
            // 用最后一条消息的时刻收尾，避免组头一直停在“正在探索”。
            if (!IsRunning)
            {
                DateTimeOffset at = Items.Count > 0
                    ? Items[Items.Count - 1].Timestamp
                    : DateTimeOffset.UtcNow;
                CloseProcessGroup(true, at, false, false, IsPaused);
            }
            else
            {
                // 切回正在运行的会话：计时挂到当前问题下方；已有过程组时由组头接管。
                UserChatItemViewModel current = Items.OfType<UserChatItemViewModel>().LastOrDefault();
                if (current != null)
                {
                    _turnUser = current;
                    current.StartTurn(current.Timestamp);
                    EnsureTurnHeader(current);
                    if (_openGroup != null)
                    {
                        current.SetHasProcessGroup();
                        _openGroup.SetPausable(CanPauseSession);
                        AssistantChatItemViewModel streaming = Items
                            .OfType<AssistantChatItemViewModel>()
                            .LastOrDefault(a => a.IsStreaming);
                        if (streaming != null)
                        {
                            streaming.SetInsideOpenGroup(true);
                        }
                    }
                }
            }

            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(HasRetryTarget));
            OnPropertyChanged(nameof(CanSend));
            OnPropertyChanged(nameof(IsContinueMode));
            OnPropertyChanged(nameof(ShowSendButton));
            if (IsPaused && !IsRunning)
            {
                // 暂停态不往标题行写“已暂停”：组的定格与输入卡的「继续」已经是全部提示。
                StatusText = null;
            }

            CommandManager.InvalidateRequerySuggested();
        }

        private void ApplyEvent(AgentEvent evt)
        {
            var stateChanged = evt as StateChangedEvent;
            if (stateChanged != null)
            {
                IsRunning = stateChanged.State == AgentSessionState.Running
                    || stateChanged.State == AgentSessionState.Cancelling;
                if (!IsRunning)
                {
                    CloseProcessGroup(true, new DateTimeOffset(_clock()), false, false, IsPaused);
                }

                StatusText = stateChanged.State == AgentSessionState.Cancelling
                    ? (IsPaused ? "正在暂停…" : "正在停止…")
                    : null;
                return;
            }

            var pausedChanged = evt as SessionPausedChangedEvent;
            if (pausedChanged != null)
            {
                SetPausedState(pausedChanged.Paused);
                if (!pausedChanged.Paused)
                {
                    if (!IsRunning)
                    {
                        StatusText = null;
                    }
                }
                else
                {
                    // 暂停已经生效，组头不再提供暂停入口；等 RunCancelled 把组头定格为「已暂停」。
                    if (_openGroup != null)
                    {
                        _openGroup.SetPausable(false);
                    }
                }

                return;
            }

            var runStarted = evt as RunStartedEvent;
            if (runStarted != null)
            {
                IsRunning = true;
                BeginTurnTimer();
                StatusText = null;
                return;
            }

            var compacted = evt as SessionCompactedEvent;
            if (compacted != null)
            {
                CloseProcessGroup(true, compacted.Timestamp);
                Items.Add(new CompactionChatItemViewModel(
                    compacted.CoveredMessages,
                    compacted.Summary,
                    compacted.Timestamp));
                OnPropertyChanged(nameof(IsEmpty));
                return;
            }

            // 轮末改动统计在 RunCompleted 之后才到：这时候过程组已经收起，卡片直接接在轮末。
            var turnChanges = evt as TurnChangesReadyEvent;
            if (turnChanges != null)
            {
                AddTurnChangesCard(turnChanges.Changes);
                return;
            }

            // 计划模式由会话侧切换（例如在别处切了菜单）时，同步胶囊与菜单勾选。
            var planModeChanged = evt as PlanModeChangedEvent;
            if (planModeChanged != null)
            {
                _pendingPlanMode = false;
                SyncPlanModeSurface();
                return;
            }

            // 权限档位由会话侧切换（例如将来自动降级）时，输入框胶囊跟着更新。
            var permissionModeChanged = evt as PermissionModeChangedEvent;
            if (permissionModeChanged != null)
            {
                SetPermissionModeState(permissionModeChanged.Mode, false);
                return;
            }

            var queueChanged = evt as SessionQueueChangedEvent;
            if (queueChanged != null)
            {
                ApplyQueue(queueChanged.Items);
                return;
            }

            var messageStarted = evt as MessageStartedEvent;
            if (messageStarted != null)
            {
                // 排队项被轮次领取时先把它从队列条移除，再按时间线插入用户气泡；
                // 这一步在服务端落盘之后，所以不会再把执行过程组从中间切开。
                RemoveQueuedRow(messageStarted.Message == null ? null : messageStarted.Message.Id);
                ApplyMessage(messageStarted.Message, false);
                return;
            }

            var delta = evt as MessageDeltaEvent;
            if (delta != null && delta.MessageId != null)
            {
                AssistantChatItemViewModel assistant;
                if (_assistantItems.TryGetValue(delta.MessageId, out assistant))
                {
                    assistant.AppendText(delta.Delta);
                }

                return;
            }

            var thinking = evt as ThinkingDeltaEvent;
            if (thinking != null && thinking.MessageId != null)
            {
                AssistantChatItemViewModel assistant;
                if (_assistantItems.TryGetValue(thinking.MessageId, out assistant))
                {
                    assistant.AppendThinking(thinking.Delta);
                }

                return;
            }

            var completed = evt as MessageCompletedEvent;
            if (completed != null && completed.Message != null)
            {
                AssistantChatItemViewModel assistant;
                if (_assistantItems.TryGetValue(completed.Message.Id, out assistant))
                {
                    assistant.Apply(completed.Message, true);
                    assistant.MarkCompleted(completed.StopReason);
                    SyncProcessMembership(assistant, completed.Message.CompletedAt ?? completed.Timestamp, true);
                }
                else
                {
                    AddAssistant(completed.Message, true);
                }

                return;
            }

            var llmRetry = evt as LlmRetryEvent;
            if (llmRetry != null)
            {
                // 一次网络抖动不等于整轮结束：标题行写清“正在重试第几次”。
                StatusText = "连接中断，重试 " + llmRetry.Attempt.ToString(CultureInfo.InvariantCulture)
                    + "/" + llmRetry.MaxAttempts.ToString(CultureInfo.InvariantCulture);
                return;
            }

            var runCompleted = evt as RunCompletedEvent;
            if (runCompleted != null)
            {
                IsRunning = false;                CompleteTurn(new DateTimeOffset(_clock()));
                CloseProcessGroup(true, new DateTimeOffset(_clock()));
                StatusText = runCompleted.HitOutputLimit
                    ? "已达到输出上限"
                    : null;

                if (runCompleted.StopReason == StopReason.ToolUse)
                {
                    AddNotice("工具未执行", "当前会话没有可用的工具执行器。", false);
                }

                // 推理把 max_tokens 用完、正文一个字都没有：看起来像“什么都没做就结束了”，
                // 这里把原因和下一步写清楚（可以继续，也可以在设置 → 模型里调大最大输出）。
                if (runCompleted.OutputLimitWithoutText)
                {
                    int outputTokens = runCompleted.Usage == null ? 0 : runCompleted.Usage.Output;
                    AddNotice(
                        "输出被截断",
                        "这一步的 " + outputTokens.ToString(CultureInfo.InvariantCulture)
                            + " token 输出全部用在了思考上，没有产出正文。发送「继续」让模型接着写，"
                            + "或在设置 → 模型里提高该模型的最大输出。",
                        false);
                }
                else if (runCompleted.HitOutputLimit)
                {
                    // 对齐 DSH 的 turn-max-tokens 提示：说明已截断、已有内容保留、可发「继续」。
                    AddNotice(
                        "已达到输出 token 上限",
                        "回答被截断，已有输出保留在对话中。发送「继续」可让模型接着输出；"
                            + "想一次写更长的回答，可在设置 → 模型里提高该模型的最大输出。",
                        false);
                }

                RaiseHasRetry();
                return;
            }

            var cancelled = evt as RunCancelledEvent;
            if (cancelled != null)
            {
                IsRunning = false;
                bool paused = IsPaused;
                AssistantChatItemViewModel assistant;
                if (cancelled.AssistantMessageId != null
                    && _assistantItems.TryGetValue(cancelled.AssistantMessageId, out assistant))
                {
                    assistant.MarkInterrupted(paused);
                    MoveFinalThinking(assistant);
                }

                CompleteTurn(new DateTimeOffset(_clock()), false, !paused, paused);
                CloseProcessGroup(true, new DateTimeOffset(_clock()), false, !paused, paused);
                StatusText = paused ? null : "已停止";
                RaiseHasRetry();
                return;
            }

            var failed = evt as RunFailedEvent;
            if (failed != null)
            {
                IsRunning = false;
                string message = failed.Error == null || string.IsNullOrWhiteSpace(failed.Error.Message)
                    ? "生成失败。"
                    : failed.Error.Message;

                AssistantChatItemViewModel assistant;
                if (failed.AssistantMessageId != null
                    && _assistantItems.TryGetValue(failed.AssistantMessageId, out assistant))
                {
                    assistant.MarkFailed(message);
                    MoveFinalThinking(assistant);
                    CompleteTurn(new DateTimeOffset(_clock()), true);
                    CloseProcessGroup(true, new DateTimeOffset(_clock()), true);
                    AddFailedNotice(failed.Error, failed.AssistantMessageId);
                }
                else
                {
                    // 连助手行都没建起来（请求在 step 之前就失败）时，至少留一个可重试的提示。
                    CompleteTurn(new DateTimeOffset(_clock()), true);
                    CloseProcessGroup(true, new DateTimeOffset(_clock()), true);
                    Items.Add(new NoticeChatItemViewModel("生成失败", message, true, _clock())
                    {
                        ActionText = "重试",
                        ActionCommand = new RelayCommand(() => FireAndForget(RetryLastAsync()))
                    });
                    OnPropertyChanged(nameof(IsEmpty));
                }

                RaiseHasRetry();
                return;
            }

            var titleChanged = evt as SessionTitleChangedEvent;
            if (titleChanged != null)
            {
                _title = titleChanged.Title;
                OnPropertyChanged(nameof(Title));
                SessionListChanged?.Invoke(this, EventArgs.Empty);
                return;
            }

            var usage = evt as UsageChangedEvent;
            if (usage != null)
            {
                UpdateMeter(usage.Meter);
                return;
            }

            var toolStarted = evt as ToolExecutionStartedEvent;
            if (toolStarted != null)
            {
                ApplyToolExecution(toolStarted.Execution);
                return;
            }

            var toolCompleted = evt as ToolExecutionCompletedEvent;
            if (toolCompleted != null)
            {
                ApplyToolExecution(toolCompleted.Execution);
                return;
            }

            // 步骤进度不再写进工具行：过程中只有「正在探索，用时 N秒」与执行过程组头，
            // 不再出现「第 N 步…」这类按步计数的临时状态。
        }

        private void ApplyMessage(AgentMessage message, bool live)
        {
            if (message == null)
            {
                return;
            }

            switch (message.Role)
            {
                case AgentMessageRole.User:
                    if (!_userItems.ContainsKey(message.Id) && !_noticeMessages.Contains(message.Id))
                    {
                        CloseProcessGroup(true, message.CreatedAt);
                        if (IsSubagentSource(message.Source))
                        {
                            // 子智能体通知 / relay：左对齐通知行，不是用户气泡（docs/02 §20.3）。
                            var notice = new SubagentNoticeChatItemViewModel(
                                message.Id,
                                string.IsNullOrWhiteSpace(message.SourceSummary)
                                    ? message.GetText()
                                    : message.SourceSummary,
                                message.GetText(),
                                ResolveSenderName(message),
                                message.CreatedAt);
                            notice.SenderSessionId = message.SenderSessionId;
                            notice.OpenSenderRequested += OnNoticeOpenSender;
                            Items.Add(notice);
                            _noticeMessages.Add(message.Id);
                            OnPropertyChanged(nameof(IsEmpty));
                            break;
                        }

                        var item = new UserChatItemViewModel(message.Id, message.GetText(), message.CreatedAt, _clipboard);
                        item.SetImagesFromBlocks(message.Blocks);
                        item.IsContinuation = string.Equals(
                            message.Source,
                            AgentMessageSources.Continue,
                            StringComparison.Ordinal);
                        Items.Add(item);
                        _userItems[message.Id] = item;
                        OnPropertyChanged(nameof(IsEmpty));
                    }

                    break;

                case AgentMessageRole.Assistant:
                    AddAssistant(message, live);
                    break;

                case AgentMessageRole.ToolResult:
                    ApplyToolResultMessage(message);
                    break;
            }
        }

        private void AddAssistant(AgentMessage message, bool live)
        {
            if (message == null)
            {
                return;
            }

            AssistantChatItemViewModel item;
            if (!_assistantItems.TryGetValue(message.Id, out item))
            {
                item = new AssistantChatItemViewModel(message.Id, _clipboard, message.CreatedAt, this);
                item.RetryRequested += (sender, args) => FireAndForget(RetryAsync(item));
                item.SetInsideOpenGroup(_openGroup != null);
                Items.Add(item);
                _assistantItems[message.Id] = item;
                OnPropertyChanged(nameof(IsEmpty));
            }

            item.Apply(message, live);
            SyncProcessMembership(item, message.CompletedAt ?? message.CreatedAt, live);
            EnsureToolCardsForMessage(message);

            if (!live)
            {
                item.RebuildMarkdown();
            }
            else if (message.Status == AgentMessageStatus.Streaming && IsRunning)
            {
                item.RebuildMarkdown();
            }
        }

        private void EnsureToolCardsForMessage(AgentMessage message)
        {
            if (message == null || message.Blocks == null)
            {
                return;
            }

            foreach (AgentContentBlock block in message.Blocks)
            {
                if (block == null || !string.Equals(block.Type, "toolCall", StringComparison.Ordinal))
                {
                    continue;
                }

                string key = string.IsNullOrWhiteSpace(block.ToolCallId)
                    ? message.Id + "/" + block.ToolName
                    : block.ToolCallId;

                if (_toolCards.ContainsKey(key))
                {
                    continue;
                }

                var card = CreateToolCard(
                    new ToolCall
                    {
                        Id = block.ToolCallId,
                        Name = block.ToolName,
                        ArgumentsJson = block.ArgumentsJson
                    },
                    message.CreatedAt);

                AddToolCard(card);
                _toolCards[key] = card;
            }
        }

        private void ApplyToolExecution(ToolExecution execution)
        {
            if (execution == null || execution.Call == null)
            {
                return;
            }

            string key = string.IsNullOrWhiteSpace(execution.Call.Id)
                ? execution.Call.Name
                : execution.Call.Id;

            ToolCardViewModel card;
            if (!_toolCards.TryGetValue(key, out card))
            {
                card = CreateToolCard(execution.Call, _clock());
                AddToolCard(card);
                _toolCards[key] = card;
            }

            card.ApplyExecution(execution);
            OnPropertyChanged(nameof(IsEmpty));
        }

        private void ApplyToolResultMessage(AgentMessage message)
        {
            string key = string.IsNullOrWhiteSpace(message.ToolCallId) ? message.ToolName : message.ToolCallId;
            if (string.IsNullOrWhiteSpace(key))
            {
                return;
            }

            ToolCardViewModel card;
            if (!_toolCards.TryGetValue(key, out card))
            {
                var call = new ToolCall { Id = message.ToolCallId, Name = message.ToolName };
                card = CreateToolCard(call, message.CreatedAt);
                AddToolCard(card);
                _toolCards[key] = card;
            }

            card.ApplyMessage(message);
        }

        private ToolCardViewModel CreateToolCard(ToolCall call, DateTimeOffset timestamp)
        {
            var card = new ToolCardViewModel(call, timestamp);
            card.UndoRequested += (sender, args) => FireAndForget(UndoWriteAsync(card));
            return card;
        }

        private async Task UndoWriteAsync(ToolCardViewModel card)
        {
            if (card == null || string.IsNullOrEmpty(card.BackupPath) || _workspace == null)
            {
                return;
            }

            string relative = ExtractPath(card.ArgumentsJson);
            if (string.IsNullOrEmpty(relative))
            {
                AddNotice("无法撤销", "找不到这次写入的目标路径。", true);
                return;
            }

            string target;
            try
            {
                target = System.IO.Path.GetFullPath(System.IO.Path.Combine(_workspace.Path, relative));
                string root = System.IO.Path.GetFullPath(_workspace.Path)
                    .TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar;

                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                {
                    AddNotice("无法撤销", "目标路径在工作区之外，已拒绝。", true);
                    return;
                }
            }
            catch (Exception exception)
            {
                AddNotice("无法撤销", exception.Message, true);
                return;
            }

            if (_dialogs != null && !_dialogs.Confirm(
                "撤销写入",
                "将用写入前的备份恢复：" + target + "\n\n这会覆盖当前文件内容。",
                "撤销写入",
                "取消"))
            {
                return;
            }

            try
            {
                var backups = new FileBackupService(_app.Paths.BackupsDirectory);
                backups.Restore(card.BackupPath, target);
                card.MarkUndone();
                AddNotice("已撤销写入", "文件已恢复到这次写入之前的内容。", false);
            }
            catch (Exception exception)
            {
                AddNotice("撤销失败", exception.Message, true);
            }

            await Task.CompletedTask;
        }

        private static string ExtractPath(string argumentsJson)
        {
            if (string.IsNullOrWhiteSpace(argumentsJson))
            {
                return null;
            }

            try
            {
                JsonValue value = JsonParser.Parse(argumentsJson);
                JsonValue path = value == null ? null : value.Get("path");
                return path == null ? null : path.AsString(null);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// 失败本身已经写在助手行里（错误文案 + 尾部重试），这里只补“必须换一个动作才能解决”的提示：
        /// 鉴权 / 权限 / 模型不存在要打开设置，上下文溢出要新建会话。其余情况不再叠一张重复的卡。
        /// </summary>
        private void AddFailedNotice(AgentError error, string assistantId)
        {
            if (error == null)
            {
                return;
            }

            string actionText;
            Action onAction;
            switch (error.Kind)
            {
                case AgentErrorKind.Auth:
                case AgentErrorKind.Permission:
                case AgentErrorKind.NotFound:
                    actionText = "打开设置";
                    onAction = () => SettingsRequested?.Invoke(this, EventArgs.Empty);
                    break;
                case AgentErrorKind.ContextOverflow:
                    actionText = "新建会话";
                    onAction = () => FireAndForget(NewSessionAsync());
                    break;
                default:
                    return;
            }

            if (assistantId != null && Items.OfType<NoticeChatItemViewModel>().Any(
                n => string.Equals(n.Tag, "error:" + assistantId, StringComparison.Ordinal)))
            {
                return;
            }

            var notice = new NoticeChatItemViewModel("生成失败", error.Message, true, _clock())
            {
                Tag = "error:" + assistantId,
                ActionText = actionText,
                ActionCommand = new RelayCommand(onAction)
            };

            Items.Add(notice);
            OnPropertyChanged(nameof(IsEmpty));
        }

        private void AddNotice(string title, string body, bool isError)
        {
            DateTimeOffset now = _clock();
            CloseProcessGroup(true, now);
            Items.Add(new NoticeChatItemViewModel(title, body, isError, now));
            OnPropertyChanged(nameof(IsEmpty));
        }

        // ---------------------------------------------------------------
        // 其他
        // ---------------------------------------------------------------

        private void UpdateMeter(SessionMeter meter)
        {
            if (meter == null)
            {
                return;
            }

            ComposerDock.Update(meter);
        }

        private void RefreshModelOptions()
        {
            ModelOptions.Clear();
            ModelGroups.Clear();
            ModelDescriptor defaultModel = _app.ResolveDefaultModel();
            string defaultKey = defaultModel == null ? null : defaultModel.Key;
            var groups = new Dictionary<string, ModelGroup>(StringComparer.OrdinalIgnoreCase);

            // 只列已配置提供商（providers.json 里带模型的条目），按目录顺序分区。
            foreach (ModelDescriptor model in _app.Models.Models)
            {
                var option = new ModelOption(
                    model.ProviderId,
                    model.ModelId,
                    model.GetDisplayName(),
                    GetProviderName(model.ProviderId),
                    string.Equals(model.Key, defaultKey, StringComparison.OrdinalIgnoreCase),
                    model.SupportsReasoning);

                ModelOptions.Add(option);

                ModelGroup group;
                if (!groups.TryGetValue(model.ProviderId, out group))
                {
                    group = new ModelGroup(model.ProviderId, option.ProviderName);
                    groups[model.ProviderId] = group;
                    ModelGroups.Add(group);
                }

                group.Models.Add(option);
            }

            OnPropertyChanged(nameof(CanPickModel));
            OnPropertyChanged(nameof(HasModelGroups));
            OnPropertyChanged(nameof(ModelToolTip));
            OnPropertyChanged(nameof(ModelEmptyText));
            OnPropertyChanged(nameof(SendToolTip));
            SyncModelSelection(null);
        }

        private string GetProviderName(string providerId)
        {
            foreach (ProviderDefinition provider in _app.Models.Providers)
            {
                if (provider != null
                    && string.Equals(provider.Id, providerId, StringComparison.OrdinalIgnoreCase))
                {
                    return string.IsNullOrWhiteSpace(provider.DisplayName)
                        ? provider.Id
                        : provider.DisplayName;
                }
            }

            return providerId;
        }

        private void SyncModelSelection(AgentSessionSnapshot snapshot)
        {
            // 模型是全局配置：切换会话时跟随共享的默认模型，而不是该会话上次用过的模型；
            // 只有共享选择为空（目录还没配置好）时才退回会话快照 / 注册表兜底。
            string providerId = null;
            string modelId = null;
            ModelDescriptor sharedModel = _app.ResolveDefaultModel();
            if (sharedModel != null)
            {
                providerId = sharedModel.ProviderId;
                modelId = sharedModel.ModelId;
            }
            else if (snapshot != null)
            {
                providerId = snapshot.ProviderId;
                modelId = snapshot.ModelId;
            }
            else if (_selectedModel != null)
            {
                providerId = _selectedModel.ProviderId;
                modelId = _selectedModel.ModelId;
            }

            ModelOption match = ModelOptions.FirstOrDefault(
                m => string.Equals(m.ProviderId, providerId, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(m.ModelId, modelId, StringComparison.OrdinalIgnoreCase));

            if (match == null && ModelOptions.Count > 0)
            {
                match = ModelOptions[0];
            }

            _selectedModel = match;
            OnPropertyChanged(nameof(SelectedModel));
            OnPropertyChanged(nameof(SelectedModelName));
        }

        private void OnMarkdownTick(object sender, EventArgs e)
        {
            foreach (AssistantChatItemViewModel assistant in _assistantItems.Values)
            {
                if (assistant.IsMarkdownDirty)
                {
                    assistant.RebuildMarkdown();
                }
            }
        }

        // ---------------------------------------------------------------
        // 执行过程组：以工具调用收尾的助手步骤 + 工具卡
        // ---------------------------------------------------------------

        /// <summary>
        /// 最后一轮答案里的思考不留在正文行上：复制成过程组的一行，正文行只留答案。
        /// 组头收回「已完成」时思考一起收起，展开时它排在这一轮过程成员的末尾。
        /// </summary>
        private void MoveFinalThinking(AssistantChatItemViewModel assistant)
        {
            if (assistant == null || !assistant.HasThinking || assistant.IsThinkingMoved)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(assistant.ThinkingText))
            {
                return;
            }

            ProcessThinkingViewModel row;
            if (!_thinkingRows.TryGetValue(assistant, out row))
            {
                row = new ProcessThinkingViewModel(
                    assistant,
                    assistant.ThinkingText,
                    assistant.ThinkingPreview,
                    assistant.Timestamp);
                row.IsThinkingExpanded = assistant.IsThinkingExpanded;
                int index = Items.IndexOf(assistant);
                Items.Insert(index < 0 ? Items.Count : index, row);
                _thinkingRows[assistant] = row;
            }

            assistant.IsThinkingMoved = true;

            ProcessGroupViewModel group = _openGroup;
            if (group == null)
            {
                group = new ProcessGroupViewModel(row.Timestamp, IsRunning && ExploreExpanded);
                group.Emptied += OnGroupEmptied;
                int index = Items.IndexOf(row);
                Items.Insert(index < 0 ? Items.Count : index, group);
                _openGroup = group;
            }

            group.Add(row);
            _groupOf[row] = group;
            if (_turnUser != null)
            {
                _turnUser.SetHasProcessGroup();
            }
        }

        /// <summary>
        /// 助手行刚建出来时还不知道它会不会以工具调用收尾；Apply / 落定后调用这里，
        /// 是过程就收进当前组，是最终答案就关掉当前组。
        /// </summary>
        private void SyncProcessMembership(AssistantChatItemViewModel assistant, DateTimeOffset? at = null, bool live = false)
        {
            if (assistant == null)
            {
                return;
            }

            // 实时事件的时间戳来自运行时时钟，界面计时用 <c>_clock</c>（测试里是假时钟）；
            // 两者不混用，否则离线快照会算出小时级时长。回放则用消息里的真实时间。
            DateTimeOffset closeAt = live
                ? new DateTimeOffset(_clock())
                : (at ?? assistant.Timestamp);

            // MessageStarted 先建一个空的流式行；此时还不知道这一步会不会以工具收尾，
            // 不能拿它去关闭上一组，否则每个工具步骤都会被拆成两组。
            if (assistant.IsStreaming && !assistant.IsProcessOnly)
            {
                return;
            }

            ProcessGroupViewModel existing;
            if (_groupOf.TryGetValue(assistant, out existing))
            {
                if (assistant.IsProcessOnly)
                {
                    return;
                }

                _groupOf.Remove(assistant);
                existing.Remove(assistant);
                MoveFinalThinking(assistant);
                CloseProcessGroup(true, closeAt);
                return;
            }

            if (!assistant.IsProcessOnly)
            {
                MoveFinalThinking(assistant);
                CloseProcessGroup(true, closeAt);
                return;
            }

            ProcessGroupViewModel group = _openGroup;
            if (group == null)
            {
                group = new ProcessGroupViewModel(assistant.Timestamp, IsRunning && ExploreExpanded);
                group.Emptied += OnGroupEmptied;
                group.SetPausable(CanPauseSession);
                int index = Items.IndexOf(assistant);
                Items.Insert(index < 0 ? Items.Count : index, group);
                _openGroup = group;
            }

            group.Add(assistant);
            _groupOf[assistant] = group;
            assistant.SetInsideOpenGroup(true);
            if (_turnUser != null)
            {
                _turnUser.SetHasProcessGroup();
            }
        }

        /// <summary>工具卡永远属于过程：没有打开的组就在它前面补一个组头。</summary>
        private void AddToolCard(ToolCardViewModel card)
        {
            ProcessGroupViewModel group = _openGroup;
            if (group == null)
            {
                group = new ProcessGroupViewModel(card.Timestamp, IsRunning && ExploreExpanded);
                group.Emptied += OnGroupEmptied;
                group.SetPausable(CanPauseSession);
                Items.Add(group);
                _openGroup = group;
            }

            Items.Add(card);
            group.Add(card);
            _groupOf[card] = group;
            if (_turnUser != null)
            {
                _turnUser.SetHasProcessGroup();
            }
        }

        /// <summary>
        /// 一轮结束 / 最终答案 / 新的用户消息：当前组收起并记下收尾时刻与结局，
        /// 后续过程另起一组。时刻必须由调用方传入，回放时才能得到真实用时。
        /// </summary>
        private void CloseProcessGroup(
            bool collapse,
            DateTimeOffset at,
            bool failed = false,
            bool stopped = false,
            bool paused = false)
        {
            if (_openGroup == null)
            {
                return;
            }

            _openGroup.SetPausable(false);

            // 从轮次开始就挂着的占位组头，如果整轮没有任何过程成员，
            // 结束时不保留一行空的「已完成」：改用问题气泡下方的完成用时。
            if (_openGroup.Members.Count == 0)
            {
                ProcessGroupViewModel placeholder = _openGroup;
                placeholder.Emptied -= OnGroupEmptied;
                Items.Remove(placeholder);
                _openGroup = null;
                ResetGroupFooterFlags();
                return;
            }

            _openGroup.Complete(at, failed, stopped, paused);
            if (collapse)
            {
                _openGroup.CollapseAfterTurn();
            }

            // 组头已经承担了这一轮的计时；组关掉后，回答行恢复时间 / 复制尾部。
            ResetGroupFooterFlags();
            _openGroup = null;
        }

        private void OnGroupEmptied(object sender, EventArgs e)
        {
            var group = sender as ProcessGroupViewModel;
            if (group == null)
            {
                return;
            }

            group.Emptied -= OnGroupEmptied;
            Items.Remove(group);
            if (ReferenceEquals(_openGroup, group))
            {
                _openGroup = null;
            }
        }

        private void UntrackGroupMember(ChatItemViewModel item)
        {
            ProcessGroupViewModel group;
            if (!_groupOf.TryGetValue(item, out group))
            {
                return;
            }

            _groupOf.Remove(item);
            group.Remove(item);
        }

        private void ClearTranscript()
        {
            Items.Clear();
            _userItems.Clear();
            _noticeMessages.Clear();
            _assistantItems.Clear();
            _toolCards.Clear();
            _groupOf.Clear();
            _thinkingRows.Clear();
            _openGroup = null;
            _turnUser = null;
            OnPropertyChanged(nameof(IsEmpty));
        }

        // ---------------------------------------------------------------
        // 标题栏后台任务
        // ---------------------------------------------------------------

        /// <summary>
        /// 把注册表里本会话的任务同步到 <see cref="Jobs"/>：运行中在前、已结束在后，
        /// 每秒调用一次，按 id 原地更新而不是整表重建，避免下拉里的焦点与展开状态被重置。
        /// </summary>
        private void RefreshJobs()
        {
            if (!HasSession)
            {
                ClearJobs();
                return;
            }

            IReadOnlyList<BackgroundJobInfo> infos;
            try
            {
                infos = _app.BackgroundJobs.List(_sessionId);
            }
            catch (Exception exception)
            {
                _app.Logger.Warn("conversation.jobs", "读取后台任务失败：" + exception.Message);
                infos = new BackgroundJobInfo[0];
            }

            var running = new List<BackgroundJobInfo>();
            var settled = new List<BackgroundJobInfo>();
            foreach (BackgroundJobInfo info in infos)
            {
                if (info.Running)
                {
                    running.Add(info);
                }
                else
                {
                    settled.Add(info);
                }
            }

            running.Sort((a, b) => b.StartedAt.CompareTo(a.StartedAt));
            settled.Sort((a, b) => b.StartedAt.CompareTo(a.StartedAt));

            DateTimeOffset now = DateTimeOffset.UtcNow;
            var existing = new Dictionary<string, JobChipItemViewModel>(StringComparer.OrdinalIgnoreCase);
            foreach (JobChipItemViewModel item in _jobs)
            {
                existing[item.Id] = item;
            }

            int index = 0;
            foreach (BackgroundJobInfo info in running)
            {
                SyncJobRow(info, index, existing, now, index == 0 ? "运行中" : null);
                index++;
            }

            bool firstSettled = true;
            foreach (BackgroundJobInfo info in settled)
            {
                SyncJobRow(info, index, existing, now, firstSettled ? "已结束" : null);
                firstSettled = false;
                index++;
            }

            while (_jobs.Count > index)
            {
                _jobs.RemoveAt(_jobs.Count - 1);
            }

            int oldCount = _jobCount;
            int oldRunning = _jobRunningCount;
            int oldSettled = _jobSettledCount;
            _jobRunningCount = running.Count;
            _jobSettledCount = settled.Count;
            _jobCount = running.Count + settled.Count;
            _jobChipText = (_jobRunningCount > 0 ? _jobRunningCount : _jobCount) + " 个任务";

            string tip = _jobCount + " 个后台任务";
            if (_jobRunningCount > 0)
            {
                tip += "，" + _jobRunningCount + " 个运行中";
            }

            tip += "\n点击查看、停止或读取输出";
            if (!string.Equals(_jobToolTip, tip, StringComparison.Ordinal))
            {
                _jobToolTip = tip;
                OnPropertyChanged(nameof(JobToolTip));
            }

            if (oldCount != _jobCount || oldRunning != _jobRunningCount)
            {
                OnPropertyChanged(nameof(HasJobs));
                OnPropertyChanged(nameof(IsAnyJobRunning));
                OnPropertyChanged(nameof(JobChipText));
                OnPropertyChanged(nameof(JobChipAutomationName));
                CommandManager.InvalidateRequerySuggested();
            }

            if (oldSettled != _jobSettledCount)
            {
                OnPropertyChanged(nameof(HasSettledJobs));
                CommandManager.InvalidateRequerySuggested();
            }

            if (_jobCount == 0)
            {
                IsJobsOpen = false;
            }

            if (HasSelectedJobOutput)
            {
                if (FindJob(_selectedJobId) == null)
                {
                    CloseJobOutput();
                }
                else
                {
                    RefreshSelectedJobOutput();
                }
            }
        }

        private void SyncJobRow(
            BackgroundJobInfo info,
            int index,
            Dictionary<string, JobChipItemViewModel> existing,
            DateTimeOffset now,
            string groupHeader)
        {
            JobChipItemViewModel item;
            if (existing.TryGetValue(info.Id, out item))
            {
                int current = _jobs.IndexOf(item);
                if (current >= 0 && current != index)
                {
                    _jobs.Move(current, index);
                }

                item.Update(info, now);
            }
            else
            {
                item = new JobChipItemViewModel(info);
                _jobs.Insert(index, item);
            }

            item.SetGroup(groupHeader);
        }

        private void ToggleJobs()
        {
            if (!HasJobs)
            {
                IsJobsOpen = false;
                return;
            }

            if (IsJobsOpen)
            {
                IsJobsOpen = false;
                return;
            }

            CloseJobOutput();

            // 点击本身会完成一次鼠标捕获；同步打开会被 StaysOpen=False 当成外部点击立刻关掉。
            _dispatcher.BeginInvoke(
                new Action(() =>
                {
                    if (HasJobs)
                    {
                        IsJobsOpen = true;
                    }
                }),
                DispatcherPriority.Input);
        }

        private void StopJob(object parameter)
        {
            var item = parameter as JobChipItemViewModel;
            if (item == null)
            {
                return;
            }

            try
            {
                BackgroundJobRegistry.BackgroundJob job = _app.BackgroundJobs.Find(item.Id);
                if (job != null)
                {
                    job.Kill();
                }
            }
            catch (Exception exception)
            {
                _app.Logger.Warn("conversation.jobs", "停止后台任务失败：" + exception.Message);
            }

            RefreshJobs();
        }

        private void ClearFinishedJobs()
        {
            if (!HasSession)
            {
                return;
            }

            try
            {
                _app.BackgroundJobs.RemoveFinished(_sessionId);
            }
            catch (Exception exception)
            {
                _app.Logger.Warn("conversation.jobs", "清理已结束任务失败：" + exception.Message);
            }

            RefreshJobs();
        }

        private void ShowJobOutput(object parameter)
        {
            var item = parameter as JobChipItemViewModel;
            if (item == null)
            {
                return;
            }

            if (string.Equals(_selectedJobId, item.Id, StringComparison.OrdinalIgnoreCase))
            {
                CloseJobOutput();
                return;
            }

            _selectedJobId = item.Id;
            _selectedJobOutput = null;
            OnPropertyChanged(nameof(HasSelectedJobOutput));
            OnPropertyChanged(nameof(SelectedJobTitle));
            RefreshSelectedJobOutput();
        }

        private void RefreshSelectedJobOutput()
        {
            if (string.IsNullOrEmpty(_selectedJobId))
            {
                return;
            }

            string text;
            try
            {
                BackgroundJobRegistry.BackgroundJob job = _app.BackgroundJobs.Find(_selectedJobId);
                if (job == null)
                {
                    CloseJobOutput();
                    return;
                }

                text = job.PeekTail(8000);
                if (string.IsNullOrEmpty(text))
                {
                    text = job.IsRunning ? "（还没有输出）" : "（没有输出）";
                }
            }
            catch (Exception exception)
            {
                text = "读取输出失败：" + exception.Message;
            }

            if (!string.Equals(_selectedJobOutput, text, StringComparison.Ordinal))
            {
                _selectedJobOutput = text;
                OnPropertyChanged(nameof(SelectedJobOutput));
            }
        }

        private void CloseJobOutput()
        {
            if (_selectedJobId == null && _selectedJobOutput == null)
            {
                return;
            }

            _selectedJobId = null;
            _selectedJobOutput = null;
            OnPropertyChanged(nameof(HasSelectedJobOutput));
            OnPropertyChanged(nameof(SelectedJobTitle));
            OnPropertyChanged(nameof(SelectedJobOutput));
        }

        private JobChipItemViewModel FindJob(string id)
        {
            if (string.IsNullOrEmpty(id))
            {
                return null;
            }

            foreach (JobChipItemViewModel item in _jobs)
            {
                if (string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase))
                {
                    return item;
                }
            }

            return null;
        }

        private void ClearJobs()
        {
            if (_jobs.Count > 0)
            {
                _jobs.Clear();
            }

            _selectedJobId = null;
            _selectedJobOutput = null;
            _jobCount = 0;
            _jobRunningCount = 0;
            _jobSettledCount = 0;
            _jobChipText = null;
            _jobToolTip = null;
            _isJobsOpen = false;
            OnPropertyChanged(nameof(HasJobs));
            OnPropertyChanged(nameof(IsAnyJobRunning));
            OnPropertyChanged(nameof(HasSettledJobs));
            OnPropertyChanged(nameof(JobChipText));
            OnPropertyChanged(nameof(JobChipAutomationName));
            OnPropertyChanged(nameof(JobToolTip));
            OnPropertyChanged(nameof(IsJobsOpen));
            OnPropertyChanged(nameof(HasSelectedJobOutput));
            OnPropertyChanged(nameof(SelectedJobTitle));
            OnPropertyChanged(nameof(SelectedJobOutput));
        }

        // ---------------------------------------------------------------
        // 轮次计时
        // ---------------------------------------------------------------

        private void OnClockTick(object sender, EventArgs e)
        {
            if (!HasSession)
            {
                return;
            }

            RefreshJobs();

            DateTimeOffset now = new DateTimeOffset(_clock());
            if (_openGroup != null)
            {
                _openGroup.RefreshElapsed(now);
            }

            if (_turnUser != null)
            {
                _turnUser.RefreshTurn(now);
            }
        }

        /// <summary>
        /// RunStarted：先放一行与执行过程组头同样式的占位头，计时从一开始就在这个位置，
        /// 不再先长在助手尾部、等组出现后再跳过去。
        /// </summary>
        private void BeginTurnTimer()
        {
            if (_turnUser != null && _turnUser.IsTurnRunning)
            {
                return;
            }

            _turnUser = Items.OfType<UserChatItemViewModel>().LastOrDefault();
            if (_turnUser == null)
            {
                return;
            }

            _turnUser.StartTurn(_turnUser.Timestamp);
            EnsureTurnHeader(_turnUser);
        }

        private void EnsureTurnHeader(UserChatItemViewModel user)
        {
            if (_openGroup != null || user == null)
            {
                return;
            }

            var group = new ProcessGroupViewModel(user.Timestamp, ExploreExpanded);
            group.Emptied += OnGroupEmptied;
            group.SetPausable(CanPauseSession);
            int index = Items.IndexOf(user);
            Items.Insert(index < 0 ? Items.Count : index + 1, group);
            _openGroup = group;
        }

        private void CompleteTurn(DateTimeOffset at, bool failed = false, bool stopped = false, bool paused = false)
        {
            if (_turnUser == null)
            {
                return;
            }

            _turnUser.CompleteTurn(at, failed, stopped, paused);
            _turnUser = null;
        }

        private void ResetGroupFooterFlags()
        {
            foreach (AssistantChatItemViewModel assistant in _assistantItems.Values)
            {
                assistant.SetInsideOpenGroup(false);
            }
        }

        private void OnProvidersChanged(object sender, EventArgs e)
        {
            if (!_dispatcher.CheckAccess())
            {
                _dispatcher.BeginInvoke(new Action(RefreshModelOptions));
                return;
            }

            RefreshModelOptions();
        }

        private void BeginRename()
        {
            if (!HasSession)
            {
                return;
            }

            RenameDraft = Title;
            IsRenaming = true;
        }

        private void Untrack(ChatItemViewModel item)
        {
            UntrackGroupMember(item);

            var user = item as UserChatItemViewModel;
            if (user != null)
            {
                _userItems.Remove(user.Id);
            }

            var assistant = item as AssistantChatItemViewModel;
            if (assistant != null)
            {
                _assistantItems.Remove(assistant.Id);
            }

            var tool = item as ToolCardViewModel;
            if (tool != null && tool.CallId != null)
            {
                _toolCards.Remove(tool.CallId);
            }

            var thinking = item as ProcessThinkingViewModel;
            if (thinking != null)
            {
                _thinkingRows.Remove(thinking.Owner);
            }
        }

        private void RaiseHasRetry()
        {
            OnPropertyChanged(nameof(HasRetryTarget));
            CommandManager.InvalidateRequerySuggested();
        }

        private void FireAndForget(Task task)
        {
            MiaoWu.App.Mvvm.FireAndForgetHelper.Run(
                task,
                _dispatcher,
                exception => AddNotice("操作失败", exception.Message, true));
        }
    }
}
