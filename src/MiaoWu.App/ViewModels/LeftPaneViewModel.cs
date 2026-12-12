using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using MiaoWu.App.Mvvm;
using MiaoWu.App.Resources;
using MiaoWu.App.Services;
using MiaoWu.Core.Abstractions;
using MiaoWu.Core.Knowledge;
using MiaoWu.Core.Sessions;
using MiaoWu.Core.Workspaces;

namespace MiaoWu.App.ViewModels
{
    /// <summary>
    /// 左栏：工作区手风琴（同时只展开一个）+ 活动工作区的会话/文件视图。
    /// 工作区行固定在上方，活动内容在下方独立虚拟化，保证 120 条会话时其它工作区仍可达。
    /// </summary>
    public sealed class LeftPaneViewModel : ObservableObject
    {
        private readonly ISessionCatalog _sessionCatalog;
        private readonly IFileCatalog _fileCatalog;
        private readonly ISessionEditor _sessionEditor;
        private readonly IFileEditor _fileEditor;
        private readonly IFolderPicker _folderPicker;
        private readonly IFilePicker _filePicker;
        private readonly IDialogService _dialogs;
        private readonly UpdateCoordinator _updates;
        private readonly ObservableCollection<WorkspaceItemViewModel> _workspaces;
        private readonly HashSet<string> _openedFiles =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private WorkspaceItemViewModel _activeWorkspace;
        private readonly WorkspaceItemViewModel _knowledge;
        private string _inlineError;
        private bool _isSchedulesOpen;
        private bool _isMarketOpen;
        private bool _isKnowledgeEnabled = true;
        private bool _hasKnowledgeAttention;

        public LeftPaneViewModel(
            ISessionCatalog sessionCatalog,
            IFileCatalog fileCatalog,
            ISessionEditor sessionEditor,
            IFileEditor fileEditor,
            IFolderPicker folderPicker,
            IFilePicker filePicker,
            IDialogService dialogs,
            WorkspaceCollection collection,
            DateTime now,
            UpdateCoordinator updates = null,
            Workspace knowledgeWorkspace = null)
        {
            _sessionCatalog = sessionCatalog ?? throw new ArgumentNullException(nameof(sessionCatalog));
            _fileCatalog = fileCatalog ?? throw new ArgumentNullException(nameof(fileCatalog));
            _sessionEditor = sessionEditor ?? throw new ArgumentNullException(nameof(sessionEditor));
            _fileEditor = fileEditor ?? throw new ArgumentNullException(nameof(fileEditor));
            _folderPicker = folderPicker ?? throw new ArgumentNullException(nameof(folderPicker));
            _filePicker = filePicker ?? throw new ArgumentNullException(nameof(filePicker));
            _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
            _updates = updates;
            Now = now;

            _workspaces = new ObservableCollection<WorkspaceItemViewModel>();
            AddWorkspaceCommand = new RelayCommand(AddWorkspace);
            RemoveWorkspaceCommand = new RelayCommand(RemoveWorkspace);
            ActivateWorkspaceCommand = new RelayCommand(ActivateWorkspaceFromParameter);
            ToggleViewCommand = new RelayCommand(ToggleViewFromParameter);
            OpenSettingsCommand = new RelayCommand(RaiseSettingsRequested);
            OpenMarketplaceCommand = new RelayCommand(RaiseMarketplaceRequested);
            OpenScheduledTasksCommand = new RelayCommand(RaiseScheduledTasksRequested);
            OpenPersonalKnowledgeCommand = new RelayCommand(RaisePersonalKnowledgeRequested);
            InstallUpdateCommand = new RelayCommand(InstallReadyUpdate);
            NewSessionCommand = new RelayCommand(RaiseNewSessionRequested, () => _activeWorkspace != null);
            IEnumerable<Workspace> workspaces = collection == null
                ? new Workspace[0]
                : WorkspacePolicy.Sort(collection.Workspaces);

            foreach (Workspace workspace in workspaces)
            {
                var item = new WorkspaceItemViewModel(this, workspace, _sessionCatalog, _fileCatalog);
                AttachWorkspaceItem(item);
                item.LoadSessionCount();
                _workspaces.Add(item);
            }

            // 知识库是固定入口：不进工作区列表、不写 workspaces.json，
            // 但复用工作区的会话 / 文件两套行与中右栏绑定。文件视图只看 wiki 目录内部
            // （entities / queries / raw / template / .state 等都不进左栏）。
            if (knowledgeWorkspace != null)
            {
                _knowledge = new WorkspaceItemViewModel(
                    this,
                    knowledgeWorkspace,
                    _sessionCatalog,
                    _fileCatalog,
                    Path.Combine(knowledgeWorkspace.Path, KnowledgeSlug.WikiFolder));
                AttachWorkspaceItem(_knowledge);
            }

            WorkspaceItemViewModel target = _workspaces.FirstOrDefault(
                w => collection != null && string.Equals(w.Id, collection.ActiveWorkspaceId, StringComparison.Ordinal));

            if (target == null)
            {
                target = _workspaces.FirstOrDefault(w => w.Model.IsExpanded);
            }

            if (target == null && _workspaces.Count > 0)
            {
                target = _workspaces[0];
            }

            if (target != null)
            {
                ActivateWorkspace(target);
                if (collection != null && !string.IsNullOrEmpty(collection.ActiveWorkspaceId)
                    && string.Equals(target.Id, collection.ActiveWorkspaceId, StringComparison.Ordinal)
                    && !string.IsNullOrWhiteSpace(collection.ActiveWorkspaceId))
                {
                    // 会话选中由 UiSettings.ActiveSessionId 恢复；这里先把行建出来。
                    target.EnsureSessionsLoaded();
                }
            }

            if (_updates != null)
            {
                _updates.PropertyChanged += OnUpdateStateChanged;
            }

            OnPropertyChanged(nameof(HasWorkspaces));
            OnPropertyChanged(nameof(IsEmpty));
        }

