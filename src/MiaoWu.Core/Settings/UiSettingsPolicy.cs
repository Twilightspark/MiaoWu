using System;
using System.Collections.Generic;
using System.IO;
using MiaoWu.Core.Documents;
using MiaoWu.Core.Layout;
using MiaoWu.Core.Pets;

namespace MiaoWu.Core.Settings
{
    /// <summary>
    /// config.json 的强类型模型。schemaVersion 用于后续迁移；
    /// 未知字段由基础设施层的存储实现原样保留，这里不丢弃。
    /// </summary>
    public sealed class AppSettings
    {
        public const int CurrentSchemaVersion = 1;

        public AppSettings()
        {
            SchemaVersion = CurrentSchemaVersion;
            FirstLaunch = true;
            Ui = new UiSettings();
            Agent = new AgentSettings();
        }

        public int SchemaVersion { get; set; }

        /// <summary>
        /// 首次启动配置项。true 时主窗口只显示首次引导；引导完成后写回 false。
        /// 配置文件为 <c>用户目录\.miaowu\config.json</c>。
        /// </summary>
        public bool FirstLaunch { get; set; }

        public UiSettings Ui { get; set; }

        public AgentSettings Agent { get; set; }
    }

    /// <summary>
    /// 界面状态：窗口尺寸、三栏宽度、右栏折叠、最近工作区/会话/文件、标签集合。
    /// </summary>
    public sealed class UiSettings
    {
        public UiSettings()
        {
            WindowWidth = 1440;
            WindowHeight = 900;
            LeftPaneWidth = 280;
            RightPaneWidth = 580;
            Language = UiLanguage.Chinese;
            OpenTabs = new List<DocumentTab>();
        }

        public double WindowWidth { get; set; }

        public double WindowHeight { get; set; }

        /// <summary>
        /// 是否已经记录过用户窗口尺寸。首次启动为 false，窗口按默认尺寸收敛；
        /// 之后启动按记住的尺寸恢复，并始终居中到主屏幕工作区。
        /// </summary>
        public bool WindowPlacementSaved { get; set; }

        public bool WindowMaximized { get; set; }

        /// <summary>历史字段：左栏固定 280（由布局策略强制），读取兼容旧 config.json，不再回写。</summary>
        public double LeftPaneWidth { get; set; }

        public double RightPaneWidth { get; set; }

        /// <summary>历史字段：启动总是收起右栏，不再回写。</summary>
        public bool IsRightPaneCollapsed { get; set; }

        public string ActiveWorkspaceId { get; set; }

        public string ActiveSessionId { get; set; }

        public string ActiveFilePath { get; set; }

        public List<DocumentTab> OpenTabs { get; set; }

        public string SelectedTabId { get; set; }

        public double DocumentScrollOffset { get; set; }

        /// <summary>
        /// 界面材质：<c>paper</c> / <c>mist</c>，空串表示默认纸感
        /// （高对比 / 远程 / Tier 0 自动退回纸感）。见 docs/01 §7。
        /// </summary>
        public string Material { get; set; }

        /// <summary>
        /// 系统语言：<c>zh</c>（默认）/ <c>en</c>（开发中）。子智能体完成通知语言跟随它。
        /// </summary>
        public string Language { get; set; }

        /// <summary>桌面宠物：开关、大小、位置与自动睡觉。默认关闭。</summary>
        public PetSettings Pet { get; set; } = new PetSettings();

        /// <summary>右栏编辑器：自动保存（默认关）。</summary>
        public EditorSettings Editor { get; set; } = new EditorSettings();
    }

    /// <summary>
    /// 桌面宠物的用户偏好。位置记的是窗口左上角（DIP），不是锚点——
    /// 锚点会随素材画布变化，左上角不会。
    /// </summary>
    public sealed class PetSettings
    {
        public const double MinScale = 0.6;
        public const double MaxScale = 1.6;

        /// <summary>1.0 倍率对应的宠物显示高度（DIP）。设置页把大小写成 200px，默认即这一档。</summary>
        public const double ReferenceSizePixels = 200.0;

