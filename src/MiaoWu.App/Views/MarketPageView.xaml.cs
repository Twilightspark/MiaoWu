using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using MiaoWu.App.ViewModels;

namespace MiaoWu.App.Views
{
    /// <summary>
    /// 能力市场页面：占满中/右栏，左栏保持不动。默认只有技能目录，
    /// 点开技能后详情以居中弹窗展示（与设置同一套遮罩 + Sheet）；
    /// Esc / 点遮罩 / 关闭按钮收起弹窗，再按一次 Esc 关闭页面。
    /// </summary>
    public partial class MarketPageView : UserControl
    {
        private const double WheelLineHeight = 16;

        private MarketViewModel _viewModel;
        private bool _wasDetailOpen;
        private SkillRowViewModel _mouseDeleteRow;
        private DateTime _mouseDeleteAt;

        public MarketPageView()
        {
            InitializeComponent();
            IsVisibleChanged += OnIsVisibleChanged;
            DataContextChanged += OnDataContextChanged;
        }

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (_viewModel != null)
            {
                _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            }

            _viewModel = e.NewValue as MarketViewModel;
            if (_viewModel != null)
            {
                _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            }
        }

        private void OnViewModelPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(MarketViewModel.HasSelection))
            {
                return;
            }

            bool open = _viewModel != null && _viewModel.HasSelection;
            if (open)
            {
                _wasDetailOpen = true;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (CanFocus(MarketDetailSheet))
                    {
                        FocusTrap.FocusEdge(MarketDetailSheet, false);
                    }
                }));
                return;
            }

            if (_wasDetailOpen)
            {
                _wasDetailOpen = false;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (CanFocus(SkillList))
                    {
                        SkillList.Focus();
                    }
                }));
            }
        }

        /// <summary>离屏快照 / 窗口尚未挂到 PresentationSource 时不能抢焦点，Focus() 会抛异常。</summary>
        private static bool CanFocus(FrameworkElement element)
        {
            return element != null
                && element.IsVisible
                && PresentationSource.FromVisual(element) != null;
        }

        private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (!(bool)e.NewValue)
            {
                return;
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (SearchBox != null && IsVisible && _viewModel != null && !_viewModel.HasSelection)
                {
                    SearchBox.Focus();
                }
            }));
        }

        private void OnPageMenuClick(object sender, RoutedEventArgs e)
        {
            OpenMenu(sender as Button);
        }

        private void OnImportMenuClick(object sender, RoutedEventArgs e)
        {
            OpenMenu(sender as Button);
        }

        /// <summary>
        /// 卡片上的删除图标：在按下阶段截住，避免 ListBoxItem 先选中卡片、把详情弹窗盖在
        /// 确认框下面。删除本身仍由 ViewModel 走二次确认。
        /// </summary>
        private void OnDeleteSkillPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left)
            {
                return;
            }

            var row = (sender as Button)?.DataContext as SkillRowViewModel;
            if (row == null)
            {
                return;
            }

            e.Handled = true;
            _mouseDeleteRow = row;
            _mouseDeleteAt = DateTime.UtcNow;
            ExecuteDelete(row);
        }

        /// <summary>键盘 Space / Enter 走 Click；鼠标已在下按阶段处理过时不再重复。</summary>
        private void OnDeleteSkillClick(object sender, RoutedEventArgs e)
        {
            var row = (sender as Button)?.DataContext as SkillRowViewModel;
            if (row == null)
            {
                return;
            }

            if (ReferenceEquals(_mouseDeleteRow, row)
                && (DateTime.UtcNow - _mouseDeleteAt).TotalMilliseconds < 500)
            {
                _mouseDeleteRow = null;
                return;
            }

            ExecuteDelete(row);
        }

        private void ExecuteDelete(SkillRowViewModel row)
        {
            if (_viewModel == null || row == null)
            {
                return;
            }

            if (_viewModel.DeleteSkillCommand.CanExecute(row))
            {
                _viewModel.DeleteSkillCommand.Execute(row);
            }
        }

        /// <summary>
        /// 详情里几块自带 ScrollViewer 的区域（工作区开关列表 / 概述 / 包含文件）：
        /// 还有余量时滚轮归它；滚到顶 / 底后把滚动交还给详情页外层 ScrollViewer，
        /// 否则指针停在列表上时整页滚不动。
        /// </summary>
        private void OnInnerScrollPreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            var inner = sender as ScrollViewer;
            if (inner == null || e.Handled || e.Delta == 0)
            {
                return;
            }

            bool canScroll = inner.ScrollableHeight > 0.5;
            bool atTop = inner.VerticalOffset <= 0.5;
            bool atBottom = inner.VerticalOffset >= inner.ScrollableHeight - 0.5;
            if (canScroll && !(e.Delta > 0 ? atTop : atBottom))
            {
                return;
            }

            ScrollViewer outer = FindAncestorScrollViewer(inner);
            if (outer == null || outer.ScrollableHeight <= 0)
            {
                return;
            }

            int lines = SystemParameters.WheelScrollLines;
            double step = lines == -1
                ? outer.ViewportHeight
                : Math.Max(1, lines) * WheelLineHeight;

            outer.ScrollToVerticalOffset(outer.VerticalOffset - Math.Sign(e.Delta) * step);
            e.Handled = true;
        }

        private static ScrollViewer FindAncestorScrollViewer(DependencyObject element)
        {
            DependencyObject current = element;
            while (current != null)
            {
                current = VisualTreeHelper.GetParent(current);
                var viewer = current as ScrollViewer;
                if (viewer != null)
                {
                    return viewer;
                }
            }

            return null;
        }
        private void OnScrimClick(object sender, MouseButtonEventArgs e)
        {
            if (_viewModel != null && _viewModel.CollapseCommand.CanExecute(null))
            {
                _viewModel.CollapseCommand.Execute(null);
            }

            e.Handled = true;
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            MarketViewModel page = _viewModel ?? DataContext as MarketViewModel;
            if (page == null)
            {
                return;
            }

            if (e.Key == Key.Tab && page.HasSelection && MarketDetailSheet != null)
            {
                if (FocusTrap.MoveFocus(MarketDetailSheet, (Keyboard.Modifiers & ModifierKeys.Shift) != 0))
                {
                    e.Handled = true;
                }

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
                if (page.RefreshCommand.CanExecute(null))
                {
                    page.RefreshCommand.Execute(null);
                }

                e.Handled = true;
            }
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
