using System;

namespace MiaoWu.Core.Settings
{
    /// <summary>
    /// config.json 的 <c>agent.subagents</c> 段：子智能体开关、深度、容量与通知文案语言。
    /// 关掉后工具不再注册（模型看不到），已在跑的子级不受影响。
    /// </summary>
    public sealed class SubagentSettings
    {
        public const int DefaultMaxActive = 8;
        public const int DefaultMaxDepth = 1;
        public const int DefaultMaxPromptChars = 20000;

        public const string LocaleChinese = "zh";
        public const string LocaleEnglish = "en";

        public SubagentSettings()
        {
            Enabled = true;
            MaxDepth = DefaultMaxDepth;
            MaxActive = DefaultMaxActive;
            NoticeLocale = LocaleChinese;
            MaxPromptChars = DefaultMaxPromptChars;
        }

        /// <summary>关掉后 <c>subagent</c> 系列工具不注册；已在跑的子级继续跑完。</summary>
        public bool Enabled { get; set; }

        /// <summary>委派深度上限：0 禁止委派，1 只允许直接子级（默认），最多 4。</summary>
        public int MaxDepth { get; set; }

        /// <summary>每棵协作树在线子级上限（1–16）。满员不排队，直接拒绝。</summary>
        public int MaxActive { get; set; }

        /// <summary>完成通知文案语言：<c>zh</c>（默认）/ <c>en</c>。</summary>
        public string NoticeLocale { get; set; }

        /// <summary>单次委派任务正文上限；超出直接拒绝，不进队列。</summary>
        public int MaxPromptChars { get; set; }

        public SubagentSettings Clone()
        {
            return new SubagentSettings
            {
                Enabled = Enabled,
                MaxDepth = MaxDepth,
                MaxActive = MaxActive,
                NoticeLocale = NoticeLocale,
                MaxPromptChars = MaxPromptChars
            };
        }

        /// <summary>把越界或损坏的值修复到可用范围，读取旧配置时也要能启动。</summary>
        public static SubagentSettings Normalize(SubagentSettings settings)
        {
            SubagentSettings value = settings ?? new SubagentSettings();

            if (value.MaxDepth < 0 || value.MaxDepth > 4)
            {
                value.MaxDepth = DefaultMaxDepth;
            }

            if (value.MaxActive < 1 || value.MaxActive > 16)
            {
                value.MaxActive = DefaultMaxActive;
            }

            if (value.MaxPromptChars < 1000 || value.MaxPromptChars > 200000)
            {
                value.MaxPromptChars = DefaultMaxPromptChars;
            }

            value.NoticeLocale = NormalizeLocale(value.NoticeLocale);
            return value;
        }

        public static string NormalizeLocale(string locale)
        {
            if (string.IsNullOrWhiteSpace(locale))
            {
                return LocaleChinese;
            }

            return string.Equals(locale.Trim(), LocaleEnglish, StringComparison.OrdinalIgnoreCase)
                ? LocaleEnglish
                : LocaleChinese;
        }
    }
}
