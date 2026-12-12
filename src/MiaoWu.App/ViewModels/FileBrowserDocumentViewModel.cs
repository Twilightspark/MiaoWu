using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using MiaoWu.App.Mvvm;
using MiaoWu.App.Resources;
using MiaoWu.Core.Abstractions;
using MiaoWu.Core.Workspaces;

namespace MiaoWu.App.ViewModels
{
    /// <summary>
    /// 右栏「查看文件」页：只读的工作区文件树。目录展开时才向上层读取，
    /// 单击文件交给画布打开预览；行数据与左栏文件树共用 <see cref="FileNode"/> 与
    /// <see cref="FileTreePolicy"/>，不复制排序 / 缩进规则。
    /// 页面可见期间每 5 秒静默重读一次目录（保留展开与选中），替代原来的刷新按钮。
    /// 定时的启停由画布按“当前选中页”驱动（见 CanvasViewModel.UpdatePanelAutoRefresh）。
    /// </summary>
    public sealed class FileBrowserDocumentViewModel : DocumentContentViewModel
    {
        private static readonly TimeSpan AutoRefreshInterval = TimeSpan.FromSeconds(5);

        private readonly CanvasViewModel _owner;
        private readonly IFileCatalog _catalog;
        private readonly Func<Workspace> _workspaceProvider;
        private readonly List<FileNode> _roots = new List<FileNode>();

        private FileBrowserRowViewModel _selectedRow;
        private bool _hasWorkspace;
        private string _workspaceName = string.Empty;
        private string _rootPath = string.Empty;
        private DispatcherTimer _autoRefreshTimer;
        private bool _isAutoRefreshActive;

        public FileBrowserDocumentViewModel(
            CanvasViewModel owner,
            IFileCatalog catalog,
            Func<Workspace> workspaceProvider)
        {
            _owner = owner ?? throw new ArgumentNullException(nameof(owner));
            _catalog = catalog;
            _workspaceProvider = workspaceProvider;

            Rows = new ObservableCollection<FileBrowserRowViewModel>();
            RefreshCommand = new RelayCommand(Refresh);
            ActivateSelectedCommand = new RelayCommand(ActivateSelected, () => _selectedRow != null);
            MetaText = Strings.FileBrowserTitle;

            Refresh();
        }

        public ObservableCollection<FileBrowserRowViewModel> Rows { get; }

        public RelayCommand RefreshCommand { get; }

        public RelayCommand ActivateSelectedCommand { get; }

