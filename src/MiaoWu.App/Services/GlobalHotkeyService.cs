using System;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using MiaoWu.Core.ComputerUse;

namespace MiaoWu.App.Services
{
    /// <summary>
    /// 全局停止快捷键（默认 <c>Ctrl+Alt+Shift+Q</c>）。用 <c>RegisterHotKey</c> 挂在
    /// 一个 0×0 的 message-only 窗口上：不抢焦点、不进任务栏，Win7 也支持。
    /// 注册失败（组合被别的程序占用）会恢复上一个可用组合，并把原因交给设置页。
    /// </summary>
    public sealed class GlobalHotkeyService : IDisposable
    {
        private const int WmHotkey = 0x0312;
        private const int HotkeyId = 0x4D57;

        private readonly object _gate = new object();
        private HwndSource _source;
        private string _registered;
        private bool _disposed;

        /// <summary>快捷键触发；在 UI 线程上调用。</summary>
        public event EventHandler Pressed;

        /// <summary>当前生效的快捷键文本；没有注册时为空。</summary>
        public string Registered
        {
            get
            {
                lock (_gate)
                {
                    return _registered ?? string.Empty;
                }
            }
        }

        /// <summary>
        /// 注册 / 替换快捷键。返回 false 时 <paramref name="error"/> 给出原因，
        /// 旧的可用注册保持不变。
        /// </summary>
        public bool TryRegister(string text, out string error)
        {
            error = null;
            if (_disposed)
            {
                error = "快捷键服务已释放。";
                return false;
            }

            ComputerUseHotkeyGesture gesture;
            if (!ComputerUseHotkey.TryParse(text, out gesture, out error))
            {
                return false;
            }

            lock (_gate)
            {
                if (string.Equals(_registered, gesture.Display, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                string previous = _registered;
                UnregisterLocked();

                if (!EnsureSourceLocked())
                {
                    error = "无法创建快捷键消息窗口。";
                    RestoreLocked(previous);
                    return false;
                }

                if (!RegisterHotKey(_source.Handle, HotkeyId, gesture.Modifiers, gesture.VirtualKey))
                {
                    error = "这个组合已被其它程序占用，请换一个。";
                    RestoreLocked(previous);
                    return false;
                }

                _registered = gesture.Display;
                return true;
            }
        }

        /// <summary>注销快捷键；不影响窗口。</summary>
        public void Unregister()
        {
            lock (_gate)
            {
                UnregisterLocked();
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            lock (_gate)
            {
                UnregisterLocked();
                if (_source != null)
                {
                    try
                    {
                        _source.RemoveHook(WndProc);
                        _source.Dispose();
                    }
                    catch (Exception)
                    {
                    }

                    _source = null;
                }
            }
        }

        private void RestoreLocked(string display)
        {
            ComputerUseHotkeyGesture gesture;
            if (string.IsNullOrWhiteSpace(display)
                || _source == null
                || !ComputerUseHotkey.TryParse(display, out gesture))
            {
                return;
            }

            if (RegisterHotKey(_source.Handle, HotkeyId, gesture.Modifiers, gesture.VirtualKey))
            {
                _registered = gesture.Display;
            }
        }

        private bool EnsureSourceLocked()
        {
            if (_source != null)
            {
                return true;
            }

            try
            {
                var parameters = new HwndSourceParameters("MiaoWu.GlobalHotkey")
                {
                    Width = 0,
                    Height = 0,
                    WindowStyle = 0,
                    ExtendedWindowStyle = 0,
                    ParentWindow = new IntPtr(-3)
                };

                _source = new HwndSource(parameters);
                _source.AddHook(WndProc);
                return true;
            }
            catch (Exception)
            {
                _source = null;
                return false;
            }
        }

        private void UnregisterLocked()
        {
            if (_source == null || string.IsNullOrEmpty(_registered))
            {
                _registered = null;
                return;
            }

            try
            {
                UnregisterHotKey(_source.Handle, HotkeyId);
            }
            catch (Exception)
            {
            }

            _registered = null;
        }

        private IntPtr WndProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (message == WmHotkey && wParam.ToInt32() == HotkeyId)
            {
                handled = true;
                EventHandler handler = Pressed;
                if (handler != null)
                {
                    try
                    {
                        handler(this, EventArgs.Empty);
                    }
                    catch (Exception)
                    {
                    }
                }
            }

            return IntPtr.Zero;
        }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint virtualKey);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    }
}
