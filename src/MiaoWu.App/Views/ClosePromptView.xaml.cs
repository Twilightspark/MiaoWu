using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MiaoWu.App.ViewModels;

namespace MiaoWu.App.Views
{
    /// <summary>
    /// 关闭确认浮层：遮罩点击 / Esc / 右上角图标按钮取消，Tab 在浮层内循环，
    /// 打开时焦点落在“后台运行”上。关闭后把焦点还给打开前的控件；不新开 Window。
    /// </summary>
    public partial class ClosePromptView : UserControl
    {
        private ClosePromptViewModel _viewModel;
        private IInputElement _previousFocus;

        public ClosePromptView()
        {
            InitializeComponent();
            DataContextChanged += OnDataContextChanged;
            PreviewKeyDown += OnPreviewKeyDown;
        }

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (_viewModel != null)
            {
                _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            }

            _viewModel = DataContext as ClosePromptViewModel;

            if (_viewModel != null)
            {
                _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            }
        }

        private void OnViewModelPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != "IsOpen" || _viewModel == null)
            {
                return;
            }

            if (_viewModel.IsOpen)
            {
                _previousFocus = Keyboard.FocusedElement;
                Dispatcher.BeginInvoke(
                    new Action(() => MinimizeButton.Focus()),
                    DispatcherPriority.Input);
            }
            else if (_previousFocus != null)
            {
                IInputElement previous = _previousFocus;
                _previousFocus = null;
                Dispatcher.BeginInvoke(
                    new Action(() => Keyboard.Focus(previous)),
                    DispatcherPriority.Input);
            }
        }

        private void OnScrimClick(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            Cancel();
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (_viewModel == null || !_viewModel.IsOpen)
            {
                return;
            }

            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Cancel();
                return;
            }

            if (e.Key != Key.Tab)
            {
                return;
            }

            if (FocusTrap.MoveFocus(this, (Keyboard.Modifiers & ModifierKeys.Shift) != 0))
            {
                e.Handled = true;
            }
        }

        private void Cancel()
        {
            if (_viewModel != null)
            {
                _viewModel.CancelCommand.Execute(null);
            }
        }
    }
}
