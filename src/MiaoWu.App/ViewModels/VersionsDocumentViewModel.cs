using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Input;
using MiaoWu.App.Mvvm;
using MiaoWu.App.Resources;
using MiaoWu.Core.Files;
using MiaoWu.Core.Text;
using MiaoWu.Core.Versions;
using MiaoWu.Core.Workspaces;

namespace MiaoWu.App.ViewModels
{
    /// <summary>
    /// 右栏「版本历史」页：当前工作区的快照列表、选中版本的变更文件与回退入口。
    /// 只做只读浏览和「恢复到此版本」；分支树、固定、删除等留给后续版本。
    /// </summary>
    public sealed class VersionsDocumentViewModel : DocumentContentViewModel
    {
        private readonly Func<Workspace> _workspaceProvider;
        private readonly Func<IWorkspaceVersionService> _serviceProvider;
        private readonly Func<string, string, string, string, bool, bool> _confirm;
        private readonly Func<DateTimeOffset> _now;

        /// <summary>按文件对比（快照 id, parent id, 相对路径）→ diff 文本；为空时退化为只读列表。</summary>
        private readonly Func<string, string, string, System.Threading.CancellationToken, System.Threading.Tasks.Task<TurnFileDiff>>
            _diffProvider;

        private string _loadedWorkspacePath;
        private VersionRowViewModel _selectedVersion;
        private VersionChangeRowViewModel _selectedChange;
        private string _branchText = "main";
        private string _statusText = string.Empty;
        private string _errorText = string.Empty;
        private string _detailTitle = string.Empty;
        private string _detailMeta = string.Empty;
        private string _diffStatus = string.Empty;
        private bool _isBusy;
        private bool _isDetailLoading;
        private bool _isDiffLoading;
        private bool _hasWorkspace;
        private bool _loaded;
        private System.Threading.Tasks.Task _detailTask;

        public VersionsDocumentViewModel(
            Func<Workspace> workspaceProvider,
            Func<IWorkspaceVersionService> serviceProvider,
            Func<string, string, string, string, bool, bool> confirm,
            Func<DateTimeOffset> now,
            Func<string, string, string, System.Threading.CancellationToken, System.Threading.Tasks.Task<TurnFileDiff>> diffProvider = null)
        {
            _workspaceProvider = workspaceProvider;
            _serviceProvider = serviceProvider;
            _confirm = confirm;
            _now = now ?? (() => DateTimeOffset.Now);
            _diffProvider = diffProvider;

            Versions = new ObservableCollection<VersionRowViewModel>();
            Changes = new ObservableCollection<VersionChangeRowViewModel>();
            DiffLines = new ObservableCollection<DiffLineViewModel>();

            RefreshCommand = new RelayCommand(() => _ = RefreshAsync());
            SaveCommand = new RelayCommand(() => _ = SaveAsync(), () => CanRunCommand);
            RestoreCommand = new RelayCommand(() => _ = RestoreAsync(), () => CanRestore);
            SelectChangeCommand = new RelayCommand(
                parameter => SelectedChange = parameter as VersionChangeRowViewModel);
            MetaText = Strings.VersionsTitle;
        }

        public ObservableCollection<VersionRowViewModel> Versions { get; }

        public ObservableCollection<VersionChangeRowViewModel> Changes { get; }

        /// <summary>选中变更文件的统一 diff 行（空表示没有可显示的改动）。</summary>
        public ObservableCollection<DiffLineViewModel> DiffLines { get; }

        public RelayCommand RefreshCommand { get; }

        public RelayCommand SaveCommand { get; }

        public RelayCommand RestoreCommand { get; }

        /// <summary>点变更行：加载该文件的统一 diff（参数是 <see cref="VersionChangeRowViewModel"/>）。</summary>
        public RelayCommand SelectChangeCommand { get; }

        public VersionRowViewModel SelectedVersion
        {
            get { return _selectedVersion; }
            set
            {
                if (ReferenceEquals(_selectedVersion, value))
                {
                    return;
                }

                _selectedVersion = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasSelection));
                OnPropertyChanged(nameof(CanRestore));
                CommandManager.InvalidateRequerySuggested();

