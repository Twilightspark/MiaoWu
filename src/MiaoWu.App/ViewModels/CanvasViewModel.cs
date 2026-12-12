using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Threading;
using MiaoWu.App.Mvvm;
using MiaoWu.App.Resources;
using MiaoWu.App.Services;
using MiaoWu.Core.Abstractions;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.Documents;
using MiaoWu.Core.Files;
using MiaoWu.Core.Markdown;
using MiaoWu.Core.Settings;
using MiaoWu.Core.Text;
using MiaoWu.Core.Versions;
using MiaoWu.Core.Workspaces;

namespace MiaoWu.App.ViewModels
{
    /// <summary>
    /// 中栏画布：标签行、操作栏、文本 / Markdown / diff / 命令输出预览与文档内查找。
    /// 标签切换 0ms，不做过渡动画；查找与滚动位置按标签各自保存。
    /// </summary>
    public sealed class CanvasViewModel : ObservableObject, IRichContentHost
    {
        private readonly IFilePreviewService _previewService;
        private readonly ITextFileService _textFileService;
        private readonly IOfficePreviewService _officePreviews;
        private readonly Func<bool> _editorAutoSave;
        private readonly IClipboardService _clipboard;
        private readonly IFilePicker _filePicker;
        private readonly MarkdownAstCache _markdownCache;
        private readonly IFileCatalog _fileCatalog;
        private readonly AppServices _services;
        private readonly Func<Workspace> _workspaceProvider;
        private readonly Func<string> _sessionIdProvider;
        private readonly Func<PermissionMode> _permissionProvider;
        private readonly Func<string, string, string, string, bool, bool> _confirm;
        private readonly Func<DateTimeOffset> _now;
        private readonly ObservableCollection<DocumentTabViewModel> _tabs;

        /// <summary>文件预览页的磁盘轮询间隔：文件被外部改过后自动重载。</summary>
        private static readonly TimeSpan FileWatchInterval = TimeSpan.FromSeconds(3);

        private DocumentTabViewModel _selectedTab;
        private bool _isFindOpen;
        private string _findQuery = string.Empty;
        private string _findSummary = string.Empty;
        private int _findMatchCount;
        private int _findMatchIndex = -1;
        private DispatcherTimer _fileWatchTimer;
        private DocumentContentViewModel _watchedContent;
        private bool _showSaveButton;

        public CanvasViewModel(
            IFilePreviewService previewService,
            IClipboardService clipboard,
            IFilePicker filePicker,
            MarkdownAstCache markdownCache,
            UiSettings settings,
            DateTime now,
            IFileCatalog fileCatalog = null,
            AppServices services = null,
            Func<Workspace> workspaceProvider = null,
            Func<string> sessionIdProvider = null,
            Func<PermissionMode> permissionProvider = null,
            Func<string, string, string, string, bool, bool> confirm = null,
            ITextFileService textFileService = null,
            IOfficePreviewService officePreviews = null,
            Func<bool> editorAutoSave = null)
        {
            _previewService = previewService ?? throw new ArgumentNullException(nameof(previewService));
            _textFileService = textFileService;
            _officePreviews = officePreviews;
            _editorAutoSave = editorAutoSave;
            _clipboard = clipboard ?? throw new ArgumentNullException(nameof(clipboard));
            _filePicker = filePicker ?? throw new ArgumentNullException(nameof(filePicker));
            _markdownCache = markdownCache ?? throw new ArgumentNullException(nameof(markdownCache));
            _fileCatalog = fileCatalog;
            _services = services;
            _workspaceProvider = workspaceProvider;
            _sessionIdProvider = sessionIdProvider;
            _permissionProvider = permissionProvider;
            _confirm = confirm;
            _now = () => new DateTimeOffset(now);

            _tabs = new ObservableCollection<DocumentTabViewModel>();

            SelectTabCommand = new RelayCommand(SelectTabFromParameter);
            CloseTabCommand = new RelayCommand(CloseTabFromParameter);
            CloseSelectedTabCommand = new RelayCommand(
                () => CloseTab(SelectedTab),
                () => SelectedTab != null && !SelectedTab.IsStart);
            AddTabCommand = new RelayCommand(OpenFileFromPicker);
            OpenStartCommand = new RelayCommand(OpenStart);
            OpenFileBrowserCommand = new RelayCommand(OpenFileBrowser, HasWorkspace);
            OpenTerminalCommand = new RelayCommand(OpenTerminal, HasWorkspace);
            OpenVersionsCommand = new RelayCommand(OpenVersions, HasWorkspace);
            OpenKnowledgeGraphCommand = new RelayCommand(OpenKnowledgeGraph, CanOpenKnowledgeGraph);
            RefreshCommand = new RelayCommand(ReloadSelectedTab, () => SelectedTab != null && SelectedTab.IsFileTab);
            FindCommand = new RelayCommand(ToggleFind, () => CanFind);
            CloseFindCommand = new RelayCommand(CloseFind);
            NextMatchCommand = new RelayCommand(() => MoveMatch(true), () => _findMatchCount > 0);
            PreviousMatchCommand = new RelayCommand(() => MoveMatch(false), () => _findMatchCount > 0);
            SaveSelectedCommand = new RelayCommand(SaveSelectedDocument, () => ShowSaveButton);

            Restore(settings);
        }

        public event EventHandler StateChanged;

        /// <summary>文件标签建立后触发，供左栏把文件树图标变绿。</summary>
        public event EventHandler<FileOpenedEventArgs> FileOpened;

