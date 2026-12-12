using System;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MiaoWu.App.ViewModels;

namespace MiaoWu.App.Views
{
    /// <summary>
    /// 终端面板：提示符直接嵌在输出流末尾，Enter 运行、↑/↓ 翻历史、
    /// Ctrl+C 停止、Ctrl+L 清空；输出追加后只在视口贴底时跟随滚到末尾。
    /// </summary>
    public partial class TerminalPanelView : UserControl
    {
        private TerminalDocumentViewModel _viewModel;
        private INotifyCollectionChanged _lines;

        public TerminalPanelView()
        {
            InitializeComponent();
            Loaded += OnLoaded;
            DataContextChanged += OnDataContextChanged;
            IsVisibleChanged += OnIsVisibleChanged;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            FocusPrompt();
            ScrollToEnd();
        }

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (_lines != null)
            {
                _lines.CollectionChanged -= OnLinesChanged;
                _lines = null;
            }

            _viewModel = DataContext as TerminalDocumentViewModel;
            if (_viewModel != null)
            {
                _lines = _viewModel.Lines;
                _lines.CollectionChanged += OnLinesChanged;
            }

            ScrollToEnd();
        }

        private void OnLinesChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            if (OutputScroll == null)
            {
                return;
            }

            bool nearBottom = OutputScroll.VerticalOffset >= OutputScroll.ScrollableHeight - 24;
            if (nearBottom)
            {
                ScrollToEnd();
            }
        }

        private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (IsVisible)
            {
                FocusPrompt();
            }
        }

        private void OnSurfaceClick(object sender, MouseButtonEventArgs e)
        {
            DependencyObject source = e.OriginalSource as DependencyObject;
            if (source != null
                && (FindAncestor<TextBox>(source) != null || FindAncestor<Button>(source) != null))
            {
                return;
            }

            FocusPrompt();
        }

        private void OnCommandKeyDown(object sender, KeyEventArgs e)
        {
            if (_viewModel == null)
            {
                return;
            }

            if (e.Key == Key.L && Keyboard.Modifiers == ModifierKeys.Control)
            {
                _viewModel.ClearCommand.Execute(null);
                e.Handled = true;
                return;
            }

            if (e.Key == Key.C
                && Keyboard.Modifiers == ModifierKeys.Control
                && _viewModel.IsRunning
                && CommandBox.SelectionLength == 0)
            {
                _viewModel.StopCommand.Execute(null);
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Up)
            {
                _viewModel.PreviousCommand();
                CommandBox.CaretIndex = CommandBox.Text.Length;
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Down)
            {
                _viewModel.NextCommand();
                CommandBox.CaretIndex = CommandBox.Text.Length;
                e.Handled = true;
                return;
            }

            if (e.Key != Key.Enter)
            {
                return;
            }

            if (_viewModel.RunCommand.CanExecute(null))
            {
                _viewModel.RunCommand.Execute(null);
                ScrollToEnd();
            }

            e.Handled = true;
        }

        private void FocusPrompt()
        {
            if (CommandBox == null)
            {
                return;
            }

            Dispatcher.BeginInvoke(
                new Action(() =>
                {
                    if (CommandBox.IsEnabled)
                    {
                        Keyboard.Focus(CommandBox);
                    }
                }),
                DispatcherPriority.Input);
        }

        private void ScrollToEnd()
        {
            if (OutputScroll == null)
            {
                return;
            }

            Dispatcher.BeginInvoke(
                new Action(() => OutputScroll.ScrollToEnd()),
                DispatcherPriority.Background);
        }

        private static T FindAncestor<T>(DependencyObject node) where T : DependencyObject
        {
            while (node != null)
            {
                T match = node as T;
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
