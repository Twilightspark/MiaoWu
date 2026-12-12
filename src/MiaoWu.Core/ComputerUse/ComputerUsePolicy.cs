using System;
using System.Collections.Generic;
using System.Globalization;
using MiaoWu.Core.Agents.Tools;

namespace MiaoWu.Core.ComputerUse
{
    /// <summary>
    /// 电脑操作的纯策略：黑名单、窗口 ID、坐标换算、键名解析与动作风险分级。
    /// 这里不碰 Win32 / 进程 / 界面，方便单测；真正的执行在 helper 里。
    /// </summary>
    public static class ComputerUsePolicy
    {
        /// <summary>
        /// 默认黑名单。终端类应用直接禁用（命令必须走 pwsh 的沙箱与审批），
        /// UAC / 登录 / 安全桌面相关的进程永远不能操作；MiaoWu 自己与 helper 也不能被操作。
        /// </summary>
        private static readonly HashSet<string> DefaultBlocked = new HashSet<string>(
            new[]
            {
                "consent.exe",
                "logonui.exe",
                "winlogon.exe",
                "csrss.exe",
                "services.exe",
                "lsass.exe",
                "smss.exe",
                "sethc.exe",
                "utilman.exe",
                "osk.exe",
                "magnify.exe",
                "narrator.exe",
                "cmd.exe",
                "powershell.exe",
                "pwsh.exe",
                "conhost.exe",
                "windowsterminal.exe",
                "wt.exe",
                "openconsole.exe",
                "bash.exe",
                "wsl.exe",
                "ssh.exe",
                "mstsc.exe",
                "miaowu.exe",
                "miaowu.computeruse.helper.exe"
            },
            StringComparer.OrdinalIgnoreCase);

        /// <summary>动作名白名单（computer_act 的 action）。</summary>
        public static readonly IReadOnlyList<string> Actions = new[]
        {
            "click",
            "move",
            "drag",
            "scroll",
            "type",
            "key",
            "invoke",
            "set_value",
            "wait"
        };

        public static readonly IReadOnlyList<string> CoordinateSpaces = new[]
        {
            "relative",
            "screenshot",
            "screen"
        };

        public static readonly IReadOnlyList<string> Modes = new[]
        {
            "auto",
            "background",
            "foreground"
        };

        /// <summary>把进程名规整成小写文件名（<c>C:\...\Notepad.exe</c> → <c>notepad.exe</c>）。</summary>
        public static string NormalizeProcessName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return string.Empty;
            }

            string value = name.Trim();
            int slash = value.LastIndexOfAny(new[] { '\\', '/' });
            if (slash >= 0)
            {
                value = value.Substring(slash + 1);
            }

            value = value.ToLowerInvariant();
            // 用户 / 模型可能只写 "cmd"；统一补成 exe 名再比对，避免绕过黑名单。
            if (value.Length > 0 && value.IndexOf('.') < 0)
            {
                value += ".exe";
            }

