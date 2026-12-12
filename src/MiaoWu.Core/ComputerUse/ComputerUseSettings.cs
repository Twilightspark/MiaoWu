using System;
using System.Collections.Generic;
using System.Globalization;

namespace MiaoWu.Core.ComputerUse
{
    /// <summary>
    /// config.json 的 <c>agent.computerUse</c> 段。默认关闭：电脑操作是高危能力，
    /// 必须先由用户在设置里显式打开；打开后每个会话第一次操作桌面时确认一次，
    /// 本次会话后续动作全部放行。
    /// </summary>
    public sealed class ComputerUseSettings
    {
        public const string Background = "background";
        public const string AskForeground = "ask-foreground";
        public const string AllowForeground = "allow-foreground";

        public const string HotkeyDefault = "Ctrl+Alt+Shift+Q";

        public ComputerUseSettings()
        {
            Enabled = false;
            InputMode = Background;
            ScreenshotLongEdge = 1280;
            RetentionHours = 24;
            IncludeScreenshotByDefault = true;
            StopHotkey = HotkeyDefault;
            ExtraBlockedApps = new List<string>();
            MaxElements = 400;
            MaxDepth = 10;
            MaxActionsPerTurn = 20;
        }

        /// <summary>全局开关；关闭时 computer_* 工具一律返回 cu_disabled。</summary>
        public bool Enabled { get; set; }

        /// <summary>
        /// background：只允许后台合成消息，前台请求直接拒绝；
        /// allow-foreground：允许前台动作（前台由模型显式请求，仍受会话确认约束）；
        /// ask-foreground 是旧配置值，语义与 allow-foreground 相同，设置页已不再提供。
        /// </summary>
        public string InputMode { get; set; }

        /// <summary>截图长边上限（720 / 1280 / 2000），默认 1280。</summary>
        public int ScreenshotLongEdge { get; set; }

        /// <summary>截图缓存保留小时数；0 表示只留在内存（不落盘），默认 24。</summary>
        public int RetentionHours { get; set; }

        /// <summary>computer_state 未显式给 include_screenshot 时的默认值。</summary>
        public bool IncludeScreenshotByDefault { get; set; }

        /// <summary>停止快捷键；必须保留一个可用组合。</summary>
        public string StopHotkey { get; set; }

        /// <summary>用户追加的黑名单进程名（不带路径）。</summary>
        public List<string> ExtraBlockedApps { get; set; }

        /// <summary>UIA 树默认节点上限（1–1000）。</summary>
        public int MaxElements { get; set; }

        /// <summary>UIA 树默认深度上限（1–15）。</summary>
        public int MaxDepth { get; set; }

        /// <summary>一轮里最多允许的 computer_act 次数；超过后要求模型先汇报。0 表示不限制。</summary>
        public int MaxActionsPerTurn { get; set; }

        public bool AllowsForeground
        {
            get
            {
                return string.Equals(InputMode, AskForeground, StringComparison.Ordinal)
                    || string.Equals(InputMode, AllowForeground, StringComparison.Ordinal);
            }
        }

        public ComputerUseSettings Clone()
        {
            var copy = new ComputerUseSettings
            {
                Enabled = Enabled,
                InputMode = InputMode,
                ScreenshotLongEdge = ScreenshotLongEdge,
                RetentionHours = RetentionHours,
                IncludeScreenshotByDefault = IncludeScreenshotByDefault,
                StopHotkey = StopHotkey,
                MaxElements = MaxElements,
                MaxDepth = MaxDepth,
                MaxActionsPerTurn = MaxActionsPerTurn,
                ExtraBlockedApps = new List<string>()
            };

            if (ExtraBlockedApps != null)
            {
                foreach (string name in ExtraBlockedApps)
                {
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        copy.ExtraBlockedApps.Add(name.Trim());
                    }
                }
            }

            return copy;
        }

        /// <summary>修复越界值与旧配置缺失字段；未知输入模式回落到后台。</summary>
        public static ComputerUseSettings Normalize(ComputerUseSettings settings)
        {
            ComputerUseSettings value = settings ?? new ComputerUseSettings();

            value.InputMode = NormalizeInputMode(value.InputMode);
            value.ScreenshotLongEdge = ClampPositive(value.ScreenshotLongEdge, 480, 2000, 1280);
            // 0 表示只留在内存、不落盘，是合法值；负数按默认 24 小时。
            value.RetentionHours = value.RetentionHours < 0
                ? 24
                : (value.RetentionHours > 24 * 7 ? 24 * 7 : value.RetentionHours);
            value.MaxElements = ClampPositive(value.MaxElements, 1, 1000, 400);
            value.MaxDepth = ClampPositive(value.MaxDepth, 1, 15, 10);
            // 0 表示不限制一轮里的动作次数，也是合法值。
            value.MaxActionsPerTurn = value.MaxActionsPerTurn < 0
                ? 20
                : (value.MaxActionsPerTurn > 200 ? 200 : value.MaxActionsPerTurn);
            if (string.IsNullOrWhiteSpace(value.StopHotkey))
            {
                value.StopHotkey = HotkeyDefault;
            }
            else
            {
                value.StopHotkey = ComputerUseHotkey.NormalizeOrDefault(value.StopHotkey);
            }

            if (value.ExtraBlockedApps == null)
            {
                value.ExtraBlockedApps = new List<string>();
            }
            else
            {
                var cleaned = new List<string>(value.ExtraBlockedApps.Count);
                foreach (string name in value.ExtraBlockedApps)
                {
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        continue;
                    }

                    string trimmed = name.Trim();
                    if (!cleaned.Exists(item => string.Equals(item, trimmed, StringComparison.OrdinalIgnoreCase)))
                    {
                        cleaned.Add(trimmed);
                    }
                }

                value.ExtraBlockedApps = cleaned;
            }

            return value;
        }

        public static string NormalizeInputMode(string mode)
        {
            if (string.Equals(mode, AskForeground, StringComparison.OrdinalIgnoreCase))
            {
                return AskForeground;
            }

            if (string.Equals(mode, AllowForeground, StringComparison.OrdinalIgnoreCase))
            {
                return AllowForeground;
            }

            return Background;
        }

        public static string DescribeInputMode(string mode)
        {
            switch (NormalizeInputMode(mode))
            {
                case AskForeground:
                case AllowForeground:
                    return "前台操作";
                default:
                    return "后台操作";
            }
        }

        private static int ClampPositive(int value, int min, int max, int fallback)
        {
            if (value <= 0)
            {
                return fallback;
            }

            if (value < min)
            {
                return min;
            }

            return value > max ? max : value;
        }
    }
}
