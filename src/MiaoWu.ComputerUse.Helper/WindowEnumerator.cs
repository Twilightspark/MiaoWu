using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using MiaoWu.Core.ComputerUse;

namespace MiaoWu.ComputerUse.Helper
{
    /// <summary>进程探测：exe 名 / 路径 / 启动时间 / 完整性级别。</summary>
 internal sealed class ProcessInfo
    {
        public uint ProcessId { get; set; }

        public string Name { get; set; }

        public string Path { get; set; }

        public long StartTicks { get; set; }

        public int IntegrityLevel { get; set; }

        public bool Elevated { get; set; }
    }

    /// <summary>窗口枚举与 HWND 校验。</summary>
    internal static class WindowEnumerator
    {
        private static readonly string[] IgnoredClasses =
        {
            "Shell_TrayWnd",
            "Shell_SecondaryTrayWnd",
            "Progman",
            "WorkerW",
            "DV2ControlHost",
            "Windows.UI.Core.CoreWindow",
            "ApplicationManager_DesktopShellWindow"
        };

        private static readonly int OwnProcessId = (int)Win32.GetCurrentProcessId();

        public static List<ComputerWindowInfo> Enumerate(ComputerUseSettings settings, out IntPtr foreground)
        {
            foreground = Win32.GetForegroundWindow();
            IntPtr foregroundHandle = foreground;
            var windows = new List<ComputerWindowInfo>();
            int ownIntegrity = CurrentIntegrity();

            Win32.EnumWindows(
                (hwnd, param) =>
                {
                    try
                    {
                        if (!Win32.IsWindowVisible(hwnd) || Win32.IsToolWindow(hwnd))
                        {
                            return true;
                        }

                        string className = Win32.GetWindowClass(hwnd);
                        for (int i = 0; i < IgnoredClasses.Length; i++)
                        {
                            if (string.Equals(className, IgnoredClasses[i], StringComparison.Ordinal))
                            {
                                return true;
                            }
                        }

                        string title = Win32.GetWindowTitle(hwnd);
                        if (string.IsNullOrWhiteSpace(title))
                        {
                            return true;
                        }

                        uint pid;
                        Win32.GetWindowThreadProcessId(hwnd, out pid);
                        if (pid == 0 || pid == OwnProcessId)
                        {
                            return true;
                        }

                        ProcessInfo process = ProcessProbe.TryGet(pid, ownIntegrity);
                        if (process == null || string.IsNullOrWhiteSpace(process.Name))
                        {
                            return true;
                        }

                        Win32.RECT bounds = Win32.GetWindowBounds(hwnd);
                        if (bounds.Width <= 0 || bounds.Height <= 0)
                        {
                            return true;
                        }

                        Win32.RECT client = Win32.GetClientBoundsOnScreen(hwnd);
                        var window = new ComputerWindowInfo
                        {
                            Id = ComputerUsePolicy.BuildWindowId((int)pid, process.StartTicks, hwnd),
                            ProcessId = (int)pid,
                            ProcessName = process.Name,
                            ExecutablePath = process.Path,
                            Title = title,
                            ClassName = className,
                            Bounds = ToRect(bounds),
                            ClientBounds = ToRect(client),
                            IsVisible = true,
                            IsMinimized = Win32.IsIconic(hwnd),
                            IsForeground = hwnd == foregroundHandle,
                            IsElevated = process.IntegrityLevel > ownIntegrity && ownIntegrity > 0,
                            IsBlocked = ComputerUsePolicy.IsBlockedProcess(
                                process.Name,
                                settings == null ? null : settings.ExtraBlockedApps),
                            Capability = GuessCapability(className)
                        };

                        windows.Add(window);
                    }
                    catch (Exception)
                    {
                        // 单个窗口读取失败不能中断整个枚举。
                    }

                    return true;
                },
                IntPtr.Zero);

            windows.Sort((left, right) =>
            {
                if (left.IsForeground != right.IsForeground)
                {
                    return left.IsForeground ? -1 : 1;
                }

                int byProcess = string.Compare(
                    left.ProcessName,
                    right.ProcessName,
                    StringComparison.OrdinalIgnoreCase);
                return byProcess != 0
                    ? byProcess
                    : string.Compare(left.Title, right.Title, StringComparison.CurrentCulture);
            });
            return windows;
        }