            return value;
        }

        /// <summary>进程是否在黑名单里；额外名单来自设置。</summary>
        public static bool IsBlockedProcess(string processName, IReadOnlyList<string> extraBlocked)
        {
            string name = NormalizeProcessName(processName);
            if (name.Length == 0)
            {
                return false;
            }

            if (DefaultBlocked.Contains(name))
            {
                return true;
            }

            if (extraBlocked != null)
            {
                for (int i = 0; i < extraBlocked.Count; i++)
                {
                    if (string.Equals(NormalizeProcessName(extraBlocked[i]), name, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// 稳定窗口 ID：进程 ID + 进程启动时间 + HWND。HWND 会被系统复用，
        /// 只靠它会让“关掉又打开”的两个窗口共享 id。
        /// </summary>
        public static string BuildWindowId(int processId, long processStartTicks, IntPtr hwnd)
        {
            return processId.ToString(CultureInfo.InvariantCulture)
                + ":"
                + processStartTicks.ToString(CultureInfo.InvariantCulture)
                + ":"
                + hwnd.ToInt64().ToString("x", CultureInfo.InvariantCulture);
        }

        /// <summary>解析窗口 ID；失败返回 false（模型可能把标题或旧格式塞进来）。</summary>
        public static bool TryParseWindowId(string windowId, out int processId, out long processStartTicks, out long hwnd)
        {
            processId = 0;
            processStartTicks = 0;
            hwnd = 0;
            if (string.IsNullOrWhiteSpace(windowId))
            {
                return false;
            }

            string[] parts = windowId.Trim().Split(':');
            if (parts.Length != 3)
            {
                return false;
            }

            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out processId)
                || processId <= 0)
            {
                return false;
            }

            if (!long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out processStartTicks)
                || processStartTicks < 0)
            {
                return false;
            }

            return long.TryParse(
                parts[2],
                NumberStyles.HexNumber,
                CultureInfo.InvariantCulture,
                out hwnd) && hwnd != 0;
        }

        /// <summary>0–999 相对坐标 → 屏幕物理坐标。</summary>
        public static int RelativeToScreen(double value, int origin, int size)
        {
            if (size <= 0)
            {
                return origin;
            }

            double clamped = value < 0 ? 0 : (value > 999 ? 999 : value);
            return origin + (int)Math.Round(clamped / 1000.0 * size, MidpointRounding.AwayFromZero);
        }

        /// <summary>截图像素 → 屏幕物理坐标（截图可能被按长边缩放）。</summary>
        public static int ScreenshotToScreen(double pixel, int captureOrigin, int captureSize, int imageSize)
        {
            if (imageSize <= 0 || captureSize <= 0)
            {
                return captureOrigin;
            }

            return captureOrigin
                + (int)Math.Round(pixel * (double)captureSize / imageSize, MidpointRounding.AwayFromZero);
        }

        /// <summary>屏幕物理坐标 → 0–65535 的绝对鼠标输入坐标。</summary>
        public static int ScreenToAbsolute(int screen, int virtualOrigin, int virtualSize)
        {
            if (virtualSize <= 0)
            {
                return 0;
            }

            int relative = screen - virtualOrigin;
            int value = (int)Math.Round(relative * 65535.0 / virtualSize, MidpointRounding.AwayFromZero);
            return value < 0 ? 0 : (value > 65535 ? 65535 : value);
        }

        /// <summary>动作是否在白名单里。</summary>
        public static bool IsSupportedAction(string action)
        {
            if (string.IsNullOrWhiteSpace(action))
            {
                return false;
            }

            string value = action.Trim();
            for (int i = 0; i < Actions.Count; i++)
            {
                if (string.Equals(Actions[i], value, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// 动作风险分级（docs/01 §17.3）。终端/UAC/提权窗口的 Blocked 由风险评估器
        /// 结合窗口进程判定，这里只管动作本身。
        /// </summary>
        public static ToolRisk EvaluateActionRisk(
            string action,
            string key,
            string button,
            int clickCount,
            string mode)
        {
            string name = (action ?? string.Empty).Trim();
            if (string.Equals(name, "wait", StringComparison.Ordinal)
                || string.Equals(name, "move", StringComparison.Ordinal)
                || string.Equals(name, "scroll", StringComparison.Ordinal))
            {
                return ToolRisk.Low;
            }

            if (string.Equals(name, "key", StringComparison.Ordinal) && IsDangerousKey(key))
            {
                return ToolRisk.High;
            }

            if (string.Equals(name, "invoke", StringComparison.Ordinal)
                || string.Equals(name, "set_value", StringComparison.Ordinal))
            {
                return ToolRisk.Medium;
            }

            if (string.Equals(mode, "foreground", StringComparison.OrdinalIgnoreCase))
            {
                return ToolRisk.High;
            }

            if (string.Equals(button, "right", StringComparison.OrdinalIgnoreCase)
                || clickCount > 1)
            {
                return ToolRisk.Medium;
            }

            return ToolRisk.Medium;
        }

        /// <summary>
        /// 破坏性 / 系统级按键。不可注入的组合（Ctrl+Alt+Del、Win+L）直接拒绝；
        /// Alt+F4 / Ctrl+W 这类关闭动作要求逐次批准。
        /// </summary>
        public static bool IsDangerousKey(string key)
        {
            ComputerUseKeyStroke stroke;
            if (!ComputerUseKeyStroke.TryParse(key, out stroke))
            {
                return false;
            }

            if (stroke.IsBlocked)
            {
                return true;
            }

            if (stroke.Win)
            {
                return true;
            }

            if (stroke.Alt && string.Equals(stroke.Key, "f4", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return stroke.Ctrl
                && (string.Equals(stroke.Key, "w", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(stroke.Key, "f4", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>动作模式：auto 在 v1 一律按后台处理；foreground 必须被设置允许。</summary>
        public static bool ResolveForeground(string requestedMode, ComputerUseSettings settings)
        {
            if (!string.Equals(requestedMode, "foreground", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return settings != null && settings.AllowsForeground;
        }
    }

    /// <summary>解析后的按键组合，例如 <c>ctrl+shift+a</c>。</summary>
    public sealed class ComputerUseKeyStroke
    {
        public bool Ctrl { get; private set; }

        public bool Alt { get; private set; }

        public bool Shift { get; private set; }

        public bool Win { get; private set; }

        /// <summary>小写主键名：<c>a</c> / <c>enter</c> / <c>f4</c> / <c>left</c>。</summary>
        public string Key { get; private set; }

        /// <summary>Ctrl+Alt+Del、Win+L 这类系统保留组合：不可注入，直接拒绝。</summary>
        public bool IsBlocked { get; private set; }

        /// <summary>解析 <c>ctrl+alt+shift+q</c> 这种单字符串；失败返回 false。</summary>
        public static bool TryParse(string text, out ComputerUseKeyStroke stroke)
        {
            stroke = null;
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            string[] parts = text.Trim().Split('+');
            var result = new ComputerUseKeyStroke();
            string key = null;
            foreach (string raw in parts)
            {
                string part = raw == null ? string.Empty : raw.Trim();
                if (part.Length == 0)
                {
                    return false;
                }

                if (Is(part, "ctrl") || Is(part, "control"))
                {
                    result.Ctrl = true;
                }
                else if (Is(part, "alt"))
                {
                    result.Alt = true;
                }
                else if (Is(part, "shift"))
                {
                    result.Shift = true;
                }
                else if (Is(part, "win") || Is(part, "windows") || Is(part, "meta"))
                {
                    result.Win = true;
                }
                else if (key == null)
                {
                    key = part.ToLowerInvariant();
                }
                else
                {
                    // 两个主键（"a+b"）不是合法组合。
                    return false;
                }
            }

            if (string.IsNullOrWhiteSpace(key))
            {
                return false;
            }

            result.Key = NormalizeKey(key);
            if (result.Key.Length == 0)
            {
                return false;
            }

            result.IsBlocked = (result.Ctrl && result.Alt && result.Key == "delete")
                || (result.Win && result.Key == "l");
            stroke = result;
            return true;
        }

        /// <summary>合并 modifiers 数组与 key 字符串里的修饰键。</summary>
        public ComputerUseKeyStroke Merge(IReadOnlyList<string> modifiers)
        {
            var merged = new ComputerUseKeyStroke
            {
                Ctrl = Ctrl,
                Alt = Alt,
                Shift = Shift,
                Win = Win,
                Key = Key,
                IsBlocked = IsBlocked
            };

            if (modifiers != null)
            {
                for (int i = 0; i < modifiers.Count; i++)
                {
                    string modifier = (modifiers[i] ?? string.Empty).Trim();
                    if (Is(modifier, "ctrl") || Is(modifier, "control"))
                    {
                        merged.Ctrl = true;
                    }
                    else if (Is(modifier, "alt"))
                    {
                        merged.Alt = true;
                    }
                    else if (Is(modifier, "shift"))
                    {
                        merged.Shift = true;
                    }
                    else if (Is(modifier, "win") || Is(modifier, "windows") || Is(modifier, "meta"))
                    {
                        merged.Win = true;
                    }
                }
            }

            merged.IsBlocked = (merged.Ctrl && merged.Alt && merged.Key == "delete")
                || (merged.Win && merged.Key == "l");
            return merged;
        }

        public override string ToString()
        {
            var parts = new List<string>(4);
            if (Ctrl)
            {
                parts.Add("ctrl");
            }

            if (Alt)
            {
                parts.Add("alt");
            }

            if (Shift)
            {
                parts.Add("shift");
            }

            if (Win)
            {
                parts.Add("win");
            }

            parts.Add(Key ?? string.Empty);
            return string.Join("+", parts);
        }

        private static bool Is(string value, string expected)
        {
            return string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeKey(string key)
        {
            switch (key)
            {
                case "return":
                case "enter":
                    return "enter";
                case "escape":
                case "esc":
                    return "esc";
                case "del":
                case "delete":
                    return "delete";
                case "ins":
                case "insert":
                    return "insert";
                case "pgup":
                case "pageup":
                case "prior":
                    return "pageup";
                case "pgdn":
                case "pagedown":
                case "next":
                    return "pagedown";
                case "space":
                case "spacebar":
                    return "space";
                case "back":
                case "backspace":
                    return "backspace";
                case "up":
                case "down":
                case "left":
                case "right":
                case "home":
                case "end":
                case "tab":
                case "pause":
                case "printscreen":
                case "apps":
                    return key;
                default:
                    return key.ToLowerInvariant();
            }
        }
    }
}