        /// <summary>设置页能输入的最小 / 最大像素高度，与倍率上下限一致（120 / 320）。</summary>
        public const double MinSizePixels = MinScale * ReferenceSizePixels;

        public const double MaxSizePixels = MaxScale * ReferenceSizePixels;

        /// <summary>已启用的动作包上限：包再多也只会挑几个用，列表太长设置页也放不下。</summary>
        public const int MaxPacks = 24;

        public PetSettings()
        {
            Enabled = false;
            Scale = 1.0;
            Gravity = PetThrowFeel.DefaultGravity;
            Restitution = PetThrowFeel.DefaultRestitution;
            SleepMinutes = 5;
            Topmost = true;
            PacksEnabled = true;
            Packs = new List<string>();
        }

        public bool Enabled { get; set; }

        /// <summary>显示倍率：1.0 表示素材原始像素（站姿约 200px 高）。</summary>
        public double Scale { get; set; }

        /// <summary>抛掷重力的归一化值（0–1）：1.0 对应 2000 DIP/s²，默认 0.9（1800）。</summary>
        public double Gravity { get; set; }

        /// <summary>抛掷弹性（0–1）：撞边后保留的速度比例，默认 0.90。</summary>
        public double Restitution { get; set; }

        /// <summary>多少分钟没有输入就去睡觉；0 表示不睡。</summary>
        public int SleepMinutes { get; set; }

        public bool Topmost { get; set; }

        /// <summary>是否已经记过位置；false 时按工作区右下角摆放。</summary>
        public bool HasPosition { get; set; }

        public double Left { get; set; }

        public double Top { get; set; }

        /// <summary>
        /// 是否启用远程动作包（额外待机、点击彩蛋……）。关掉之后基础包照常播放，
        /// 已下载的包留在 <c>pets\</c> 里不删，重新打开即生效。
        /// </summary>
        public bool PacksEnabled { get; set; }

        /// <summary>已启用的动作包 id；已下载但不在列表里的包只是躺在磁盘上。</summary>
        public List<string> Packs { get; set; }

        public PetSettings Clone()
        {
            return new PetSettings
            {
                Enabled = Enabled,
                Scale = Scale,
                Gravity = Gravity,
                SleepMinutes = SleepMinutes,
                Topmost = Topmost,
                HasPosition = HasPosition,
                Left = Left,
                Top = Top,
                PacksEnabled = PacksEnabled,
                Packs = Packs == null ? new List<string>() : new List<string>(Packs)
            };
        }

        /// <summary>
        /// 设置页里的像素高度 → 显示倍率。传入非法值回落到默认 200px；
        /// 越界值夹到 <see cref="MinSizePixels"/> / <see cref="MaxSizePixels"/>。
        /// </summary>
        public static double ScaleFromSize(double pixels)
        {
            if (double.IsNaN(pixels) || double.IsInfinity(pixels))
            {
                return 1.0;
            }

            if (pixels < MinSizePixels)
            {
                return MinScale;
            }

            if (pixels > MaxSizePixels)
            {
                return MaxScale;
            }

            return pixels / ReferenceSizePixels;
        }

        /// <summary>显示倍率 → 设置页里的像素高度（四舍五入到整数，默认 200px）。</summary>
        public static int SizeFromScale(double scale)
        {
            if (double.IsNaN(scale) || double.IsInfinity(scale))
            {
                scale = 1.0;
            }

            if (scale < MinScale)
            {
                scale = MinScale;
            }
            else if (scale > MaxScale)
            {
                scale = MaxScale;
            }

            return (int)Math.Round(scale * ReferenceSizePixels, MidpointRounding.AwayFromZero);
        }
    }

    /// <summary>界面尺寸的合法范围。默认值与 Themes/Tokens.xaml 及 02 第 4 节一致。</summary>
    public sealed class UiLimits
    {
        public UiLimits()
        {
            MinWindowWidth = 1152;
            MinWindowHeight = 760;
            MaxWindowWidth = 3840;
            MaxWindowHeight = 2160;
            LeftWidth = 280;
            RightMin = 384;
            RightMax = 640;
            MaxTabs = TabStripPolicy.MaxTabs;
        }

        public double MinWindowWidth { get; set; }

