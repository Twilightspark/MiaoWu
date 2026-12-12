using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MiaoWu.App.ViewModels;

namespace MiaoWu.App.Views
{
    /// <summary>
    /// 右栏文件树：单击目录展开 / 收起，单击文件打开预览；Enter 对选中行同效。
    /// 定时刷新由 CanvasViewModel 按“当前选中页”驱动，视图不再自己管生命周期。
    /// </summary>
    public partial class FileBrowserView : UserControl
    {
        public FileBrowserView()
        {
            InitializeComponent();
        }

        private void OnTreeClick(object sender, MouseButtonEventArgs e)
        {
            if (e.OriginalSource is DependencyObject source && FindAncestor<Button>(source) != null)
            {
                return;
            }

            var viewModel = DataContext as FileBrowserDocumentViewModel;
            var row = TreeList.SelectedItem as FileBrowserRowViewModel;
            if (viewModel == null || row == null)
            {
                return;
            }

            if (row.IsDirectory)
            {
                viewModel.Toggle(row);
            }
            else
            {
                viewModel.Open(row);
            }
        }

        private void OnTreeKeyDown(object sender, KeyEventArgs e)
        {
            var viewModel = DataContext as FileBrowserDocumentViewModel;
            var row = TreeList.SelectedItem as FileBrowserRowViewModel;
            if (viewModel == null || row == null)
            {
                return;
            }

            if (e.Key == Key.Enter)
            {
                if (row.IsDirectory)
                {
                    viewModel.Toggle(row);
                }
                else
                {
                    viewModel.Open(row);
                }

                e.Handled = true;
                return;
            }

            if (e.Key == Key.Right && row.IsDirectory && !row.IsExpanded)
            {
                viewModel.Toggle(row);
                e.Handled = true;
            }
            else if (e.Key == Key.Left && row.IsDirectory && row.IsExpanded)
            {
                viewModel.Toggle(row);
                e.Handled = true;
            }
        }

        private static T FindAncestor<T>(DependencyObject node) where T : DependencyObject
        {
            while (node != null)
            {
                var match = node as T;
                if (match != null)
                {
                    return match;
                }

                node = node is Visual || node is System.Windows.Media.Media3D.Visual3D
                    ? VisualTreeHelper.GetParent(node)
                    : LogicalTreeHelper.GetParent(node);
            }

            return null;
        }
    }
}