        /// <summary>最后一个同路径标签关闭后触发，左栏取消绿色图标。</summary>
        public event EventHandler<FileOpenedEventArgs> FileClosed;

        /// <summary>关闭标签后让视图把焦点放到相邻标签上。</summary>
        public event EventHandler<TabFocusRequestedEventArgs> TabFocusRequested;

        public ObservableCollection<DocumentTabViewModel> Tabs
        {
            get { return _tabs; }
        }

        public DocumentTabViewModel SelectedTab
        {
            get { return _selectedTab; }
            set
            {
                if (ReferenceEquals(_selectedTab, value))
                {
                    return;
                }

                // 开始页只是“还没有页面可看”时的落脚点：选中任何真实页面都顺手收起它。
                // 删除放在赋值前，由下面的正常流程把新标签设为选中。
                if (value != null && !value.IsStart)
                {
                    RemoveStartTab();
                }

                if (_selectedTab != null)
                {
                    _selectedTab.IsSelected = false;
                }

                _selectedTab = value;

                if (_selectedTab != null)
                {
                    _selectedTab.IsSelected = true;
                }

                OnPropertyChanged();
                OnPropertyChanged(nameof(HasTabs));
                OnPropertyChanged(nameof(IsEmpty));
                OnPropertyChanged(nameof(ShowOpenStartButton));
                OnPropertyChanged(nameof(ShowDocumentToolbar));
                OnPropertyChanged(nameof(ShowFindBar));
                OnPropertyChanged(nameof(CanFind));
                OnPropertyChanged(nameof(ShowTruncationNotice));
                OnPropertyChanged(nameof(TruncationText));
                RaiseStateChanged();
                WatchSelectedContent();

                if (IsFindOpen)
                {
                    ApplyFind();
                }

                if (_selectedTab != null)
                {
                    _selectedTab.ActivateContent();
                }

                UpdatePanelAutoRefresh();
                CommandManager.InvalidateRequerySuggested();
            }
        }

        /// <summary>
        /// 操作栏右侧的保存按钮：只有当前文档是可保存类型且真的改过才出现。
        /// 修改在编辑器内部发生，画布靠订阅 IsDirty / CanSave 变化来同步按钮。
        /// </summary>
        public bool ShowSaveButton
        {
            get { return _showSaveButton; }
            private set
            {
                if (SetProperty(ref _showSaveButton, value))
                {
                    CommandManager.InvalidateRequerySuggested();
                }
            }
        }

        public RelayCommand SaveSelectedCommand { get; private set; }

        public bool HasTabs
        {
            get { return _tabs.Count > 0; }
        }

        public bool IsEmpty
        {
            get { return _tabs.Count == 0; }
        }

        /// <summary>
        /// 标签行右侧的 +：只有已经打开真实页面时才出现；开始页自己就占着标签行时不再给 +，
        /// 免得点一下只是把当前页重新选中。
        /// </summary>
        public bool ShowOpenStartButton
        {
            get { return _tabs.Count > 0 && !_tabs.Any(t => t.IsStart); }
        }

        /// <summary>
        /// 文件预览页的操作栏：左侧显示文件路径，右侧只留默认打开方式。
        /// 刷新按钮已去掉（文件由定时检查自动重载），diff / 命令输出没有真实文件，不占这条栏。
        /// </summary>
        public bool ShowDocumentToolbar
        {
            get { return _selectedTab != null && _selectedTab.IsFileTab; }
        }

        /// <summary>查找条仍走 Ctrl+F；入口按钮随操作栏一起去掉了，所以不再依赖操作栏可见。</summary>
        public bool ShowFindBar
        {
            get { return _isFindOpen && CanFind; }
        }

        public bool CanFind
        {
            get { return _selectedTab != null && _selectedTab.Content != null && _selectedTab.Content.CanFind; }
        }

        public bool IsFindOpen
        {
            get { return _isFindOpen; }
            private set
            {
                if (SetProperty(ref _isFindOpen, value))
                {
                    OnPropertyChanged(nameof(IsFindClosed));
                    OnPropertyChanged(nameof(ShowFindBar));
                }
            }
        }

        public bool IsFindClosed
        {
            get { return !_isFindOpen; }
        }

        public string FindQuery
        {
            get { return _findQuery; }
            set
            {
                if (SetProperty(ref _findQuery, value ?? string.Empty))
                {
                    ApplyFind();
                }
            }
        }

        public string FindSummary
        {
            get { return _findSummary; }
            private set { SetProperty(ref _findSummary, value); }
        }

        public bool ShowTruncationNotice
        {
            get
            {
                return _selectedTab != null
                    && _selectedTab.Content != null
                    && _selectedTab.Content.IsTruncated;
            }
        }

        public string TruncationText
        {
            get
            {
                if (_selectedTab == null || _selectedTab.Content == null)
                {
                    return string.Empty;
                }

                return string.IsNullOrEmpty(_selectedTab.Content.TruncationReason)
                    ? Strings.Truncated
                    : _selectedTab.Content.TruncationReason;
            }
        }

        public RelayCommand SelectTabCommand { get; }

        public RelayCommand CloseTabCommand { get; }

        public RelayCommand CloseSelectedTabCommand { get; }

        public RelayCommand AddTabCommand { get; }

        /// <summary>标签行右侧 +：打开开始页（已打开时只切换过去）。</summary>
        public RelayCommand OpenStartCommand { get; }

        public RelayCommand OpenFileBrowserCommand { get; }

        public RelayCommand OpenTerminalCommand { get; }

        public RelayCommand OpenVersionsCommand { get; }

