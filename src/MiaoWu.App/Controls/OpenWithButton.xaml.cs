using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using MiaoWu.App.Resources;
using MiaoWu.App.Services;

namespace MiaoWu.App.Controls
{
    /// <summary>
    /// 文件 / 文件夹的打开方式分体按钮。主按钮执行默认打开，
    /// 箭头展开 DSH 式的应用菜单（当前默认项打「（默认）」，文件末尾追加「显示文件位置」）。
    /// 目标路径为空时整枚按钮收起，可直接放进各类工具栏和列表行。
    /// </summary>
    public partial class OpenWithButton : UserControl
    {
        public static readonly DependencyProperty TargetPathProperty = DependencyProperty.Register(
            nameof(TargetPath),
            typeof(string),
            typeof(OpenWithButton),
            new PropertyMetadata(string.Empty, OnTargetChanged));

        public static readonly DependencyProperty IsDirectoryProperty = DependencyProperty.Register(
            nameof(IsDirectory),
            typeof(bool),
            typeof(OpenWithButton),
            new PropertyMetadata(false, OnTargetChanged));

        private OpenWithTarget _target;
        private ContextMenu _menu;

        public OpenWithButton()
        {
            InitializeComponent();
            Loaded += OnLoaded;
        }

        /// <summary>要打开的文件或文件夹绝对路径。</summary>
        public string TargetPath
        {
            get { return (string)GetValue(TargetPathProperty); }
            set { SetValue(TargetPathProperty, value); }
        }

        /// <summary>目标是否是文件夹；文件夹菜单不提供「显示文件位置」。</summary>
        public bool IsDirectory
        {
            get { return (bool)GetValue(IsDirectoryProperty); }
            set { SetValue(IsDirectoryProperty, value); }
        }

        private static void OnTargetChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            ((OpenWithButton)d).Reload();
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            Reload();
        }

        private void Reload()
        {
            string path = TargetPath;
            if (string.IsNullOrWhiteSpace(path))
            {
                _target = null;
                Visibility = Visibility.Collapsed;
                return;
            }

            _target = OpenWithCatalog.Resolve(path, IsDirectory);
            Visibility = Visibility.Visible;

            bool revealDefault = _target.DefaultIsReveal;
            OpenWithApplication primary = _target.DefaultApplication;
            bool hasPrimary = primary != null && !revealDefault;

            AppIcon.Source = hasPrimary ? primary.Icon : null;
            AppIcon.Visibility = AppIcon.Source == null ? Visibility.Collapsed : Visibility.Visible;

            FallbackIcon.Data = (Geometry)FindResource(
                IsDirectory || revealDefault ? "Ico.FolderOpen" : "Ico.File");
            FallbackIcon.Visibility = hasPrimary && primary.Icon != null
                ? Visibility.Collapsed
                : Visibility.Visible;

            string primaryLabel = revealDefault
                ? Strings.OpenWithReveal
                : hasPrimary
                    ? string.Format(Strings.OpenWithUse, primary.Name)
                    : Strings.OpenWithReveal;
            MainButton.ToolTip = primaryLabel;
            AutomationProperties.SetName(MainButton, primaryLabel);

            bool hasMenu = _target.Applications.Count + (IsDirectory ? 0 : 1) > 1;
            Divider.Visibility = hasMenu ? Visibility.Visible : Visibility.Collapsed;
            ChevronButton.Visibility = hasMenu ? Visibility.Visible : Visibility.Collapsed;
            ChevronButton.ToolTip = Strings.OpenWithMenu;
            AutomationProperties.SetName(ChevronButton, Strings.OpenWithMenu);
        }

        private void OnMainClick(object sender, RoutedEventArgs e)
        {
            bool opened = OpenWithCatalog.OpenDefault(_target);
            if (!opened)
            {
                ShowFailure();
            }
        }

        private void OnChevronClick(object sender, RoutedEventArgs e)
        {
            if (_target == null)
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
                PlacementTarget = ChevronButton,
                Placement = PlacementMode.Bottom,
                HorizontalOffset = -8,
                VerticalOffset = 2
            };

            foreach (OpenWithApplication application in _target.Applications)
            {
                bool isDefault = !_target.DefaultIsReveal
                    && _target.DefaultApplication != null
                    && ReferenceEquals(application, _target.DefaultApplication);
                var item = new MenuItem
                {
                    Header = application.Name + (isDefault ? Strings.OpenWithDefault : string.Empty),
                    Tag = application
                };
                ImageSource icon = application.Icon;
                if (icon != null)
                {
                    var image = new Image
                    {
                        Width = 16,
                        Height = 16,
                        Source = icon
                    };
                    RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
                    item.Icon = image;
                }

                item.Click += OnApplicationClick;
                menu.Items.Add(item);
            }

            if (!IsDirectory)
            {
                menu.Items.Add(new Separator());
                var reveal = new MenuItem
                {
                    Header = Strings.OpenWithReveal
                };
                reveal.Click += OnRevealClick;
                menu.Items.Add(reveal);
            }

            menu.Closed += (s, args) =>
            {
                if (ReferenceEquals(_menu, menu))
                {
                    _menu = null;
                }
            };

            _menu = menu;
            menu.IsOpen = true;
        }

        private void OnApplicationClick(object sender, RoutedEventArgs e)
        {
            var item = sender as MenuItem;
            var application = item == null ? null : item.Tag as OpenWithApplication;
            if (!OpenWithCatalog.Open(_target, application))
            {
                ShowFailure();
            }
        }

        private void OnRevealClick(object sender, RoutedEventArgs e)
        {
            if (!OpenWithCatalog.Reveal(_target == null ? null : _target.Path, IsDirectory))
            {
                ShowFailure();
            }
        }

        private void ShowFailure()
        {
            Window owner = Window.GetWindow(this);
            if (owner != null)
            {
                MessageBox.Show(owner, Strings.OpenWithFailed, Strings.OpenWithMenu,
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else
            {
                MessageBox.Show(Strings.OpenWithFailed, Strings.OpenWithMenu,
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }
}
