using System;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace MiaoWu.App.Pet
{
    /// <summary>
    /// 「用户还在不在」的唯一信号源：定时问 Windows「上一次系统级输入发生在什么时候」。
    ///
    /// 这里刻意不用键盘钩子、Raw Input 或全局鼠标轮询：
    /// <list type="bullet">
    /// <item><c>GetLastInputInfo</c> 只返回一个时间戳，读不到键值、扫不到输入内容；</item>
    /// <item>鼠标和键盘都算，用户只打字不动鼠标时桌宠也不会误睡；</item>
    /// <item>不装钩子意味着不会被安全软件当成键盘记录器，也不需要额外权限。</item>
    /// </list>
    /// 桌宠只拿这个事件做「醒来 / 续命」，不区分是谁按的什么。
    /// </summary>
    public sealed class PetInputMonitor : IDisposable
    {
        private readonly DispatcherTimer _timer;
        private uint _lastInputTick;
        private bool _running;
        private bool _disposed;

        public PetInputMonitor()
        {
            _timer = new DispatcherTimer(DispatcherPriority.Background);
            _timer.Interval = TimeSpan.FromMilliseconds(500);
            _timer.Tick += OnTick;
        }

        /// <summary>检测到新的系统级输入（鼠标移动、点击、按键都算）。</summary>
        public event EventHandler Activity;

        public void Start()
        {
            if (_running || _disposed)
            {
                return;
            }

            _lastInputTick = ReadLastInputTick();
            _running = true;
            _timer.Start();
        }

        public void Stop()
        {
            _running = false;
            _timer.Stop();
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                _timer.Stop();
                _timer.Tick -= OnTick;
            }
            catch (Exception)
            {
            }
        }

        private void OnTick(object sender, EventArgs e)
        {
            if (!_running)
            {
                return;
            }

            uint tick = ReadLastInputTick();
            if (tick == 0 || tick == _lastInputTick)
            {
                return;
            }

            _lastInputTick = tick;
            EventHandler handler = Activity;
            if (handler != null)
            {
                handler(this, EventArgs.Empty);
            }
        }

        /// <summary>最近一次系统级输入的 GetTickCount 时刻；读不到返回 0。</summary>
        private static uint ReadLastInputTick()
        {
            var info = new LastInputInfo();
            info.Size = (uint)Marshal.SizeOf(typeof(LastInputInfo));
            try
            {
                return GetLastInputInfo(ref info) ? info.Time : 0u;
            }
            catch (Exception)
            {
                return 0u;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LastInputInfo
        {
            public uint Size;

            public uint Time;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetLastInputInfo(ref LastInputInfo info);
    }
}