        public event EventHandler StateChanged;

        public event EventHandler<FileOpenRequestedEventArgs> FileOpenRequested;

        public event EventHandler SettingsRequested;

        public event EventHandler MarketplaceRequested;

        /// <summary>用户点击“定时任务”。由主壳打开整页任务页。</summary>
        public event EventHandler ScheduledTasksRequested;

        /// <summary>用户点击“个人知识”。由主壳展开知识库上下文（会话 / 文件树）。</summary>
        public event EventHandler PersonalKnowledgeRequested;

        /// <summary>活动工作区的选中会话变化（含首次加载与新建后选中）。</summary>
        public event EventHandler SessionSelectionChanged;

        /// <summary>用户点击“新建会话”。由主窗口创建真实的 .miaowu 会话。</summary>
        public event EventHandler NewSessionRequested;

        /// <summary>左栏重命名会话成功后通知主窗口同步右栏标题。</summary>
        public event EventHandler<SessionRenamedEventArgs> SessionRenamed;

        /// <summary>用户要求删除会话；由主窗口先关停运行中的会话再删文件。</summary>
        public event EventHandler<SessionActionRequestedEventArgs> SessionDeleteRequested;

        /// <summary>用户要求导出会话；由主窗口读取 transcript 并落盘。</summary>
        public event EventHandler<SessionActionRequestedEventArgs> SessionExportRequested;

        /// <summary>用户要求清空工作区会话；由主窗口统一关停并删除。</summary>
        public event EventHandler<WorkspaceActionRequestedEventArgs> ClearSessionsRequested;

        /// <summary>
        /// 用户确认删除工作区（整个文件夹移入回收站）；由主窗口先关停该工作区的会话，
        /// 再把文件夹移入回收站，成功后调用 <see cref="CompleteWorkspaceRemoval"/> 收掉列表项。
        /// </summary>
        public event EventHandler<WorkspaceActionRequestedEventArgs> WorkspaceDeleteRequested;

        /// <summary>文件重命名/删除后通知主窗口同步中栏标签。</summary>
        public event EventHandler<FileRenamedEventArgs> FileRenamed;

        public event EventHandler<FileDeletedEventArgs> FileDeleted;

        public DateTime Now { get; }

        /// <summary>
        /// 会话行的活动状态（运行 / 待处理 / 失败 / 完成）。主壳持有运行时事件与挂起请求，
        /// 左栏只按 id 取值；为 null 时一律当 None（设计器与测试里没有服务）。
        /// </summary>
        public Func<string, SessionActivityKind> SessionActivityProvider { get; set; }

        public SessionActivityKind GetSessionActivity(string sessionId)
        {
            Func<string, SessionActivityKind> provider = SessionActivityProvider;
            return provider == null ? SessionActivityKind.None : provider(sessionId);
        }

        /// <summary>状态点变化时刷新所有已建会话行，不重新读会话索引。</summary>
        public void RefreshSessionActivity()
        {
            foreach (WorkspaceItemViewModel item in _workspaces)
            {
                item.RefreshSessionActivity();
            }

            if (_knowledge != null)
            {
                _knowledge.RefreshSessionActivity();
            }
        }

        public ObservableCollection<WorkspaceItemViewModel> Workspaces
        {
            get { return _workspaces; }
        }

        public WorkspaceItemViewModel ActiveWorkspace
        {
            get { return _activeWorkspace; }
        }

        public bool HasWorkspaces
        {
            get { return _workspaces.Count > 0; }
        }

        public bool IsEmpty
        {
            get { return _workspaces.Count == 0; }
        }

        public bool HasActiveWorkspace
        {
            get { return _activeWorkspace != null; }
        }

        /// <summary>定时任务整页是否打开；左栏入口据此显示选中态。</summary>
        public bool IsSchedulesOpen
        {
            get { return _isSchedulesOpen; }
        }

        /// <summary>能力市场整页是否打开；左栏入口据此显示选中态。</summary>
        public bool IsMarketOpen
        {
            get { return _isMarketOpen; }
        }

        /// <summary>个人知识入口展开的固定行（不进工作区列表）。</summary>
        public WorkspaceItemViewModel Knowledge
        {
            get { return _knowledge; }
        }

        /// <summary>知识库当前是否是活动上下文（中右栏随之绑定知识库工作区）。</summary>
        public bool IsKnowledgeActive
        {
            get { return _knowledge != null && ReferenceEquals(_activeWorkspace, _knowledge); }
        }

        /// <summary>个人知识入口是否处于选中态。</summary>
        public bool IsKnowledgeOpen
        {
            get { return IsKnowledgeActive; }
        }

