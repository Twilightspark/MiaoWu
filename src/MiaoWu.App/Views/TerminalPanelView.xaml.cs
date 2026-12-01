using System;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using MiaoWu.App.ViewModels;

namespace MiaoWu.App.Views
{
    /// <summary>终端面板：Enter 运行、输出追加后自动滚到末尾、选中页签时把焦点放回输入框。</summary>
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
            ScrollToEnd();
        }

        private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (IsVisible)
            {
                Dispatcher.BeginInvoke(
                    new Action(() =>
                    {
                        if (CommandBox != null && CommandBox.IsEnabled)
                        {
                            Keyboard.Focus(CommandBox);
                        }
                    }),
                    DispatcherPriority.Input);
            }
        }

        private void OnCommandKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter || _viewModel == null)
            {
                return;
            }

            if (e.KeyboardDevice.Modifiers == ModifierKeys.Shift)
            {
                return;
            }

            if (_viewModel.RunCommand.CanExecute(null))
            {
                _viewModel.RunCommand.Execute(null);
            }

            e.Handled = true;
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
    }
}