        /// <summary>右栏「知识图谱」：知识库启用时可用，不依赖当前工作区。</summary>
        public RelayCommand OpenKnowledgeGraphCommand { get; }

        public RelayCommand RefreshCommand { get; }

        public RelayCommand FindCommand { get; }

        public RelayCommand CloseFindCommand { get; }

        public RelayCommand NextMatchCommand { get; }

        public RelayCommand PreviousMatchCommand { get; }

        /// <summary>富内容块用的工作区根：右栏文档与中栏回答共用同一套 Markdown 模板。</summary>
        string IRichContentHost.WorkspaceRoot
        {
            get
            {
                Workspace workspace = _workspaceProvider == null ? null : _workspaceProvider();
                return workspace == null ? null : workspace.Path;
            }
        }

        /// <summary>文档里的图片 / 文件索引行只在工作区内解析，越界返回 null。</summary>
        string IRichContentHost.ResolveFile(string relativePath)
        {
            return ResolveWorkspaceFile(relativePath);
        }

        /// <summary>点文档里的文件索引行：在当前画布开标签。</summary>
        void IRichContentHost.OpenFile(string relativePath, string displayName)
        {
            string full = ResolveWorkspaceFile(relativePath);
            if (full == null)
            {
                return;
            }

            OpenFile(full, displayName);
        }

        /// <summary>工作区相对路径 → 绝对路径；只接受工作区内的既有文件。</summary>
        private string ResolveWorkspaceFile(string relativePath)
        {
            Workspace workspace = _workspaceProvider == null ? null : _workspaceProvider();
            if (string.IsNullOrWhiteSpace(relativePath) || workspace == null)
            {
                return null;
            }

            try
            {
                string root = System.IO.Path.GetFullPath(workspace.Path)
                    .TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
                string combined = System.IO.Path.IsPathRooted(relativePath)
                    ? relativePath
                    : System.IO.Path.Combine(
                        root,
                        relativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));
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

        /// <summary>从左栏或文件选择器打开文件。已打开时只切换标签。</summary>
        public void OpenFile(string filePath, string displayName)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return;
            }

            DocumentTabViewModel existing = _tabs.FirstOrDefault(
                t => t.IsFileTab
                    && string.Equals(t.FilePath, filePath, StringComparison.OrdinalIgnoreCase));

            if (existing != null)
            {
                SelectedTab = existing;
                return;
            }

            if (_tabs.Count >= TabStripPolicy.MaxTabs)
            {
                CloseTab(_tabs[0]);
            }

            string title = string.IsNullOrWhiteSpace(displayName)
                ? Path.GetFileName(filePath)
                : displayName;

            DocumentTab model = DocumentTab.CreateFile(filePath, title);
            var tab = new DocumentTabViewModel(
                this,
                model,
                new LoadingDocumentContent(),
                filePath);

            _tabs.Add(tab);
            SelectedTab = tab;
            FileOpened?.Invoke(this, new FileOpenedEventArgs(filePath));

            OnPropertyChanged(nameof(HasTabs));
            OnPropertyChanged(nameof(IsEmpty));
            RaiseStateChanged();
            UpdateFileWatch();

            StartLoad(tab, 0);
        }

        public void OpenDiffSample()
        {
            DocumentTabViewModel existing = _tabs.FirstOrDefault(t => t.Kind == DocumentTabKind.Diff);
            if (existing != null)
            {
                SelectedTab = existing;
                return;
            }

            DocumentTab model = DocumentTab.CreateStatic(
                DocumentTabKind.Diff,
                Strings.DiffTabTitle,
                "p2-diff");
            var tab = new DocumentTabViewModel(
                this,
                model,
                LineDocumentViewModel.FromDiff(SampleDocuments.CreateDiff()),
                Strings.DiffTabTitle);

            _tabs.Add(tab);
            SelectedTab = tab;
            OnPropertyChanged(nameof(HasTabs));
            OnPropertyChanged(nameof(IsEmpty));
            RaiseStateChanged();
        }

        public void OpenCommandSample()
        {
            DocumentTabViewModel existing = _tabs.FirstOrDefault(t => t.Kind == DocumentTabKind.CommandOutput);
            if (existing != null)
            {
                SelectedTab = existing;
                return;
            }

            DocumentTab model = DocumentTab.CreateStatic(
                DocumentTabKind.CommandOutput,
                Strings.CommandOutputTabTitle,
                "p2-command");
            var tab = new DocumentTabViewModel(
                this,
                model,
                LineDocumentViewModel.FromCommand(SampleDocuments.CreateCommand()),
                Strings.CommandOutputTabTitle);

            _tabs.Add(tab);
            SelectedTab = tab;
            OnPropertyChanged(nameof(HasTabs));
            OnPropertyChanged(nameof(IsEmpty));
            RaiseStateChanged();
        }

        /// <summary>回到开始页：没有开始页标签时补一个，然后选中它；标签行右侧的 + 走这里。</summary>
        public void OpenStart()
        {
            DocumentTabViewModel existing = _tabs.FirstOrDefault(t => t.IsStart);
            if (existing != null)
            {
                SelectedTab = existing;
                return;
            }

            var model = DocumentTab.CreateStatic(
                DocumentTabKind.Start,
                Strings.StartTabTitle,
                "start");
            var tab = new DocumentTabViewModel(
                this,
                model,
                new StartDocumentViewModel(
                    OpenFileBrowser,
                    OpenTerminal,
                    OpenVersions,
                    OpenKnowledgeGraph,
                    HasWorkspace,
                    CanOpenKnowledgeGraph),
                Strings.StartTabTitle);

            _tabs.Add(tab);
            SelectedTab = tab;
            RaiseTabSetChanged();
        }