        public double MinWindowHeight { get; set; }

        public double MaxWindowWidth { get; set; }

        public double MaxWindowHeight { get; set; }

        /// <summary>左栏固定宽度，不再接受用户拖动；读到旧配置时统一归一到这个值。</summary>
        public double LeftWidth { get; set; }

        public double RightMin { get; set; }

        public double RightMax { get; set; }

        public int MaxTabs { get; set; }
    }

    /// <summary>
    /// 设置值的校验与修复：越界值夹紧、NaN/无穷回退默认、标签集合去重与上限。
    /// 读取损坏或过期的 config.json 时，界面仍要能启动。
    /// </summary>
    public static class UiSettingsPolicy
    {
        public static AppSettings CreateDefault()
        {
            return new AppSettings();
        }

        public static AppSettings Normalize(AppSettings settings, UiLimits limits)
        {
            return Normalize(settings, limits, double.NaN, double.NaN);
        }

        /// <summary>
        /// 按工作区尺寸修复设置。workAreaWidth/Height 传入 NaN 表示未知，只用 limits 的范围。
        /// </summary>
        public static AppSettings Normalize(
            AppSettings settings,
            UiLimits limits,
            double workAreaWidth,
            double workAreaHeight)
        {
            UiLimits effective = limits ?? new UiLimits();
            AppSettings target = settings ?? new AppSettings();

            if (target.SchemaVersion <= 0)
            {
                target.SchemaVersion = AppSettings.CurrentSchemaVersion;
            }

            UiSettings ui = target.Ui ?? new UiSettings();
            target.Ui = ui;

            double maxWindowWidth = effective.MaxWindowWidth;
            double maxWindowHeight = effective.MaxWindowHeight;
            if (!double.IsNaN(workAreaWidth) && workAreaWidth > 0)
            {
                maxWindowWidth = Math.Min(maxWindowWidth, Math.Max(effective.MinWindowWidth, workAreaWidth));
            }

            if (!double.IsNaN(workAreaHeight) && workAreaHeight > 0)
            {
                maxWindowHeight = Math.Min(maxWindowHeight, Math.Max(effective.MinWindowHeight, workAreaHeight));
            }

            ui.WindowWidth = Clamp(ui.WindowWidth, effective.MinWindowWidth, maxWindowWidth, 1440);
            ui.WindowHeight = Clamp(ui.WindowHeight, effective.MinWindowHeight, maxWindowHeight, 900);
            ui.LeftPaneWidth = effective.LeftWidth;
            ui.RightPaneWidth = Clamp(ui.RightPaneWidth, effective.RightMin, effective.RightMax, 580);
            ui.DocumentScrollOffset = Clamp(ui.DocumentScrollOffset, 0, double.MaxValue, 0);

            if (ui.OpenTabs == null)
            {
                ui.OpenTabs = new List<DocumentTab>();
            }

            var tabs = new List<DocumentTab>();
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (DocumentTab tab in ui.OpenTabs)
            {
                if (tab == null || !Enum.IsDefined(typeof(DocumentTabKind), tab.Kind))
                {
                    continue;
                }

                if (tab.Kind == DocumentTabKind.File)
                {
                    if (string.IsNullOrWhiteSpace(tab.FilePath) || !seenPaths.Add(tab.FilePath))
                    {
                        continue;
                    }
                }

                DocumentTab copy = tab.Clone();
                copy.Id = string.IsNullOrWhiteSpace(copy.Id) ? Guid.NewGuid().ToString("N") : copy.Id;
                copy.Title = string.IsNullOrWhiteSpace(copy.Title)
                    ? GetFallbackTitle(copy)
                    : copy.Title;
                copy.ScrollOffset = Clamp(copy.ScrollOffset, 0, double.MaxValue, 0);
                tabs.Add(copy);

                if (tabs.Count >= effective.MaxTabs)
                {
                    break;
                }
            }

            ui.OpenTabs = tabs;

            if (tabs.Count == 0)
            {
                ui.SelectedTabId = null;
            }
            else if (string.IsNullOrEmpty(ui.SelectedTabId)
                || tabs.Find(t => string.Equals(t.Id, ui.SelectedTabId, StringComparison.Ordinal)) == null)
            {
                ui.SelectedTabId = tabs[0].Id;
            }

            ui.ActiveWorkspaceId = Trim(ui.ActiveWorkspaceId);
            ui.ActiveSessionId = Trim(ui.ActiveSessionId);
            ui.ActiveFilePath = Trim(ui.ActiveFilePath);

            // 界面材质：空 = 默认纸感；未知值同样回落为默认，不把用户的错字写回。
            MaterialMode? material = MaterialModes.Parse(ui.Material);
            ui.Material = material.HasValue ? MaterialModes.ToConfigValue(material.Value) : string.Empty;

            // 系统语言：非法值回落中文；子智能体完成通知语言跟随系统语言，不再单独配置。
            ui.Language = UiLanguage.Normalize(ui.Language);

            // 编辑器设置：整段缺失按默认（自动保存关）。
            ui.Editor = ui.Editor ?? new EditorSettings();
            if (target.Agent != null && target.Agent.Subagents != null)
            {
                target.Agent.Subagents.NoticeLocale = ui.Language;
            }

            ui.Pet = NormalizePet(ui.Pet);

            return target;
        }

