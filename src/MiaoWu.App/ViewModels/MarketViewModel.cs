using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows.Media;
using MiaoWu.App.Mvvm;
using MiaoWu.App.Services;
using MiaoWu.Core.Conversations;
using MiaoWu.Core.Skills;

namespace MiaoWu.App.ViewModels
{
    /// <summary>能力市场筛选：全部 / 全局（用户级激活）/ 工作区激活 / 未激活。</summary>
    public enum MarketFilter
    {
        All = 0,
        Global = 1,
        Workspace = 2,
        Inactive = 3
    }

    /// <summary>筛选 chip 的绑定项。</summary>
    public sealed class MarketFilterOption
    {
        public MarketFilterOption(MarketFilter filter, string label)
        {
            Filter = filter;
            Label = label;
        }

        public MarketFilter Filter { get; }

        public string Label { get; }
    }

    /// <summary>能力市场卡片：技能池里的一条技能，激活状态只读，写动作回到页面。</summary>
    public sealed class SkillRowViewModel : ObservableObject
    {
        private int _workspaceActivationCount;

        public SkillRowViewModel(SkillDescriptor model)
        {
            Model = model;
            _workspaceActivationCount = 0;
        }

        public SkillDescriptor Model { get; }

        public string Key
        {
            get { return Model.Key; }
        }

        public string Name
        {
            get { return Model.Name; }
        }

        public string Description
        {
            get { return Model.Description; }
        }

        /// <summary>
        /// 技能来源：预设 / 用户级 / 工作区 / 只在技能池。卡片右上角不再显示这枚标签，
        /// 来源只在详情弹窗里看；这里保留给筛选、排序、读屏名与离屏快照探针。
        /// </summary>
        public string SourceLabel
        {
            get
            {
                if (Model.IsPreset)
                {
                    return "预设";
                }

                if (Model.IsUserActivated)
                {
                    return "用户级";
                }

                return _workspaceActivationCount > 0 ? "工作区" : "技能池";
            }
        }

        public bool IsUserActivated
        {
            get { return Model.IsUserActivated; }
        }

        /// <summary>当前有多少个工作区里放着这份技能副本；用户级激活时恒为 0。</summary>
        public int WorkspaceActivationCount
        {
            get { return _workspaceActivationCount; }
        }

        public bool IsValid
        {
            get { return Model.IsValid; }
        }

        /// <summary>用户自己导入进技能池的技能可以删除；预设技能由应用释放，只能停用。</summary>
        public bool CanDelete
        {
            get { return Model.Source == SkillSource.Pool && !Model.IsPreset; }
        }

        public bool HasWarning
        {
            get { return !Model.IsValid || (Model.Diagnostics != null && Model.Diagnostics.Count > 0); }
        }

        public string Subtitle
        {
            get
            {
                if (!Model.IsValid)
                {
                    return "无法加载 · " + (string.IsNullOrWhiteSpace(Model.InvalidReason) ? "读取失败" : Model.InvalidReason);
                }

                return string.IsNullOrWhiteSpace(Model.Description) ? "没有描述" : Model.Description;
            }
        }

        /// <summary>卡片底部的一行激活状态；用户级与工作区级互斥，只会显示其中一种。</summary>
        public string ActivationText
        {
            get
            {
                if (!Model.IsValid)
                {
                    return "无法激活";
                }

                if (Model.IsUserActivated)
                {
                    return "用户级已激活";
                }

                if (_workspaceActivationCount == 1)
                {
                    return "工作区已激活";
                }

                return _workspaceActivationCount > 1
                    ? "工作区已激活（" + _workspaceActivationCount + " 个）"
                    : "未激活";
            }
        }

        public string AutomationName
        {
            get
            {
                string state = !Model.IsValid
                    ? "无法加载"
                    : (Model.IsUserActivated
                        ? "用户级已激活"
                        : (_workspaceActivationCount > 0 ? "工作区已激活" : "未激活"));
                return Model.Name + "，" + state + "，" + Description;
            }
        }

        /// <summary>同步激活状态；<paramref name="workspaceActivationCount"/> 是放有副本的工作区数量。</summary>
        public void RefreshActivation(bool userActivated, int workspaceActivationCount)
        {
            Model.IsUserActivated = userActivated;
            _workspaceActivationCount = workspaceActivationCount < 0 ? 0 : workspaceActivationCount;
            OnPropertyChanged(nameof(IsUserActivated));
            OnPropertyChanged(nameof(WorkspaceActivationCount));
            OnPropertyChanged(nameof(SourceLabel));
            OnPropertyChanged(nameof(Subtitle));
            OnPropertyChanged(nameof(ActivationText));
            OnPropertyChanged(nameof(AutomationName));
            OnPropertyChanged(nameof(HasWarning));
        }

