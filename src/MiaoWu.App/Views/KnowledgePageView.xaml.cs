using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using MiaoWu.App.ViewModels;

namespace MiaoWu.App.Views
{
    /// <summary>
    /// 个人知识页面：占满中/右栏，左栏保持不动。列表常驻，选中页面后详情从右侧滑出；
    /// 导入面板再盖在详情上（480 宽）；体检报告整块替换内容区。Esc 逐层关闭。
    /// </summary>
    public partial class KnowledgePageView : UserControl
    {
        public KnowledgePageView()
        {
            InitializeComponent();
            IsVisibleChanged += OnIsVisibleChanged;
        }

        private KnowledgeViewModel ViewModel
        {
            get { return DataContext as KnowledgeViewModel; }
        }

        private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (!(bool)e.NewValue)
            {
                return;
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (SearchBox != null && IsVisible && SearchBox.IsKeyboardFocusWithin == false)
                {
                    SearchBox.Focus();
                }
            }));
        }

        /// <summary>详情列按内容宽度的 47% 计算；列表仍是 53%。</summary>
        private void OnKnowledgeContentSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (KnowledgeDetailPane == null || e == null || e.NewSize.Width <= 0)
            {
                return;
            }

            KnowledgeDetailPane.ExpandedWidth = Math.Max(0, Math.Round(e.NewSize.Width * 0.47));
        }

        private void OnPageMenuClick(object sender, RoutedEventArgs e)
        {
            OpenMenu(sender as Button);
        }

        private void OnDetailMenuClick(object sender, RoutedEventArgs e)
        {
            OpenMenu(sender as Button);
        }

        private void OnSearchClick(object sender, RoutedEventArgs e)
        {
            FocusSearch();
        }

        private void FocusSearch()
        {
            if (SearchBox == null)
            {
                return;
            }

            SearchBox.Focus();
            SearchBox.SelectAll();
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            KnowledgeViewModel page = ViewModel;
            if (page == null)
            {
                return;
            }

            if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            {
                FocusSearch();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Escape)
            {
                page.Escape();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.F5)
            {
                page.Reload(page.Selected == null ? null : page.Selected.Id);
                e.Handled = true;
                return;
            }

            // 搜索框里回车走全文索引；列表里的回车由 ListBox 自己处理（上下键选择、回车沿用选中）。
            if (e.Key == Key.Enter
                && SearchBox != null
                && SearchBox.IsKeyboardFocusWithin
                && page.SearchCommand.CanExecute(null))
            {
                page.SearchCommand.Execute(null);
                e.Handled = true;
            }
        }

        private void OnDragOver(object sender, DragEventArgs e)
        {
            e.Effects = e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop)
                ? DragDropEffects.Copy
                : DragDropEffects.None;
            e.Handled = true;
        }

        private void OnDrop(object sender, DragEventArgs e)
        {
            KnowledgeViewModel page = ViewModel;
            if (page == null || e.Data == null)
            {
                return;
            }

            string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length == 0)
            {
                return;
            }

            page.AcceptDroppedFiles(files);
            e.Handled = true;
        }

        private static void OpenMenu(Button button)
        {
            if (button == null || button.ContextMenu == null)
            {
                return;
            }

            button.ContextMenu.PlacementTarget = button;
            button.ContextMenu.Placement = PlacementMode.Bottom;
            button.ContextMenu.IsOpen = true;
        }
    }
}
