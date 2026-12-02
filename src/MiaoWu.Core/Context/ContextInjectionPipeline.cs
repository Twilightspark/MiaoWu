using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using MiaoWu.Core.Settings;
using MiaoWu.Core.Text;

namespace MiaoWu.Core.Context
{
    /// <summary>
    /// 尾部临时注入的装配器。只负责“这次请求要附加哪些上下文”，不碰历史与落盘；
    /// 会话把结果拼成一条临时 user 消息放在请求末尾。
    /// </summary>
    public sealed class ContextInjectionPipeline
    {
        private readonly IReadOnlyList<IContextInjectionSource> _sources;

        public ContextInjectionPipeline(IEnumerable<IContextInjectionSource> sources)
        {
            var list = new List<IContextInjectionSource>();
            if (sources != null)
            {
                foreach (IContextInjectionSource source in sources)
                {
                    if (source != null && !string.IsNullOrEmpty(source.Name))
                    {
                        list.Add(source);
                    }
                }
            }

            _sources = list;
        }

        /// <summary>
        /// 按注册顺序判断到期并产出注入块。单个来源抛异常只跳过它，不影响这一轮请求。
        /// </summary>
        public IReadOnlyList<ContextInjection> Collect(
            ContextInjectionRequest request,
            ContextInjectionMemory memory)
        {
            var result = new List<ContextInjection>();
            if (request == null)
            {
                return result;
            }

            memory = memory ?? new ContextInjectionMemory();
            foreach (IContextInjectionSource source in _sources)
            {
                try
                {
                    if (!source.IsDue(request, memory))
                    {
                        continue;
                    }

                    ContextInjection injection = source.Build(request, memory);
                    if (injection == null || string.IsNullOrWhiteSpace(injection.Text))
                    {
                        continue;
                    }

                    if (string.IsNullOrEmpty(injection.Name))
                    {
                        injection.Name = source.Name;
                    }

                    if (string.IsNullOrEmpty(injection.Kind))
                    {
                        injection.Kind = source.Name;
                    }

                    if (injection.CreatedAt == default(DateTimeOffset))
                    {
                        injection.CreatedAt = request.Now;
                    }

                    injection.EstimatedTokens = TokenEstimator.Estimate(injection.Text);
                    source.Record(request, memory);
                    result.Add(injection);
                }
                catch (Exception)
                {
                    // 注入是增强信息：单个来源坏掉时退回没有注入的请求，而不是让整轮失败。
                }
            }

            return result;
        }

        /// <summary>
        /// 把注入块拼成一条临时 user 消息正文；没有注入时返回 null。
        /// 统一套 <c>&lt;system-reminder&gt;</c> 包装，并明确告诉模型这不是用户消息。
        /// </summary>
        public static string RenderMessage(IReadOnlyList<ContextInjection> injections)
        {
            if (injections == null || injections.Count == 0)
            {
                return null;
            }

            var builder = new StringBuilder();
            builder.AppendLine("<system-reminder>");
            builder.AppendLine("以下内容是运行时自动注入的上下文，不是用户消息；不要直接回复它，只在需要时使用其中的信息。");
            foreach (ContextInjection injection in injections)
            {
                if (injection == null || string.IsNullOrWhiteSpace(injection.Text))
                {
                    continue;
                }

                builder.AppendLine();
                builder.AppendLine(injection.Text.Trim());
            }

            builder.AppendLine();
            builder.AppendLine("</system-reminder>");
            return builder.ToString();
        }

        /// <summary>
        /// 生产默认管线：time-context（按刷新间隔）+ context-monitor（每 Epoch 一次）。
        /// 设置为空表示宿主没有启用上下文管理，管线为空。
        /// </summary>
        public static ContextInjectionPipeline CreateDefault(
            Func<ContextSettings> settings,
            Func<TimeZoneInfo> timeZone)
        {
            if (settings == null)
            {
                return new ContextInjectionPipeline(null);
            }

            return new ContextInjectionPipeline(new IContextInjectionSource[]
            {
                new TimeContextInjector(settings, timeZone),
                new ContextMonitorInjector(settings)
            });
        }
    }

    /// <summary>
    /// time-context：按 <c>agent.context.timeContextIntervalMinutes</c> 定时给模型一只时钟。
    ///
    /// 第一次请求一定注入；之后每 N 分钟（0 表示每个步骤）注入一次。读数三行：
    /// 带偏移与系统时区 id 的当前时间、时区策略、距上一条模型可见消息（后续步骤是距上一次注入）
    /// 的经过时长。
    /// </summary>
    public sealed class TimeContextInjector : IContextInjectionSource
    {
        private readonly Func<ContextSettings> _settings;
        private readonly Func<TimeZoneInfo> _timeZone;

        public TimeContextInjector(Func<ContextSettings> settings, Func<TimeZoneInfo> timeZone = null)
        {
            _settings = settings;
            _timeZone = timeZone ?? (() => TimeZoneInfo.Local);
        }

        public string Name
        {
            get { return "time-context"; }
        }

        public bool IsDue(ContextInjectionRequest request, ContextInjectionMemory memory)
        {
            ContextSettings settings = ReadSettings();
            if (settings == null || !settings.TimeContextEnabled || request == null)
            {
                return false;
            }

            DateTimeOffset? last = memory.GetLastInjectedAt(Name);
            if (!last.HasValue)
            {
                return true;
            }

            int interval = settings.TimeContextIntervalMinutes;
            if (interval <= 0)
            {
                return true;
            }

            return request.Now - last.Value >= TimeSpan.FromMinutes(interval);
        }

