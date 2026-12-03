using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MiaoWu.Infrastructure.Pets;

namespace MiaoWu.App.Pet
{
    /// <summary>
    /// 逗猫模式的「逗猫棒光标」：一层铺满虚拟桌面的透明窗口。
    ///
    /// 为什么不是换系统光标：系统光标不能只在本应用内全局替换（<c>SetSystemCursor</c> 是
    /// 全系统且崩溃后不恢复），而 WPF 的 <see cref="Cursor"/> 只在自己窗口上生效。这里把
    /// 整块桌面盖上一层可命中的透明窗口，隐藏系统光标、在指针位置画逗猫棒：
    /// <list type="bullet">
    /// <item>视觉上光标就是逗猫棒，而且能按移动速度倾斜，像真的在晃；</item>
    /// <item>右键 / 左键双击落在这层窗口上，直接退出，不依赖全局钩子；</item>
    /// <item>进程退出时窗口一起消失，光标自动恢复，不留系统级副作用。</item>
    /// </list>
    /// 代价是模式期间桌面点击被这层窗口接管（这是有意的「进入玩法」状态），
    /// 所以提示条必须写清退出手势。
    /// </summary>
    public partial class PetWandWindow : Window
    {
        /// <summary>逗猫棒图片的画布边长（DIP）；素材按这个盒子烘焙。</summary>
        public const double ArtSize = 160.0;

        /// <summary>
        /// 握点在画布里的位置：指针落在手柄中段而不是末端，整根棒子围着手走，
        /// 视觉重心不会甩出指针一百多像素，也不会像“棒子没跟上鼠标”。
        /// </summary>
        public const double HotspotX = 40.0;

        public const double HotspotY = 116.0;

        private const string ArtFileName = "teaser.png";
        private const int GwlExStyle = -20;
        private const int WsExNoActivate = 0x08000000;
        private const int WsExToolWindow = 0x00000080;
        private const int WmMouseActivate = 0x0021;
        private const int MaNoActivate = 3;
        private const uint SwpNoSize = 0x0001;
        private const uint SwpNoMove = 0x0002;
        private const uint SwpNoActivate = 0x0010;
        private const double TiltPerPixel = 1.2;
        private const double MaxTilt = 16.0;

        private readonly string _artDirectory;
        private readonly DispatcherTimer _idleTimer;
        private readonly DispatcherTimer _followTimer;
        private readonly Stopwatch _clock = new Stopwatch();
        private readonly Stopwatch _shownFor = new Stopwatch();

        private HwndSource _source;
        private Point _lastPoint;
        private double _lastMoveSeconds;
        private bool _hasPoint;
        private bool _hintFading;
        private bool _exitRequested;
        private bool _closing;
        private int _captureAttempts;

        /// <summary>
        /// <paramref name="artDirectory"/> 默认取 exe 旁边的 <c>pet</c> 目录；
        /// 离屏验收可以直接指向 <c>assets/pet/build</c>。
        /// </summary>
        public PetWandWindow(string artDirectory = null)
        {
            InitializeComponent();
            _artDirectory = string.IsNullOrWhiteSpace(artDirectory)
                ? PetAssetLoader.DefaultDirectory
                : artDirectory;

            Left = SystemParameters.VirtualScreenLeft;
            Top = SystemParameters.VirtualScreenTop;
            Width = Math.Max(1.0, SystemParameters.VirtualScreenWidth);
            Height = Math.Max(1.0, SystemParameters.VirtualScreenHeight);

            // 鼠标停下后让杆身慢慢回正；40ms 足够顺，也不占渲染线程。
            _idleTimer = new DispatcherTimer(DispatcherPriority.Background);
            _idleTimer.Interval = TimeSpan.FromMilliseconds(40);
            _idleTimer.Tick += OnIdleTick;

            // 跟手不靠 MouseMove：指针一进猫身 / 任务栏 / 别的窗口，WPF 的移动事件就可能断。
            // 15ms 直接读一次系统光标位置，无论谁在接收鼠标消息，棒子都跟着真实指针走。
            _followTimer = new DispatcherTimer(DispatcherPriority.Render);
            _followTimer.Interval = TimeSpan.FromMilliseconds(15);
            _followTimer.Tick += OnFollowTick;

            Loaded += OnLoaded;
            Closed += OnClosed;
            SourceInitialized += OnSourceInitialized;
        }

        /// <summary>逗猫棒移动：屏幕 DIP 坐标 + 速度（DIP/s）。</summary>
        public event EventHandler<PetWandMovedEventArgs> WandMoved;

        /// <summary>右键或左键双击：退出逗猫模式。</summary>
        public event EventHandler ExitRequested;

        /// <summary>当前指针位置的屏幕 DIP 坐标；还没初始化时是窗口中心。</summary>
        public Point WandPosition { get; private set; }