        public FileBrowserRowViewModel SelectedRow
        {
            get { return _selectedRow; }
            set
            {
                if (SetProperty(ref _selectedRow, value))
                {
                    CommandManager.InvalidateRequerySuggested();
                }
            }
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

        public string WorkspaceName
        {
            get { return _workspaceName; }
            private set { SetProperty(ref _workspaceName, value); }
        }

        public string RootPath
        {
            get { return _rootPath; }
            private set { SetProperty(ref _rootPath, value); }
        }

        public bool ShowEmpty
        {
            get { return _hasWorkspace && Rows.Count == 0; }
        }

        public bool ShowNoWorkspace
        {
            get { return !_hasWorkspace; }
        }

        /// <summary>工作区切换后重新读根目录；已经关掉的页签不会再被调用。</summary>
        public void Reload()
        {
            Refresh();
        }

        public void Refresh()
        {
            Workspace workspace = _workspaceProvider == null ? null : _workspaceProvider();
            _roots.Clear();
            Rows.Clear();
            SelectedRow = null;

            if (workspace == null || string.IsNullOrWhiteSpace(workspace.Path))
            {
                HasWorkspace = false;
                WorkspaceName = string.Empty;
                RootPath = string.Empty;
                OnPropertyChanged(nameof(ShowEmpty));
                return;
            }

            HasWorkspace = true;
            WorkspaceName = workspace.Name;
            RootPath = workspace.Path;

            if (_catalog != null)
            {
                IReadOnlyList<FileNode> children = _catalog.GetChildren(workspace.Path, 0);
                if (children != null)
                {
                    _roots.AddRange(children);
                    FileTreePolicy.SortInPlace(_roots);
                }
            }

            RebuildRows();
        }

        /// <summary>页签被选中时启动定时刷新；切走（或页签关闭）由画布调用停止。</summary>
        public void StartAutoRefresh()
        {
            if (_isAutoRefreshActive)
            {
                return;
            }

            _isAutoRefreshActive = true;

            if (_autoRefreshTimer == null)
            {
                // 后台优先级：目录枚举不与输入 / 滚动抢 UI 线程。
                _autoRefreshTimer = new DispatcherTimer(DispatcherPriority.Background)
                {
                    Interval = AutoRefreshInterval
                };
                _autoRefreshTimer.Tick += OnAutoRefreshTick;
            }

            _autoRefreshTimer.Start();
        }

        public void StopAutoRefresh()
        {
            _isAutoRefreshActive = false;
            if (_autoRefreshTimer != null)
            {
                _autoRefreshTimer.Stop();
            }
        }

        private void OnAutoRefreshTick(object sender, EventArgs e)
        {
            SoftRefresh();
        }

        /// <summary>
        /// 定时静默刷新：重读根目录与已展开目录，展开状态、选中行按路径保留。
        /// 可见行没有变化时整棵旧树原地保留，不重建列表——否则每 5 秒会把滚动位置顶回顶部。
        /// </summary>
        public void SoftRefresh()
        {
            Workspace workspace = _workspaceProvider == null ? null : _workspaceProvider();
            if (workspace == null || string.IsNullOrWhiteSpace(workspace.Path))
            {
                if (_hasWorkspace)
                {
                    Refresh();
                }

                return;
            }

            if (!_hasWorkspace || !string.Equals(workspace.Path, _rootPath, StringComparison.OrdinalIgnoreCase))
            {
                // 工作区换了：整页重来，展开状态没有跨工作区意义。
                Refresh();
                return;
            }

            if (_catalog == null)
            {
                return;
            }

            List<FileNode> roots = ReadTree(workspace.Path, 0, _roots);
            if (HasSameVisibleRows(_roots, roots))
            {
                return;
            }

            string selectedPath = _selectedRow == null ? null : _selectedRow.Node.FullPath;

            _roots.Clear();
            _roots.AddRange(roots);
            RebuildRows();
            RestoreSelection(selectedPath);
        }

        /// <summary>按上一棵树的展开状态重读目录，返回全新的节点树。</summary>
        private List<FileNode> ReadTree(string directoryPath, int depth, IList<FileNode> previous)
        {
            var nodes = new List<FileNode>();
            IReadOnlyList<FileNode> children = _catalog.GetChildren(directoryPath, depth);
            if (children != null)
            {
                nodes.AddRange(children);
            }

            FileTreePolicy.SortInPlace(nodes);

            if (previous == null || previous.Count == 0)
            {
                return nodes;
            }

            foreach (FileNode node in nodes)
            {
                if (!node.CanExpand)
                {
                    continue;
                }

                FileNode old = previous.FirstOrDefault(p => p.IsDirectory
                    && string.Equals(p.FullPath, node.FullPath, StringComparison.OrdinalIgnoreCase));
                if (old == null || !old.IsExpanded)
                {
                    continue;
                }

                node.State = FileNodeState.Loaded;
                node.IsExpanded = true;
                node.Children.AddRange(ReadTree(node.FullPath, depth + 1, old.Children));
            }

            return nodes;
        }

        private static bool HasSameVisibleRows(IList<FileNode> left, IList<FileNode> right)
        {
            IReadOnlyList<FileNode> before = FileTreePolicy.Flatten(left);
            IReadOnlyList<FileNode> after = FileTreePolicy.Flatten(right);
            if (before.Count != after.Count)
            {
                return false;
            }

            for (int index = 0; index < before.Count; index++)
            {
                FileNode a = before[index];
                FileNode b = after[index];
                if (!string.Equals(a.FullPath, b.FullPath, StringComparison.OrdinalIgnoreCase)
                    || a.IsDirectory != b.IsDirectory
                    || a.IsExpanded != b.IsExpanded
                    || a.IsErrorRow != b.IsErrorRow)
                {
                    return false;
                }
            }

            return true;
        }

        private void RestoreSelection(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return;
            }

            FileBrowserRowViewModel row = Rows.FirstOrDefault(
                r => string.Equals(r.Node.FullPath, path, StringComparison.OrdinalIgnoreCase));
            if (row != null)
            {
                SelectedRow = row;
            }
        }

