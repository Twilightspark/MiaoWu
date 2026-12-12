using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using MiaoWu.App.ViewModels;
using MiaoWu.Core.Text;

namespace MiaoWu.App.Controls
{
    /// <summary>
    /// 编辑器顶部的编码下拉：显示当前编码，点开后列出所有可选编码并勾选当前项。
    /// DataContext 必须是 <see cref="CodeEditorViewModel"/>。
    /// </summary>
    public partial class EncodingMenuButton : UserControl
    {
        private ContextMenu _menu;

        public EncodingMenuButton()
        {
            InitializeComponent();
        }

        private void OnClick(object sender, RoutedEventArgs e)
        {
            var viewModel = DataContext as CodeEditorViewModel;
            if (viewModel == null)
            {
                return;
            }

            if (_menu != null)
            {
                _menu.IsOpen = false;
                _menu = null;
            }

            var menu = new ContextMenu
            {
                Style = TryFindResource("ContextMenu.Card") as Style,
                PlacementTarget = Root,
                Placement = PlacementMode.Bottom,
                HorizontalOffset = -4,
                VerticalOffset = 2,
                MinWidth = 180
            };

            foreach (TextEncodingOption option in viewModel.EncodingOptions)
            {
                TextEncodingOption captured = option;
                var item = new MenuItem
                {
                    Header = option.DisplayName,
                    IsCheckable = true,
                    IsChecked = viewModel.SelectedEncoding != null
                        && string.Equals(option.Id, viewModel.SelectedEncoding.Id, StringComparison.OrdinalIgnoreCase)
                };
                item.Click += async (senderItem, args) => await viewModel.SelectEncodingAsync(captured);
                menu.Items.Add(item);
            }

            menu.Closed += (senderMenu, args) =>
            {
                if (ReferenceEquals(_menu, menu))
                {
                    _menu = null;
                }
            };

            _menu = menu;
            menu.IsOpen = true;
        }
    }
}