        /// <summary>展开知识库上下文：收起全部工作区，中右栏复用会话与文档面板。</summary>
        public void ActivateKnowledge()
        {
            if (_knowledge == null)
            {
                return;
            }

            WorkspacePolicy.ExpandOnly(_workspaces.Select(w => w.Model), null);
            foreach (WorkspaceItemViewModel item in _workspaces)
            {
                item.RefreshExpansion();
            }

            _knowledge.Model.IsExpanded = true;
            _knowledge.RefreshExpansion();
            _activeWorkspace = _knowledge;
            try
            {
                // 知识根同时是工作区：第一次展开就把 .miaowu 的保留目录建出来。
                _sessionCatalog.EnsureWorkspace(_knowledge.Model);
            }
            catch (Exception)
            {
                // 只读盘 / 权限不足时退回“空会话”，错误由内联错误条承担。
            }

            _knowledge.EnsureSessionsLoaded();
            if (_knowledge.IsFilesView)
            {
                _knowledge.EnsureTreeLoaded();
            }

            InlineError = null;
            OnPropertyChanged(nameof(ActiveWorkspace));
            OnPropertyChanged(nameof(HasActiveWorkspace));
            OnPropertyChanged(nameof(ActiveSessionId));
            OnPropertyChanged(nameof(CanCreateSession));
            OnPropertyChanged(nameof(IsKnowledgeActive));
            OnPropertyChanged(nameof(IsKnowledgeOpen));
            RaiseStateChanged();
            RaiseSessionSelectionChanged();
        }

        /// <summary>收起知识库上下文并把活动上下文清空（回到未选工作区）。</summary>
        public void CollapseKnowledge()
        {
            if (_knowledge == null)
            {
                return;
            }

            _knowledge.Model.IsExpanded = false;
            _knowledge.RefreshExpansion();
            if (ReferenceEquals(_activeWorkspace, _knowledge))
            {
                _activeWorkspace = null;
            }

            InlineError = null;
            OnPropertyChanged(nameof(ActiveWorkspace));
            OnPropertyChanged(nameof(HasActiveWorkspace));
            OnPropertyChanged(nameof(ActiveSessionId));
            OnPropertyChanged(nameof(CanCreateSession));
            OnPropertyChanged(nameof(IsKnowledgeActive));
            OnPropertyChanged(nameof(IsKnowledgeOpen));
            RaiseStateChanged();
            RaiseSessionSelectionChanged();
        }

        /// <summary>有未处理体检结果时，个人知识入口图标右侧显示 6px 琥珀点。</summary>
        public bool HasKnowledgeAttention
        {
            get { return _hasKnowledgeAttention; }
        }

        /// <summary>个人知识是否启用；关闭后入口隐藏，文件保留。</summary>
        public bool IsKnowledgeEnabled
        {
            get { return _isKnowledgeEnabled; }
        }

        public void SetKnowledgeEnabled(bool enabled)
        {
            if (_isKnowledgeEnabled == enabled)
            {
                return;
            }

            _isKnowledgeEnabled = enabled;
            OnPropertyChanged(nameof(IsKnowledgeEnabled));
        }

        /// <summary>主壳在页面切换后同步两个整页入口的选中态。</summary>
        public void SetPageStates(bool schedulesOpen, bool marketOpen)
        {
            if (_isSchedulesOpen != schedulesOpen)
            {
                _isSchedulesOpen = schedulesOpen;
                OnPropertyChanged(nameof(IsSchedulesOpen));
            }

            if (_isMarketOpen != marketOpen)
            {
                _isMarketOpen = marketOpen;
                OnPropertyChanged(nameof(IsMarketOpen));
            }
        }

        /// <summary>主壳读到体检摘要后同步未处理发现的提醒点。</summary>
        public void SetKnowledgeAttention(bool hasAttention)
        {
            if (_hasKnowledgeAttention == hasAttention)
            {
                return;
            }

            _hasKnowledgeAttention = hasAttention;
            OnPropertyChanged(nameof(HasKnowledgeAttention));
        }

