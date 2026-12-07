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
    /// 右栏「版本历史」页：快照列表、选中版本的变更文件、回退 / 固定 / 删除，
    /// 以及工具栏上的分支下拉（切换 / 新建 / 删除分支）。
    /// 存储与写入全部走 <see cref="IWorkspaceVersionService"/>，这里只做编排与文案。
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
        private bool _isBranchesOpen;
        private bool _isCreatingBranch;
        private string _newBranchText;
        private string _headSnapshotId;
        private bool _skipAutoSelectOnce;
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
            Branches = new ObservableCollection<VersionBranchRowViewModel>();
            Changes = new ObservableCollection<VersionChangeRowViewModel>();
            DiffLines = new ObservableCollection<DiffLineViewModel>();

            RefreshCommand = new RelayCommand(() => _ = RefreshAsync());
            SaveCommand = new RelayCommand(() => _ = SaveAsync(), () => CanRunCommand);
            RestoreCommand = new RelayCommand(() => _ = RestoreAsync(), () => CanRestore);
            SelectChangeCommand = new RelayCommand(
                parameter => SelectedChange = parameter as VersionChangeRowViewModel);
            ToggleBranchesCommand = new RelayCommand(ToggleBranches, () => CanRunCommand);
            // 当前分支也可点（点了什么都不做）：禁用会让「当前分支」看起来像不可用，
            // 勾选图标已经表达了「就是这条」。
            SwitchBranchCommand = new RelayCommand(
                parameter => _ = SwitchBranchAsync(parameter as VersionBranchRowViewModel),
                parameter => CanRunCommand && parameter is VersionBranchRowViewModel);
            DeleteBranchCommand = new RelayCommand(
                parameter => _ = DeleteBranchAsync(parameter as VersionBranchRowViewModel),
                parameter => CanRunCommand
                    && parameter is VersionBranchRowViewModel
                    && ((VersionBranchRowViewModel)parameter).CanDelete);
            BeginCreateBranchCommand = new RelayCommand(
                BeginCreateBranch,
                () => CanRunCommand && !_isCreatingBranch);
            TogglePinCommand = new RelayCommand(() => _ = TogglePinAsync(), () => CanTogglePin);
            DeleteVersionCommand = new RelayCommand(() => _ = DeleteVersionAsync(), () => CanDeleteVersion);
            MetaText = Strings.VersionsTitle;
        }

        public ObservableCollection<VersionRowViewModel> Versions { get; }

        /// <summary>工具栏分支下拉里的分支（当前分支带勾选，其余可切换 / 删除）。</summary>
        public ObservableCollection<VersionBranchRowViewModel> Branches { get; }

        public ObservableCollection<VersionChangeRowViewModel> Changes { get; }

        /// <summary>选中变更文件的统一 diff 行（空表示没有可显示的改动）。</summary>
        public ObservableCollection<DiffLineViewModel> DiffLines { get; }

        public RelayCommand RefreshCommand { get; }

        public RelayCommand SaveCommand { get; }

        public RelayCommand RestoreCommand { get; }

        /// <summary>点变更行：加载该文件的统一 diff（参数是 <see cref="VersionChangeRowViewModel"/>）。</summary>
        public RelayCommand SelectChangeCommand { get; }

        /// <summary>开 / 关分支下拉；打开时重新读一次 <c>ListBranchesAsync</c>。</summary>
        public RelayCommand ToggleBranchesCommand { get; }

        /// <summary>切到另一个分支（参数是 <see cref="VersionBranchRowViewModel"/>），先弹确认。</summary>
        public RelayCommand SwitchBranchCommand { get; }

        /// <summary>删除分支引用（参数是 <see cref="VersionBranchRowViewModel"/>）；当前分支与 main 不可删。</summary>
        public RelayCommand DeleteBranchCommand { get; }

        /// <summary>把工具栏换成行内输入框，等待用户填新分支名。</summary>
        public RelayCommand BeginCreateBranchCommand { get; }

        /// <summary>固定 / 取消固定选中版本。</summary>
        public RelayCommand TogglePinCommand { get; }

        /// <summary>删除选中版本记录（只删快照，不动工作区文件）。</summary>
        public RelayCommand DeleteVersionCommand { get; }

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
                RaiseSelectionActions();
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

        /// <summary>详情区「固定 / 取消固定」按钮文案；没有选中时回落到「固定」。</summary>
        public string PinButtonText
        {
            get
            {
                return _selectedVersion != null && _selectedVersion.IsPinned
                    ? Strings.VersionsUnpin
                    : Strings.VersionsPin;
            }
        }

        public bool CanTogglePin
        {
            get { return CanRunCommand && _selectedVersion != null; }
        }

        /// <summary>
        /// 「删除版本」只在非当前版本上可用；已固定的版本仍可点，点了在错误行说明要先取消固定
        /// （按钮变灰会让用户不知道原因）。
        /// </summary>
        public bool CanDeleteVersion
        {
            get
            {
                return CanRunCommand
                    && _selectedVersion != null
                    && !_selectedVersion.IsCurrent;
            }
        }

        /// <summary>选中项变化时要一起刷新的按钮状态与文案。</summary>
        private void RaiseSelectionActions()
        {
            OnPropertyChanged(nameof(HasSelection));
            OnPropertyChanged(nameof(CanRestore));
            OnPropertyChanged(nameof(PinButtonText));
            OnPropertyChanged(nameof(CanTogglePin));
            OnPropertyChanged(nameof(CanDeleteVersion));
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
                    OnPropertyChanged(nameof(CanTogglePin));
                    OnPropertyChanged(nameof(CanDeleteVersion));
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

        /// <summary>分支下拉是否展开；Popup 的 IsOpen 双向绑定它。</summary>
        public bool IsBranchesOpen
        {
            get { return _isBranchesOpen; }
            set
            {
                if (!SetProperty(ref _isBranchesOpen, value))
                {
                    return;
                }

                if (value)
                {
                    // 每次打开都重读一次：分支可能在另一处（设置 / 别的窗口）新建或删除。
                    _ = RefreshBranchesAsync();
                }
                else
                {
                    // 下拉收起时顺带放弃没提交的新分支名，避免下次打开还挂着半截输入。
                    CancelNewBranch();
                }
            }
        }

        /// <summary>工具栏是否处于「新建分支」行内输入态。</summary>
        public bool IsCreatingBranch
        {
            get { return _isCreatingBranch; }
            private set
            {
                if (SetProperty(ref _isCreatingBranch, value))
                {
                    OnPropertyChanged(nameof(IsBranchReading));
                    CommandManager.InvalidateRequerySuggested();
                }
            }
        }

        /// <summary>给 XAML 的反向可见性用：不在输入态时显示分支按钮。</summary>
        public bool IsBranchReading
        {
            get { return !_isCreatingBranch; }
        }

        /// <summary>新分支名的行内草稿；Enter 提交、Esc 取消。</summary>
        public string NewBranchText
        {
            get { return _newBranchText; }
            set { SetProperty(ref _newBranchText, value); }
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
                IReadOnlyList<VersionBranch> branches = null;
                try
                {
                    branches = await service.ListBranchesAsync(System.Threading.CancellationToken.None);
                }
                catch (VersionStoreException)
                {
                    // 分支读不到不影响快照列表；工具栏继续显示状态里的 head 分支。
                }
                catch (Exception)
                {
                    // 同上：分支只是导航，坏掉的索引不该让整页读不出来。
                }

                HasWorkspace = true;
                ApplyStatus(status);
                RebuildBranches(branches);
                RebuildRows(snapshots, status == null ? null : status.HeadSnapshotId);
                _loaded = true;
                _loadedWorkspacePath = workspace.Path;

                if (_skipAutoSelectOnce)
                {
                    // 刚删掉选中的版本：按约定清空选中，不要自动跳回 HEAD。
                    _skipAutoSelectOnce = false;
                    SelectedVersion = null;
                }
                else if (Versions.Count == 0)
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
            _headSnapshotId = status.HeadSnapshotId;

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

        /// <summary>用 <c>ListBranchesAsync</c> 的结果重建下拉；当前分支同步到工具栏文字。</summary>
        private void RebuildBranches(IReadOnlyList<VersionBranch> branches)
        {
            Branches.Clear();
            string current = null;

            if (branches != null)
            {
                foreach (VersionBranch branch in branches)
                {
                    if (branch == null)
                    {
                        continue;
                    }

                    var row = new VersionBranchRowViewModel(branch);
                    Branches.Add(row);
                    if (row.IsCurrent)
                    {
                        current = row.Name;
                    }
                }
            }

            if (!string.IsNullOrEmpty(current))
            {
                BranchText = current;
            }
        }

        /// <summary>
        /// 打开分支下拉时重读一次分支（<c>ListBranchesAsync</c>）。失败不覆盖已有内容：
        /// 分支只是导航，读不到时保留上次那份比清空更有用。
        /// </summary>
        private async System.Threading.Tasks.Task RefreshBranchesAsync()
        {
            IWorkspaceVersionService service = GetService();
            if (service == null || !_hasWorkspace)
            {
                return;
            }

            try
            {
                IReadOnlyList<VersionBranch> branches =
                    await service.ListBranchesAsync(System.Threading.CancellationToken.None);
                RebuildBranches(branches);
            }
            catch (VersionStoreException)
            {
            }
            catch (Exception)
            {
            }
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

        /// <summary>工具栏分支按钮：开 / 关下拉（打开时重读分支列表）。</summary>
        private void ToggleBranches()
        {
            if (!CanRunCommand)
            {
                return;
            }

            IsBranchesOpen = !IsBranchesOpen;
        }

        /// <summary>
        /// 进入「新建分支」行内输入态：先收下拉（关下拉会顺手放弃草稿），再清空输入。
        /// 输入框的 Enter / Esc 由 VersionsPanelView 转成 <see cref="CommitNewBranch"/> /
        /// <see cref="CancelNewBranch"/>。
        /// </summary>
        private void BeginCreateBranch()
        {
            if (!CanRunCommand)
            {
                return;
            }

            IsBranchesOpen = false;
            NewBranchText = string.Empty;
            ErrorText = string.Empty;
            IsCreatingBranch = true;
        }

        /// <summary>
        /// 提交新分支名：先过 <see cref="VersionActionPolicy.EvaluateBranchName"/>（空 / 超长 /
        /// 非法字符 / 重名），不合格时留在输入态并在错误行说明，不改动任何状态。
        /// </summary>
        public void CommitNewBranch()
        {
            if (!IsCreatingBranch)
            {
                return;
            }

            VersionBranchNameProblem problem =
                VersionActionPolicy.EvaluateBranchName(NewBranchText, BranchNames());
            if (problem != VersionBranchNameProblem.None)
            {
                ErrorText = DescribeBranchProblem(problem);
                return;
            }

            string name = NewBranchText;
            NewBranchText = null;
            IsCreatingBranch = false;
            _ = CreateBranchAsync(name);
        }

        /// <summary>放弃输入（Esc / 点到别处 / 关闭下拉），不改动分支。</summary>
        public void CancelNewBranch()
        {
            if (!IsCreatingBranch && NewBranchText == null)
            {
                return;
            }

            NewBranchText = null;
            IsCreatingBranch = false;
        }

        private async System.Threading.Tasks.Task TogglePinAsync()
        {
            VersionRowViewModel row = _selectedVersion;
            IWorkspaceVersionService service = GetService();
            if (row == null || service == null || !CanTogglePin)
            {
                return;
            }

            bool pinned = !row.IsPinned;
            IsBusy = true;
            ErrorText = string.Empty;

            try
            {
                await service.SetPinnedAsync(
                    row.Id,
                    pinned,
                    System.Threading.CancellationToken.None);
                StatusText = pinned ? Strings.VersionsPinnedStatus : Strings.VersionsUnpinnedStatus;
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

            // 刷新列表并按 id 保持选中：固定状态与「已固定」标记都来自新的快照摘要。
            await RefreshAsync();
        }

        private async System.Threading.Tasks.Task DeleteVersionAsync()
        {
            VersionRowViewModel row = _selectedVersion;
            IWorkspaceVersionService service = GetService();
            if (row == null || service == null || !CanDeleteVersion)
            {
                return;
            }

            VersionDeleteBlock block = VersionActionPolicy.EvaluateDelete(row.IsPinned, row.IsCurrent);
            if (block == VersionDeleteBlock.Pinned)
            {
                // 固定行仍可点：明确告诉用户先取消固定，而不是让按钮变灰。
                ErrorText = Strings.VersionsDeletePinned;
                return;
            }

            if (block == VersionDeleteBlock.Current)
            {
                ErrorText = Strings.VersionsDeleteCurrent;
                return;
            }

            string message = Strings.VersionsDeleteMessage
                + "\n\n" + row.TimeText + " · " + row.TriggerText;
            if (_confirm != null
                && !_confirm(
                    Strings.VersionsDeleteTitle,
                    message,
                    Strings.VersionsDeleteConfirm,
                    Strings.Cancel,
                    true))
            {
                return;
            }

            IsBusy = true;
            ErrorText = string.Empty;
            bool deleted = false;

            try
            {
                await service.DeleteAsync(row.Id, System.Threading.CancellationToken.None);
                StatusText = Strings.VersionsDeleted;
                deleted = true;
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

            if (!deleted)
            {
                return;
            }

            // 删掉的那条不再存在：先清空选中，再刷新；刷新时也不要自动跳回 HEAD。
            SelectedVersion = null;
            _skipAutoSelectOnce = true;
            await RefreshAsync();
        }

        private async System.Threading.Tasks.Task CreateBranchAsync(string name)
        {
            IWorkspaceVersionService service = GetService();
            if (service == null || string.IsNullOrEmpty(name))
            {
                return;
            }

            // 新分支默认指向当前 HEAD；没有任何版本时退到选中版本，两者都没有就提示先保存。
            string fromId = _headSnapshotId;
            if (string.IsNullOrEmpty(fromId) && _selectedVersion != null)
            {
                fromId = _selectedVersion.Id;
            }

            if (string.IsNullOrEmpty(fromId))
            {
                ErrorText = Strings.VersionsBranchCreateNoHead;
                return;
            }

            IsBusy = true;
            ErrorText = string.Empty;

            try
            {
                await service.CreateBranchAsync(
                    name,
                    fromId,
                    System.Threading.CancellationToken.None);
                StatusText = Strings.VersionsBranchCreated(name);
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

        private async System.Threading.Tasks.Task SwitchBranchAsync(VersionBranchRowViewModel branch)
        {
            IWorkspaceVersionService service = GetService();
            if (branch == null || service == null || !CanRunCommand || branch.IsCurrent)
            {
                return;
            }

            IsBranchesOpen = false;

            if (_confirm != null
                && !_confirm(
                    Strings.VersionsBranchSwitchTitle(branch.Name),
                    Strings.VersionsBranchSwitchMessage,
                    Strings.VersionsBranchSwitchConfirm,
                    Strings.Cancel,
                    false))
            {
                return;
            }

            IsBusy = true;
            ErrorText = string.Empty;

            try
            {
                await service.SwitchBranchAsync(
                    branch.Name,
                    System.Threading.CancellationToken.None);
                StatusText = Strings.VersionsBranchSwitched(branch.Name);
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

        private async System.Threading.Tasks.Task DeleteBranchAsync(VersionBranchRowViewModel branch)
        {
            IWorkspaceVersionService service = GetService();
            if (branch == null || service == null || !CanRunCommand)
            {
                return;
            }

            if (!branch.CanDelete)
            {
                ErrorText = Strings.VersionsBranchDeleteBlocked;
                return;
            }

            IsBranchesOpen = false;

            if (_confirm != null
                && !_confirm(
                    Strings.VersionsBranchDeleteTitle(branch.Name),
                    Strings.VersionsBranchDeleteMessage,
                    Strings.VersionsBranchDeleteConfirm,
                    Strings.Cancel,
                    true))
            {
                return;
            }

            IsBusy = true;
            ErrorText = string.Empty;

            try
            {
                await service.DeleteBranchAsync(
                    branch.Name,
                    System.Threading.CancellationToken.None);
                StatusText = Strings.VersionsBranchDeleted(branch.Name);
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

        /// <summary>分支下拉里现有的名字（重名判定用）。</summary>
        private IReadOnlyList<string> BranchNames()
        {
            var names = new List<string>(Branches.Count);
            foreach (VersionBranchRowViewModel row in Branches)
            {
                names.Add(row.Name);
            }

            return names;
        }

        private static string DescribeBranchProblem(VersionBranchNameProblem problem)
        {
            switch (problem)
            {
                case VersionBranchNameProblem.Empty:
                    return Strings.VersionsBranchNameEmpty;
                case VersionBranchNameProblem.TooLong:
                    return Strings.VersionsBranchNameTooLong(VersionBranchNames.MaxLength);
                case VersionBranchNameProblem.Duplicate:
                    return Strings.VersionsBranchNameDuplicate;
                default:
                    return Strings.VersionsBranchNameInvalid;
            }
        }

        private void ClearForNoWorkspace()
        {
            HasWorkspace = false;
            Versions.Clear();
            Branches.Clear();
            Changes.Clear();
            SelectedVersion = null;
            CancelNewBranch();
            IsBranchesOpen = false;
            StatusText = string.Empty;
            BranchText = VersionBranchNames.Main;
            _headSnapshotId = null;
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

    /// <summary>分支下拉的一行：名字、是否当前分支、能否删除。</summary>
    public sealed class VersionBranchRowViewModel
    {
        public VersionBranchRowViewModel(VersionBranch branch)
        {
            Branch = branch ?? new VersionBranch();
        }

        public VersionBranch Branch { get; }

        public string Name
        {
            get
            {
                return string.IsNullOrEmpty(Branch.Name) ? VersionBranchNames.Main : Branch.Name;
            }
        }

        public bool IsCurrent
        {
            get { return Branch.IsCurrent; }
        }

        public bool IsMain
        {
            get { return string.Equals(Name, VersionBranchNames.Main, StringComparison.Ordinal); }
        }

        /// <summary>当前分支与 main 不提供删除入口；其余分支可以删（只删引用）。</summary>
        public bool CanDelete
        {
            get { return !IsCurrent && !IsMain; }
        }

        /// <summary>读屏名：当前分支带一句「当前」，与勾选图标表达同一件事。</summary>
        public string AutomationName
        {
            get { return IsCurrent ? Name + " · " + Strings.VersionsCurrent : Name; }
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