        /// <summary>校验 window_id 仍指向同一个窗口（HWND + 进程 + 启动时间）。</summary>
        public static IntPtr ResolveWindow(string windowId, out ComputerWindowInfo window, ComputerUseSettings settings)
        {
            window = null;
            int pid;
            long startTicks;
            long hwndValue;
            if (!ComputerUsePolicy.TryParseWindowId(windowId, out pid, out startTicks, out hwndValue))
            {
                return IntPtr.Zero;
            }

            var hwnd = new IntPtr(hwndValue);
            if (!Win32.IsWindow(hwnd))
            {
                return IntPtr.Zero;
            }

            uint actualPid;
            Win32.GetWindowThreadProcessId(hwnd, out actualPid);
            if ((int)actualPid != pid)
            {
                return IntPtr.Zero;
            }

            ProcessInfo process = ProcessProbe.TryGet(actualPid, CurrentIntegrity());
            if (process == null || (startTicks != 0 && process.StartTicks != 0 && process.StartTicks != startTicks))
            {
                return IntPtr.Zero;
            }

            Win32.RECT bounds = Win32.GetWindowBounds(hwnd);
            Win32.RECT client = Win32.GetClientBoundsOnScreen(hwnd);
            window = new ComputerWindowInfo
            {
                Id = windowId,
                ProcessId = pid,
                ProcessName = process.Name,
                ExecutablePath = process.Path,
                Title = Win32.GetWindowTitle(hwnd),
                ClassName = Win32.GetWindowClass(hwnd),
                Bounds = ToRect(bounds),
                ClientBounds = ToRect(client),
                IsVisible = Win32.IsWindowVisible(hwnd),
                IsMinimized = Win32.IsIconic(hwnd),
                IsForeground = hwnd == Win32.GetForegroundWindow(),
                IsElevated = process.IntegrityLevel > CurrentIntegrity() && CurrentIntegrity() > 0,
                IsBlocked = ComputerUsePolicy.IsBlockedProcess(
                    process.Name,
                    settings == null ? null : settings.ExtraBlockedApps),
                Capability = GuessCapability(Win32.GetWindowClass(hwnd))
            };
            return hwnd;
        }

        public static int CurrentIntegrity()
        {
            int level = Win32.GetProcessIntegrityLevel(Win32.GetCurrentProcessId());
            return level <= 0 ? 0x2000 : level;
        }

        private static ComputerRect ToRect(Win32.RECT rect)
        {
            return new ComputerRect
            {
                Left = rect.Left,
                Top = rect.Top,
                Width = rect.Width,
                Height = rect.Height
            };
        }

        private static string GuessCapability(string className)
        {
            string value = className ?? string.Empty;
            if (value.IndexOf("Chrome_WidgetWin", StringComparison.OrdinalIgnoreCase) >= 0
                || value.IndexOf("SunAwt", StringComparison.OrdinalIgnoreCase) >= 0
                || value.StartsWith("Qt", StringComparison.OrdinalIgnoreCase))
            {
                return "uia_partial";
            }

            if (value.IndexOf("Mozilla", StringComparison.OrdinalIgnoreCase) >= 0
                || value.IndexOf("Internet Explorer", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "uia_partial";
            }

            return "uia_rich";
        }
    }

    /// <summary>进程信息读取：exe 名 / 完整路径 / 启动时间 / 完整性级别。</summary>
    internal static class ProcessProbe
    {
        public static ProcessInfo TryGet(uint processId, int ownIntegrity)
        {
            IntPtr process = Win32.OpenProcess(Win32.PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
            if (process == IntPtr.Zero)
            {
                process = Win32.OpenProcess(Win32.PROCESS_QUERY_INFORMATION, false, processId);
            }

            if (process == IntPtr.Zero)
            {
                // 受保护进程（杀软、系统进程）：拿不到句柄时只回退名字，窗口会被当作不可操作。
                return TryGetNameOnly(processId, ownIntegrity);
            }

            try
            {
                var path = new StringBuilder(1024);
                int size = path.Capacity;
                string fullPath = Win32.QueryFullProcessImageNameW(process, 0, path, ref size)
                    ? path.ToString()
                    : string.Empty;

                long startTicks = 0;
                Win32.FILETIME creation;
                Win32.FILETIME exit;
                Win32.FILETIME kernel;
                Win32.FILETIME user;
                if (Win32.GetProcessTimes(process, out creation, out exit, out kernel, out user))
                {
                    startTicks = creation.ToInt64();
                }

                string name = string.IsNullOrEmpty(fullPath)
                    ? string.Empty
                    : System.IO.Path.GetFileName(fullPath);
                if (string.IsNullOrEmpty(name))
                {
                    try
                    {
                        name = Process.GetProcessById((int)processId).ProcessName + ".exe";
                    }
                    catch (Exception)
                    {
                        name = string.Empty;
                    }
                }

                int integrity = Win32.GetProcessIntegrityLevel(processId);
                return new ProcessInfo
                {
                    ProcessId = processId,
                    Name = name,
                    Path = fullPath,
                    StartTicks = startTicks,
                    IntegrityLevel = integrity,
                    Elevated = integrity > ownIntegrity && ownIntegrity > 0
                };
            }
            finally
            {
                Win32.CloseHandle(process);
            }
        }

        private static ProcessInfo TryGetNameOnly(uint processId, int ownIntegrity)
        {
            try
            {
                Process process = Process.GetProcessById((int)processId);
                int integrity = Win32.GetProcessIntegrityLevel(processId);
                return new ProcessInfo
                {
                    ProcessId = processId,
                    Name = process.ProcessName + ".exe",
                    Path = string.Empty,
                    StartTicks = 0,
                    IntegrityLevel = integrity,
                    Elevated = integrity > ownIntegrity && ownIntegrity > 0
                };
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
