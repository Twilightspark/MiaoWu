using System;
using System.Diagnostics;
using System.Threading;
using MiaoWu.Core.ComputerUse;

namespace MiaoWu.ComputerUse.Helper
{
    /// <summary>启动 / 激活应用。</summary>
    internal static class AppLauncher
    {
        public static ComputerAppResult Launch(string app, ComputerUseSettings settings)
        {
            if (string.IsNullOrWhiteSpace(app))
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.InvalidArguments,
                    "launch 需要 app（exe 路径或开始菜单里的名字）。");
            }

            string target = app.Trim();
            if (target.IndexOfAny(new[] { '\r', '\n', '"' }) >= 0
                || target.IndexOf("://", StringComparison.Ordinal) >= 0
                || target.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.InvalidArguments,
                    "app 只能是 exe / lnk 路径或开始菜单名字，不接受 URL、shell: 或引号。");
            }

            string fileName = System.IO.Path.GetFileName(target);
            if (ComputerUsePolicy.IsBlockedProcess(
                fileName,
                settings == null ? null : settings.ExtraBlockedApps))
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.BlockedApp,
                    "该应用在黑名单里，不能用电脑操作启动：" + fileName);
            }

            ProcessStartInfo startInfo;
            if (target.IndexOf('\\') >= 0 || target.IndexOf('/') >= 0)
            {
                string full;
                try
                {
                    full = System.IO.Path.GetFullPath(target);
                }
                catch (Exception exception)
                {
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.InvalidArguments,
                        "路径不合法：" + exception.Message);
                }

                if (!System.IO.File.Exists(full))
                {
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.InvalidArguments,
                        "找不到可执行文件：" + full);
                }

                string extension = System.IO.Path.GetExtension(full);
                if (!string.Equals(extension, ".exe", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(extension, ".lnk", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.InvalidArguments,
                        "launch 只接受 .exe / .lnk；脚本与批处理请用 pwsh。");
                }

                startInfo = new ProcessStartInfo(full) { UseShellExecute = true };
            }
            else
            {
                string nameExtension = System.IO.Path.GetExtension(target);
                if (string.Equals(nameExtension, ".bat", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(nameExtension, ".cmd", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(nameExtension, ".ps1", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(nameExtension, ".vbs", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.BlockedApp,
                        "launch 不执行脚本 / 批处理；命令请用 pwsh。");
                }

                startInfo = new ProcessStartInfo(target) { UseShellExecute = true };
            }

            Process process;
            try
            {
                process = Process.Start(startInfo);
            }
            catch (Exception exception)
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.Unsupported,
                    "启动失败：" + exception.Message);
            }

            if (process == null)
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.Unsupported,
                    "系统没有返回新进程；应用可能已经由 shell 接管。");
            }

            var result = new ComputerAppResult
            {
                ProcessId = process.Id,
                ProcessName = SafeProcessName(process)
            };

            // 等主窗口出现（最多 8 秒）；开始菜单启动的进程可能把窗口交给已有实例。
            IntPtr window = IntPtr.Zero;
            for (int i = 0; i < 40; i++)
            {
                window = FindMainWindow(process.Id);
                if (window != IntPtr.Zero)
                {
                    break;
                }

                Thread.Sleep(200);
            }

            if (window != IntPtr.Zero)
            {
                ProcessInfo info = ProcessProbe.TryGet((uint)process.Id, WindowEnumerator.CurrentIntegrity());
                result.WindowId = ComputerUsePolicy.BuildWindowId(
                    (int)process.Id,
                    info == null ? 0 : info.StartTicks,
                    window);
                result.Message = "已启动并找到窗口。";
            }
            else
            {
                result.Message = "已启动进程，但 8 秒内没有找到主窗口；可以 computer_state 再列一次窗口。";
                result.Warnings.Add("没有等到主窗口，应用可能还在启动或把窗口交给了已有实例。");
            }

            return result;
        }

        public static ComputerAppResult Activate(IntPtr hwnd, ComputerWindowInfo window)
        {
            if (window == null)
            {
                throw new ComputerUseException(
                    ComputerUseErrorCodes.WindowGone,
                    "窗口已关闭。");
            }

            if (window.IsMinimized)
            {
                Win32.ShowWindow(hwnd, Win32.SW_RESTORE);
                Thread.Sleep(100);
            }

            Win32.SetForegroundWindow(hwnd);
            for (int i = 0; i < 10; i++)
            {
                if (Win32.GetForegroundWindow() == hwnd)
                {
                    return new ComputerAppResult
                    {
                        WindowId = window.Id,
                        ProcessId = window.ProcessId,
                        ProcessName = window.ProcessName,
                        Message = "已切到前台。"
                    };
                }

                Thread.Sleep(40);
            }

            throw new ComputerUseException(
                ComputerUseErrorCodes.ForegroundDenied,
                "系统拒绝把该窗口切到前台；请用户先点一下目标窗口。");
        }

        private static IntPtr FindMainWindow(int processId)
        {
            IntPtr found = IntPtr.Zero;
            Win32.EnumWindows(
                (hwnd, param) =>
                {
                    uint pid;
                    Win32.GetWindowThreadProcessId(hwnd, out pid);
                    if ((int)pid != processId
                        || !Win32.IsWindowVisible(hwnd)
                        || Win32.GetWindow(hwnd, Win32.GW_OWNER) != IntPtr.Zero
                        || string.IsNullOrWhiteSpace(Win32.GetWindowTitle(hwnd)))
                    {
                        return true;
                    }

                    found = hwnd;
                    return false;
                },
                IntPtr.Zero);
            return found;
        }

        private static string SafeProcessName(Process process)
        {
            try
            {
                return process.ProcessName + ".exe";
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }
    }
}
