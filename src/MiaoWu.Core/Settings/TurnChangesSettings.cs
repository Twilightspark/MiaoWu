using System;

namespace MiaoWu.Core.Settings
{
    /// <summary>
    /// config.json 的 <c>agent.turnChanges</c> 段：每轮改动卡片的计数与预览护栏
    /// （见 docs/PLAN-2026-12-03-turn-changes-card.md §4.5）。
    /// 越界值由 <see cref="Normalize"/> 夹回可用范围，旧配置缺段时用默认值。
    /// </summary>
    public sealed class TurnChangesSettings
    {
        public const int DefaultMaxFiles = 200;
        public const int DefaultMaxFileBytes = 2 * 1024 * 1024;
        public const int DefaultPreviewMaxLines = 400;

        public TurnChangesSettings()
        {
            MaxFiles = DefaultMaxFiles;
            MaxFileBytes = DefaultMaxFileBytes;
            PreviewMaxLines = DefaultPreviewMaxLines;
        }

        /// <summary>单张卡片携带的文件上限；<c>Total</c> 仍是真实文件数。</summary>
        public int MaxFiles { get; set; }

        /// <summary>单文件参与计行的字节上限，超过记「过大」。</summary>
        public int MaxFileBytes { get; set; }

        /// <summary>悬停预览展示的最大行数。</summary>
        public int PreviewMaxLines { get; set; }

        public TurnChangesSettings Clone()
        {
            return new TurnChangesSettings
            {
                MaxFiles = MaxFiles,
                MaxFileBytes = MaxFileBytes,
                PreviewMaxLines = PreviewMaxLines
            };
        }

        public static TurnChangesSettings Normalize(TurnChangesSettings settings)
        {
            TurnChangesSettings value = settings ?? new TurnChangesSettings();
            value.MaxFiles = Clamp(value.MaxFiles, 20, 1000, DefaultMaxFiles);
            value.MaxFileBytes = Clamp(
                value.MaxFileBytes,
                64 * 1024,
                16 * 1024 * 1024,
                DefaultMaxFileBytes);
            value.PreviewMaxLines = Clamp(value.PreviewMaxLines, 20, 5000, DefaultPreviewMaxLines);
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
    }
}
