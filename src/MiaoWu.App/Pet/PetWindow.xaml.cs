using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using MiaoWu.Core.Pets;

namespace MiaoWu.App.Pet
{
    /// <summary>
    /// 桌宠窗口：无边框、透明、不进任务栏、不抢焦点，只在猫身上接收点击。
    ///
    /// 三个 Win32 细节决定它像不像桌宠：
    /// <list type="bullet">
    /// <item><c>WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW</c>：点它不会把主窗口挤到后面，也不出现在 Alt+Tab；</item>
    /// <item><c>WM_NCHITTEST</c> 按当前帧的占用格返回 <c>HTTRANSPARENT</c>：没画猫的像素直接点穿到桌面，
    /// 而不是拿一个 312×232 的透明矩形挡住底下的窗口；</item>
    /// <item><c>WM_MOUSEACTIVATE</c> 回 <c>MA_NOACTIVATE</c>：按下鼠标也不激活。</item>
    /// </list>
    /// 右键菜单挂在窗口上（WPF <see cref="ContextMenu"/>，独立 Popup），按鼠标点的位置弹出，
    /// 菜单项只有「打开窗口」与「隐藏 / 显示桌宠」两项。
    /// </summary>
    public partial class PetWindow : Window
    {
        private const int GwlExStyle = -20;
        private const int WsExNoActivate = 0x08000000;
        private const int WsExToolWindow = 0x00000080;
        private const int WmNcHitTest = 0x0084;
        private const int WmMouseActivate = 0x0021;
        private const int HtClient = 1;
        private const int HtTransparent = -1;
        private const int MaNoActivate = 3;
        private const double DragThreshold = 4.0;

        private static readonly PetPhysicsOptions DefaultPhysics = PetPhysicsOptions.Default;

        private readonly PetThrowVelocityTracker _releaseVelocity = new PetThrowVelocityTracker();

        private HwndSource _source;
        private ContextMenu _menu;
        private MenuItem _hideItem;
        private bool _pressed;
        private bool _dragging;
        private int _pressCursorX;
        private int _pressCursorY;
        private double _pressLeft;
        private double _pressTop;

        public PetWindow()
        {
            InitializeComponent();
            BuildMenu();
            SourceInitialized += OnSourceInitialized;
            Closed += OnClosed;
        }

        /// <summary>点在这里算不算点到猫（参数是 0..1 的归一化坐标）。</summary>
        public Func<double, double, bool> HitTest { get; set; }

        /// <summary>桌宠当前是否露在桌面上；宿主收起 / 显示后同步过来，右键菜单据此换文案。</summary>
        public bool PetShown { get; set; } = true;

        /// <summary>右键菜单（离屏验收直接读它检查条目与文案）。</summary>
        public ContextMenu Menu
        {
            get { return _menu; }
        }

        /// <summary>短按（没拖动）视为点击。</summary>
        public event EventHandler Clicked;

        /// <summary>拖拽开始：宿主据此暂停状态机、停止睡眠计时。</summary>
        public event EventHandler DragStarted;

        /// <summary>拖拽结束：宿主保存位置，并按松手速度决定要不要抛出去。</summary>
        public event EventHandler<PetDragFinishedEventArgs> DragFinished;

        /// <summary>右键菜单「打开窗口」。</summary>
        public event EventHandler OpenWindowRequested;

        /// <summary>右键菜单「隐藏桌宠 / 显示桌宠」。</summary>
        public event EventHandler HideToggleRequested;

        /// <summary>
        /// 用窗口里的两层画刷建一个播放器。宿主与离屏验收走同一条构造路径，
        /// 免得验收脚本自己去拼 Rectangle / ImageBrush 而和真实渲染不一致。
        /// </summary>
        public PetFramePlayer CreatePlayer()
        {
            return new PetFramePlayer(FramePrimary, FrameSecondary, PrimaryBrush, SecondaryBrush);
        }

        /// <summary>按画布尺寸与倍率调整窗口大小；位置由 <see cref="PlaceAt"/> 负责。</summary>
        public void ApplyScale(double canvasWidth, double canvasHeight, double scale)
        {
            Width = Math.Max(1.0, canvasWidth * scale);
            Height = Math.Max(1.0, canvasHeight * scale);
        }

