using System;

namespace MiaoWu.Core.Settings
{
    /// <summary>
    /// 上下文管理（docs/01 §11.2）：尾部临时注入、最近内容预算与自动压缩阈值。
    ///
    /// 这些值都写进 <c>config.json</c> 的 <c>agent.context</c> 段；注入本身不落盘、不进消息流，
    /// 因此改配置只影响下一次请求，不会改写已有会话。
    /// </summary>
    public sealed class ContextSettings
    {
        /// <summary>time-context 两次注入之间的最小间隔（分钟）；0 表示每个步骤都注入。</summary>
        public const int DefaultTimeContextIntervalMinutes = 10;

        /// <summary>40% 提醒线：进入这个占用后，本 Epoch 注入一次 context-monitor。</summary>
        public const int DefaultReminderPercent = 40;

        /// <summary>55% 强制深压线：步骤边界上达到这个占用就自动压缩。</summary>
        public const int DefaultAutoCompactPercent = 55;

        /// <summary>压缩后保留的最近工作内容预算（token）。</summary>
        public const int DefaultRecentBudgetTokens = 20000;

        /// <summary>8K 摘要上限（token）。</summary>
        public const int DefaultSummaryTokenLimit = 8192;

        public ContextSettings()
        {
            TimeContextEnabled = true;
            TimeContextIntervalMinutes = DefaultTimeContextIntervalMinutes;
            ReminderEnabled = true;
            ReminderPercent = DefaultReminderPercent;
            AutoCompactEnabled = true;
            AutoCompactPercent = DefaultAutoCompactPercent;
            RecentBudgetTokens = DefaultRecentBudgetTokens;
            SummaryTokenLimit = DefaultSummaryTokenLimit;
        }

        /// <summary>是否注入 time-context（当前时间 / 时区 / 距上一条模型可见消息的间隔）。</summary>
        public bool TimeContextEnabled { get; set; }

        /// <summary>time-context 最小刷新间隔（分钟）；0 表示每个步骤都注入。</summary>
        public int TimeContextIntervalMinutes { get; set; }

        /// <summary>是否注入 40% 占用提醒。</summary>
        public bool ReminderEnabled { get; set; }

        /// <summary>提醒线（百分比）。</summary>
        public int ReminderPercent { get; set; }

        /// <summary>是否允许在步骤边界自动深压。</summary>
        public bool AutoCompactEnabled { get; set; }

        /// <summary>自动深压线（百分比）；模型申请压缩不受它限制。</summary>
        public int AutoCompactPercent { get; set; }

        /// <summary>请求里保留的最近内容预算（token）。</summary>
        public int RecentBudgetTokens { get; set; }

        /// <summary>摘要长度上限（token）。</summary>
        public int SummaryTokenLimit { get; set; }

        public ContextSettings Clone()
        {
            return new ContextSettings
            {
                TimeContextEnabled = TimeContextEnabled,
                TimeContextIntervalMinutes = TimeContextIntervalMinutes,
                ReminderEnabled = ReminderEnabled,
                ReminderPercent = ReminderPercent,
                AutoCompactEnabled = AutoCompactEnabled,
                AutoCompactPercent = AutoCompactPercent,
                RecentBudgetTokens = RecentBudgetTokens,
                SummaryTokenLimit = SummaryTokenLimit
            };
        }

        /// <summary>把损坏或越界的值修回可用范围；自动压缩线不得低于提醒线。</summary>
        public static ContextSettings Normalize(ContextSettings settings)
        {
            ContextSettings value = settings ?? new ContextSettings();
            value.TimeContextIntervalMinutes = Clamp(
                value.TimeContextIntervalMinutes,
                0,
                1440,
                DefaultTimeContextIntervalMinutes);
            value.ReminderPercent = Clamp(value.ReminderPercent, 0, 90, DefaultReminderPercent);
            value.AutoCompactPercent = Clamp(
                value.AutoCompactPercent,
                0,
                95,
                DefaultAutoCompactPercent);
            value.RecentBudgetTokens = Clamp(
                value.RecentBudgetTokens,
                1000,
                200000,
                DefaultRecentBudgetTokens);
            value.SummaryTokenLimit = Clamp(
                value.SummaryTokenLimit,
                1024,
                32768,
                DefaultSummaryTokenLimit);

            if (value.ReminderPercent > 0
                && value.AutoCompactPercent > 0
                && value.AutoCompactPercent < value.ReminderPercent)
            {
                value.AutoCompactPercent = value.ReminderPercent;
            }

            return value;
        }

        private static int Clamp(int value, int min, int max, int fallback)
        {
            if (value < min || value > max)
            {
                return value == 0 && min <= 0 ? 0 : fallback;
            }

            return value;
        }
    }
}