        public void Refresh()
        {
            RefreshActivation(Model.IsUserActivated, _workspaceActivationCount);
        }
    }

    /// <summary>
    /// 「工作区级激活」列表里的一行：开关状态来自目标工作区里有没有副本，
    /// 点一下在副本存在 / 不存在之间切换；用户级与工作区级互斥由页面统一裁决。
    /// </summary>
    public sealed class SkillWorkspaceOptionViewModel : ObservableObject
    {
        private readonly MarketViewModel _owner;
        private readonly SkillRowViewModel _row;
        private readonly bool _isLast;
        private bool _isActivated;

        public SkillWorkspaceOptionViewModel(
            MarketViewModel owner,
            SkillRowViewModel row,
            SkillWorkspaceTarget target,
            bool isLast = false)
        {
            _owner = owner;
            _row = row;
            _isLast = isLast;
            Target = target;
            ToggleCommand = new RelayCommand(Toggle);
            _isActivated = _owner.IsWorkspaceActivated(_row, Target);
        }

        public SkillWorkspaceTarget Target { get; }

        public string Name
        {
            get { return Target.Name; }
        }

        public string RootPath
        {
            get { return Target.RootPath; }
        }

        public bool IsActivated
        {
            get { return _isActivated; }
        }

        /// <summary>列表最后一行：界面据此去掉底部发丝线，避免和卡片边框叠在一起。</summary>
        public bool IsLast
        {
            get { return _isLast; }
        }

        /// <summary>读屏名：工作区名 + 当前激活态，路径放在行 tooltip 里。</summary>
        public string AutomationName
        {
            get { return Name + (_isActivated ? "，已激活" : "，未激活"); }
        }

        public RelayCommand ToggleCommand { get; }

        /// <summary>激活状态在别处变化后刷新开关；即使状态没变也重发一次通知。</summary>
        public void Refresh()
        {
            _isActivated = _owner.IsWorkspaceActivated(_row, Target);
            OnPropertyChanged(nameof(IsActivated));
            OnPropertyChanged(nameof(AutomationName));
        }

        private void Toggle()
        {
            _owner.ToggleWorkspaceActivation(_row, Target);
        }
    }

    /// <summary>「包含文件」的一行。</summary>
    public sealed class SkillFileRowViewModel
    {
        public SkillFileRowViewModel(SkillFileEntry entry)
        {
            RelativePath = entry.RelativePath;
            FullPath = entry.FullPath;
            SizeText = MarketViewModel.FormatSize(entry.SizeBytes);
            IconSource = FileAppIcon.Load(entry.FullPath);
        }

        public string RelativePath { get; }

        public string FullPath { get; }

        public string SizeText { get; }

        /// <summary>系统默认打开该类型文件的应用图标；取不到为 null，界面退回通用文件图标。</summary>
        public ImageSource IconSource { get; }
    }

    /// <summary>技能详情：激活与文件列表。所有写动作都回到 <see cref="MarketViewModel"/>。</summary>
    public sealed class SkillDetailViewModel : ObservableObject
    {
        private readonly MarketViewModel _owner;
        private readonly IReadOnlyList<SkillWorkspaceTarget> _workspaces;
        private readonly IReadOnlyList<SkillWorkspaceOptionViewModel> _workspaceOptions;
        private readonly IReadOnlyList<SkillFileRowViewModel> _files;

        public SkillDetailViewModel(MarketViewModel owner, SkillRowViewModel row)
        {
            _owner = owner;
            Row = row;
            // 工作区列表在详情打开时取一次：每次读都新建列表会让开关行与状态对不上。
            _workspaces = _owner.WorkspaceTargets;

            var options = new List<SkillWorkspaceOptionViewModel>(_workspaces.Count);
            for (int i = 0; i < _workspaces.Count; i++)
            {
                options.Add(new SkillWorkspaceOptionViewModel(
                    _owner,
                    row,
                    _workspaces[i],
                    i == _workspaces.Count - 1));
            }

            _workspaceOptions = options;

            // 文件列表只按描述符算一次：以前每次读 Files 都 new 一个 List + 新的行对象，
            // 绑定与 HasFiles 反复读它，ItemsSource 每次都是新集合，选中 / 滚动 / 容器复用全部丢失。
            // 现在列出全部文件，由列表自己滚动。
            if (row != null && row.Model != null && row.Model.Files != null)
            {
                var files = new List<SkillFileRowViewModel>(row.Model.Files.Count);
                for (int i = 0; i < row.Model.Files.Count; i++)
                {
                    files.Add(new SkillFileRowViewModel(row.Model.Files[i]));
                }

                _files = files;
            }
            else
            {
                _files = new SkillFileRowViewModel[0];
            }

            ToggleUserCommand = new RelayCommand(() => _owner.ToggleUserActivation(Row));
            OpenFolderCommand = new RelayCommand(() => _owner.OpenFolder(Row));
            OpenFileCommand = new RelayCommand(parameter => _owner.OpenFile(parameter as SkillFileRowViewModel));
        }