        /// <summary>供离屏验收检查：提示条的文案。</summary>
        public string Hint
        {
            get { return HintText == null ? string.Empty : HintText.Text; }
        }

        /// <summary>供离屏验收检查：真素材是否加载成功（否则走兜底矢量图）。</summary>
        public bool HasArt
        {
            get { return WandImage != null && WandImage.Source != null; }
        }

        /// <summary>逗猫棒层是否拿到了鼠标捕获；拿到后指针移到猫、任务栏或别的窗口上也会继续跟随。</summary>
        public bool IsWandCaptured
        {
            get { return Root != null && Root.IsMouseCaptured; }
        }

        private void OnSourceInitialized(object sender, EventArgs e)
        {
            _source = PresentationSource.FromVisual(this) as HwndSource;
            if (_source == null)
            {
                return;
            }

            IntPtr handle = _source.Handle;
            int style = GetWindowLong(handle, GwlExStyle);
            SetWindowLong(handle, GwlExStyle, style | WsExNoActivate | WsExToolWindow);
            _source.AddHook(WndProc);
        }

        private IntPtr WndProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (message == WmMouseActivate)
            {
                handled = true;
                return new IntPtr(MaNoActivate);
            }

            return IntPtr.Zero;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            // 盖到最后：桌宠窗口也是 Topmost，后进 Topmost 组的这层才在它上面。
            IntPtr handle = new WindowInteropHelper(this).Handle;
            if (handle != IntPtr.Zero)
            {
                SetWindowPos(handle, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
            }

            LoadArt();

            Point point = Mouse.GetPosition(this);
            if (double.IsNaN(point.X) || double.IsNaN(point.Y))
            {
                point = new Point(ActualWidth / 2.0, ActualHeight / 2.0);
            }

            PlaceWand(point);
            CaptureWand();

            _clock.Restart();
            _shownFor.Restart();
            _followTimer.Start();
            _idleTimer.Start();
            ShowHint();
        }

        /// <summary>
        /// 抓住鼠标：整块桌面都是这层窗口，但任务栏、桌宠窗口本身都可能盖在它上面；
        /// 不抓鼠标的话，右键 / 双击可能落到别的窗口。移动本身由 15ms 的光标轮询保证。
        /// 捕获之后所有移动与右键 / 双击都先经过这里。
        /// </summary>
        private void CaptureWand()
        {
            if (_closing || _exitRequested || Root == null || !IsVisible)
            {
                return;
            }

            if (Root.CaptureMouse())
            {
                _captureAttempts = 0;
                return;
            }

            // 后台线程 / 别的程序正抓着鼠标时抢不到捕获：不要因此把模式踢掉。
            // 我们还有「桌宠窗口穿透 + 以猫为 Owner」两层保险，至少猫身上不会跟丢。
            if (++_captureAttempts >= 3)
            {
                return;
            }

            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(CaptureWand));
        }

        protected override void OnLostMouseCapture(MouseEventArgs e)
        {
            base.OnLostMouseCapture(e);
            if (_closing || _exitRequested || !IsVisible)
            {
                return;
            }

            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(CaptureWand));
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            _closing = true;
            if (Root != null && Root.IsMouseCaptured)
            {
                Root.ReleaseMouseCapture();
            }

