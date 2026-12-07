using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MiaoWu.App.ViewModels;

namespace MiaoWu.App.Views
{
    /// <summary>
    /// 设置浮层：遮罩点击 / Esc 关闭，Tab 焦点在浮层内循环，打开时不新开 Window。
    /// 模型表单展开时把表单滚进可视区。
    /// </summary>
    public partial class SettingsView : UserControl
    {
        private SettingsViewModel _viewModel;
        private bool _syncingPasswords;

        public SettingsView()
        {
            InitializeComponent();
            IsVisibleChanged += OnIsVisibleChanged;
            PreviewKeyDown += OnPreviewKeyDown;
            DataContextChanged += OnDataContextChanged;
        }

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (_viewModel != null)
            {
                _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            }

            _viewModel = e.NewValue as SettingsViewModel;
            if (_viewModel != null)
            {
                _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            }

            SyncPasswordBoxes();
        }

        private void OnViewModelPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            SyncPasswordBoxes();

            if (e.PropertyName != "HasProviderForm" || _viewModel == null || !_viewModel.HasProviderForm)
            {
                return;
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                ProviderFormPanel.UpdateLayout();
                ProviderFormPanel.BringIntoView();
            }));
        }

        /// <summary>
        /// API Key 是 PasswordBox，不能直接绑定；这里把 VM 的当前值同步到框里。
        /// 密钥永远不回显已保存值，所以同步只用于清空（切换预置、关闭表单）。
        /// </summary>
        private void SyncPasswordBoxes()
        {
            if (_viewModel == null || ThirdPartyKeyBox == null || CustomKeyBox == null)
            {
                return;
            }

            _syncingPasswords = true;
            try
            {
                string thirdParty = _viewModel.ThirdPartyApiKey ?? string.Empty;
                if (!string.Equals(ThirdPartyKeyBox.Password, thirdParty, StringComparison.Ordinal))
                {
                    ThirdPartyKeyBox.Password = thirdParty;
                }

                ProviderEditorViewModel draft = _viewModel.DraftProvider;
                string custom = draft == null ? string.Empty : draft.ApiKey ?? string.Empty;
                if (!string.Equals(CustomKeyBox.Password, custom, StringComparison.Ordinal))
                {
                    CustomKeyBox.Password = custom;
                }
            }
            finally
            {
                _syncingPasswords = false;
            }
        }

        private void OnThirdPartyKeyChanged(object sender, RoutedEventArgs e)
        {
            if (_syncingPasswords || _viewModel == null)
            {
                return;
            }

            _viewModel.ThirdPartyApiKey = ThirdPartyKeyBox.Password;
        }

        private void OnCustomKeyChanged(object sender, RoutedEventArgs e)
        {
            if (_syncingPasswords || _viewModel == null || _viewModel.DraftProvider == null)
            {
                return;
            }

            _viewModel.DraftProvider.ApiKey = CustomKeyBox.Password;
        }

        private void OnScrimClick(object sender, MouseButtonEventArgs e)
        {
            SettingsViewModel viewModel = DataContext as SettingsViewModel;
            if (viewModel != null)
            {
                viewModel.CloseCommand.Execute(null);
            }
        }

        /// <summary>宠物大小输入：Enter 保存，Esc 取消；两者都回到只读数字。</summary>
        private void OnPetSizeKeyDown(object sender, KeyEventArgs e)
        {
            if (_viewModel == null)
            {
                return;
            }

            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                _viewModel.CommitPetSizeEdit();
                if (PetSizeValue != null)
                {
                    PetSizeValue.Focus();
                }
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                _viewModel.CancelPetSizeEdit();
                if (PetSizeValue != null)
                {
                    PetSizeValue.Focus();
                }
            }
        }

        /// <summary>点到别处也算「输入数字后保存」；解析失败时保持原值。</summary>
        private void OnPetSizeLostFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (_viewModel != null && _viewModel.IsPetSizeEditing)
            {
                _viewModel.CommitPetSizeEdit();
            }
        }

        /// <summary>输入框刚显示出来时聚焦并全选，用户可以直接键入新数字。</summary>
        private void OnPetSizeBoxVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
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

        /// <summary>行内数值输入：Enter 保存并回车到只读数字，Esc 由 OnPreviewKeyDown 统一取消。</summary>
        private void OnInlineNumberKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter)
            {
                return;
            }

            IInlineEditor editor = ResolveInlineEditor(sender);
            if (editor == null)
            {
                return;
            }

            e.Handled = true;
            editor.CommitEdit();
            FocusInlineReadButton(sender as FrameworkElement);
        }

        /// <summary>点到别处也算「输入数字后保存」；解析失败时保持原值。</summary>
        private void OnInlineNumberLostFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            IInlineEditor editor = ResolveInlineEditor(sender);
            if (editor != null && editor.IsEditing)
            {
                editor.CommitEdit();
            }
        }

        /// <summary>输入框刚显示出来时聚焦并全选，用户可以直接键入新数字。</summary>
        private void OnInlineNumberBoxVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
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

        private static IInlineEditor ResolveInlineEditor(object sender)
        {
            var element = sender as FrameworkElement;
            return element == null ? null : element.Tag as IInlineEditor;
        }

        /// <summary>输入框收起后把焦点还给同一行的只读数字按钮。</summary>
        private static void FocusInlineReadButton(FrameworkElement box)
        {
            if (box == null)
            {
                return;
            }

            DependencyObject node = box;
            while (node != null && !(node is Grid))
            {
                node = VisualTreeHelper.GetParent(node);
            }

            var grid = node as Grid;
            if (grid == null)
            {
                return;
            }

            foreach (UIElement child in grid.Children)
            {
                var button = child as Button;
                if (button != null && button.IsVisible)
                {
                    button.Focus();
                    return;
                }
            }
        }

        /// <summary>点「关闭」或点到别处：输入框按当前文本保存，非法值由 VM 回退并提示。</summary>
        private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (e.NewValue is bool && (bool)e.NewValue)
            {
                Dispatcher.BeginInvoke(new Action(FocusFirst));
            }
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            SettingsViewModel viewModel = DataContext as SettingsViewModel;
            if (viewModel == null)
            {
                return;
            }

            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                if (viewModel.IsPetSizeEditing)
                {
                    // 大小输入框里按 Esc 只退出编辑，不关整个设置浮层。
                    viewModel.CancelPetSizeEdit();
                    if (PetSizeValue != null)
                    {
                        PetSizeValue.Focus();
                    }

                    return;
                }

                // 行内整数输入同理：Esc 只退出编辑，不关设置浮层。
                var inlineBox = Keyboard.FocusedElement as TextBox;
                IInlineEditor inlineEditor = inlineBox == null
                    ? null
                    : inlineBox.Tag as IInlineEditor;
                if (inlineEditor != null)
                {
                    inlineEditor.CancelEdit();
                    FocusInlineReadButton(inlineBox);
                    return;
                }

                viewModel.CloseCommand.Execute(null);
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

        private void FocusFirst()
        {
            FocusTrap.FocusEdge(this, false);
        }
    }
}
