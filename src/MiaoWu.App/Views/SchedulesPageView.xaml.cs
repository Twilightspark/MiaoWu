using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using MiaoWu.App.ViewModels;

namespace MiaoWu.App.Views
{
    /// <summary>
    /// 定时任务页面：占满中/右栏的原三栏内容区，左栏保持不动。
    /// 任务是卡片网格；点卡片或「新建」后编辑表单以居中弹窗出现，
    /// Esc / 点遮罩 / 关闭按钮收起弹窗，再按一次 Esc 关闭整页。
    /// </summary>
    public partial class SchedulesPageView : UserControl
    {
        private SchedulesViewModel _viewModel;
        private bool _wasEditorOpen;

        public SchedulesPageView()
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

            _viewModel = e.NewValue as SchedulesViewModel;
            if (_viewModel != null)
            {
                _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            }
        }

        private void OnViewModelPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(SchedulesViewModel.HasSelection))
            {
                return;
            }

            bool open = _viewModel != null && _viewModel.HasSelection;
            if (open)
            {
                _wasEditorOpen = true;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (CanFocus(TitleBox))
                    {
                        FocusTrap.FocusEdge(ScheduleEditorSheet, false);
                    }
                }));
                return;
            }

            if (_wasEditorOpen)
            {
                _wasEditorOpen = false;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (CanFocus(TaskList))
                    {
                        TaskList.Focus();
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
                if (SearchBox != null && IsVisible
                    && (_viewModel == null || !_viewModel.HasSelection))
                {
                    SearchBox.Focus();
                }
            }));
        }

        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            base.OnPreviewKeyDown(e);
            if (e.Handled || _viewModel == null)
            {
                return;
            }

            if (e.Key == Key.Tab && _viewModel.HasSelection && ScheduleEditorSheet != null)
            {
                if (FocusTrap.MoveFocus(ScheduleEditorSheet, (Keyboard.Modifiers & ModifierKeys.Shift) != 0))
                {
                    e.Handled = true;
                }
            }
        }

        private void OnScrimClick(object sender, MouseButtonEventArgs e)
        {
            if (_viewModel != null && _viewModel.DismissCommand.CanExecute(null))
            {
                _viewModel.DismissCommand.Execute(null);
            }

            e.Handled = true;
        }

        private void OnModelSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (e == null || e.AddedItems == null || e.AddedItems.Count == 0)
            {
                return;
            }

            ScheduleModelOption option = e.AddedItems[0] as ScheduleModelOption;
            SchedulesViewModel page = DataContext as SchedulesViewModel;
            if (option != null && page != null && page.Editor != null)
            {
                page.Editor.SelectedModelOption = option;
            }
        }

        private void OnPageMenuClick(object sender, RoutedEventArgs e)
        {
            OpenMenu(sender as Button);
        }

        private void OnTaskMenuClick(object sender, RoutedEventArgs e)
        {
            OpenMenu(sender as Button);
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
