using System;
using System.Collections.Generic;

namespace MiaoWu.Core.Settings
{
    /// <summary>
    /// config.json 的 <c>agent.versions</c> 段：工作区版本历史（见 docs/04 §11.3）。
    /// 自动保存默认打开；范围越界或旧配置缺段时由 <see cref="Normalize"/> 修复。
    /// </summary>
    public sealed class WorkspaceVersionSettings
    {
        public const int DefaultIntervalMinutes = 10;
        public const int DefaultMaxSnapshots = 400;
        public const long DefaultMaxBytes = 512L * 1024 * 1024;
        public const int DefaultMaxFileBytes = 16 * 1024 * 1024;

        /// <summary>版本总数上限的可选范围（设置页的行内输入共用）。</summary>
        public const int MinMaxSnapshots = 50;
        public const int MaxMaxSnapshots = 2000;

        /// <summary>版本库磁盘上限的可选范围（MB，设置页按 MB 输入与显示）。</summary>
        public const int MinMaxMegabytes = 256;
        public const int MaxMaxMegabytes = 20480;

        public WorkspaceVersionSettings()
        {
            Enabled = true;
            IntervalMinutes = DefaultIntervalMinutes;
            CaptureOnTurnStart = true;
            CaptureOnTurnEnd = true;
            MaxSnapshots = DefaultMaxSnapshots;
            MaxBytes = DefaultMaxBytes;
            MaxFileBytes = DefaultMaxFileBytes;
            Excludes = new List<string>();
            SensitiveExcludes = true;
        }

        /// <summary>自动保存总开关；关闭后只剩手动保存、回退前快照与回退本身。</summary>
        public bool Enabled { get; set; }

        /// <summary>定时检查间隔（分钟），5–60。</summary>
        public int IntervalMinutes { get; set; }

        /// <summary>每轮提问前是否拍检查点；它是「编辑历史提问」的数据基础。</summary>
        public bool CaptureOnTurnStart { get; set; }

        /// <summary>
        /// 轮末是否拍 after 快照：每轮改动卡片的主数据来源。关掉后卡片只剩写捕获，
        /// 看不到 shell 命令造成的改动。
        /// </summary>
        public bool CaptureOnTurnEnd { get; set; }

        /// <summary>版本总数上限（手动 / 固定版本不参与自动清理）。</summary>
        public int MaxSnapshots { get; set; }

        /// <summary>版本库占用上限（字节）。</summary>
        public long MaxBytes { get; set; }

        /// <summary>单文件上限（字节），超过的文件不进版本。</summary>
        public int MaxFileBytes { get; set; }

        /// <summary>用户自定义的排除 glob（一行一个）。</summary>
        public List<string> Excludes { get; set; }

        /// <summary>是否排除证书 / 私钥 / <c>secrets.json</c> 一类非点号敏感文件。</summary>
        public bool SensitiveExcludes { get; set; }

        public WorkspaceVersionSettings Clone()
        {
            return new WorkspaceVersionSettings
            {
                Enabled = Enabled,
                IntervalMinutes = IntervalMinutes,
                CaptureOnTurnStart = CaptureOnTurnStart,
                CaptureOnTurnEnd = CaptureOnTurnEnd,
                MaxSnapshots = MaxSnapshots,
                MaxBytes = MaxBytes,
                MaxFileBytes = MaxFileBytes,
                Excludes = Excludes == null ? new List<string>() : new List<string>(Excludes),
                SensitiveExcludes = SensitiveExcludes
            };
        }

        /// <summary>把越界值夹回可用范围。缺失（<c>null</c>）时返回默认值，自动保存为开。</summary>
        public static WorkspaceVersionSettings Normalize(WorkspaceVersionSettings settings)
        {
            WorkspaceVersionSettings value = settings ?? new WorkspaceVersionSettings();

            value.IntervalMinutes = Clamp(value.IntervalMinutes, 5, 60, DefaultIntervalMinutes);
            value.MaxSnapshots = Clamp(value.MaxSnapshots, MinMaxSnapshots, MaxMaxSnapshots, DefaultMaxSnapshots);
            value.MaxBytes = Clamp(
                value.MaxBytes,
                MinMaxMegabytes * 1024L * 1024L,
                MaxMaxMegabytes * 1024L * 1024L,
                DefaultMaxBytes);
            value.MaxFileBytes = Clamp(
                value.MaxFileBytes,
                1024 * 1024,
                64 * 1024 * 1024,
                DefaultMaxFileBytes);

            if (value.Excludes == null)
            {
                value.Excludes = new List<string>();
            }

            // 排除规则只保留有效行，避免把空行 / 超长文本带进扫描。
            var excludes = new List<string>();
            foreach (string raw in value.Excludes)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                string trimmed = raw.Trim();
                if (trimmed.Length <= 260 && excludes.Count < 200)
                {
                    excludes.Add(trimmed);
                }
            }

            value.Excludes = excludes;
            return value;
        }

        private static int Clamp(int value, int min, int max, int fallback)
        {
            if (value == 0)
            {
                return fallback;
            }

            return value < min || value > max ? Math.Max(min, Math.Min(max, value)) : value;
        }

        private static long Clamp(long value, long min, long max, long fallback)
        {
            if (value == 0)
            {
                return fallback;
            }

            return value < min || value > max ? Math.Max(min, Math.Min(max, value)) : value;
        }
    }
}