        public SkillRowViewModel Row { get; }

        public SkillDescriptor Model
        {
            get { return Row.Model; }
        }

        public string Name
        {
            get { return Model.Name; }
        }

        /// <summary>技能概述：frontmatter 里的 description；为空时给一句说明，避免出现空框。</summary>
        public string Description
        {
            get
            {
                return string.IsNullOrWhiteSpace(Model.Description)
                    ? "没有描述。模型无法判断什么时候加载这个技能。"
                    : Model.Description;
            }
        }

        public bool IsUserActivated
        {
            get { return _owner.IsUserActivated(Row); }
        }

        public bool CanToggleUser
        {
            get { return Model.IsValid; }
        }

        /// <summary>用户级激活打开时隐藏；关闭后在下方按工作区逐个列出开关。</summary>
        public bool ShowWorkspaceList
        {
            get { return Model.IsValid && !IsUserActivated; }
        }

        public IReadOnlyList<SkillWorkspaceOptionViewModel> WorkspaceOptions
        {
            get { return _workspaceOptions; }
        }

        public bool HasWorkspaces
        {
            get { return _workspaceOptions.Count > 0; }
        }

        public IReadOnlyList<SkillFileRowViewModel> Files
        {
            get { return _files; }
        }

        public bool HasFiles
        {
            get { return Files.Count > 0; }
        }

        public IReadOnlyList<SkillDiagnostic> Diagnostics
        {
            get
            {
                var list = new List<SkillDiagnostic>();
                if (!Model.IsValid)
                {
                    list.Add(new SkillDiagnostic(
                        SkillDiagnosticLevel.Error,
                        "skill.invalid",
                        "无法加载：" + (string.IsNullOrWhiteSpace(Model.InvalidReason) ? "读取失败" : Model.InvalidReason),
                        Model.BodyPath));
                }

                if (Model.Diagnostics != null)
                {
                    list.AddRange(Model.Diagnostics);
                }

                return list;
            }
        }

        public bool HasDiagnostics
        {
            get { return Diagnostics.Count > 0; }
        }

        public RelayCommand ToggleUserCommand { get; }

        public RelayCommand OpenFolderCommand { get; }

        public RelayCommand OpenFileCommand { get; }

        /// <summary>激活状态在别处变化后刷新绑定。</summary>
        public void RefreshActivation()
        {
            OnPropertyChanged(nameof(IsUserActivated));
            OnPropertyChanged(nameof(CanToggleUser));
            OnPropertyChanged(nameof(ShowWorkspaceList));
            OnPropertyChanged(nameof(HasWorkspaces));
            for (int i = 0; i < _workspaceOptions.Count; i++)
            {
                _workspaceOptions[i].Refresh();
            }
        }
    }

    /// <summary>
    /// 能力市场页面：只展示技能池里的技能，不跟当前工作区绑定。
    /// 详情里可以把池内技能复制到用户级目录或若干工作区的技能目录（激活）；
    /// 用户级与工作区级互斥，取消激活只删除副本，池内母本不动。导入以文件夹为单位，落到技能池。
    /// </summary>
    public sealed class MarketViewModel : ObservableObject, IDisposable
    {
        private readonly ISkillCatalogService _catalog;
        private readonly Func<IReadOnlyList<SkillWorkspaceTarget>> _workspaces;
        private readonly IFolderPicker _folderPicker;
        private readonly IFilePicker _filePicker;
        private readonly IDialogService _dialogs;
        private readonly Action<string> _openPath;
        private readonly Action<string> _openFolder;
        private readonly Action<string, string> _showToast;

        private readonly List<SkillRowViewModel> _all = new List<SkillRowViewModel>();
        private IReadOnlyList<SkillDiagnostic> _catalogDiagnostics;
        private SkillRowViewModel _selected;
        private SkillDetailViewModel _detail;
        private string _searchText = string.Empty;
        private bool _isOpen;
        private bool _disposed;

        /// <summary>筛选 tag 的顺序与文案：默认「全部」。</summary>
        private static readonly MarketFilterOption[] FilterOptions =
        {
            new MarketFilterOption(MarketFilter.All, "全部"),
            new MarketFilterOption(MarketFilter.Global, "全局"),
            new MarketFilterOption(MarketFilter.Workspace, "工作区"),
            new MarketFilterOption(MarketFilter.Inactive, "未激活")
        };

        private MarketFilterOption _selectedFilter = FilterOptions[0];

