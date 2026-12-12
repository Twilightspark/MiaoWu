using System;
using System.Text;
using MiaoWu.Core.ComputerUse;

namespace MiaoWu.ComputerUse.Helper
{
    /// <summary>当前输入桌面 / 锁屏 / 安全桌面探测。</summary>
    internal static class DesktopSession
    {
        /// <summary>
        /// 安全桌面（UAC、登录、锁屏）下 OpenInputDesktop 通常失败，或者桌面名不是 Default。
        /// 这里只探测，绝不调用 SwitchDesktop，也不尝试注入。
        /// </summary>
        public static ComputerDesktopState Probe()
        {
            var state = new ComputerDesktopState { DesktopName = string.Empty };
            state.SessionId = CurrentSessionId();

            IntPtr desktop = Win32.OpenInputDesktop(
                0,
                false,
                Win32.DESKTOP_READOBJECTS);
            if (desktop == IntPtr.Zero)
            {
                state.Secure = true;
                state.Locked = true;
                state.DesktopName = "unavailable";
                return state;
            }

            try
            {
                var buffer = new StringBuilder(256);
                int needed;
                if (Win32.GetUserObjectInformationW(
                    desktop,
                    Win32.UOI_NAME,
                    buffer,
                    buffer.Capacity * sizeof(char),
                    out needed))
                {
                    state.DesktopName = buffer.ToString();
                }
            }
            finally
            {
                Win32.CloseDesktop(desktop);
            }

            if (string.IsNullOrWhiteSpace(state.DesktopName))
            {
                state.DesktopName = "unknown";
            }

            bool isDefault = string.Equals(state.DesktopName, "Default", StringComparison.OrdinalIgnoreCase);
            bool isWinlogon = state.DesktopName.IndexOf("Winlogon", StringComparison.OrdinalIgnoreCase) >= 0
                || state.DesktopName.IndexOf("Lock", StringComparison.OrdinalIgnoreCase) >= 0;
            state.Secure = !isDefault;
            state.Locked = isWinlogon;

            // 锁屏在部分系统上仍报告 Default 桌面：前台窗口为空 / 锁屏类名时按锁屏处理，
            // 宁可拒绝，也不要把点击投到锁屏上。
            if (!state.Locked && isDefault)
            {
                IntPtr foreground = Win32.GetForegroundWindow();
                if (foreground == IntPtr.Zero)
                {
                    state.Locked = true;
                }
                else
                {
                    string className = Win32.GetWindowClass(foreground);
                    if (className.IndexOf("LockScreen", StringComparison.OrdinalIgnoreCase) >= 0
                        || className.IndexOf("LogonUI", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        state.Locked = true;
                    }
                }
            }

            return state;
        }

        public static int CurrentSessionId()
        {
            uint session;
            return Win32.ProcessIdToSessionId(Win32.GetCurrentProcessId(), out session)
                ? (int)session
                : 1;
        }
    }
}