        /// <summary>把窗口左上角放到指定 DIP 位置。</summary>
        public void PlaceAt(double left, double top)
        {
            if (double.IsNaN(left) || double.IsNaN(top))
            {
                return;
            }

            Left = left;
            Top = top;
        }

        /// <summary>点一下的弹跳：只有 Y 位移，窗口本身不动，避免拖出一串窗口位置变化。</summary>
        public void PlayHop()
        {
            var animation = new DoubleAnimationUsingKeyFrames();
            animation.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            animation.KeyFrames.Add(new EasingDoubleKeyFrame(
                -16.0,
                KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(120)),
                new QuadraticEase { EasingMode = EasingMode.EaseOut }));
            animation.KeyFrames.Add(new EasingDoubleKeyFrame(
                0.0,
                KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(320)),
                new QuadraticEase { EasingMode = EasingMode.EaseIn }));

            Hop.BeginAnimation(TranslateTransform.YProperty, animation);
        }

        /// <summary>
        /// 撞击压扁：以脚底为原点把身体压短、横向撑开一点再弹回。
        /// 强度按撞击速度归一（1200 DIP/s 以上就到最大），撞得越重压得越扁；
        /// <paramref name="sideways"/> 为真时压横轴（撞左右边缘），否则压纵轴（落地 / 撞天花板）。
        /// 只动画面，不动窗口位置——窗口位置由物理负责。
        /// </summary>
        public void PlaySquash(double impactSpeed, bool sideways = false)
        {
            double speed = double.IsNaN(impactSpeed) || impactSpeed <= 0 ? 480.0 : impactSpeed;
            double strength = Math.Min(1.0, Math.Max(0.25, speed / 1200.0));
            double pinch = 0.18 * strength;
            double stretch = 0.10 * strength;

            double scaleX = sideways ? 1.0 - pinch : 1.0 + stretch;
            double scaleY = sideways ? 1.0 + stretch : 1.0 - pinch;

            Squash.BeginAnimation(ScaleTransform.ScaleYProperty, SquashAnimation(scaleY, strength));
            Squash.BeginAnimation(ScaleTransform.ScaleXProperty, SquashAnimation(scaleX, strength));
        }

        /// <summary>压到目标值再弹回 1；强度小时回弹幅度也小，不至于看着像弹簧。</summary>
        private static DoubleAnimationUsingKeyFrames SquashAnimation(double target, double strength)
        {
            var animation = new DoubleAnimationUsingKeyFrames();
            animation.KeyFrames.Add(new EasingDoubleKeyFrame(
                1.0,
                KeyTime.FromTimeSpan(TimeSpan.Zero)));
            animation.KeyFrames.Add(new EasingDoubleKeyFrame(
                target,
                KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(70)),
                new QuadraticEase { EasingMode = EasingMode.EaseOut }));
            animation.KeyFrames.Add(new EasingDoubleKeyFrame(
                1.0,
                KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(360)),
                new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.2 + 0.2 * strength }));

            return animation;
        }

        /// <summary>按当前可见性刷新菜单文案；宿主隐藏 / 显示之后调用。</summary>
        public void RefreshMenu()
        {
            if (_hideItem != null)
            {
                _hideItem.Header = PetShown ? "隐藏桌宠" : "显示桌宠";
            }
        }

        /// <summary>收起已经打开的右键菜单（宿主隐藏窗口前先关，避免 Popup 留在桌面上）。</summary>
        public void CloseMenu()
        {
            if (_menu != null)
            {
                _menu.IsOpen = false;
            }
        }

        private void BuildMenu()
        {
            var menu = new ContextMenu();
            Style menuStyle = TryFindResource("ContextMenu.Card") as Style;
            if (menuStyle != null)
            {
                menu.Style = menuStyle;
            }

            menu.PlacementTarget = this;
            menu.Placement = PlacementMode.MousePoint;

            var openItem = new MenuItem();
            Style itemStyle = TryFindResource("MenuItem.Card") as Style;
            if (itemStyle != null)
            {
                openItem.Style = itemStyle;
            }

            openItem.Header = "打开窗口";
            openItem.Icon = CreateMenuIcon("Ico.WindowRestore");
            openItem.Click += OnOpenWindowClick;

            _hideItem = new MenuItem();
            if (itemStyle != null)
            {
                _hideItem.Style = itemStyle;
            }

            _hideItem.Icon = CreateMenuIcon("Ico.WindowMinimize");
            _hideItem.Click += OnHideToggleClick;

            menu.Items.Add(openItem);
            menu.Items.Add(_hideItem);
            _menu = menu;
            RefreshMenu();
        }

        /// <summary>菜单图标：沿用 <c>Icon.Menu</c> 的 14×14 与 <c>Brush.Text3</c>，找不到资源就留白。</summary>
        private Path CreateMenuIcon(string key)
        {
            var path = new Path();
            Style iconStyle = TryFindResource("Icon.Menu") as Style;
            if (iconStyle != null)
            {
                path.Style = iconStyle;
            }

            var geometry = TryFindResource(key) as Geometry;
            if (geometry != null)
            {
                path.Data = geometry;
            }

            return path;
        }

        private void OnOpenWindowClick(object sender, RoutedEventArgs e)
        {
            CloseMenu();
            EventHandler handler = OpenWindowRequested;
            if (handler != null)
            {
                handler(this, EventArgs.Empty);
            }
        }

        private void OnHideToggleClick(object sender, RoutedEventArgs e)
        {
            CloseMenu();
            EventHandler handler = HideToggleRequested;
            if (handler != null)
            {
                handler(this, EventArgs.Empty);
            }
        }

        private void ShowMenu()
        {
            if (_menu == null)
            {
                return;
            }

            RefreshMenu();
            _menu.PlacementTarget = this;
            _menu.Placement = PlacementMode.MousePoint;
            _menu.IsOpen = true;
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
            if (message == WmNcHitTest)
            {
                // 坐标是屏幕像素；转成窗口内的 DIP 再去问占用格。
                int packed = lParam.ToInt32();
                int screenX = unchecked((short)(packed & 0xFFFF));
                int screenY = unchecked((short)((packed >> 16) & 0xFFFF));

                handled = true;
                return new IntPtr(IsOpaqueAt(screenX, screenY) ? HtClient : HtTransparent);
            }

            if (message == WmMouseActivate)
            {
                handled = true;
                return new IntPtr(MaNoActivate);
            }

            return IntPtr.Zero;
        }

        private bool IsOpaqueAt(int screenX, int screenY)
        {
            Func<double, double, bool> hitTest = HitTest;
            if (hitTest == null)
            {
                return true;
            }

            if (ActualWidth < 1 || ActualHeight < 1)
            {
                return false;
            }

            Point local;
            try
            {
                local = PointFromScreen(new Point(screenX, screenY));
            }
            catch (InvalidOperationException)
            {
                return false;
            }

            double normalizedX = local.X / ActualWidth;
            double normalizedY = local.Y / ActualHeight;
            if (normalizedX < 0 || normalizedX > 1 || normalizedY < 0 || normalizedY > 1)
            {
                return false;
            }

            return hitTest(normalizedX, normalizedY);
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            if (e.ButtonState != MouseButtonState.Pressed || _pressed)
            {
                return;
            }

            NativePoint cursor;
            if (!GetCursorPos(out cursor))
            {
                return;
            }

            _pressed = true;
            _dragging = false;
            _pressCursorX = cursor.X;
            _pressCursorY = cursor.Y;
            _pressLeft = Left;
            _pressTop = Top;

            // 松手速度只看这一次拖拽：从按下的位置开始采样。
            _releaseVelocity.Reset();
            _releaseVelocity.Add(Left, Top, DateTime.UtcNow);

            if (CaptureMouse())
            {
                e.Handled = true;
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_pressed)
            {
                return;
            }

            NativePoint cursor;
            if (!GetCursorPos(out cursor))
            {
                return;
            }

            double dx = cursor.X - _pressCursorX;
            double dy = cursor.Y - _pressCursorY;
            if (!_dragging)
            {
                if (Math.Abs(dx) < DragThreshold && Math.Abs(dy) < DragThreshold)
                {
                    return;
                }

                _dragging = true;
                EventHandler started = DragStarted;
                if (started != null)
                {
                    started(this, EventArgs.Empty);
                }
            }

            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
            double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

            Left = _pressLeft + dx / scaleX;
            Top = _pressTop + dy / scaleY;
            _releaseVelocity.Add(Left, Top, DateTime.UtcNow);
            e.Handled = true;
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            EndPointerInteraction();
        }

        protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseRightButtonUp(e);
            if (e == null || e.ChangedButton != MouseButton.Right)
            {
                return;
            }

            // 右键按在猫身上：按鼠标位置弹菜单。窗口不激活，但 Popup 自己会拿鼠标捕获。
            e.Handled = true;
            ShowMenu();
        }

        protected override void OnLostMouseCapture(MouseEventArgs e)
        {
            base.OnLostMouseCapture(e);

            // 右键菜单会抢走鼠标捕获，这时候不能把「正在拖」当成松手抛出去。
            if (_menu != null && _menu.IsOpen)
            {
                CancelPointerInteraction();
                return;
            }

            EndPointerInteraction();
        }

        private void EndPointerInteraction()
        {
            if (!_pressed)
            {
                return;
            }

            _pressed = false;
            if (_dragging)
            {
                _dragging = false;
                double velocityX;
                double velocityY;
                if (!_releaseVelocity.TryGetVelocity(
                    DateTime.UtcNow,
                    DefaultPhysics.MaxThrowSpeed,
                    out velocityX,
                    out velocityY))
                {
                    velocityX = 0;
                    velocityY = 0;
                }

                EventHandler<PetDragFinishedEventArgs> finished = DragFinished;
                if (finished != null)
                {
                    finished(this, new PetDragFinishedEventArgs(velocityX, velocityY));
                }
            }
            else
            {
                EventHandler clicked = Clicked;
                if (clicked != null)
                {
                    clicked(this, EventArgs.Empty);
                }
            }

            _releaseVelocity.Reset();

            if (IsMouseCaptured)
            {
                ReleaseMouseCapture();
            }
        }

        /// <summary>
        /// 被菜单打断：不再点击、也不按松手速度抛出去，但如果已经在拖拽，仍要告诉宿主「松手了」，
        /// 否则状态机会一直停在拖拽态。
        /// </summary>
        private void CancelPointerInteraction()
        {
            bool wasDragging = _pressed && _dragging;
            _pressed = false;
            _dragging = false;
            _releaseVelocity.Reset();

            if (IsMouseCaptured)
            {
                ReleaseMouseCapture();
            }

            if (wasDragging)
            {
                EventHandler<PetDragFinishedEventArgs> finished = DragFinished;
                if (finished != null)
                {
                    finished(this, new PetDragFinishedEventArgs(0, 0));
                }
            }
        }

        private void OnClosed(object sender, EventArgs e)
        {
            if (_menu != null)
            {
                _menu.IsOpen = false;
                _menu = null;
            }

            if (_source != null)
            {
                _source.RemoveHook(WndProc);
                _source = null;
            }
        }

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hwnd, int index);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetCursorPos(out NativePoint point);

        /// <summary>Win32 POINT；两个 int 必须连续放在一个结构里，不能拆成两个 out 参数。</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint
        {
            public int X;

            public int Y;
        }
    }

    /// <summary>
    /// 拖拽结束事件参数。速度是 DIP/s（已按 DPI 折算，和窗口 Left/Top 同一套单位），
    /// 宿主拿它和 <see cref="PetPhysicsOptions.ThrowThreshold"/> 比：超过就当抛出，否则原地放下。
    /// </summary>
    public sealed class PetDragFinishedEventArgs : EventArgs
    {
        public PetDragFinishedEventArgs(double velocityX, double velocityY)
        {
            VelocityX = velocityX;
            VelocityY = velocityY;
        }

        public double VelocityX { get; }

        public double VelocityY { get; }
    }
}
