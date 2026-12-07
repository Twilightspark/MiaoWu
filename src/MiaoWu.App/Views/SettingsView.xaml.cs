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

        /// <summary>点「关闭」或点到别处：输入框按当前文本保存，非法值由 VM 回退并提示。</summary>
        private void OnVersionsIntervalLostFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (_viewModel != null)
            {
                _viewModel.CommitVersionsInterval();
            }
        }

        /// <summary>「自动保存间隔」：Enter 立即提交；Esc 交给 OnPreviewKeyDown 回退。</summary>
        private void OnVersionsIntervalKeyDown(object sender, KeyEventArgs e)
        {
            if (_viewModel == null || e.Key != Key.Enter)
            {
                return;
            }

            e.Handled = true;
            _viewModel.CommitVersionsInterval();
        }

        /// <summary>「快照上限」失焦即提交，与自动保存间隔同一套口径。</summary>
        private void OnVersionsMaxSnapshotsLostFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (_viewModel != null)
            {
                _viewModel.CommitVersionsMaxSnapshots();
            }
        }

        /// <summary>「快照上限」：Enter 立即提交；Esc 交给 OnPreviewKeyDown 回退。</summary>
        private void OnVersionsMaxSnapshotsKeyDown(object sender, KeyEventArgs e)
        {
            if (_viewModel == null || e.Key != Key.Enter)
            {
                return;
            }

            e.Handled = true;
            _viewModel.CommitVersionsMaxSnapshots();
        }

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

                // 版本历史的两个数字输入同理：Esc 只把文本回退成配置值，不关设置浮层。
                if (VersionsIntervalBox != null && VersionsIntervalBox.IsKeyboardFocusWithin)
                {
                    viewModel.CancelVersionsIntervalEdit();
                    return;
                }

                if (VersionsMaxSnapshotsBox != null && VersionsMaxSnapshotsBox.IsKeyboardFocusWithin)
                {
                    viewModel.CancelVersionsMaxSnapshotsEdit();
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