        /// <summary>右栏展开时调用：一个标签都没有就先落到开始页，而不是留一张白纸。</summary>
        public void OpenStartIfEmpty()
        {
            if (_tabs.Count == 0)
            {
                OpenStart();
            }
        }

        /// <summary>
        /// 收起开始页标签。只在内部用：开始页没有关闭按钮，也不接受 CloseTab，
        /// 让位给真实页面的路径统一走这里，避免经过选中项回填。
        /// </summary>
        private void RemoveStartTab()
        {
            DocumentTabViewModel start = _tabs.FirstOrDefault(t => t.IsStart);
            if (start == null)
            {
                return;
            }

            bool wasSelected = ReferenceEquals(start, _selectedTab);
            _tabs.Remove(start);

            if (wasSelected)
            {
                start.IsSelected = false;
                _selectedTab = null;
            }

            RaiseTabSetChanged();
        }

        /// <summary>清空选中项回到开始页；已打开标签保持不动，再点标签即可返回。</summary>
        public void ShowEmptyState()
        {
            OpenStart();
        }

        /// <summary>开始页的入口可用性随工作区 / 知识库开关变化。</summary>
        private void RefreshStartTab()
        {
            DocumentTabViewModel start = _tabs.FirstOrDefault(t => t.IsStart);
            var content = start == null ? null : start.Content as StartDocumentViewModel;
            if (content != null)
            {
                content.Refresh();
            }
        }

        /// <summary>开始页“查看文件”：打开工作区文件树页签。</summary>
        public void OpenFileBrowser()
        {
            if (CurrentWorkspace() == null)
            {
                return;
            }

            OpenFunctionTab(
                DocumentTabKind.FileBrowser,
                Strings.FileBrowserTitle,
                () => new FileBrowserDocumentViewModel(this, _fileCatalog, _workspaceProvider));
        }

        /// <summary>开始页“新建终端”：打开命令面板；命令仍走工具审批与命令沙箱。</summary>
        public void OpenTerminal()
        {
            if (CurrentWorkspace() == null)
            {
                return;
            }

            OpenFunctionTab(
                DocumentTabKind.Terminal,
                Strings.TerminalTitle,
                () => new TerminalDocumentViewModel(
                    _services,
                    _workspaceProvider,
                    _sessionIdProvider,
                    _permissionProvider));
        }

        /// <summary>开始页“版本历史”：打开当前工作区的版本列表。</summary>
        public void OpenVersions()
        {
            if (CurrentWorkspace() == null)
            {
                return;
            }

            OpenFunctionTab(
                DocumentTabKind.Versions,
                Strings.VersionsTitle,
                () => new VersionsDocumentViewModel(
                    _workspaceProvider,
                    GetVersionService,
                    _confirm,
                    _now,
                    _services == null
                        ? null
                        : (Func<string, string, string, CancellationToken, Task<TurnFileDiff>>)(
                            (snapshotId, parentId, path, token) => _services.GetVersionFileDiffAsync(
                                CurrentWorkspace(),
                                snapshotId,
                                parentId,
                                path,
                                token))));
        }

        /// <summary>开始页「知识图谱」：知识库页面与内链的可视化；不写配置，工作区切换时保留。</summary>
        public void OpenKnowledgeGraph()
        {
            if (!CanOpenKnowledgeGraph())
            {
                return;
            }

            OpenFunctionTab(
                DocumentTabKind.KnowledgeGraph,
                Strings.KnowledgeGraphTitle,
                () => new KnowledgeGraphDocumentViewModel(
                    () => _services.Knowledge.GetGraph(),
                    (path, title) => OpenFile(path, title)));
        }

        private bool CanOpenKnowledgeGraph()
        {
            return _services != null
                && _services.Knowledge != null
                && _services.Settings != null
                && _services.Settings.Agent.Knowledge.Enabled;
        }

        /// <summary>右栏已经打开的版本页（没有时返回 <c>null</c>）；改动卡片靠它定位文件。</summary>
        public VersionsDocumentViewModel FindVersionsDocument()
        {
            DocumentTabViewModel tab = _tabs.FirstOrDefault(t => t.Kind == DocumentTabKind.Versions);
            return tab == null ? null : tab.Content as VersionsDocumentViewModel;
        }

        /// <summary>
        /// 工作区切换：文件树 / 终端 / 版本页都绑定旧工作区，直接关掉；
        /// 文件预览标签与既有行为一致，保留。
        /// </summary>
        public void OnWorkspaceChanged()
        {
            foreach (DocumentTabViewModel tab in _tabs.ToList())
            {
                // 开始页不是工作区内容；知识图谱是全局知识库的视图，都不随工作区切换。
                if (tab.IsStart || tab.Kind == DocumentTabKind.KnowledgeGraph)
                {
                    continue;
                }

                if (tab.IsFunctionTab)
                {
                    CloseTab(tab);
                }
            }

            RefreshStartTab();
            OnPropertyChanged(nameof(ShowDocumentToolbar));
            CommandManager.InvalidateRequerySuggested();
        }

        private IWorkspaceVersionService GetVersionService()
        {
            Workspace workspace = CurrentWorkspace();
            if (workspace == null || _services == null)
            {
                return null;
            }

            return _services.GetVersionService(workspace);
        }

        private Workspace CurrentWorkspace()
        {
            return _workspaceProvider == null ? null : _workspaceProvider();
        }

        private bool HasWorkspace()
        {
            return CurrentWorkspace() != null;
        }