        public string InlineError
        {
            get { return _inlineError; }
            private set
            {
                if (string.Equals(_inlineError, value, StringComparison.Ordinal))
                {
                    return;
                }

                _inlineError = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasInlineError));
            }
        }

        public bool HasInlineError
        {
            get { return !string.IsNullOrEmpty(_inlineError); }
        }

        /// <summary>P3 起可从任意工作区新建会话。</summary>
        public bool CanCreateSession
        {
            get { return _activeWorkspace != null; }
        }

        public string NewSessionToolTip
        {
            get { return "新建会话 (Ctrl+N)"; }
        }

        public string ActiveSessionId
        {
            get
            {
                return _activeWorkspace == null || _activeWorkspace.SelectedSession == null
                    ? null
                    : _activeWorkspace.SelectedSession.Session.Id;
            }
        }

        /// <summary>按工作区 id 找显示名；定时任务页面用来显示关联工作区。</summary>
        public string FindWorkspaceName(string workspaceId)
        {
            if (string.IsNullOrWhiteSpace(workspaceId))
            {
                return null;
            }

            for (int i = 0; i < _workspaces.Count; i++)
            {
                if (string.Equals(_workspaces[i].Id, workspaceId, StringComparison.Ordinal))
                {
                    return _workspaces[i].Name;
                }
            }

            return null;
        }

        public string SearchToolTip
        {
            get { return Strings.SearchPendingHint; }
        }

        public RelayCommand AddWorkspaceCommand { get; }

        public RelayCommand RemoveWorkspaceCommand { get; }

        public RelayCommand ActivateWorkspaceCommand { get; }

        public RelayCommand ToggleViewCommand { get; }

        public RelayCommand OpenSettingsCommand { get; }

        public RelayCommand OpenMarketplaceCommand { get; }

        public RelayCommand OpenScheduledTasksCommand { get; }

        public RelayCommand OpenPersonalKnowledgeCommand { get; }

        /// <summary>左栏设置按钮右侧的更新入口：拉起已下载的安装程序。</summary>
        public RelayCommand InstallUpdateCommand { get; }

        /// <summary>后台已下载安装包：在设置按钮右侧显示更新图标。</summary>
        public bool HasUpdateReady
        {
            get { return _updates != null && _updates.IsUpdateReady; }
        }

        public string UpdateReadyToolTip
        {
            get
            {
                if (_updates == null || !_updates.IsUpdateReady)
                {
                    return "安装更新";
                }

                return string.IsNullOrWhiteSpace(_updates.ReadyVersion)
                    ? "更新已下载，点击安装"
                    : "更新 " + _updates.ReadyVersion + " 已下载，点击安装";
            }
        }

        public RelayCommand NewSessionCommand { get; }

        /// <summary>手风琴：展开指定工作区，其余收起；已展开的保持不动。</summary>
        public void ActivateWorkspace(WorkspaceItemViewModel workspace)
        {
            if (ReferenceEquals(workspace, _knowledge))
            {
                ActivateKnowledge();
                return;
            }

            if (workspace == null || !_workspaces.Contains(workspace))
            {
                return;
            }

            // 切回普通工作区时把知识库展开项收起来，背景选中态跟着消失。
            if (_knowledge != null && _knowledge.Model.IsExpanded)
            {
                _knowledge.Model.IsExpanded = false;
                _knowledge.RefreshExpansion();
            }

            WorkspacePolicy.ExpandOnly(_workspaces.Select(w => w.Model), workspace.Id);
            _activeWorkspace = workspace;

            foreach (WorkspaceItemViewModel item in _workspaces)
            {
                item.RefreshExpansion();
            }

            workspace.EnsureSessionsLoaded();
            if (workspace.IsFilesView)
            {
                workspace.EnsureTreeLoaded();
            }

            InlineError = null;
            OnPropertyChanged(nameof(ActiveWorkspace));
            OnPropertyChanged(nameof(HasActiveWorkspace));
            OnPropertyChanged(nameof(ActiveSessionId));
            OnPropertyChanged(nameof(CanCreateSession));
            OnPropertyChanged(nameof(IsKnowledgeActive));
            OnPropertyChanged(nameof(IsKnowledgeOpen));
            RaiseStateChanged();
            RaiseSessionSelectionChanged();
        }

        /// <summary>
        /// 取消工作区选中：收起全部工作区与知识库、清掉活动工作区与会话选中。
        /// 能力市场 / 定时任务这类全局页面打开时用这个把左栏恢复成“未选工作区”。
        /// </summary>
        public void ClearActiveWorkspace()
        {
            bool knowledgeExpanded = _knowledge != null && _knowledge.Model.IsExpanded;
            if (_activeWorkspace == null
                && !knowledgeExpanded
                && !_workspaces.Any(item => item.Model.IsExpanded))
            {
                return;
            }

            if (knowledgeExpanded)
            {
                _knowledge.Model.IsExpanded = false;
                _knowledge.RefreshExpansion();
            }

            WorkspacePolicy.ExpandOnly(_workspaces.Select(w => w.Model), null);
            foreach (WorkspaceItemViewModel item in _workspaces)
            {
                item.RefreshExpansion();
            }

            _activeWorkspace = null;
            InlineError = null;
            OnPropertyChanged(nameof(ActiveWorkspace));
            OnPropertyChanged(nameof(HasActiveWorkspace));
            OnPropertyChanged(nameof(ActiveSessionId));
            OnPropertyChanged(nameof(CanCreateSession));
            OnPropertyChanged(nameof(IsKnowledgeActive));
            OnPropertyChanged(nameof(IsKnowledgeOpen));
            RaiseStateChanged();
            RaiseSessionSelectionChanged();
        }

        /// <summary>单击工作区行：已展开的收起，其余展开（保持手风琴单选）。</summary>
        public void ToggleWorkspace(WorkspaceItemViewModel workspace)
        {
            if (ReferenceEquals(workspace, _knowledge))
            {
                if (IsKnowledgeActive && _knowledge.Model.IsExpanded)
                {
                    CollapseKnowledge();
                }
                else
                {
                    ActivateKnowledge();
                }

                return;
            }

            if (workspace == null || !_workspaces.Contains(workspace))
            {
                return;
            }

            bool collapsedHere = ReferenceEquals(workspace, _activeWorkspace) && workspace.Model.IsExpanded;
            if (!collapsedHere)
            {
                ActivateWorkspace(workspace);
                return;
            }

            WorkspacePolicy.ExpandOnly(_workspaces.Select(w => w.Model), null);
            foreach (WorkspaceItemViewModel item in _workspaces)
            {
                item.RefreshExpansion();
            }

            InlineError = null;
            RaiseStateChanged();
        }

        public void SetActiveView(WorkspaceView view)
        {
            if (_activeWorkspace == null)
            {
                return;
            }

            _activeWorkspace.SetView(view);
            OnPropertyChanged(nameof(ActiveView));
        }

        public WorkspaceView ActiveView
        {
            get
            {
                return _activeWorkspace == null
                    ? WorkspaceView.Sessions
                    : _activeWorkspace.Model.View;
            }
        }

        public void NotifyWorkspaceStateChanged()
        {
            RaiseStateChanged();
        }

        /// <summary>内联错误：一次只显示一条，下一次成功操作时清除。</summary>
        public void ReportError(string message)
        {
            InlineError = message;
        }

        /// <summary>在指定工作区新建会话：先激活该工作区，再走统一的 NewSessionRequested。</summary>
        public void NewSessionFor(WorkspaceItemViewModel workspace)
        {
            if (!ReferenceEquals(workspace, _knowledge)
                && (workspace == null || !_workspaces.Contains(workspace)))
            {
                return;
            }

            ActivateWorkspace(workspace);
            RaiseNewSessionRequested();
        }

        /// <summary>按置顶优先刷新工作区行顺序；活动工作区引用不变。</summary>
        public void SortWorkspaceItems()
        {
            IReadOnlyList<Workspace> orderedModels = WorkspacePolicy.Sort(
                _workspaces.Select(w => w.Model));
            var orderedItems = new List<WorkspaceItemViewModel>(orderedModels.Count);

            foreach (Workspace model in orderedModels)
            {
                WorkspaceItemViewModel match = _workspaces.FirstOrDefault(
                    w => ReferenceEquals(w.Model, model));
                if (match != null)
                {
                    orderedItems.Add(match);
                }
            }

            for (int index = 0; index < orderedItems.Count; index++)
            {
                int current = _workspaces.IndexOf(orderedItems[index]);
                if (current != index)
                {
                    _workspaces.Move(current, index);
                }
            }
        }

        public void RenameSession(WorkspaceItemViewModel workspace, string sessionId, string title)
        {
            if (workspace == null || string.IsNullOrEmpty(sessionId))
            {
                return;
            }

            try
            {
                _sessionEditor
                    .RenameAsync(workspace.Model, sessionId, title, System.Threading.CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();

                InlineError = null;
                workspace.RefreshSessions();
                workspace.SelectSessionById(sessionId);
                SessionRenamed?.Invoke(this, new SessionRenamedEventArgs(workspace, sessionId, title));
            }
            catch (Exception exception)
            {
                ReportError(exception.Message);
            }
        }

        public void SetSessionPinned(WorkspaceItemViewModel workspace, string sessionId, bool pinned)
        {
            if (workspace == null || string.IsNullOrEmpty(sessionId))
            {
                return;
            }

            try
            {
                _sessionEditor
                    .SetPinnedAsync(
                        workspace.Model,
                        sessionId,
                        pinned,
                        System.Threading.CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();

                InlineError = null;
                workspace.RefreshSessions();
                workspace.SelectSessionById(sessionId);
            }
            catch (Exception exception)
            {
                ReportError(exception.Message);
            }
        }

        public void SetSessionArchived(WorkspaceItemViewModel workspace, string sessionId, bool archived)
        {
            if (workspace == null || string.IsNullOrEmpty(sessionId))
            {
                return;
            }

            try
            {
                _sessionEditor
                    .SetArchivedAsync(
                        workspace.Model,
                        sessionId,
                        archived,
                        System.Threading.CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();

                InlineError = null;
                workspace.RefreshSessions();
                if (!archived)
                {
                    workspace.SelectSessionById(sessionId);
                }
            }
            catch (Exception exception)
            {
                ReportError(exception.Message);
            }
        }

        public void RequestDeleteSession(
            WorkspaceItemViewModel workspace,
            string sessionId,
            string title)
        {
            if (workspace == null || string.IsNullOrEmpty(sessionId))
            {
                return;
            }

            SessionDeleteRequested?.Invoke(
                this,
                new SessionActionRequestedEventArgs(workspace, sessionId, title));
        }

        public void RequestExportSession(
            WorkspaceItemViewModel workspace,
            string sessionId,
            string title)
        {
            if (workspace == null || string.IsNullOrEmpty(sessionId))
            {
                return;
            }

            SessionExportRequested?.Invoke(
                this,
                new SessionActionRequestedEventArgs(workspace, sessionId, title));
        }

        public void RequestClearSessions(WorkspaceItemViewModel workspace)
        {
            if (workspace == null)
            {
                return;
            }

            ClearSessionsRequested?.Invoke(
                this,
                new WorkspaceActionRequestedEventArgs(workspace));
        }

        /// <summary>重命名文件；成功后在已打开集合里同步旧路径，并通知中栏。</summary>
        public string RenameFile(string filePath, string newName)
        {
            string oldPath = System.IO.Path.GetFullPath(filePath);
            string newPath = System.IO.Path.GetFullPath(_fileEditor.Rename(oldPath, newName));
            InlineError = null;

            if (_openedFiles.Remove(oldPath))
            {
                _openedFiles.Add(newPath);
            }

            FileRenamed?.Invoke(this, new FileRenamedEventArgs(oldPath, newPath));
            return newPath;
        }

        /// <summary>删除文件（回收站），并从已打开集合移除。</summary>
        public void DeleteFile(string filePath)
        {
            string path = System.IO.Path.GetFullPath(filePath);
            _fileEditor.Delete(path);
            InlineError = null;

            if (_openedFiles.Remove(path))
            {
                foreach (WorkspaceItemViewModel workspace in _workspaces)
                {
                    ApplyOpenedState(workspace);
                }
            }

            FileDeleted?.Invoke(this, new FileDeletedEventArgs(path));
        }

        public bool ConfirmFileDelete(string fileName)
        {
            return _dialogs.Confirm(
                Strings.DeleteFileConfirmTitle,
                "“" + (fileName ?? string.Empty) + "”将被移到回收站，可从回收站恢复。",
                Strings.Delete,
                Strings.Cancel);
        }

        /// <summary>用磁盘上的最新工作区列表重建左栏（首次向导完成后调用）。</summary>
        public void Reload(WorkspaceCollection collection)
        {
            _workspaces.Clear();
            _activeWorkspace = null;

            IEnumerable<Workspace> workspaces = collection == null
                ? new Workspace[0]
                : WorkspacePolicy.Sort(collection.Workspaces);

            foreach (Workspace workspace in workspaces)
            {
                var item = new WorkspaceItemViewModel(this, workspace, _sessionCatalog, _fileCatalog);
                AttachWorkspaceItem(item);
                item.LoadSessionCount();
                _workspaces.Add(item);
            }

            WorkspaceItemViewModel target = _workspaces.FirstOrDefault(
                w => collection != null && string.Equals(w.Id, collection.ActiveWorkspaceId, StringComparison.Ordinal));
            if (target == null && _workspaces.Count > 0)
            {
                target = _workspaces[0];
            }

            if (target != null)
            {
                ActivateWorkspace(target);
            }

            OnPropertyChanged(nameof(HasWorkspaces));
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(ActiveWorkspace));
            OnPropertyChanged(nameof(HasActiveWorkspace));
            RaiseStateChanged();
        }

        /// <summary>恢复工作区列表：保持选中项，重新读会话索引。</summary>
        public void RefreshSessions()
        {
            WorkspaceItemViewModel active = _activeWorkspace;
            foreach (WorkspaceItemViewModel item in _workspaces)
            {
                item.LoadSessionCount();
            }

            if (active != null)
            {
                active.RefreshSessions();
                OnPropertyChanged(nameof(ActiveSessionId));
            }
        }

        /// <summary>只刷新指定工作区的会话行（用于删掉非活动工作区里的空白会话）。</summary>
        public void RefreshSessions(Workspace workspace)
        {
            WorkspaceItemViewModel item = workspace == null
                ? null
                : _workspaces.FirstOrDefault(w => ReferenceEquals(w.Model, workspace));
            if (item == null)
            {
                return;
            }

            item.LoadSessionCount();
            item.RefreshSessions();
            if (ReferenceEquals(item, _activeWorkspace))
            {
                OnPropertyChanged(nameof(ActiveSessionId));
            }
        }

        public void SelectSession(string sessionId)
        {
            if (_activeWorkspace != null)
            {
                _activeWorkspace.SelectSessionById(sessionId);
            }
        }

        /// <summary>
        /// 按会话 id 选中会话，必要时切到它所属的工作区（点系统通知时的跨工作区跳转）。
        /// 先选中再切工作区：否则 ActivateWorkspace 会先按目标工作区旧的选中项切一次会话，
        /// 紧接着再切到目标会话，等于多闪一屏。
        /// </summary>
        public bool SelectSessionAcrossWorkspaces(string sessionId)
        {
            if (string.IsNullOrEmpty(sessionId))
            {
                return false;
            }

            WorkspaceItemViewModel target = null;
            foreach (WorkspaceItemViewModel workspace in _workspaces)
            {
                workspace.EnsureSessionsLoaded();
                if (workspace.FindSessionRow(sessionId) != null)
                {
                    target = workspace;
                    break;
                }
            }

            if (target == null)
            {
                return false;
            }

            if (ReferenceEquals(target, _activeWorkspace))
            {
                target.SelectSessionById(sessionId);
                return true;
            }

            target.SelectSessionById(sessionId);
            ActivateWorkspace(target);
            return true;
        }

        /// <summary>
        /// 刷新前把模型选中项对齐到指定会话：RefreshSessions 会按旧 id 重建选中项，
        /// 不先对齐就会在刷新过程中触发一次指向旧会话的“切换”事件。
        /// </summary>
        public void AlignSelectedSession(string sessionId)
        {
            if (_activeWorkspace != null && !string.IsNullOrEmpty(sessionId))
            {
                _activeWorkspace.Model.SelectedSessionId = sessionId;
            }
        }

        /// <summary>与中栏标签同步：已打开的文件在树里显示绿色图标。</summary>
        public void MarkFileOpened(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return;
            }

            string normalized;
            try
            {
                normalized = System.IO.Path.GetFullPath(filePath);
            }
            catch (Exception)
            {
                return;
            }

            _openedFiles.Add(normalized);

            foreach (WorkspaceItemViewModel workspace in _workspaces)
            {
                ApplyOpenedState(workspace);
            }
        }

        public bool IsFileOpened(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return false;
            }

            string normalized;
            try
            {
                normalized = System.IO.Path.GetFullPath(filePath);
            }
            catch (Exception)
            {
                return false;
            }

            return _openedFiles.Contains(normalized);
        }

        public void UnmarkFileOpened(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return;
            }

            string normalized;
            try
            {
                normalized = System.IO.Path.GetFullPath(filePath);
            }
            catch (Exception)
            {
                return;
            }

            if (!_openedFiles.Remove(normalized))
            {
                return;
            }

            foreach (WorkspaceItemViewModel workspace in _workspaces)
            {
                ApplyOpenedState(workspace);
            }
        }

        public void ApplyOpenedState(WorkspaceItemViewModel workspace)
        {
            if (workspace == null)
            {
                return;
            }

            foreach (FileTreeRowViewModel row in workspace.TreeRows)
            {
                if (row.IsDirectory)
                {
                    continue;
                }

                bool opened = IsFileOpened(row.Node.FullPath);
                if (row.Node.IsOpened != opened)
                {
                    row.Node.IsOpened = opened;
                    row.Refresh();
                }
            }
        }

        public void RequestOpenFile(string filePath, string displayName)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return;
            }

            FileOpenRequested?.Invoke(
                this,
                new FileOpenRequestedEventArgs(filePath, string.IsNullOrWhiteSpace(displayName)
                    ? System.IO.Path.GetFileName(filePath)
                    : displayName));
        }

        public WorkspaceCollection GetCollection()
        {
            var collection = new WorkspaceCollection
            {
                SchemaVersion = 1,
                ActiveWorkspaceId = _activeWorkspace == null ? null : _activeWorkspace.Id
            };

            foreach (WorkspaceItemViewModel item in _workspaces)
            {
                collection.Workspaces.Add(item.Model);
            }

            return collection;
        }

        public void OpenFileFromPicker(WorkspaceItemViewModel workspace)
        {
            if (workspace == null)
            {
                return;
            }

            string file = _filePicker.PickFile(
                Strings.OpenFileDialogTitle,
                workspace.Path,
                "文本与 Markdown|*.md;*.markdown;*.txt;*.json;*.cs;*.xaml;*.xml;*.log;*.ps1;*.config;*.yml;*.yaml;*.sql;*.html;*.css;*.js;*.ts|图片|*.png;*.jpg;*.jpeg;*.bmp;*.gif|所有文件|*.*");

            if (!string.IsNullOrEmpty(file))
            {
                RequestOpenFile(file, Path.GetFileName(file));
            }
        }

        public static string GetGroupHeaderText(SessionGroup group)
        {
            switch (group)
            {
                case SessionGroup.Pinned:
                    return Strings.Pinned;
                case SessionGroup.Today:
                    return Strings.Today;
                case SessionGroup.Yesterday:
                    return Strings.Yesterday;
                case SessionGroup.Archived:
                    return Strings.Archived;
                default:
                    return Strings.Earlier;
            }
        }

        private void AddWorkspace()
        {
            string initialPath = _activeWorkspace == null ? null : _activeWorkspace.Path;
            string path = _folderPicker.PickFolder(Strings.AddWorkspaceTooltip, initialPath);
            if (path == null)
            {
                return;
            }

            var models = _workspaces.Select(w => w.Model).ToList();
            Workspace created;
            string error;

            if (!WorkspacePolicy.TryAdd(models, path, out created, out error))
            {
                InlineError = error;
                return;
            }

            InlineError = null;
            var item = new WorkspaceItemViewModel(this, created, _sessionCatalog, _fileCatalog);
            AttachWorkspaceItem(item);
            item.LoadSessionCount();
            _workspaces.Add(item);

            OnPropertyChanged(nameof(HasWorkspaces));
            OnPropertyChanged(nameof(IsEmpty));
            ActivateWorkspace(item);
        }

        private void RemoveWorkspace(object parameter)
        {
            RemoveWorkspaceItem(parameter as WorkspaceItemViewModel);
        }

        /// <summary>移除工作区：确认后只从工作区列表移除，磁盘上的文件一个都不动。</summary>
        public void RemoveWorkspaceItem(WorkspaceItemViewModel workspace)
        {
            if (workspace == null || !_workspaces.Contains(workspace))
            {
                return;
            }

            bool confirmed = _dialogs.Confirm(
                Strings.RemoveWorkspace,
                Strings.RemoveWorkspaceConfirmBody,
                Strings.Remove,
                Strings.Cancel,
                false);

            if (!confirmed)
            {
                return;
            }

            CompleteWorkspaceRemoval(workspace);
        }

        /// <summary>
        /// 删除工作区：确认后交给主窗口处理——先关停该工作区里运行中的会话，
        /// 再把工作区文件夹整个移到回收站，成功才从列表移除。
        /// </summary>
        public void DeleteWorkspaceItem(WorkspaceItemViewModel workspace)
        {
            if (workspace == null || !_workspaces.Contains(workspace))
            {
                return;
            }

            // 另一个工作区就落在这个文件夹里面：整只搬进回收站会把它一起带走，
            // 列表里却还留着一条指向已消失目录的记录。
            WorkspaceItemViewModel nested = FindWorkspaceInside(workspace);
            if (nested != null)
            {
                InlineError = "“" + nested.Name + "”就在这个工作区文件夹里面，先移除或删除它，再删除本工作区。";
                return;
            }

            bool confirmed = _dialogs.Confirm(
                Strings.DeleteWorkspaceConfirmTitle,
                "“" + workspace.Name + "”" + Strings.DeleteWorkspaceConfirmBody,
                Strings.Delete,
                Strings.Cancel);

            if (!confirmed)
            {
                return;
            }

            WorkspaceDeleteRequested?.Invoke(
                this,
                new WorkspaceActionRequestedEventArgs(workspace));
        }

        /// <summary>找出落在给定工作区文件夹里面的其它工作区（嵌套工作区），没有时返回 null。</summary>
        private WorkspaceItemViewModel FindWorkspaceInside(WorkspaceItemViewModel workspace)
        {
            string folder = (workspace.Path ?? string.Empty).TrimEnd('\\') + "\\";
            if (folder.Length <= 1)
            {
                return null;
            }

            return _workspaces.FirstOrDefault(
                other => !ReferenceEquals(other, workspace)
                    && (other.Path ?? string.Empty).StartsWith(folder, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// 从列表里收掉一个工作区并切换活动工作区。移除工作区直接调它；
        /// 删除工作区要等文件夹移入回收站之后由主窗口调它。
        /// </summary>
        public void CompleteWorkspaceRemoval(WorkspaceItemViewModel workspace)
        {
            if (workspace == null || !_workspaces.Contains(workspace))
            {
                return;
            }

            int index = _workspaces.IndexOf(workspace);
            bool wasActive = ReferenceEquals(_activeWorkspace, workspace);
            _workspaces.Remove(workspace);
            WorkspacePolicy.Renumber(_workspaces.Select(w => w.Model).ToList());

            // 工作区没了，它下面已经打开的文件的“已打开”标记同时失效。
            string prefix = (workspace.Path ?? string.Empty).TrimEnd('\\') + "\\";
            _openedFiles.RemoveWhere(
                path => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

            if (wasActive)
            {
                _activeWorkspace = null;
                if (_workspaces.Count > 0)
                {
                    ActivateWorkspace(_workspaces[Math.Min(index, _workspaces.Count - 1)]);
                }
            }

            OnPropertyChanged(nameof(HasWorkspaces));
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(ActiveWorkspace));
            OnPropertyChanged(nameof(HasActiveWorkspace));
            RaiseStateChanged();
        }

        private void ActivateWorkspaceFromParameter(object parameter)
        {
            ActivateWorkspace(parameter as WorkspaceItemViewModel);
        }

        private void ToggleViewFromParameter(object parameter)
        {
            string value = parameter as string;
            WorkspaceView view = string.Equals(value, "Files", StringComparison.OrdinalIgnoreCase)
                ? WorkspaceView.Files
                : WorkspaceView.Sessions;

            SetActiveView(view);
        }

        private void RaiseSettingsRequested()
        {
            SettingsRequested?.Invoke(this, EventArgs.Empty);
        }

        private void RaiseNewSessionRequested()
        {
            NewSessionRequested?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>左栏更新按钮：只拉起已下载的安装包；失败原因显示在左栏内联错误行。</summary>
        private void InstallReadyUpdate()
        {
            if (_updates == null)
            {
                InlineError = "更新安装服务不可用。";
                return;
            }

            string error;
            if (_updates.TryInstall(out error))
            {
                InlineError = null;
                return;
            }

            InlineError = error;
        }

        private void OnUpdateStateChanged(object sender, PropertyChangedEventArgs e)
        {
            if (string.Equals(e.PropertyName, nameof(UpdateCoordinator.IsUpdateReady), StringComparison.Ordinal)
                || string.Equals(e.PropertyName, nameof(UpdateCoordinator.ReadyVersion), StringComparison.Ordinal))
            {
                OnPropertyChanged(nameof(HasUpdateReady));
                OnPropertyChanged(nameof(UpdateReadyToolTip));
            }
        }

        private void RaiseSessionSelectionChanged()
        {
            OnPropertyChanged(nameof(ActiveSessionId));
            SessionSelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        private void AttachWorkspaceItem(WorkspaceItemViewModel item)
        {
            item.PropertyChanged += (sender, args) =>
            {
                if (string.Equals(args.PropertyName, "SelectedSession", StringComparison.Ordinal)
                    && ReferenceEquals(item, _activeWorkspace))
                {
                    RaiseSessionSelectionChanged();
                }
            };
        }

        private void RaiseMarketplaceRequested()
        {
            MarketplaceRequested?.Invoke(this, EventArgs.Empty);
        }

        private void RaiseScheduledTasksRequested()
        {
            ScheduledTasksRequested?.Invoke(this, EventArgs.Empty);
        }

        private void RaisePersonalKnowledgeRequested()
        {
            PersonalKnowledgeRequested?.Invoke(this, EventArgs.Empty);
        }

        private void RaiseStateChanged()
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public sealed class SessionRenamedEventArgs : EventArgs
    {
        public SessionRenamedEventArgs(WorkspaceItemViewModel workspace, string sessionId, string title)
        {
            Workspace = workspace;
            SessionId = sessionId;
            Title = title;
        }

        public WorkspaceItemViewModel Workspace { get; }

        public string SessionId { get; }

        public string Title { get; }
    }

    public sealed class SessionActionRequestedEventArgs : EventArgs
    {
        public SessionActionRequestedEventArgs(
            WorkspaceItemViewModel workspace,
            string sessionId,
            string title)
        {
            Workspace = workspace;
            SessionId = sessionId;
            Title = title;
        }

        public WorkspaceItemViewModel Workspace { get; }

        public string SessionId { get; }

        public string Title { get; }
    }

    public sealed class WorkspaceActionRequestedEventArgs : EventArgs
    {
        public WorkspaceActionRequestedEventArgs(WorkspaceItemViewModel workspace)
        {
            Workspace = workspace;
        }

        public WorkspaceItemViewModel Workspace { get; }
    }

    public sealed class FileRenamedEventArgs : EventArgs
    {
        public FileRenamedEventArgs(string oldPath, string newPath)
        {
            OldPath = oldPath;
            NewPath = newPath;
        }

        public string OldPath { get; }

        public string NewPath { get; }
    }

    public sealed class FileDeletedEventArgs : EventArgs
    {
        public FileDeletedEventArgs(string filePath)
        {
            FilePath = filePath;
        }

        public string FilePath { get; }
    }

    public sealed class FileOpenRequestedEventArgs : EventArgs
    {
        public FileOpenRequestedEventArgs(string filePath, string displayName)
        {
            FilePath = filePath;
            DisplayName = displayName;
        }

        public string FilePath { get; }

        public string DisplayName { get; }
    }
}
