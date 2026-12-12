using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace MiaoWu.App.Services
{
    /// <summary>
    /// 电脑操作的虚拟光标：一层 48×48 的透明无焦点窗口，画环 + 中心点。
    /// <list type="bullet">
    /// <item>不抢焦点、不进任务栏、不吃鼠标（<c>WS_EX_TRANSPARENT</c>）；</item>
    /// <item>按动作落点的物理像素坐标用 <c>SetWindowPos</c> 定位，多屏负坐标也成立；</item>
    /// <item>截图观察期间由宿主隐藏，不会把光标截进画面。</item>
    /// </list>
    /// </summary>
    public sealed class ComputerCursorWindow : Window
    {
        private const int GwlExStyle = -20;
        private const int WsExLayered = 0x00080000;
        private const int WsExTransparent = 0x00000020;
        private const int WsExToolWindow = 0x00000080;
        private const int WsExNoActivate = 0x08000000;
        private const uint SwpNoActivate = 0x0010;
        private const uint SwpShowWindow = 0x0040;
        private const double BoxSize = 48.0;
        private const double RingSize = 24.0;

        private static readonly IntPtr HwndTopmost = new IntPtr(-1);

        private HwndSource _source;
        private bool _shown;

        public ComputerCursorWindow()
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            ResizeMode = ResizeMode.NoResize;
            Width = BoxSize;
            Height = BoxSize;
            IsHitTestVisible = false;
            Focusable = false;

            bool highContrast = SystemParameters.HighContrast;
            Color accent = highContrast
                ? SystemColors.WindowTextColor
                : Color.FromRgb(0x20, 0xC9, 0x82);
            var fill = new SolidColorBrush(Color.FromArgb(highContrast ? (byte)0 : (byte)44, accent.R, accent.G, accent.B));
            fill.Freeze();
            var stroke = new SolidColorBrush(accent);
            stroke.Freeze();

            var ring = new Ellipse
            {
                Width = RingSize,
                Height = RingSize,
                Stroke = stroke,
                StrokeThickness = 2.0,
                Fill = fill,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };

            var center = new Ellipse
            {
                Width = 4,
                Height = 4,
                Fill = stroke,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };

            var grid = new Grid { Width = BoxSize, Height = BoxSize, IsHitTestVisible = false };
            grid.Children.Add(ring);
            grid.Children.Add(center);
            Content = grid;

            SourceInitialized += OnSourceInitialized;
        }

        /// <summary>把光标放到屏幕物理坐标；越界坐标交给系统夹取。</summary>
        public void ShowAt(int screenX, int screenY)
        {
            if (_source == null)
            {
                // 还没显示过：先让 WPF 建窗口，位置在 Loaded 后设置。
                Show();
            }

            DpiScale dpi;
            try
            {
                dpi = VisualTreeHelper.GetDpi(this);
            }
            catch (Exception)
            {
                dpi = new DpiScale(1.0, 1.0);
            }

            int width = (int)Math.Round(BoxSize * Math.Max(0.5, dpi.DpiScaleX));
            int height = (int)Math.Round(BoxSize * Math.Max(0.5, dpi.DpiScaleY));
            IntPtr handle = _source == null ? IntPtr.Zero : _source.Handle;
            if (handle == IntPtr.Zero)
            {
                return;
            }

            SetWindowPos(
                handle,
                HwndTopmost,
                screenX - width / 2,
                screenY - height / 2,
                width,
                height,
                SwpNoActivate | SwpShowWindow);
            _shown = true;
        }

        /// <summary>隐藏光标；下次动作再显示。</summary>
        public void HideCursor()
        {
            if (_shown)
            {
                Hide();
                _shown = false;
            }
        }

        private void OnSourceInitialized(object sender, EventArgs e)
        {
            _source = PresentationSource.FromVisual(this) as HwndSource;
            if (_source == null)
            {
                return;
            }

            int style = GetWindowLong(_source.Handle, GwlExStyle);
            SetWindowLong(
                _source.Handle,
                GwlExStyle,
                style | WsExLayered | WsExTransparent | WsExToolWindow | WsExNoActivate);
        }

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hwnd, int index);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(
            IntPtr hwnd,
            IntPtr insertAfter,
            int x,
            int y,
            int width,
            int height,
            uint flags);
    }
}