        private void OpenFunctionTab(
            DocumentTabKind kind,
            string title,
            Func<DocumentContentViewModel> contentFactory)
        {
            DocumentTabViewModel existing = _tabs.FirstOrDefault(t => t.Kind == kind);
            if (existing != null)
            {
                SelectedTab = existing;
                return;
            }

            if (_tabs.Count >= TabStripPolicy.MaxTabs)
            {
                CloseTab(_tabs[0]);
            }

            var model = DocumentTab.CreateStatic(kind, title);
            var tab = new DocumentTabViewModel(this, model, contentFactory(), title);
            _tabs.Add(tab);
            SelectedTab = tab;

            OnPropertyChanged(nameof(HasTabs));
            OnPropertyChanged(nameof(IsEmpty));
            RaiseStateChanged();
        }

        public void CloseTab(DocumentTabViewModel tab)
        {
            if (tab == null || tab.IsStart)
            {
                // 开始页没有关闭按钮；它只在真实页面被选中时由 RemoveStartTab 收起。
                return;
            }

            int index = _tabs.IndexOf(tab);
            if (index < 0)
            {
                return;
            }

            bool wasSelected = ReferenceEquals(tab, _selectedTab);
            _tabs.RemoveAt(index);
            UpdateFileWatch();
            UpdatePanelAutoRefresh();

            if (tab.IsFileTab && !_tabs.Any(t => t.IsFileTab
                && string.Equals(t.FilePath, tab.FilePath, StringComparison.OrdinalIgnoreCase)))
            {
                FileClosed?.Invoke(this, new FileOpenedEventArgs(tab.FilePath));
            }

            if (_tabs.Count == 0)
            {
                // 最后一个标签关掉后不留白屏：直接落到开始页。
                OpenStart();
                RaiseTabSetChanged();
                return;
            }

            if (wasSelected)
            {
                int next = TabStripPolicy.GetNextSelectionAfterClose(index, _tabs.Count);
                SelectedTab = next >= 0 ? _tabs[next] : null;

                if (SelectedTab != null)
                {
                    TabFocusRequested?.Invoke(this, new TabFocusRequestedEventArgs(SelectedTab));
                }
            }

            OnPropertyChanged(nameof(HasTabs));
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(ShowOpenStartButton));
            RaiseStateChanged();
        }

        /// <summary>文件被重命名：同步同路径标签，并重新加载预览。</summary>
        public void HandleFileRenamed(string oldPath, string newPath)
        {
            if (string.IsNullOrEmpty(oldPath) || string.IsNullOrEmpty(newPath))
            {
                return;
            }

            foreach (DocumentTabViewModel tab in _tabs.ToList())
            {
                if (!tab.IsFileTab
                    || !string.Equals(tab.FilePath, oldPath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                tab.ApplyRename(newPath, Path.GetFileName(newPath));
                tab.ReplaceContent(new LoadingDocumentContent());
                StartLoad(tab, tab.Model.ScrollOffset);
                FileClosed?.Invoke(this, new FileOpenedEventArgs(oldPath));
                FileOpened?.Invoke(this, new FileOpenedEventArgs(newPath));
            }

            RaiseStateChanged();
        }

        /// <summary>文件被删除：关闭所有指向该路径的标签。</summary>
        public void HandleFileDeleted(string filePath)
        {
            if (string.IsNullOrEmpty(filePath))
            {
                return;
            }

            foreach (DocumentTabViewModel tab in _tabs.ToList())
            {
                if (tab.IsFileTab
                    && string.Equals(tab.FilePath, filePath, StringComparison.OrdinalIgnoreCase))
                {
                    CloseTab(tab);
                }
            }
        }

        public void Save(UiSettings settings)
        {
            if (settings == null)
            {
                return;
            }

            var tabs = new List<DocumentTab>();
            foreach (DocumentTabViewModel tab in _tabs)
            {
                // 文件树 / 终端 / 版本是会话内的工作面板，开始页更只是入口目录：都不写进配置。
                if (tab.IsFunctionTab)
                {
                    continue;
                }

                if (tab.Content != null)
                {
                    tab.Model.ScrollOffset = tab.Content.ScrollOffset;
                }

                tabs.Add(tab.Model.Clone());
            }

            settings.OpenTabs = tabs;
            settings.SelectedTabId = _selectedTab == null || _selectedTab.IsStart ? null : _selectedTab.Id;
        }

        private void Restore(UiSettings settings)
        {
            if (settings == null || settings.OpenTabs == null)
            {
                return;
            }

            DocumentTabViewModel selected = null;

            foreach (DocumentTab model in settings.OpenTabs)
            {
                DocumentTabViewModel tab = CreateRestoredTab(model);
                if (tab == null)
                {
                    continue;
                }

                _tabs.Add(tab);

                if (string.Equals(model.Id, settings.SelectedTabId, StringComparison.Ordinal))
                {
                    selected = tab;
                }
            }

            if (selected == null && _tabs.Count > 0)
            {
                selected = _tabs[0];
            }

            SelectedTab = selected;

            if (_tabs.Count == 0)
            {
                OnPropertyChanged(nameof(HasTabs));
                OnPropertyChanged(nameof(IsEmpty));
            }

            UpdateFileWatch();
        }

        private DocumentTabViewModel CreateRestoredTab(DocumentTab model)
        {
            if (model == null)
            {
                return null;
            }

            switch (model.Kind)
            {
                case DocumentTabKind.File:
                    if (string.IsNullOrWhiteSpace(model.FilePath) || !File.Exists(model.FilePath))
                    {
                        return null;
                    }

                    var fileTab = new DocumentTabViewModel(
                        this,
                        model,
                        new LoadingDocumentContent(),
                        model.FilePath);
                    FileOpened?.Invoke(this, new FileOpenedEventArgs(model.FilePath));
                    StartLoad(fileTab, model.ScrollOffset);
                    return fileTab;

                // Diff / CommandOutput 是演示样例（只由离屏快照工具打开），不进持久化恢复：
                // 从旧配置里恢复出来的“假 diff / 假 netstat 输出”会被当成真实内容展示。
                default:
                    return null;
            }
        }

        private void StartLoad(DocumentTabViewModel tab, double scrollOffset)
        {
            _ = LoadFileCoreAsync(tab, scrollOffset);
        }

        private async Task LoadFileCoreAsync(DocumentTabViewModel tab, double scrollOffset)
        {
            try
            {
                // 先记下读之前的时间戳与大小：定时检查用同一组值判断“文件变了没有”。
                tab.CaptureFileStamp();

                FilePreview preview = await _previewService.LoadAsync(
                    tab.FilePath,
                    CancellationToken.None);

                DocumentContentViewModel content = await CreateContentAsync(tab.FilePath, preview);
                content.ScrollOffset = scrollOffset;
                tab.ReplaceContent(content);
                tab.NotifyMetaChanged();

                if (ReferenceEquals(tab, _selectedTab))
                {
                    WatchSelectedContent();
                    OnPropertyChanged(nameof(SelectedTab));
                    OnPropertyChanged(nameof(CanFind));
                    OnPropertyChanged(nameof(ShowFindBar));
                    OnPropertyChanged(nameof(ShowTruncationNotice));
                    OnPropertyChanged(nameof(TruncationText));

                    if (IsFindOpen)
                    {
                        ApplyFind();
                    }
                }

                CommandManager.InvalidateRequerySuggested();
                RaiseStateChanged();
            }
            catch (Exception ex)
            {
                tab.ReplaceContent(new ErrorDocumentContent("读取失败：" + ex.Message));
                tab.NotifyMetaChanged();
                if (ReferenceEquals(tab, _selectedTab))
                {
                    WatchSelectedContent();
                }
            }
        }

        /// <summary>订阅当前文档的脏标记，供操作栏的保存按钮与 Ctrl+S 使用。</summary>
        private void WatchSelectedContent()
        {
            DocumentContentViewModel content = _selectedTab == null ? null : _selectedTab.Content;
            if (!ReferenceEquals(_watchedContent, content))
            {
                if (_watchedContent != null)
                {
                    _watchedContent.PropertyChanged -= OnWatchedContentPropertyChanged;
                }

                _watchedContent = content;
                if (_watchedContent != null)
                {
                    _watchedContent.PropertyChanged += OnWatchedContentPropertyChanged;
                }
            }

            UpdateSaveState();
        }

        private void OnWatchedContentPropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == "IsDirty" || e.PropertyName == "CanSave")
            {
                UpdateSaveState();
            }
        }

        private void UpdateSaveState()
        {
            var savable = _selectedTab == null ? null : _selectedTab.Content as ISavableDocument;
            ShowSaveButton = savable != null && savable.CanSave && savable.IsDirty;
        }

        /// <summary>Ctrl+S / 操作栏保存按钮：交给当前文档自己落盘。</summary>
        public void SaveSelectedDocument()
        {
            var savable = _selectedTab == null ? null : _selectedTab.Content as ISavableDocument;
            if (savable != null && savable.CanSave)
            {
                savable.RequestSave();
            }
        }

        private async Task<DocumentContentViewModel> CreateContentAsync(string filePath, FilePreview preview)
        {
            // Word / Excel / PowerPoint（OOXML）先走只读预览：它们本身是二进制，
            // 但不应落到“不支持的文件”卡片。
            if (_officePreviews != null && OfficeFileKinds.Detect(filePath).HasValue)
            {
                try
                {
                    OfficePreview office = await Task.Run(() => _officePreviews.Load(filePath));
                    return new OfficeDocumentViewModel(office);
                }
                catch (Exception ex)
                {
                    return new ErrorDocumentContent("Office 文档读取失败：" + ex.Message);
                }
            }

            FilePreviewKind kind = FileTreePolicy.GetPreviewKind(filePath);
            if (kind == FilePreviewKind.Image)
            {
                var image = new ImageDocumentViewModel(filePath);
                return image.HasError ? (DocumentContentViewModel)new ErrorDocumentContent(image.ErrorMessage) : image;
            }

            // 编辑器自己整段读取（不经过预览的 2 MB / 5000 行截断），编码也由它探测。
            if (_textFileService != null)
            {
                TextFileContent fileContent = await _textFileService.LoadAsync(
                    filePath,
                    null,
                    CancellationToken.None);

                if (fileContent.HasError)
                {
                    return new ErrorDocumentContent(fileContent.ErrorMessage);
                }

                if (fileContent.IsBinary)
                {
                    return new BinaryDocumentContent(filePath, fileContent.ByteLength);
                }

                if (string.Equals(Path.GetExtension(filePath), ".svg", StringComparison.OrdinalIgnoreCase))
                {
                    return new SvgDocumentViewModel(_textFileService, fileContent, _editorAutoSave);
                }

                if (kind == FilePreviewKind.Markdown)
                {
                    try
                    {
                        FilePreview info = CreatePreviewInfo(fileContent);
                        MarkdownDocument document = await ParseMarkdownAsync(filePath, fileContent);
                        var editor = new CodeEditorViewModel(
                            _textFileService,
                            fileContent,
                            CodeLanguage.Markdown,
                            _editorAutoSave);
                        var previewViewModel = new MarkdownDocumentViewModel(info, document, _clipboard, this);
                        return new MarkdownEditorDocumentViewModel(
                            editor,
                            previewViewModel,
                            _clipboard,
                            this,
                            info);
                    }
                    catch (Exception ex)
                    {
                        return new ErrorDocumentContent("Markdown 解析失败：" + ex.Message);
                    }
                }

                return new CodeEditorViewModel(
                    _textFileService,
                    fileContent,
                    CodeLanguageDetector.Detect(filePath),
                    _editorAutoSave);
            }

            if (preview == null)
            {
                return new ErrorDocumentContent(Strings.FileMissingError);
            }

            if (preview.HasError)
            {
                return new ErrorDocumentContent(preview.ErrorMessage);
            }

            if (preview.IsBinary)
            {
                return new BinaryDocumentContent(filePath, preview.ByteLength);
            }

            if (kind == FilePreviewKind.Markdown)
            {
                try
                {
                    var info = new FileInfo(filePath);
                    MarkdownDocument document;

                    if (preview.Content != null && preview.Content.Length > 256 * 1024)
                    {
                        // 大文档解析放后台线程，UI 只接收结果。
                        document = await Task.Run(() => _markdownCache.GetOrParse(
                            filePath,
                            info.LastWriteTimeUtc,
                            info.Length,
                            preview.Content));
                    }
                    else
                    {
                        document = _markdownCache.GetOrParse(
                            filePath,
                            info.LastWriteTimeUtc,
                            info.Length,
                            preview.Content);
                    }

                    return new MarkdownDocumentViewModel(preview, document, _clipboard, this);
                }
                catch (Exception ex)
                {
                    return new ErrorDocumentContent("Markdown 解析失败：" + ex.Message);
                }
            }

            return LineDocumentViewModel.FromText(
                preview,
                FileTreePolicy.IsCodeFile(filePath));
        }

        private static FilePreview CreatePreviewInfo(TextFileContent content)
        {
            return new FilePreview
            {
                FilePath = content.FilePath,
                Exists = true,
                IsBinary = false,
                EncodingName = content.Encoding == null ? "UTF-8" : content.Encoding.DisplayName,
                HasBom = content.HasBom,
                NewLine = content.NewLine,
                ByteLength = content.ByteLength,
                LineCount = content.LineCount,
                TotalLineCount = content.LineCount,
                Content = content.Text,
                MetaText = DocumentMetaFormatter.Format(
                    content.Encoding == null ? "UTF-8" : content.Encoding.DisplayName,
                    content.NewLine,
                    content.ByteLength,
                    content.LineCount)
            };
        }

        private async Task<MarkdownDocument> ParseMarkdownAsync(string filePath, TextFileContent content)
        {
            var info = new FileInfo(filePath);
            string text = content.Text ?? string.Empty;
            if (text.Length > 256 * 1024)
            {
                return await Task.Run(() => _markdownCache.GetOrParse(
                    filePath,
                    info.LastWriteTimeUtc,
                    info.Length,
                    text));
            }

            return _markdownCache.GetOrParse(filePath, info.LastWriteTimeUtc, info.Length, text);
        }

        private void ReloadSelectedTab()
        {
            ReloadFileTab(_selectedTab);
        }

        /// <summary>
        /// 重新读取某个文件标签；定时检查发现磁盘变化时也走这里。
        /// 保留原滚动位置，选中项只刷新与查找 / 截断有关的状态。
        /// </summary>
        private void ReloadFileTab(DocumentTabViewModel tab)
        {
            if (tab == null || !tab.IsFileTab || (tab.Content != null && tab.Content.IsLoading))
            {
                return;
            }

            double offset = tab.Content == null ? 0 : tab.Content.ScrollOffset;
            tab.ReplaceContent(new LoadingDocumentContent(tab.MetaText));
            tab.NotifyMetaChanged();

            if (ReferenceEquals(tab, _selectedTab))
            {
                WatchSelectedContent();
                OnPropertyChanged(nameof(CanFind));
                OnPropertyChanged(nameof(ShowFindBar));
                OnPropertyChanged(nameof(ShowTruncationNotice));
                OnPropertyChanged(nameof(TruncationText));
            }

            StartLoad(tab, offset);
        }

        /// <summary>
        /// 每 3 秒比一次磁盘戳（最后写入时间 + 字节数）：文件被外部改过就自动重载。
        /// 只在有文件标签时跑；diff / 命令输出没有真实文件，不参与。
        /// </summary>
        private void CheckFileChanges()
        {
            foreach (DocumentTabViewModel tab in _tabs.ToList())
            {
                if (!tab.IsFileTab || !tab.HasFileStamp)
                {
                    continue;
                }

                if (tab.Content != null && tab.Content.IsLoading)
                {
                    continue;
                }

                FileInfo info;
                try
                {
                    info = new FileInfo(tab.FilePath);
                }
                catch (Exception)
                {
                    continue;
                }

                if (!info.Exists
                    || (info.LastWriteTimeUtc == tab.LastWriteUtc && info.Length == tab.LastLength))
                {
                    continue;
                }

                // 编辑器里有未保存的修改时，不用磁盘内容盖掉它（保存后再由下一轮检查收敛）。
                var savable = tab.Content as ISavableDocument;
                if (savable != null)
                {
                    if (savable.IsDirty)
                    {
                        continue;
                    }

                    // 磁盘上的版本正是编辑器刚写下去的：同步标签戳，不再重载（保住光标与滚动位置）。
                    if (savable.DiskStampUtc != DateTime.MinValue
                        && info.LastWriteTimeUtc == savable.DiskStampUtc
                        && info.Length == savable.DiskLength)
                    {
                        tab.UpdateFileStamp(info.LastWriteTimeUtc, info.Length);
                        continue;
                    }
                }

                ReloadFileTab(tab);
            }
        }

        /// <summary>
        /// 文件面板（文件树）的自动刷新跟着“当前选中页”走：选中时启动、切走时停止。
        /// 不依赖视图的 Loaded / IsVisible——离屏渲染与后台窗口里没有这两个信号，
        /// 而且刷新只读目录，收起右栏时多跑一张表的代价可以忽略。
        /// </summary>
        private void UpdatePanelAutoRefresh()
        {
            foreach (DocumentTabViewModel tab in _tabs)
            {
                var browser = tab.Content as FileBrowserDocumentViewModel;
                if (browser == null)
                {
                    continue;
                }

                if (ReferenceEquals(tab, _selectedTab))
                {
                    browser.StartAutoRefresh();
                }
                else
                {
                    browser.StopAutoRefresh();
                }
            }
        }

        /// <summary>回归：磁盘轮询只在有文件标签时跑。</summary>
        private void UpdateFileWatch()
        {
            if (!_tabs.Any(t => t.IsFileTab))
            {
                if (_fileWatchTimer != null)
                {
                    _fileWatchTimer.Stop();
                }

                return;
            }

            if (_fileWatchTimer == null)
            {
                _fileWatchTimer = new DispatcherTimer(DispatcherPriority.Background)
                {
                    Interval = FileWatchInterval
                };
                _fileWatchTimer.Tick += (sender, args) => CheckFileChanges();
            }

            if (!_fileWatchTimer.IsEnabled)
            {
                _fileWatchTimer.Start();
            }
        }

        private void OpenFileFromPicker()
        {
            string file = _filePicker.PickFile(
                Strings.OpenFileDialogTitle,
                null,
                "文本与 Markdown|*.md;*.markdown;*.txt;*.json;*.cs;*.xaml;*.xml;*.log;*.ps1;*.config;*.yml;*.yaml;*.sql;*.html;*.css;*.js;*.ts|图片|*.png;*.jpg;*.jpeg;*.bmp;*.gif|所有文件|*.*");

            if (!string.IsNullOrEmpty(file))
            {
                OpenFile(file, Path.GetFileName(file));
            }
        }

        private void SelectTabFromParameter(object parameter)
        {
            var tab = parameter as DocumentTabViewModel;
            if (tab != null)
            {
                SelectedTab = tab;
                return;
            }

            string id = parameter as string;
            if (!string.IsNullOrEmpty(id))
            {
                SelectedTab = _tabs.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));
            }
        }

        private void CloseTabFromParameter(object parameter)
        {
            CloseTab(parameter as DocumentTabViewModel);
        }

        private void ToggleFind()
        {
            if (!CanFind)
            {
                return;
            }

            IsFindOpen = !IsFindOpen;
            if (IsFindOpen)
            {
                ApplyFind();
            }
            else
            {
                CloseFind();
            }
        }

        private void CloseFind()
        {
            IsFindOpen = false;
            FindSummary = string.Empty;
            _findMatchCount = 0;
            _findMatchIndex = -1;

            if (_selectedTab != null && _selectedTab.Content != null)
            {
                _selectedTab.Content.ClearFind();
            }

            FindQuery = string.Empty;
        }

        private void ApplyFind()
        {
            if (_selectedTab == null || _selectedTab.Content == null || !_selectedTab.Content.CanFind)
            {
                _findMatchCount = 0;
                _findMatchIndex = -1;
                FindSummary = string.Empty;
                return;
            }

            _findMatchCount = _selectedTab.Content.Find(FindQuery);
            _findMatchIndex = _findMatchCount > 0 ? 0 : -1;

            if (_findMatchCount > 0)
            {
                _selectedTab.Content.GoToFindMatch(_findMatchIndex);
            }

            UpdateFindSummary();
        }

        private void MoveMatch(bool forward)
        {
            if (_findMatchCount <= 0 || _selectedTab == null || _selectedTab.Content == null)
            {
                return;
            }

            _findMatchIndex = TextSearchPolicy.NextIndex(_findMatchIndex, _findMatchCount, forward);
            _selectedTab.Content.GoToFindMatch(_findMatchIndex);
            UpdateFindSummary();
        }

        private void UpdateFindSummary()
        {
            if (string.IsNullOrWhiteSpace(FindQuery))
            {
                FindSummary = string.Empty;
                return;
            }

            if (_findMatchCount <= 0)
            {
                FindSummary = Strings.FindNoMatches;
                return;
            }

            FindSummary = Strings.FindPosition(_findMatchIndex + 1, _findMatchCount);
        }

        private void RaiseStateChanged()
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        private void RaiseTabSetChanged()
        {
            OnPropertyChanged(nameof(HasTabs));
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(ShowOpenStartButton));
        }
    }

    public sealed class TabFocusRequestedEventArgs : EventArgs
    {
        public TabFocusRequestedEventArgs(DocumentTabViewModel tab)
        {
            Tab = tab;
        }

        public DocumentTabViewModel Tab { get; }
    }

    public sealed class FileOpenedEventArgs : EventArgs
    {
        public FileOpenedEventArgs(string filePath)
        {
            FilePath = filePath;
        }

        public string FilePath { get; }
    }
}
