using System;
using MiaoWu.App.Mvvm;

namespace MiaoWu.App.ViewModels
{
    /// <summary>
    /// 右栏开始页：原先挂在空白页上的工作台入口目录，现在是一张独立页面。
    /// 它由宿主包成一个不带关闭按钮的标签：任一真实页面被打开或选中时收起，
    /// 标签行右侧的 + 或“右栏展开时一个标签都没有”会重新打开它。
    /// </summary>
    public sealed class StartDocumentViewModel : DocumentContentViewModel
    {
        private readonly Func<bool> _hasWorkspace;
        private readonly Func<bool> _canOpenGraph;

        public StartDocumentViewModel(
            Action openFiles,
            Action openTerminal,
            Action openVersions,
            Action openGraph,
            Func<bool> hasWorkspace,
            Func<bool> canOpenGraph)
        {
            if (openFiles == null)
            {
                throw new ArgumentNullException(nameof(openFiles));
            }

            if (openTerminal == null)
            {
                throw new ArgumentNullException(nameof(openTerminal));
            }

            if (openVersions == null)
            {
                throw new ArgumentNullException(nameof(openVersions));
            }

            if (openGraph == null)
            {
                throw new ArgumentNullException(nameof(openGraph));
            }

            _hasWorkspace = hasWorkspace ?? (() => false);
            _canOpenGraph = canOpenGraph ?? (() => false);

            OpenFilesCommand = new RelayCommand(openFiles, () => HasWorkspace);
            OpenTerminalCommand = new RelayCommand(openTerminal, () => HasWorkspace);
            OpenVersionsCommand = new RelayCommand(openVersions, () => HasWorkspace);
            OpenGraphCommand = new RelayCommand(openGraph, () => CanOpenGraph);
        }

        public RelayCommand OpenFilesCommand { get; }

        public RelayCommand OpenTerminalCommand { get; }

        public RelayCommand OpenVersionsCommand { get; }

        public RelayCommand OpenGraphCommand { get; }

        public bool HasWorkspace
        {
            get { return _hasWorkspace(); }
        }

        public bool CanOpenGraph
        {
            get { return _canOpenGraph(); }
        }

        /// <summary>没有工作区时入口仍显示但禁用，目录下方补一行提示。</summary>
        public bool ShowWorkspaceHint
        {
            get { return !HasWorkspace; }
        }

        /// <summary>每次切回开始页都重算入口可用性（工作区可能已换）。</summary>
        public override void OnActivated()
        {
            base.OnActivated();
            Refresh();
        }

        public void Refresh()
        {
            OnPropertyChanged(nameof(HasWorkspace));
            OnPropertyChanged(nameof(CanOpenGraph));
            OnPropertyChanged(nameof(ShowWorkspaceHint));
        }
    }
}