        public MarketViewModel(
            ISkillCatalogService catalog,
            Func<IReadOnlyList<SkillWorkspaceTarget>> workspaces,
            IFolderPicker folderPicker,
            IFilePicker filePicker,
            IDialogService dialogs,
            Action<string> openPath,
            Action<string> openFolder,
            Action<string, string> showToast = null)
        {
            _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            _workspaces = workspaces ?? (() => new SkillWorkspaceTarget[0]);
            _folderPicker = folderPicker;
            _filePicker = filePicker;
            _dialogs = dialogs;
            _openPath = openPath;
            _openFolder = openFolder;
            _showToast = showToast;

            Items = new ObservableCollection<SkillRowViewModel>();

            ImportCommand = new RelayCommand(Import);
            ImportZipCommand = new RelayCommand(ImportZip);
            DeleteSkillCommand = new RelayCommand(
                parameter => DeleteSkill(parameter as SkillRowViewModel),
                parameter =>
                {
                    var row = parameter as SkillRowViewModel;
                    return row != null && row.CanDelete;
                });
            ClearSearchCommand = new RelayCommand(() => SearchText = string.Empty);
            RefreshCommand = new RelayCommand(() => Reload(Selected == null ? null : Selected.Key));
            CollapseCommand = new RelayCommand(() => Selected = null, () => Selected != null);
            OpenSkillPoolFolderCommand = new RelayCommand(OpenSkillPoolFolder);
            EscapeCommand = new RelayCommand(Escape);

            _catalogDiagnostics = new List<SkillDiagnostic>();
        }

        public ObservableCollection<SkillRowViewModel> Items { get; }

        public bool IsOpen
        {
            get { return _isOpen; }
            private set { SetProperty(ref _isOpen, value); }
        }

        /// <summary>技能池目录；页面菜单「打开技能目录」与详情路径都指向它。</summary>
        public string SkillPoolDirectory
        {
            get { return _catalog.SkillPoolDirectory; }
        }

        /// <summary>工作区级激活的候选目标；每次读取都取当前左栏工作区列表。</summary>
        public IReadOnlyList<SkillWorkspaceTarget> WorkspaceTargets
        {
            get
            {
                IReadOnlyList<SkillWorkspaceTarget> targets = _workspaces();
                return targets ?? new SkillWorkspaceTarget[0];
            }
        }

        public string SearchText
        {
            get { return _searchText; }
            set
            {
                if (SetProperty(ref _searchText, value ?? string.Empty))
                {
                    ApplyFilter(null);
                }
            }
        }

        /// <summary>筛选 tag：全部 / 全局 / 工作区 / 未激活；与搜索词叠加过滤。</summary>
        public IReadOnlyList<MarketFilterOption> Filters
        {
            get { return FilterOptions; }
        }

        public MarketFilterOption SelectedFilter
        {
            get { return _selectedFilter; }
            set
            {
                if (value == null || ReferenceEquals(_selectedFilter, value))
                {
                    return;
                }

                _selectedFilter = value;
                OnPropertyChanged(nameof(SelectedFilter));
                ApplyFilter(null);
            }
        }

        public SkillRowViewModel Selected
        {
            get { return _selected; }
            set
            {
                if (ReferenceEquals(_selected, value))
                {
                    return;
                }

                _selected = value;
                _detail = value == null ? null : new SkillDetailViewModel(this, value);
                OnPropertyChanged(nameof(Selected));
                OnPropertyChanged(nameof(Detail));
                OnPropertyChanged(nameof(HasSelection));
                OnPropertyChanged(nameof(IsDetailCollapsed));
                CollapseCommand.RaiseCanExecuteChanged();
            }
        }

        public SkillDetailViewModel Detail
        {
            get { return _detail; }
        }

        public bool HasSelection
        {
            get { return _selected != null; }
        }

        public bool IsDetailCollapsed
        {
            get { return _selected == null; }
        }

        public bool HasNoItems
        {
            get { return Items.Count == 0; }
        }

        public bool ShowEmpty
        {
            get { return Items.Count == 0; }
        }

        public string EmptyTitle
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(_searchText))
                {
                    return "没有匹配的技能";
                }

                if (IsFilterActive)
                {
                    return "没有符合条件的技能";
                }