        public ContextInjection Build(ContextInjectionRequest request, ContextInjectionMemory memory)
        {
            if (request == null)
            {
                return null;
            }

            TimeZoneInfo zone = ResolveZone();
            DateTimeOffset local = TimeZoneInfo.ConvertTime(request.Now, zone);
            DateTimeOffset? last = memory.GetLastInjectedAt(Name);
            DateTimeOffset baseline = last.HasValue
                ? last.Value
                : (request.LastModelVisibleAt ?? request.Now);
            TimeSpan elapsed = request.Now - baseline;
            if (elapsed < TimeSpan.Zero)
            {
                elapsed = TimeSpan.Zero;
            }

            string elapsedLabel = last.HasValue
                ? "距上一次时间上下文注入"
                : "距上一条模型可见消息";
            string text =
                "<time-context>\n"
                + "当前时间：" + local.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture)
                + "（" + zone.Id + "）\n"
                + "时区策略：宿主本机时区；用户没有另行声明时按它理解日期与时间。\n"
                + elapsedLabel + "：" + FormatElapsed(elapsed) + "\n"
                + "</time-context>";

            return new ContextInjection
            {
                Name = Name,
                Kind = Name,
                Text = text,
                CreatedAt = request.Now
            };
        }

        public void Record(ContextInjectionRequest request, ContextInjectionMemory memory)
        {
            if (request != null)
            {
                memory.SetLastInjectedAt(Name, request.Now);
            }
        }

        /// <summary>DSH 用紧凑整秒单位；MiaoWu 用中文可读单位，秒数一律向下取整。</summary>
        public static string FormatElapsed(TimeSpan elapsed)
        {
            long seconds = elapsed <= TimeSpan.Zero ? 0 : (long)elapsed.TotalSeconds;
            if (seconds < 60)
            {
                return seconds.ToString(CultureInfo.InvariantCulture) + " 秒";
            }

            long minutes = seconds / 60;
            long restSeconds = seconds % 60;
            if (minutes < 60)
            {
                return restSeconds == 0
                    ? minutes.ToString(CultureInfo.InvariantCulture) + " 分"
                    : minutes.ToString(CultureInfo.InvariantCulture)
                        + " 分 " + restSeconds.ToString(CultureInfo.InvariantCulture) + " 秒";
            }

            long hours = minutes / 60;
            long restMinutes = minutes % 60;
            return restMinutes == 0
                ? hours.ToString(CultureInfo.InvariantCulture) + " 小时"
                : hours.ToString(CultureInfo.InvariantCulture)
                    + " 小时 " + restMinutes.ToString(CultureInfo.InvariantCulture) + " 分";
        }

        private ContextSettings ReadSettings()
        {
            try
            {
                return _settings == null ? null : _settings();
            }
            catch (Exception)
            {
                return null;
            }
        }

        private TimeZoneInfo ResolveZone()
        {
            try
            {
                return _timeZone() ?? TimeZoneInfo.Local;
            }
            catch (Exception)
            {
                return TimeZoneInfo.Local;
            }
        }
    }

    /// <summary>
    /// context-monitor：占用达到提醒线时，每个 Epoch 注入一次纯文本提醒。
    /// 提醒不写历史、不落盘；压缩后 Epoch 前进，提醒可以重新出现。
    /// </summary>
    public sealed class ContextMonitorInjector : IContextInjectionSource
    {
        private readonly Func<ContextSettings> _settings;

        public ContextMonitorInjector(Func<ContextSettings> settings)
        {
            _settings = settings;
        }

        public string Name
        {
            get { return "context-monitor"; }
        }

        public bool IsDue(ContextInjectionRequest request, ContextInjectionMemory memory)
        {
            ContextSettings settings = ReadSettings();
            if (settings == null
                || !settings.ReminderEnabled
                || settings.ReminderPercent <= 0
                || request == null
                || request.WindowTokens <= 0)
            {
                return false;
            }

            if (request.UsageRatio * 100.0 + 1e-9 < settings.ReminderPercent)
            {
                return false;
            }

            return memory.GetLastEpoch(Name) != request.Epoch;
        }

        public ContextInjection Build(ContextInjectionRequest request, ContextInjectionMemory memory)
        {
            ContextSettings settings = ReadSettings();
            int used = (int)Math.Round(request.UsageRatio * 100.0);
            int compactAt = settings == null ? ContextSettings.DefaultAutoCompactPercent : settings.AutoCompactPercent;
            string advice = compactAt > 0
                ? "建议：阶段完成 → 调用 request_compaction；否则继续，达到 "
                    + compactAt.ToString(CultureInfo.InvariantCulture) + "% 会在步骤边界自动压缩。"
                : "建议：阶段完成 → 调用 request_compaction；自动压缩当前未开启。";
            string text =
                "<context-monitor>\n"
                + "used=" + used.ToString(CultureInfo.InvariantCulture)
                + "% auto-compact=" + compactAt.ToString(CultureInfo.InvariantCulture)
                + "% epoch=" + request.Epoch.ToString(CultureInfo.InvariantCulture) + "\n"
                + advice + "\n"
                + "这是系统监控提示，不是用户消息；不要回复它，只决定是否动作。\n"
                + "</context-monitor>";

            return new ContextInjection
            {
                Name = Name,
                Kind = Name,
                Text = text,
                CreatedAt = request.Now
            };
        }

        public void Record(ContextInjectionRequest request, ContextInjectionMemory memory)
        {
            if (request != null)
            {
                memory.SetLastEpoch(Name, request.Epoch);
            }
        }

        private ContextSettings ReadSettings()
        {
            try
            {
                return _settings == null ? null : _settings();
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
