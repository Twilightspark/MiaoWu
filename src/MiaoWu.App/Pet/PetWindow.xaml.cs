using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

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

        private HwndSource _source;
        private bool _pressed;
        private bool _dragging;
        private int _pressCursorX;
        private int _pressCursorY;
        private double _pressLeft;
        private double _pressTop;

        public PetWindow()
        {
            InitializeComponent();
            SourceInitialized += OnSourceInitialized;
            Closed += OnClosed;
        }

        /// <summary>点在这里算不算点到猫（参数是 0..1 的归一化坐标）。</summary>
        public Func<double, double, bool> HitTest { get; set; }

        /// <summary>短按（没拖动）视为点击。</summary>
        public event EventHandler Clicked;

        /// <summary>拖拽开始：宿主据此暂停状态机、停止睡眠计时。</summary>
        public event EventHandler DragStarted;

        /// <summary>拖拽结束：宿主保存位置并恢复状态机。</summary>
        public event EventHandler DragFinished;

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
            e.Handled = true;
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            EndPointerInteraction();
        }

        protected override void OnLostMouseCapture(MouseEventArgs e)
        {
            base.OnLostMouseCapture(e);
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
                EventHandler finished = DragFinished;
                if (finished != null)
                {
                    finished(this, EventArgs.Empty);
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

            if (IsMouseCaptured)
            {
                ReleaseMouseCapture();
            }
        }

        private void OnClosed(object sender, EventArgs e)
        {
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
}