                return "技能池还是空的";
            }
        }

        public string EmptyText
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(_searchText))
                {
                    return "没有匹配「" + _searchText.Trim() + "」的技能。清除搜索后再试。";
                }

                switch (_selectedFilter.Filter)
                {
                    case MarketFilter.Global:
                        return "还没有全局激活的技能。打开技能详情，开启「用户级激活」后它会对所有工作区生效。";
                    case MarketFilter.Workspace:
                        return "还没有在工作区里激活的技能。打开技能详情，在「工作区级激活」里逐个打开。";
                    case MarketFilter.Inactive:
                        return "技能池里的技能都已经激活了。";
                    default:
                        return "导入一个带 SKILL.md 的文件夹或 ZIP 技能包；技能放进技能池后，按需激活到用户级或某个工作区。";
                }
            }
        }

        public bool ShowEmptyImport
        {
            get { return string.IsNullOrWhiteSpace(_searchText) && !IsFilterActive; }
        }

        public bool ShowEmptyClear
        {
            get { return !string.IsNullOrWhiteSpace(_searchText); }
        }

        public bool ShowEmptyBrand
        {
            get { return string.IsNullOrWhiteSpace(_searchText); }
        }

        /// <summary>当前是否按筛选 chip 过滤（「全部」以外）。</summary>
        public bool IsFilterActive
        {
            get { return _selectedFilter.Filter != MarketFilter.All; }
        }

        public string LoadError
        {
            get
            {
                if (_catalogDiagnostics == null || _catalogDiagnostics.Count == 0)
                {
                    return string.Empty;
                }

                return _catalogDiagnostics[0].Message;
            }
        }

        public bool HasLoadError
        {
            get { return !string.IsNullOrEmpty(LoadError); }
        }

        public RelayCommand ImportCommand { get; }

        public RelayCommand ImportZipCommand { get; }

        /// <summary>卡片 hover 删除：只对用户导入的技能有效，先走确认弹窗。</summary>
        public RelayCommand DeleteSkillCommand { get; }

        public RelayCommand ClearSearchCommand { get; }

        public RelayCommand RefreshCommand { get; }

        public RelayCommand CollapseCommand { get; }

        public RelayCommand OpenSkillPoolFolderCommand { get; }

        public RelayCommand EscapeCommand { get; }

        /// <summary>打开页面并重新扫描；不自动选中任何技能。</summary>
        public void Open()
        {
            IsOpen = true;
            Selected = null;
            _searchText = string.Empty;
            OnPropertyChanged(nameof(SearchText));
            ResetFilter();
            Reload(null);
        }

        public void Close()
        {
            IsOpen = false;
        }

        /// <summary>重新扫描技能池；<paramref name="selectKey"/> 指定刷新后仍要选中的技能。</summary>
        public void Reload(string selectKey)
        {
            if (_disposed)
            {
                return;
            }

            SkillCatalog catalog = _catalog.LoadPool();
            _catalogDiagnostics = catalog.Diagnostics ?? new SkillDiagnostic[0];

            string keep = selectKey ?? (Selected == null ? null : Selected.Key);
            _all.Clear();
            IReadOnlyList<string> workspaceDirectories = GetWorkspaceSkillsDirectories();
            for (int i = 0; i < catalog.Skills.Count; i++)
            {
                SkillDescriptor skill = catalog.Skills[i];
                if (skill != null)
                {
                    var row = new SkillRowViewModel(skill);
                    row.RefreshActivation(
                        _catalog.IsActivated(skill, _catalog.UserSkillsDirectory),
                        CountWorkspaceActivations(skill, workspaceDirectories));
                    _all.Add(row);
                }
            }

            ApplyFilter(keep);
            OnPropertyChanged(nameof(HasNoItems));
            OnPropertyChanged(nameof(ShowEmpty));
            OnPropertyChanged(nameof(EmptyTitle));
            OnPropertyChanged(nameof(EmptyText));
            OnPropertyChanged(nameof(ShowEmptyImport));
            OnPropertyChanged(nameof(ShowEmptyClear));
            OnPropertyChanged(nameof(ShowEmptyBrand));
            OnPropertyChanged(nameof(SkillPoolDirectory));
            OnPropertyChanged(nameof(LoadError));
            OnPropertyChanged(nameof(HasLoadError));
            ImportCommand.RaiseCanExecuteChanged();
            ImportZipCommand.RaiseCanExecuteChanged();
            CollapseCommand.RaiseCanExecuteChanged();
        }

        public bool IsUserActivated(SkillRowViewModel row)
        {
            return row != null && _catalog.IsActivated(row.Model, _catalog.UserSkillsDirectory);
        }

        public bool IsWorkspaceActivated(SkillRowViewModel row, SkillWorkspaceTarget target)
        {
            string directory = GetWorkspaceSkillsDirectory(target);
            return row != null && !string.IsNullOrWhiteSpace(directory) && _catalog.IsActivated(row.Model, directory);
        }

        /// <summary>
        /// 切换用户级激活：打开时从技能池复制到用户级目录，并清掉全部工作区副本；
        /// 关闭时只删除用户级副本，由下方的工作区开关列表接管。
        /// </summary>
        public void ToggleUserActivation(SkillRowViewModel row)
        {
            if (row == null || !row.Model.IsValid)
            {
                return;
            }

            bool activated = _catalog.IsActivated(row.Model, _catalog.UserSkillsDirectory);
            SkillActivationResult result = activated
                ? _catalog.Deactivate(row.Model, _catalog.UserSkillsDirectory)
                : _catalog.ActivateExclusive(
                    row.Model,
                    _catalog.UserSkillsDirectory,
                    GetWorkspaceSkillsDirectories());
            ApplyActivationResult(row, result);
        }

        /// <summary>
        /// 切换某个工作区的激活：勾选时复制到该工作区的 <c>.miaowu\skills</c>，并清掉用户级副本
        /// （互斥）；取消勾选只删除这个工作区的副本，其它工作区不受影响。
        /// </summary>
        public void ToggleWorkspaceActivation(SkillRowViewModel row, SkillWorkspaceTarget target)
        {
            if (row == null || !row.Model.IsValid || target == null)
            {
                return;
            }

            string directory = GetWorkspaceSkillsDirectory(target);
            if (string.IsNullOrWhiteSpace(directory))
            {
                Alert("无法激活技能", "工作区路径不可用。");
                return;
            }

            bool activated = _catalog.IsActivated(row.Model, directory);
            SkillActivationResult result = activated
                ? _catalog.Deactivate(row.Model, directory)
                : _catalog.ActivateExclusive(
                    row.Model,
                    directory,
                    new[] { _catalog.UserSkillsDirectory });
            ApplyActivationResult(row, result);
        }

        /// <summary>
        /// 激活 / 取消激活后刷新卡片与开关。页面不再有页脚状态行：成功只改状态，
        /// 失败与「互斥副本没能删掉」走应用内提示弹窗。
        /// </summary>
        private void ApplyActivationResult(SkillRowViewModel row, SkillActivationResult result)
        {
            if (result == null)
            {
                return;
            }

            IReadOnlyList<string> workspaceDirectories = GetWorkspaceSkillsDirectories();
            row.RefreshActivation(
                _catalog.IsActivated(row.Model, _catalog.UserSkillsDirectory),
                CountWorkspaceActivations(row.Model, workspaceDirectories));

            // 激活状态变了，当前筛选下这一行可能不再属于本组：重新过滤并保留仍可见的选中项。
            ApplyFilter(row.Key);
            if (_detail != null && ReferenceEquals(_detail.Row, row))
            {
                _detail.RefreshActivation();
            }

            if (result.Status == SkillActivationStatus.Failed)
            {
                Alert("无法激活技能", string.IsNullOrWhiteSpace(result.Message) ? "激活失败。" : result.Message);
                return;
            }

            if (result.ExclusiveRemovalFailures > 0)
            {
                Alert(
                    "已激活，但清理未完成",
                    "另有 " + result.ExclusiveRemovalFailures + " 处互斥副本未能删除，请手动检查技能目录。");
            }
        }

        /// <summary>
        /// 删除用户导入的技能：确认后同时移除技能池母本与用户级 / 各工作区的同名副本。
        /// 预设技能不显示删除入口，服务端也会拒绝。
        /// </summary>
        public void DeleteSkill(SkillRowViewModel row)
        {
            if (row == null || !row.CanDelete)
            {
                return;
            }

            if (_dialogs == null)
            {
                return;
            }

            bool confirmed = _dialogs.Confirm(
                "删除技能",
                "删除「" + row.Name + "」会同时移除技能池里的母本，"
                + "以及它在用户级 / 各工作区的已激活副本。此操作不可撤销。",
                "删除",
                "取消",
                true);
            if (!confirmed)
            {
                return;
            }

            var copyDirectories = new List<string>();
            if (!string.IsNullOrWhiteSpace(_catalog.UserSkillsDirectory))
            {
                copyDirectories.Add(_catalog.UserSkillsDirectory);
            }

            IReadOnlyList<SkillWorkspaceTarget> targets = WorkspaceTargets;
            for (int i = 0; i < targets.Count; i++)
            {
                string directory = GetWorkspaceSkillsDirectory(targets[i]);
                if (!string.IsNullOrWhiteSpace(directory))
                {
                    copyDirectories.Add(directory);
                }
            }

            SkillDeleteResult result = _catalog.DeleteFromPool(row.Model, copyDirectories);
            if (result == null || result.Status != SkillDeleteStatus.Deleted)
            {
                Alert(
                    "无法删除技能",
                    result == null || string.IsNullOrWhiteSpace(result.Message)
                        ? "删除失败。"
                        : result.Message);
                return;
            }

            // 清掉可能残留的停用名单项：同一个名字重新导入后应当是启用状态。
            for (int i = 0; i < targets.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(targets[i].RootPath))
                {
                    _catalog.SetEnabled(targets[i].RootPath, row.Name, true);
                }
            }

            Reload(null);
        }

        /// <summary>导入技能文件夹到技能池；成功后选中新技能，失败落右下角轻提示。</summary>
        public void Import()
        {
            string folder = _folderPicker == null
                ? null
                : _folderPicker.PickFolder("选择技能文件夹（文件夹里要有 SKILL.md）", _catalog.SkillPoolDirectory);
            if (string.IsNullOrWhiteSpace(folder))
            {
                return;
            }

            HandleImportResult(_catalog.ImportToPool(folder));
        }

        /// <summary>导入 ZIP 技能包到技能池；压缩包里没有 SKILL.md 时落右下角轻提示。</summary>
        public void ImportZip()
        {
            string archive = _filePicker == null
                ? null
                : _filePicker.PickFile(
                    "选择技能 ZIP 包",
                    _catalog.SkillPoolDirectory,
                    "技能包 (*.zip)|*.zip|所有文件 (*.*)|*.*");
            if (string.IsNullOrWhiteSpace(archive))
            {
                return;
            }

            HandleImportResult(_catalog.ImportArchiveToPool(archive));
        }

        private void HandleImportResult(SkillImportResult result)
        {
            if (result == null)
            {
                return;
            }

            if (result.Status != SkillImportStatus.Imported)
            {
                string message = string.IsNullOrWhiteSpace(result.Message) ? "导入失败。" : result.Message;
                if (_showToast != null)
                {
                    _showToast("无法导入技能", message);
                }
                else
                {
                    Alert("无法导入技能", message);
                }

                return;
            }

            // 搜索词 / 筛选可能把刚导入的技能过滤掉：先回到「全部」并清空搜索，
            // 再按 key（不是显示名）从刷新后的列表里选中，否则用户会看到“导入成功但没有选中任何东西”。
            ResetFilter();
            if (!string.IsNullOrEmpty(_searchText))
            {
                _searchText = string.Empty;
                OnPropertyChanged(nameof(SearchText));
            }

            string key = "p:" + (result.Name ?? string.Empty).ToLowerInvariant();
            Reload(key);
            SelectByKey(key);
        }

        private void Alert(string title, string message)
        {
            if (_dialogs != null)
            {
                _dialogs.Alert(title, message, "知道了");
            }
        }

        public void OpenFolder(SkillRowViewModel row)
        {
            if (row == null)
            {
                return;
            }

            string folder = !string.IsNullOrWhiteSpace(row.Model.DirectoryPath)
                ? row.Model.DirectoryPath
                : Path.GetDirectoryName(row.Model.BodyPath);
            if (!string.IsNullOrWhiteSpace(folder) && _openFolder != null)
            {
                _openFolder(folder);
            }
        }

        public void OpenFile(SkillFileRowViewModel file)
        {
            if (file != null && !string.IsNullOrWhiteSpace(file.FullPath) && _openPath != null)
            {
                _openPath(file.FullPath);
            }
        }

        /// <summary>页面菜单「打开技能目录」：指向技能池。</summary>
        public void OpenSkillPoolFolder()
        {
            string directory = _catalog.SkillPoolDirectory;
            if (string.IsNullOrWhiteSpace(directory))
            {
                return;
            }

            Directory.CreateDirectory(directory);
            if (_openFolder != null)
            {
                _openFolder(directory);
            }
        }

        /// <summary>Esc：详情打开时先收起详情，再按一次关闭页面。</summary>
        public void Escape()
        {
            if (!IsOpen)
            {
                return;
            }

            if (Selected != null)
            {
                Selected = null;
                return;
            }

            Close();
        }

        public void Dispose()
        {
            _disposed = true;
        }

        public static string FormatSize(long bytes)
        {
            if (bytes < 1024)
            {
                return bytes.ToString(CultureInfo.InvariantCulture) + " B";
            }

            double value = bytes / 1024.0;
            if (value < 1024)
            {
                return value.ToString("0.#", CultureInfo.InvariantCulture) + " KB";
            }

            return (value / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " MB";
        }

        private string GetWorkspaceSkillsDirectory(SkillWorkspaceTarget target)
        {
            if (target == null || string.IsNullOrWhiteSpace(target.RootPath))
            {
                return null;
            }

            try
            {
                return AgentWorkspaceLayout.GetSkillsDirectory(target.RootPath);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>当前左栏里全部工作区的技能目录；用户级激活要清掉这些位置里的副本。</summary>
        private IReadOnlyList<string> GetWorkspaceSkillsDirectories()
        {
            IReadOnlyList<SkillWorkspaceTarget> targets = WorkspaceTargets;
            var directories = new List<string>(targets.Count);
            for (int i = 0; i < targets.Count; i++)
            {
                string directory = GetWorkspaceSkillsDirectory(targets[i]);
                if (!string.IsNullOrWhiteSpace(directory))
                {
                    directories.Add(directory);
                }
            }

            return directories;
        }

        private int CountWorkspaceActivations(SkillDescriptor skill, IReadOnlyList<string> directories)
        {
            if (skill == null || directories == null)
            {
                return 0;
            }

            int count = 0;
            for (int i = 0; i < directories.Count; i++)
            {
                if (_catalog.IsActivated(skill, directories[i]))
                {
                    count++;
                }
            }

            return count;
        }

        /// <summary>按当前筛选 chip + 搜索词重建可见列表；<paramref name="keepKey"/> 指定仍要选中的技能。</summary>
        private void ApplyFilter(string keepKey)
        {
            string query = (_searchText ?? string.Empty).Trim();
            var visible = new List<SkillRowViewModel>();
            for (int i = 0; i < _all.Count; i++)
            {
                SkillRowViewModel row = _all[i];
                if (MatchesFilter(row) && MatchesSearch(row, query))
                {
                    visible.Add(row);
                }
            }

            // 原地增删 / 移动，不 Clear 整表：ListBox 在 Clear 时会先把 TwoWay 的
            // SelectedItem 写回 null，详情弹窗会被无谓地关掉，激活开关也来不及刷新。
            SyncItems(visible);

            OnPropertyChanged(nameof(HasNoItems));
            OnPropertyChanged(nameof(ShowEmpty));
            OnPropertyChanged(nameof(EmptyTitle));
            OnPropertyChanged(nameof(EmptyText));
            OnPropertyChanged(nameof(ShowEmptyImport));
            OnPropertyChanged(nameof(ShowEmptyClear));
            OnPropertyChanged(nameof(ShowEmptyBrand));
            OnPropertyChanged(nameof(IsFilterActive));

            SkillRowViewModel target = null;
            if (!string.IsNullOrEmpty(keepKey))
            {
                for (int i = 0; i < Items.Count; i++)
                {
                    if (string.Equals(Items[i].Key, keepKey, StringComparison.OrdinalIgnoreCase))
                    {
                        target = Items[i];
                        break;
                    }
                }
            }

            if (!ReferenceEquals(_selected, target))
            {
                Selected = target;
            }
        }

        /// <summary>
        /// 把可见列表同步到 <see cref="Items"/>：先删掉不再可见的行，再按目标顺序插入 / 移动。
        /// 不整表 Clear，避免 ListBox 把 SelectedItem 写回 null、把详情弹窗一起关掉。
        /// </summary>
        private void SyncItems(IReadOnlyList<SkillRowViewModel> visible)
        {
            var keep = new HashSet<SkillRowViewModel>(visible);
            for (int i = Items.Count - 1; i >= 0; i--)
            {
                if (!keep.Contains(Items[i]))
                {
                    Items.RemoveAt(i);
                }
            }

            for (int i = 0; i < visible.Count; i++)
            {
                SkillRowViewModel row = visible[i];
                int index = Items.IndexOf(row);
                if (index < 0)
                {
                    Items.Insert(i, row);
                }
                else if (index != i)
                {
                    Items.Move(index, i);
                }
            }
        }

        /// <summary>回到「全部」筛选；打开页面与导入成功后用，避免新技能被别的 chip 挡住。</summary>
        private void ResetFilter()
        {
            if (ReferenceEquals(_selectedFilter, FilterOptions[0]))
            {
                return;
            }

            _selectedFilter = FilterOptions[0];
            OnPropertyChanged(nameof(SelectedFilter));
        }

        private void SelectByKey(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                return;
            }

            for (int i = 0; i < Items.Count; i++)
            {
                if (string.Equals(Items[i].Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    Selected = Items[i];
                    return;
                }
            }
        }

        private bool MatchesFilter(SkillRowViewModel row)
        {
            if (row == null)
            {
                return false;
            }

            switch (_selectedFilter.Filter)
            {
                case MarketFilter.Global:
                    return row.IsUserActivated;
                case MarketFilter.Workspace:
                    return row.WorkspaceActivationCount > 0;
                case MarketFilter.Inactive:
                    return !row.IsUserActivated && row.WorkspaceActivationCount == 0;
                default:
                    return true;
            }
        }

        private static bool MatchesSearch(SkillRowViewModel row, string query)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return true;
            }

            string needle = query.ToLowerInvariant();
            if ((row.Name ?? string.Empty).ToLowerInvariant().Contains(needle))
            {
                return true;
            }

            if ((row.Description ?? string.Empty).ToLowerInvariant().Contains(needle))
            {
                return true;
            }

            return (row.Model.BodyPath ?? string.Empty).ToLowerInvariant().Contains(needle);
        }
    }
}
