using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace MiaoWu.App.Pet
{
    /// <summary>
    /// 桌宠所在显示器的工作区（不含任务栏），坐标换算成 WPF 的 DIP。
    ///
    /// <see cref="SystemParameters.WorkArea"/> 只给主屏，多显示器下会把副屏上的桌宠
    /// 拉回主屏、抛掷也只在主屏里弹。这里用 Win32 的 <c>MonitorFromWindow</c> /
    /// <c>MonitorFromPoint</c> 取「离桌宠最近的那块屏」的工作区；应用是系统级 DPI
    /// 感知（app.manifest 里 <c>dpiAware=true</c>），所以物理像素除以窗口 DPI 就是
    /// <see cref="Window.Left"/> / <see cref="Window.Top"/> 的同一套单位。
    /// </summary>
    internal static class PetScreen
    {
        private const uint MonitorDefaultToNearest = 2;
        private const int LogPixelsX = 88;

        /// <summary>桌宠窗口当前所在（或最近）的显示器工作区；取不到时退回主屏。</summary>
        public static Rect WorkAreaOf(Window window)
        {
            if (window != null)
            {
                IntPtr handle = new WindowInteropHelper(window).Handle;
                if (handle != IntPtr.Zero)
                {
                    return FromMonitor(MonitorFromWindow(handle, MonitorDefaultToNearest), window);
                }

                if (!double.IsNaN(window.Left) && !double.IsNaN(window.Top))
                {
                    return WorkAreaAt(window, window.Left, window.Top);
                }
            }

            return SystemParameters.WorkArea;
        }

        /// <summary>包含指定 DIP 点（窗口左上角）的显示器工作区；取不到时退回主屏。</summary>
        public static Rect WorkAreaAt(Window window, double left, double top)
        {
            if (double.IsNaN(left) || double.IsNaN(top)
                || double.IsInfinity(left) || double.IsInfinity(top))
            {
                return SystemParameters.WorkArea;
            }

            double scaleX;
            double scaleY;
            GetDpiScale(window, out scaleX, out scaleY);

            var point = new NativePoint
            {
                X = (int)Math.Round(left * scaleX),
                Y = (int)Math.Round(top * scaleY)
            };

            return FromMonitor(MonitorFromPoint(point, MonitorDefaultToNearest), window);
        }

        private static Rect FromMonitor(IntPtr monitor, Window window)
        {
            if (monitor == IntPtr.Zero)
            {
                return SystemParameters.WorkArea;
            }

            var info = new MonitorInfo
            {
                cbSize = Marshal.SizeOf(typeof(MonitorInfo))
            };

            if (!GetMonitorInfo(monitor, ref info))
            {
                return SystemParameters.WorkArea;
            }

            double scaleX;
            double scaleY;
            GetDpiScale(window, out scaleX, out scaleY);

            NativeRect work = info.rcWork;
            return new Rect(
                work.Left / scaleX,
                work.Top / scaleY,
                Math.Max(1.0, (work.Right - work.Left) / scaleX),
                Math.Max(1.0, (work.Bottom - work.Top) / scaleY));
        }

        private static void GetDpiScale(Window window, out double scaleX, out double scaleY)
        {
            scaleX = 1.0;
            scaleY = 1.0;
            if (window != null && PresentationSource.FromVisual(window) != null)
            {
                try
                {
                    DpiScale dpi = VisualTreeHelper.GetDpi(window);
                    if (dpi.DpiScaleX > 0)
                    {
                        scaleX = dpi.DpiScaleX;
                    }

                    if (dpi.DpiScaleY > 0)
                    {
                        scaleY = dpi.DpiScaleY;
                    }

                    return;
                }
                catch (InvalidOperationException)
                {
                    // 窗口还没进入可视树：下面退回系统 DPI。
                }
            }

            // 落位发生在 Show 之前（句柄已经用 EnsureHandle 建好）时，按系统 DPI 换算；
            // 应用是系统级 DPI 感知，这与 WPF 的 Left / Top 单位一致。
            int systemDpi = GetSystemDpi();
            if (systemDpi > 0)
            {
                scaleX = systemDpi / 96.0;
                scaleY = scaleX;
            }
        }

        private static int GetSystemDpi()
        {
            IntPtr screen = GetDC(IntPtr.Zero);
            if (screen == IntPtr.Zero)
            {
                return 0;
            }

            try
            {
                return GetDeviceCaps(screen, LogPixelsX);
            }
            finally
            {
                ReleaseDC(IntPtr.Zero, screen);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint
        {
            public int X;

            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left;

            public int Top;

            public int Right;

            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MonitorInfo
        {
            public int cbSize;

            public NativeRect rcMonitor;

            public NativeRect rcWork;

            public int dwFlags;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern int GetDeviceCaps(IntPtr hdc, int index);
    }
}
