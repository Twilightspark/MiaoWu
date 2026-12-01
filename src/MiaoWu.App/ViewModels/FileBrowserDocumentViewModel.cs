using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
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
    /// </summary>
    public sealed class FileBrowserDocumentViewModel : DocumentContentViewModel
    {
        private readonly CanvasViewModel _owner;
        private readonly IFileCatalog _catalog;
        private readonly Func<Workspace> _workspaceProvider;
        private readonly List<FileNode> _roots = new List<FileNode>();

        private FileBrowserRowViewModel _selectedRow;
        private bool _hasWorkspace;
        private string _workspaceName = string.Empty;
        private string _rootPath = string.Empty;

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
