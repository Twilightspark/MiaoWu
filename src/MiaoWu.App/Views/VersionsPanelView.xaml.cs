using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MiaoWu.App.ViewModels;

namespace MiaoWu.App.Views
{
    /// <summary>
    /// 版本历史面板：列表、详情与分支下拉都由 ViewModel 驱动；
    /// 这里只处理工具栏内联输入框（新分支名）的键盘与焦点。
    /// </summary>
    public partial class VersionsPanelView : UserControl
    {
        public VersionsPanelView()
        {
            InitializeComponent();
        }

        private VersionsDocumentViewModel ViewModel
        {
            get { return DataContext as VersionsDocumentViewModel; }
        }

        /// <summary>新分支名输入：Enter 提交（名字校验在 VM 里），Esc 取消。</summary>
        private void OnNewBranchKeyDown(object sender, KeyEventArgs e)
        {
            VersionsDocumentViewModel viewModel = ViewModel;
            if (viewModel == null)
            {
                return;
            }

            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                viewModel.CommitNewBranch();
                if (!viewModel.IsCreatingBranch)
                {
                    FocusBranchButton();
                }
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                viewModel.CancelNewBranch();
                FocusBranchButton();
            }
        }

        /// <summary>点到别处：有内容就提交，空着就静默放弃，不弹多余提示。</summary>
        private void OnNewBranchLostFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            VersionsDocumentViewModel viewModel = ViewModel;
            if (viewModel == null || !viewModel.IsCreatingBranch)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(viewModel.NewBranchText))
            {
                viewModel.CancelNewBranch();
                return;
            }

            viewModel.CommitNewBranch();
        }

        /// <summary>输入框刚显示出来时聚焦并全选，用户可以直接键入名字。</summary>
        private void OnNewBranchBoxVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            var box = sender as TextBox;
            if (box == null || !(e.NewValue is bool) || !(bool)e.NewValue)
            {
                return;
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (box.IsVisible)
                {
                    box.Focus();
                    box.SelectAll();
                }
            }));
        }

        private void FocusBranchButton()
        {
            if (BranchButton != null)
            {
                BranchButton.Focus();
            }
        }
    }
}