        public void Toggle(FileBrowserRowViewModel row)
        {
            if (row == null || !row.IsDirectory || !row.CanExpand)
            {
                return;
            }

            FileNode node = row.Node;
            if (node.IsExpanded)
            {
                node.IsExpanded = false;
                RebuildRows();
                return;
            }

            if (node.State != FileNodeState.Loaded && _catalog != null)
            {
                node.State = FileNodeState.Loading;
                IReadOnlyList<FileNode> children = _catalog.GetChildren(node.FullPath, node.Depth + 1);
                node.Children.Clear();
                if (children != null)
                {
                    node.Children.AddRange(children);
                    FileTreePolicy.SortInPlace(node.Children);
                }

                node.State = FileNodeState.Loaded;
            }

            node.IsExpanded = true;
            RebuildRows();
        }

        public void Open(FileBrowserRowViewModel row)
        {
            if (row == null)
            {
                return;
            }

            if (row.IsDirectory)
            {
                Toggle(row);
                return;
            }

            if (!row.IsError)
            {
                _owner.OpenFile(row.Node.FullPath, row.Node.Name);
            }
        }

        private void ActivateSelected()
        {
            Open(_selectedRow);
        }

        private void RebuildRows()
        {
            Rows.Clear();
            foreach (FileNode node in FileTreePolicy.Flatten(_roots))
            {
                Rows.Add(new FileBrowserRowViewModel(this, node));
            }

            OnPropertyChanged(nameof(ShowEmpty));
        }

        internal void Select(FileBrowserRowViewModel row)
        {
            SelectedRow = row;
        }
    }

    /// <summary>右栏文件树的一行；只读，不提供重命名 / 删除。</summary>
    public sealed class FileBrowserRowViewModel : ObservableObject
    {
        private readonly FileBrowserDocumentViewModel _owner;

        public FileBrowserRowViewModel(FileBrowserDocumentViewModel owner, FileNode node)
        {
            _owner = owner ?? throw new ArgumentNullException(nameof(owner));
            Node = node ?? throw new ArgumentNullException(nameof(node));
            Indent = new Thickness(FileTreePolicy.GetIndent(node.Depth), 0, 0, 0);
            ToggleCommand = new RelayCommand(() => _owner.Toggle(this));
            OpenCommand = new RelayCommand(() => _owner.Open(this));
        }

        public FileNode Node { get; }

        public string Name
        {
            get { return Node.Name; }
        }

        public string ToolTip
        {
            get { return Node.FullPath; }
        }

        public Thickness Indent { get; }

        public bool IsDirectory
        {
            get { return Node.IsDirectory; }
        }

        public bool CanExpand
        {
            get { return Node.IsDirectory && !Node.IsReparsePoint; }
        }

        public bool IsExpanded
        {
            get { return Node.IsExpanded; }
        }

        public bool IsReparsePoint
        {
            get { return Node.IsReparsePoint; }
        }

        public bool IsError
        {
            get { return Node.IsErrorRow; }
        }

        public bool IsOpened
        {
            get { return Node.IsOpened; }
        }

        public string AutomationName
        {
            get
            {
                if (IsError)
                {
                    return Name;
                }

                return IsDirectory ? Name + " 文件夹" : Name + " 文件";
            }
        }

        public RelayCommand ToggleCommand { get; }

        public RelayCommand OpenCommand { get; }

        public void Refresh()
        {
            OnPropertyChanged(nameof(IsExpanded));
            OnPropertyChanged(nameof(IsOpened));
            OnPropertyChanged(nameof(IsError));
            OnPropertyChanged(nameof(AutomationName));
        }
    }
}