                if (value == null)
                {
                    DetailTitle = string.Empty;
                    DetailMeta = string.Empty;
                    Changes.Clear();
                    SelectedChange = null;
                    IsDetailLoading = false;
                    return;
                }

                SelectedChange = null;
                _detailTask = LoadDetailAsync(value);
            }
        }

        /// <summary>详情里选中的变更文件；选中即加载该文件的统一 diff。</summary>
        public VersionChangeRowViewModel SelectedChange
        {
            get { return _selectedChange; }
            set
            {
                if (ReferenceEquals(_selectedChange, value))
                {
                    return;
                }

                if (_selectedChange != null)
                {
                    _selectedChange.IsSelected = false;
                }

                _selectedChange = value;
                if (_selectedChange != null)
                {
                    _selectedChange.IsSelected = true;
                }

                OnPropertyChanged();
                DiffLines.Clear();
                DiffStatus = string.Empty;
                if (value != null)
                {
                    _ = LoadChangeDiffAsync(value);
                }

                OnPropertyChanged(nameof(HasDiff));
                OnPropertyChanged(nameof(ShowDiff));
            }
        }

        public bool HasDiff
        {
            get { return DiffLines.Count > 0; }
        }

        public bool ShowDiff
        {
            get { return _selectedChange != null; }
        }

        public bool IsDiffLoading
        {
            get { return _isDiffLoading; }
            private set
            {
                if (SetProperty(ref _isDiffLoading, value))
                {
                    OnPropertyChanged(nameof(HasDiffStatus));
                }
            }
        }

        /// <summary>diff 不可用时的说明（二进制 / 过大 / 已不可用）。</summary>
        public string DiffStatus
        {
            get { return _diffStatus; }
            private set
            {
                if (SetProperty(ref _diffStatus, value))
                {
                    OnPropertyChanged(nameof(HasDiffStatus));
                }
            }
        }

        public bool HasDiffStatus
        {
            get { return !string.IsNullOrEmpty(_diffStatus) && !_isDiffLoading; }
        }

        /// <summary>
        /// 从改动卡片跳进来：刷新列表（轮末快照可能刚产生）→ 选中该版本 →
        /// 等详情加载完 → 选中并展开目标文件的 diff。
        /// </summary>
        public async System.Threading.Tasks.Task OpenFileDiffAsync(string snapshotId, string relativePath)
        {
            if (string.IsNullOrEmpty(snapshotId))
            {
                return;
            }

            if (!_isBusy)
            {
                await RefreshAsync().ConfigureAwait(true);
            }

            VersionRowViewModel row = null;
            foreach (VersionRowViewModel candidate in Versions)
            {
                if (string.Equals(candidate.Id, snapshotId, StringComparison.Ordinal))
                {
                    row = candidate;
                    break;
                }
            }

            if (row == null)
            {
                ErrorText = Strings.VersionsOpenMissing;
                return;
            }

            await SelectVersionAndFileAsync(row, relativePath).ConfigureAwait(true);
        }

        /// <summary>
        /// 老卡片（落盘时轮末快照服务认为「没有变化」，after 为空）：退到当前版本（HEAD），
        /// 按该文件在这里的改动定位，而不是停在更旧的轮前基线上。
        /// </summary>
        public async System.Threading.Tasks.Task OpenLatestFileDiffAsync(string relativePath)
        {
            if (!_isBusy)
            {
                await RefreshAsync().ConfigureAwait(true);
            }

            VersionRowViewModel row = null;
            foreach (VersionRowViewModel candidate in Versions)
            {
                if (candidate.IsCurrent)
                {
                    row = candidate;
                    break;
                }
            }

            if (row == null && Versions.Count > 0)
            {
                row = Versions[0];
            }

            if (row == null)
            {
                ErrorText = Strings.VersionsOpenMissing;
                return;
            }

            await SelectVersionAndFileAsync(row, relativePath).ConfigureAwait(true);
        }

        private async System.Threading.Tasks.Task SelectVersionAndFileAsync(
            VersionRowViewModel row,
            string relativePath)
        {
            ErrorText = string.Empty;
            SelectedVersion = row;
            System.Threading.Tasks.Task detail = _detailTask;
            if (detail != null)
            {
                try
                {
                    await detail.ConfigureAwait(true);
                }
                catch (Exception)
                {
                    // 详情失败已经在 ErrorText 里说明，定位到此为止。
                }
            }

            if (string.IsNullOrEmpty(relativePath))
            {
                return;
            }

            foreach (VersionChangeRowViewModel change in Changes)
            {
                if (string.Equals(change.Path, relativePath, StringComparison.OrdinalIgnoreCase))
                {
                    SelectedChange = change;
                    return;
                }
            }

            DiffStatus = Strings.VersionsDiffMissing;
        }

        public bool HasSelection
        {
            get { return _selectedVersion != null; }
        }

        public bool CanRestore
        {
            get
            {
                return CanRunCommand
                    && _selectedVersion != null
                    && !_selectedVersion.IsCurrent
                    && !_selectedVersion.IsCorrupt;
            }
        }

        public bool IsBusy
        {
            get { return _isBusy; }
            private set
            {
                if (SetProperty(ref _isBusy, value))
                {
                    OnPropertyChanged(nameof(CanRunCommand));
                    OnPropertyChanged(nameof(IsIdle));
                    OnPropertyChanged(nameof(CanRestore));
                    OnPropertyChanged(nameof(ShowEmpty));
                    CommandManager.InvalidateRequerySuggested();
                }
            }
        }

        public bool IsIdle
        {
            get { return !_isBusy; }
        }

        public bool IsDetailLoading
        {
            get { return _isDetailLoading; }
            private set { SetProperty(ref _isDetailLoading, value); }
        }

        public bool HasWorkspace
        {
            get { return _hasWorkspace; }
            private set
            {
                if (SetProperty(ref _hasWorkspace, value))
                {
                    OnPropertyChanged(nameof(ShowEmpty));
                    OnPropertyChanged(nameof(ShowNoWorkspace));
                }
            }
        }

        public bool ShowNoWorkspace
        {
            get { return !_hasWorkspace; }
        }

        public bool ShowEmpty
        {
            get { return _hasWorkspace && Versions.Count == 0 && !_isBusy && string.IsNullOrEmpty(_errorText); }
        }

        public bool HasErrorText
        {
            get { return !string.IsNullOrEmpty(_errorText); }
        }

        public string BranchText
        {
            get { return _branchText; }
            private set { SetProperty(ref _branchText, value); }
        }

        public string StatusText
        {
            get { return _statusText; }
            private set { SetProperty(ref _statusText, value); }
        }

        public string ErrorText
        {
            get { return _errorText; }
            private set
            {
                if (SetProperty(ref _errorText, value))
                {
                    OnPropertyChanged(nameof(HasErrorText));
                    OnPropertyChanged(nameof(ShowEmpty));
                }
            }
        }

        public string DetailTitle
        {
            get { return _detailTitle; }
            private set { SetProperty(ref _detailTitle, value); }
        }

        public string DetailMeta
        {
            get { return _detailMeta; }
            private set { SetProperty(ref _detailMeta, value); }
        }

        public string ChangesHeader
        {
            get { return Strings.VersionsChangedFiles; }
        }

        public string NoSelectionText
        {
            get { return Strings.VersionsNoSelection; }
        }

        private bool CanRunCommand
        {
            get { return !_isBusy && _hasWorkspace && _serviceProvider != null; }
        }

        /// <summary>页签被选中时调用；工作区变了才重读，切回本页不重复拉取。</summary>
        public override void OnActivated()
        {
            EnsureLoaded();
        }

        private void EnsureLoaded()
        {
            Workspace workspace = CurrentWorkspace();
            string path = workspace == null ? null : workspace.Path;

            if (!_loaded || !string.Equals(path, _loadedWorkspacePath, StringComparison.OrdinalIgnoreCase))
            {
                _ = RefreshAsync();
                return;
            }

            // 仅刷新底部状态，让「最近保存」跟得上后台自动保存。
            _ = RefreshStatusAsync();
        }

        private async System.Threading.Tasks.Task RefreshAsync()
        {
            if (_isBusy)
            {
                return;
            }

            Workspace workspace = CurrentWorkspace();
            if (workspace == null)
            {
                ClearForNoWorkspace();
                return;
            }

            IWorkspaceVersionService service = GetService();
            if (service == null)
            {
                HasWorkspace = true;
                ErrorText = Strings.VersionsUnavailable;
                StatusText = string.Empty;
                _loaded = true;
                _loadedWorkspacePath = workspace.Path;
                return;
            }

            IsBusy = true;
            ErrorText = string.Empty;

            try
            {
                VersionsStatus status = await service.GetStatusAsync(System.Threading.CancellationToken.None);
                IReadOnlyList<VersionSnapshot> snapshots = await service.ListAsync(
                    80,
                    System.Threading.CancellationToken.None);

                HasWorkspace = true;
                ApplyStatus(status);
                RebuildRows(snapshots, status == null ? null : status.HeadSnapshotId);
                _loaded = true;
                _loadedWorkspacePath = workspace.Path;

                if (Versions.Count == 0)
                {
                    SelectedVersion = null;
                }
                else if (_selectedVersion == null)
                {
                    // 默认选中当前 HEAD，右侧详情直接有内容可看。
                    VersionRowViewModel head = null;
                    foreach (VersionRowViewModel row in Versions)
                    {
                        if (row.IsCurrent)
                        {
                            head = row;
                            break;
                        }
                    }

                    SelectedVersion = head ?? Versions[0];
                }
            }
            catch (VersionStoreException exception)
            {
                ErrorText = DescribeError(exception);
                HasWorkspace = true;
                _loaded = true;
                _loadedWorkspacePath = workspace.Path;
            }
            catch (Exception exception)
            {
                ErrorText = Strings.VersionsLoadFailed + exception.Message;
                HasWorkspace = true;
                _loaded = true;
                _loadedWorkspacePath = workspace.Path;
            }
            finally
            {
                IsBusy = false;
                OnPropertyChanged(nameof(ShowEmpty));
            }
        }

        private async System.Threading.Tasks.Task RefreshStatusAsync()
        {
            Workspace workspace = CurrentWorkspace();
            IWorkspaceVersionService service = GetService();
            if (workspace == null || service == null)
            {
                return;
            }

            try
            {
                VersionsStatus status = await service.GetStatusAsync(System.Threading.CancellationToken.None);
                ApplyStatus(status);
            }
            catch (VersionStoreException)
            {
                // 状态刷新失败不覆盖列表。
            }
            catch (Exception)
            {
                // 同上。
            }
        }

        private void ApplyStatus(VersionsStatus status)
        {
            if (status == null)
            {
                return;
            }

            BranchText = string.IsNullOrWhiteSpace(status.HeadBranch)
                ? VersionBranchNames.Main
                : status.HeadBranch;

            if (!status.Enabled)
            {
                StatusText = Strings.VersionsAutoOff;
                return;
            }

            if (status.AutoSavePaused)
            {
                StatusText = string.IsNullOrWhiteSpace(status.PauseReason)
                    ? Strings.VersionsAutoPaused
                    : Strings.VersionsAutoPaused + " · " + status.PauseReason;
                return;
            }

            string lastSaved = status.LastSavedAt.HasValue
                ? status.LastSavedAt.Value.ToLocalTime().ToString("HH:mm", CultureInfo.CurrentCulture)
                : "—";
            StatusText = Strings.VersionsStatus(
                FileSizeFormatter.Format(status.LibraryBytes),
                FileSizeFormatter.Format(status.MaxBytes),
                lastSaved);
        }

        private void RebuildRows(IReadOnlyList<VersionSnapshot> snapshots, string headId)
        {
            string selectedId = _selectedVersion == null ? null : _selectedVersion.Id;
            Versions.Clear();

            if (snapshots != null)
            {
                foreach (VersionSnapshot snapshot in snapshots)
                {
                    if (snapshot == null)
                    {
                        continue;
                    }

                    Versions.Add(new VersionRowViewModel(
                        snapshot,
                        string.Equals(snapshot.Id, headId, StringComparison.Ordinal)));
                }
            }

            VersionRowViewModel match = null;
            foreach (VersionRowViewModel row in Versions)
            {
                if (selectedId != null && string.Equals(row.Id, selectedId, StringComparison.Ordinal))
                {
                    match = row;
                    break;
                }
            }

            if (match != null)
            {
                SelectedVersion = match;
            }
            else
            {
                SelectedVersion = null;
            }

            OnPropertyChanged(nameof(ShowEmpty));
        }

        private async System.Threading.Tasks.Task LoadDetailAsync(VersionRowViewModel row)
        {
            IWorkspaceVersionService service = GetService();
            if (service == null || row == null)
            {
                return;
            }

            IsDetailLoading = true;
            DetailTitle = row.TimeText + " · " + row.TriggerText;
            DetailMeta = row.MetaText;
            Changes.Clear();

            try
            {
                VersionDiff diff = await service.DiffAsync(
                    row.Id,
                    null,
                    System.Threading.CancellationToken.None);

                if (row != _selectedVersion)
                {
                    // 用户已经切到别的版本，丢弃这次结果。
                    return;
                }

                if (diff != null && diff.Changes != null)
                {
                    int count = 0;
                    foreach (VersionChange change in diff.Changes)
                    {
                        if (change == null)
                        {
                            continue;
                        }

                        Changes.Add(new VersionChangeRowViewModel(change));
                        count++;
                        if (count >= 60)
                        {
                            break;
                        }
                    }

                    DetailMeta = Strings.VersionFileCount(row.FileCount)
                        + " · " + Strings.VersionChanges(diff.Added, diff.Modified, diff.Deleted);
                }

                if (Changes.Count == 0)
                {
                    DetailMeta = Strings.VersionFileCount(row.FileCount);
                }
            }
            catch (VersionStoreException exception)
            {
                if (row == _selectedVersion)
                {
                    ErrorText = DescribeError(exception);
                }
            }
            catch (Exception exception)
            {
                if (row == _selectedVersion)
                {
                    ErrorText = Strings.VersionsLoadFailed + exception.Message;
                }
            }
            finally
            {
                if (row == _selectedVersion)
                {
                    IsDetailLoading = false;
                }
            }
        }

        /// <summary>选中变更文件后加载它的统一 diff；失败以 <see cref="DiffStatus"/> 说明。</summary>
        private async System.Threading.Tasks.Task LoadChangeDiffAsync(VersionChangeRowViewModel row)
        {
            VersionRowViewModel version = _selectedVersion;
            if (_diffProvider == null || version == null || row == null)
            {
                DiffStatus = Strings.VersionsDiffUnavailable;
                return;
            }

            IsDiffLoading = true;
            DiffStatus = string.Empty;
            DiffLines.Clear();
            OnPropertyChanged(nameof(HasDiff));

            try
            {
                TurnFileDiff diff = await _diffProvider(
                    version.Id,
                    version.Snapshot == null ? null : version.Snapshot.ParentId,
                    row.Path,
                    System.Threading.CancellationToken.None).ConfigureAwait(true);

                if (!ReferenceEquals(_selectedChange, row))
                {
                    return;
                }

                ApplyDiff(diff);
            }
            catch (VersionStoreException exception)
            {
                if (ReferenceEquals(_selectedChange, row))
                {
                    DiffStatus = DescribeError(exception);
                }
            }
            catch (Exception)
            {
                if (ReferenceEquals(_selectedChange, row))
                {
                    DiffStatus = Strings.VersionsDiffUnavailable;
                }
            }
            finally
            {
                if (ReferenceEquals(_selectedChange, row))
                {
                    IsDiffLoading = false;
                }
            }
        }

        private void ApplyDiff(TurnFileDiff diff)
        {
            DiffLines.Clear();
            DiffStatus = string.Empty;

            if (diff == null)
            {
                DiffStatus = Strings.VersionsDiffUnavailable;
            }
            else if (diff.Kind == TurnFileDiffKind.Binary)
            {
                DiffStatus = Strings.VersionsDiffBinary;
            }
            else if (diff.Kind == TurnFileDiffKind.Oversized)
            {
                DiffStatus = Strings.VersionsDiffOversized;
            }
            else if (diff.Kind == TurnFileDiffKind.Unavailable)
            {
                DiffStatus = Strings.VersionsDiffUnavailable;
            }
            else if (string.IsNullOrEmpty(diff.Text))
            {
                DiffStatus = Strings.VersionsDiffEmpty;
            }
            else
            {
                foreach (string line in diff.Text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
                {
                    DiffLines.Add(new DiffLineViewModel(line));
                }
            }

            OnPropertyChanged(nameof(HasDiff));
            OnPropertyChanged(nameof(ShowDiff));
        }

        private async System.Threading.Tasks.Task SaveAsync()        {
            if (!CanRunCommand)
            {
                return;
            }

            IWorkspaceVersionService service = GetService();
            if (service == null)
            {
                return;
            }

            IsBusy = true;
            ErrorText = string.Empty;

            try
            {
                await service.CreateSnapshotAsync(
                    new VersionSnapshotRequest
                    {
                        Trigger = VersionTrigger.Manual,
                        Label = Strings.VersionTriggerManual,
                        AllowEmpty = true
                    },
                    System.Threading.CancellationToken.None);

                StatusText = Strings.VersionsSaved;
            }
            catch (VersionStoreException exception)
            {
                ErrorText = DescribeError(exception);
            }
            catch (Exception exception)
            {
                ErrorText = Strings.VersionsLoadFailed + exception.Message;
            }
            finally
            {
                IsBusy = false;
            }

            await RefreshAsync();
        }

        private async System.Threading.Tasks.Task RestoreAsync()
        {
            VersionRowViewModel row = _selectedVersion;
            IWorkspaceVersionService service = GetService();
            if (row == null || service == null || !CanRestore)
            {
                return;
            }

            RestorePlan plan;
            try
            {
                plan = await service.PlanRestoreAsync(
                    row.Id,
                    RestoreMode.KeepNewFiles,
                    null,
                    System.Threading.CancellationToken.None);
            }
            catch (VersionStoreException exception)
            {
                ErrorText = DescribeError(exception);
                return;
            }
            catch (Exception exception)
            {
                ErrorText = Strings.VersionsLoadFailed + exception.Message;
                return;
            }

            int modified = plan == null ? 0 : plan.Modifies;
            int restored = plan == null ? 0 : plan.Restores;
            int extra = plan == null ? 0 : plan.ExtraFiles;
            string message = Strings.VersionsRestorePlan(modified, restored, extra)
                + "\n\n" + row.TimeText + " · " + row.TriggerText;

            if (_confirm != null
                && !_confirm(
                    Strings.VersionsRestoreTitle,
                    message,
                    Strings.VersionsRestoreConfirm,
                    Strings.Cancel,
                    false))
            {
                return;
            }

            IsBusy = true;
            ErrorText = string.Empty;

            try
            {
                RestoreResult result = await service.RestoreAsync(
                    new VersionRestoreRequest
                    {
                        SnapshotId = row.Id,
                        Mode = RestoreMode.KeepNewFiles,
                        Trigger = VersionTrigger.Manual
                    },
                    System.Threading.CancellationToken.None);

                StatusText = result != null && result.Failed > 0
                    ? Strings.VersionsRestored + "（" + result.Failed + " 个文件失败）"
                    : Strings.VersionsRestored;
            }
            catch (VersionStoreException exception)
            {
                ErrorText = DescribeError(exception);
            }
            catch (Exception exception)
            {
                ErrorText = Strings.VersionsLoadFailed + exception.Message;
            }
            finally
            {
                IsBusy = false;
            }

            await RefreshAsync();
        }

        private void ClearForNoWorkspace()
        {
            HasWorkspace = false;
            Versions.Clear();
            Changes.Clear();
            SelectedVersion = null;
            StatusText = string.Empty;
            BranchText = VersionBranchNames.Main;
            _loaded = false;
            _loadedWorkspacePath = null;
            OnPropertyChanged(nameof(ShowEmpty));
        }

        private Workspace CurrentWorkspace()
        {
            return _workspaceProvider == null ? null : _workspaceProvider();
        }

        private IWorkspaceVersionService GetService()
        {
            Workspace workspace = CurrentWorkspace();
            if (workspace == null || _serviceProvider == null)
            {
                return null;
            }

            try
            {
                return _serviceProvider();
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string DescribeError(VersionStoreException exception)
        {
            if (exception == null)
            {
                return Strings.VersionsLoadFailed;
            }

            if (exception.Kind == VersionErrorKind.Busy)
            {
                return Strings.VersionsBusy;
            }

            string message = Strings.VersionsLoadFailed + exception.Message;
            if (!string.IsNullOrWhiteSpace(exception.NextStep))
            {
                message += " " + exception.NextStep;
            }

            return message;
        }
    }

    /// <summary>版本列表的一行：时间、来源、文件数与 +/- 统计。</summary>
    public sealed class VersionRowViewModel
    {
        public VersionRowViewModel(VersionSnapshot snapshot, bool isCurrent)
        {
            Snapshot = snapshot ?? new VersionSnapshot();
            IsCurrent = isCurrent;
        }

        public VersionSnapshot Snapshot { get; }

        public string Id
        {
            get { return Snapshot.Id; }
        }

        public bool IsCurrent { get; }

        public int FileCount
        {
            get { return Snapshot.FileCount; }
        }

        public bool IsPinned
        {
            get { return Snapshot.IsPinned; }
        }

        public bool IsCorrupt
        {
            get { return Snapshot.IsCorrupt; }
        }

        public string TimeText
        {
            get
            {
                DateTime local = Snapshot.CreatedAt.ToLocalTime().DateTime;
                return local.ToString("MM-dd HH:mm", CultureInfo.CurrentCulture);
            }
        }

        public string TriggerText
        {
            get { return VersionTriggerLabels.Get(Snapshot.Trigger); }
        }

        public string MetaText
        {
            get
            {
                VersionStats stats = Snapshot.Stats ?? new VersionStats();
                return Strings.VersionFileCount(stats.Files)
                    + " · +" + stats.Added.ToString(CultureInfo.CurrentCulture)
                    + " −" + stats.Deleted.ToString(CultureInfo.CurrentCulture);
            }
        }

        public string AutomationName
        {
            get
            {
                return TimeText + " " + TriggerText + " " + Strings.VersionFileCount(Snapshot.FileCount);
            }
        }
    }

    /// <summary>版本详情里的一行变更文件。</summary>
    public sealed class VersionChangeRowViewModel : ObservableObject
    {
        private bool _isSelected;

        public VersionChangeRowViewModel(VersionChange change)
        {
            Change = change ?? new VersionChange();
        }

        public VersionChange Change { get; }

        /// <summary>当前正在看 diff 的那一行（卡片跳进来时也靠它标出来）。</summary>
        public bool IsSelected
        {
            get { return _isSelected; }
            set { SetProperty(ref _isSelected, value); }
        }

        public string Path
        {
            get { return Change.Path; }
        }

        public string KindText
        {
            get
            {
                switch (Change.Kind)
                {
                    case VersionChangeKind.Added:
                        return "新增";
                    case VersionChangeKind.Deleted:
                        return "删除";
                    default:
                        return "修改";
                }
            }
        }

        public bool IsAdded
        {
            get { return Change.Kind == VersionChangeKind.Added; }
        }

        public bool IsDeleted
        {
            get { return Change.Kind == VersionChangeKind.Deleted; }
        }

        public string AutomationName
        {
            get { return KindText + " " + Path; }
        }
    }

    /// <summary>版本来源的中文标签；未知值回落成“自动保存”。</summary>
    public static class VersionTriggerLabels
    {
        public static string Get(VersionTrigger trigger)
        {
            switch (trigger)
            {
                case VersionTrigger.Manual:
                    return Strings.VersionTriggerManual;
                case VersionTrigger.PreRestore:
                    return Strings.VersionTriggerPreRestore;
                case VersionTrigger.SessionStart:
                    return Strings.VersionTriggerSessionStart;
                case VersionTrigger.Startup:
                    return Strings.VersionTriggerStartup;
                case VersionTrigger.Exit:
                    return Strings.VersionTriggerExit;
                case VersionTrigger.Edit:
                    return Strings.VersionTriggerEdit;
                case VersionTrigger.TurnEnd:
                    return Strings.VersionTriggerTurnEnd;
                default:
                    return Strings.VersionTriggerAuto;
            }
        }
    }
}