            base.OnClosing(e);
        }

        private void LoadArt()
        {
            try
            {
                string path = Path.Combine(_artDirectory, ArtFileName);
                if (!File.Exists(path))
                {
                    FallbackWand.Visibility = Visibility.Visible;
                    return;
                }

                var image = new BitmapImage();
                image.BeginInit();
                image.UriSource = new Uri(path, UriKind.Absolute);
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                image.EndInit();
                image.Freeze();

                WandImage.Source = image;
                FallbackWand.Visibility = Visibility.Collapsed;
            }
            catch (Exception)
            {
                FallbackWand.Visibility = Visibility.Visible;
            }
        }

        /// <summary>
        /// 15ms 跟随一次系统光标。不用 <c>MouseMove</c>：指针进入桌宠 / 任务栏 / 别的窗口时
        /// 事件会断，棒子会停在原地；直接读光标位置则无论谁接收鼠标消息都能跟住。
        /// </summary>
        private void OnFollowTick(object sender, EventArgs e)
        {
            NativePoint cursor;
            if (!GetCursorPos(out cursor))
            {
                return;
            }

            Point point;
            try
            {
                point = PointFromScreen(new Point(cursor.X, cursor.Y));
            }
            catch (InvalidOperationException)
            {
                return;
            }

            double now = _clock.Elapsed.TotalSeconds;
            if (!_hasPoint)
            {
                _hasPoint = true;
                _lastPoint = point;
                _lastMoveSeconds = now;
                PlaceWand(point);
                return;
            }

            double dx = point.X - _lastPoint.X;
            double dy = point.Y - _lastPoint.Y;
            if (Math.Abs(dx) + Math.Abs(dy) <= 0.4)
            {
                return;
            }

            double dt = Math.Max(0.008, now - _lastMoveSeconds);
            _lastMoveSeconds = now;
            _lastPoint = point;
            PlaceWand(point);

            double speed = Math.Sqrt(dx * dx + dy * dy) / dt;
            WandTilt.Angle = Math.Max(-MaxTilt, Math.Min(MaxTilt, -dx * TiltPerPixel));

            EventHandler<PetWandMovedEventArgs> handler = WandMoved;
            if (handler != null)
            {
                // Left / Top 是 DIP，窗口内坐标也是 DIP，两者相加就是屏幕 DIP。
                handler(this, new PetWandMovedEventArgs(Left + point.X, Top + point.Y, speed));
            }
        }

        /// <summary>把逗猫棒画在指针位置：手柄中段的握点对准指针。</summary>
        private void PlaceWand(Point point)
        {
            Canvas.SetLeft(WandLayer, point.X - HotspotX);
            Canvas.SetTop(WandLayer, point.Y - HotspotY);
            WandPosition = new Point(Left + point.X, Top + point.Y);
            PlaceHint(point);
        }

        private void PlaceHint(Point point)
        {
            if (HintCard == null)
            {
                return;
            }

            const double offsetX = 18.0;
            const double offsetY = 50.0;
            double x = point.X + offsetX;
            double y = point.Y + offsetY;
            double maxX = Math.Max(0, ActualWidth - HintCard.ActualWidth - 8);
            double maxY = Math.Max(0, ActualHeight - HintCard.ActualHeight - 8);
            Canvas.SetLeft(HintCard, Math.Min(x, maxX));
            Canvas.SetTop(HintCard, Math.Min(y, maxY));
        }

        private void ShowHint()
        {
            // 等布局量出提示条宽度，位置才不会先偏一下再跳回来。
            HintCard.Opacity = 1;
            Dispatcher.BeginInvoke(
                DispatcherPriority.Loaded,
                new Action(() =>
                {
                    PlaceHint(new Point(WandPosition.X - Left, WandPosition.Y - Top));
                    var fade = new DoubleAnimation
                    {
                        From = 1.0,
                        To = 0.0,
                        BeginTime = TimeSpan.FromSeconds(4.0),
                        Duration = new Duration(TimeSpan.FromMilliseconds(420)),
                        EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
                    };

                    HintCard.BeginAnimation(UIElement.OpacityProperty, fade);
                }));
        }

        private void OnIdleTick(object sender, EventArgs e)
        {
            double now = _clock.Elapsed.TotalSeconds;
            if (_hasPoint && now - _lastMoveSeconds > 0.12)
            {
                double angle = WandTilt.Angle * 0.72;
                WandTilt.Angle = Math.Abs(angle) < 0.4 ? 0 : angle;
            }

            if (!_hintFading && _shownFor.Elapsed > TimeSpan.FromSeconds(4.4))
            {
                _hintFading = true;
                HintCard.BeginAnimation(UIElement.OpacityProperty, null);
                HintCard.Opacity = 0;
            }
        }

        protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseRightButtonUp(e);
            if (e == null || e.ChangedButton != MouseButton.Right)
            {
                return;
            }

            e.Handled = true;
            RequestExit();
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            if (e != null && e.ClickCount >= 2)
            {
                e.Handled = true;
                RequestExit();
            }
        }

        private void RequestExit()
        {
            if (_exitRequested)
            {
                return;
            }

            _exitRequested = true;

            EventHandler handler = ExitRequested;
            if (handler != null)
            {
                handler(this, EventArgs.Empty);
                return;
            }

            Close();
        }

        private void OnClosed(object sender, EventArgs e)
        {
            _followTimer.Stop();
            _followTimer.Tick -= OnFollowTick;
            _idleTimer.Stop();
            _idleTimer.Tick -= OnIdleTick;
            _clock.Stop();
            _shownFor.Stop();

            if (WandImage != null)
            {
                WandImage.Source = null;
            }

            if (_source != null)
            {
                _source.RemoveHook(WndProc);
                _source = null;
            }
        }

        private static readonly IntPtr HwndTopmost = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint
        {
            public int X;

            public int Y;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetCursorPos(out NativePoint point);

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

    /// <summary>逗猫棒移动事件：坐标是屏幕 DIP，速度是 DIP/s。</summary>
    public sealed class PetWandMovedEventArgs : EventArgs
    {
        public PetWandMovedEventArgs(double screenX, double screenY, double speed)
        {
            ScreenX = screenX;
            ScreenY = screenY;
            Speed = speed;
        }

        public double ScreenX { get; }

        public double ScreenY { get; }

        public double Speed { get; }
    }
}