        /// <summary>
        /// 桌宠设置校验：倍率夹到 0.6~1.6，重力档位回落到中档，睡觉时间夹到 0~180 分钟，
        /// 位置在读不到时标成“没记过”，下次按工作区右下角摆放。
        /// </summary>
        public static PetSettings NormalizePet(PetSettings pet)
        {
            PetSettings value = pet ?? new PetSettings();

            // 0（或负数 / 非数字）表示“没配过”，回落到默认 1.0，而不是被夹到最小倍率；
            // 与其它设置段“0 表示用默认值”的语义一致。
            if (double.IsNaN(value.Scale) || double.IsInfinity(value.Scale) || value.Scale <= 0)
            {
                value.Scale = 1.0;
            }
            else
            {
                value.Scale = Clamp(value.Scale, PetSettings.MinScale, PetSettings.MaxScale, 1.0);
            }

            value.Gravity = PetThrowFeel.NormalizeGravity(value.Gravity);
            value.Restitution = PetThrowFeel.NormalizeRestitution(value.Restitution);

            if (value.SleepMinutes < 0)
            {
                value.SleepMinutes = 0;
            }
            else if (value.SleepMinutes > 180)
            {
                value.SleepMinutes = 180;
            }

            if (double.IsNaN(value.Left) || double.IsInfinity(value.Left)
                || double.IsNaN(value.Top) || double.IsInfinity(value.Top))
            {
                value.HasPosition = false;
                value.Left = 0;
                value.Top = 0;
            }

            var packs = new List<string>();
            if (value.Packs != null)
            {
                foreach (string id in value.Packs)
                {
                    if (PetPackIds.IsValid(id) && !packs.Contains(id))
                    {
                        packs.Add(id);
                        if (packs.Count >= PetSettings.MaxPacks)
                        {
                            break;
                        }
                    }
                }
            }

            value.Packs = packs;
            return value;
        }

        public static double Clamp(double value, double minimum, double maximum, double fallback)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                value = fallback;
            }

            if (double.IsNaN(value) || double.IsInfinity(value))
            {
                value = minimum;
            }

            if (maximum < minimum)
            {
                maximum = minimum;
            }

            if (value < minimum)
            {
                return minimum;
            }

            if (value > maximum)
            {
                return maximum;
            }

            return value;
        }

        private static string GetFallbackTitle(DocumentTab tab)
        {
            if (!string.IsNullOrEmpty(tab.FilePath))
            {
                try
                {
                    return Path.GetFileName(tab.FilePath);
                }
                catch (ArgumentException)
                {
                    return tab.FilePath;
                }
            }

            switch (tab.Kind)
            {
                case DocumentTabKind.Diff:
                    return "diff";
                case DocumentTabKind.CommandOutput:
                    return "命令输出";
                case DocumentTabKind.ToolTimeline:
                    return "工具";
                default:
                    return "文档";
            }
        }

        private static string Trim(string value)
        {
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }
    }
}
