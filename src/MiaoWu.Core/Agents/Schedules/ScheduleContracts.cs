using System;
using System.Collections.Generic;
using System.Globalization;

namespace MiaoWu.Core.Agents.Schedules
{
    /// <summary>任务在列表里的三态。</summary>
    public enum ScheduleStatus
    {
        /// <summary>已开启，到点会投递。</summary>
        Active = 0,

        /// <summary>已暂停，保留下一次时刻，但不投递。</summary>
        Paused = 1,

        /// <summary>规则已耗尽或一次性任务已跑完。</summary>
        Ended = 2
    }

    /// <summary>一次投递是到点触发还是用户点了「立即执行」。</summary>
    public enum ScheduleDeliveryKind
    {
        Automatic = 0,
        Manual = 1
    }

    /// <summary>
    /// 一次投递的记录。只证明消息已排进会话（或投递失败），不代表模型执行成功；
    /// <see cref="Prompt"/> 是当时的不可变快照，之后改任务内容不会回填旧记录。
    /// </summary>
    public sealed class ScheduleDeliveryRecord
    {
        public DateTimeOffset DeliveredAt { get; set; }

        public string Prompt { get; set; }

        public ScheduleDeliveryKind Kind { get; set; }

        /// <summary>投递委托报告失败时为 true；任务本身仍会推进下一次。</summary>
        public bool Failed { get; set; }
    }

    /// <summary>定时任务投递到哪里。</summary>
    public enum ScheduleTarget
    {
        /// <summary>投递到创建它的会话；会话不在了就跳过。</summary>
        ThisSession = 0,

        /// <summary>第一次投递时新建会话，之后复用同一个会话。</summary>
        NewOnce = 1,

        /// <summary>每次投递都新建会话。</summary>
        New = 2
    }

    /// <summary>一次定时任务的持久化状态。</summary>
    public sealed class ScheduleDefinition
    {
        public string Id { get; set; }

        public string Title { get; set; }

        /// <summary>到点时作为用户消息投递的正文。</summary>
        public string Prompt { get; set; }

        /// <summary>原始规则文本（DTSTART + RRULE 两行）。</summary>
        public string Rule { get; set; }

        public ScheduleTarget Target { get; set; }

        /// <summary>创建时的会话；NewOnce 复用它，New 每次覆盖。</summary>
        public string SessionId { get; set; }

        public string WorkspaceId { get; set; }

        /// <summary>执行模型所属 Provider；为空表示跟随默认模型。</summary>
        public string ProviderId { get; set; }

        /// <summary>执行模型 id；为空表示跟随默认模型。</summary>
        public string ModelId { get; set; }

        /// <summary>推理等级：空表示默认档，其余为 low / medium / high。</summary>
        public string ReasoningEffort { get; set; }

        public bool Active { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        public DateTimeOffset UpdatedAt { get; set; }

        public DateTimeOffset? LastRunAt { get; set; }

        /// <summary>下一次到点时间；为空表示没有后续。</summary>
        public DateTimeOffset? NextRunAt { get; set; }

        public int RunCount { get; set; }

        /// <summary>最近若干次投递记录，按发生顺序排列；旧文件没有该字段时为空。</summary>
        public List<ScheduleDeliveryRecord> History { get; set; }

        /// <summary>由 <see cref="Active"/> 与 <see cref="NextRunAt"/> 推出的三态。</summary>
        public ScheduleStatus Status
        {
            get
            {
                if (Active)
                {
                    return ScheduleStatus.Active;
                }

                return NextRunAt.HasValue ? ScheduleStatus.Paused : ScheduleStatus.Ended;
            }
        }
    }

    /// <summary>编辑结果：更新成功、任务不存在、或 <c>expectedUpdatedAt</c> 与当前版本不一致。</summary>
    public enum ScheduleUpdateStatus
    {
        Updated = 0,
        NotFound = 1,
        Conflict = 2
    }

    /// <summary>一次编辑的结果；冲突时不做任何写入。</summary>
    public sealed class ScheduleUpdateResult
    {
        public ScheduleUpdateResult(ScheduleUpdateStatus status, ScheduleDefinition definition)
        {
            Status = status;
            Definition = definition;
        }

        public ScheduleUpdateStatus Status { get; }

        /// <summary>更新成功时是写入后的任务快照；其它情况为 null。</summary>
        public ScheduleDefinition Definition { get; }
    }

    /// <summary>规则、存储或参数错误；工具层把它转成结构化失败结果。</summary>
    public sealed class ScheduleException : Exception
    {
        public ScheduleException(string code, string message)
            : base(message)
        {
            Code = code;
        }

        public string Code { get; }
    }

    /// <summary>
    /// 定时任务：创建 / 编辑 / 查询。投递由宿主实现（进程内定时器 + 会话入队），
    /// 这里只约定契约，不引用运行时。
    /// </summary>
    public interface IScheduleService
    {
        /// <summary>任一任务增删改后触发。</summary>
        event EventHandler Changed;

        ScheduleDefinition Create(
            string title,
            string prompt,
            string rule,
            ScheduleTarget target,
            string sessionId,
            string workspaceId,
            string providerId = null,
            string modelId = null,
            string reasoningEffort = null);

        /// <summary>
        /// 编辑；传 null 表示不改该字段（模型 / 推理等级传空串表示清回默认）。
        /// 带 <paramref name="expectedUpdatedAt"/> 时按 CAS 校验，与当前版本不一致返回
        /// <see cref="ScheduleUpdateStatus.Conflict"/> 且不写入。
        /// </summary>
        ScheduleUpdateResult Update(
            string id,
            string title,
            string prompt,
            string rule,
            bool? active,
            DateTimeOffset? expectedUpdatedAt = null,
            ScheduleTarget? target = null,
            string sessionId = null,
            string workspaceId = null,
            string providerId = null,
            string modelId = null,
            string reasoningEffort = null);

        /// <summary>删除任务及其投递记录；已排进会话的消息不撤回。</summary>
        bool Delete(string id);

        /// <summary>立即投递一次，但不移动下一次时刻；任务不存在时返回 false。</summary>
        bool RunNow(string id);

        /// <summary>
        /// 记下 NewOnce 首次投递创建的会话 id；之后同一任务复用它。
        /// </summary>
        bool UpdateSession(string id, string sessionId);

        IReadOnlyList<ScheduleDefinition> List(bool includeInactive);

        ScheduleDefinition Get(string id);
    }

    /// <summary>
    /// RFC 5545 子集：DTSTART 一行 + RRULE 一行，支持 DAILY / WEEKLY / MONTHLY，
    /// INTERVAL、BYDAY（周几）、BYHOUR、BYMINUTE、COUNT、UNTIL。按本地时间触发。
    /// BYHOUR / BYMINUTE 接受逗号列表并取笛卡尔积；BYTIME 是 MiaoWu 扩展，
    /// 用逗号列出的精确时刻表达任意集合。一个周期内可发生多次。
    /// </summary>
    public sealed class ScheduleRecurrence
    {
        /// <summary>COUNT 的取值上限（一条规则最多发生多少次），不参与「从哪里开始找下一次」。</summary>
        public const int MaxCount = 1000;

        /// <summary>从起始周期往后最多扫多少个周期，只当安全网用（正常一两轮就能定位）。</summary>
        private const int MaxScanPeriods = 4000;

        private ScheduleRecurrence(
            DateTimeOffset start,
            string frequency,
            int interval,
            IReadOnlyList<DayOfWeek> byDay,
            IReadOnlyList<TimeSpan> times,
            int? count,
            DateTimeOffset? until)
        {
            Start = start;
            Frequency = frequency;
            Interval = interval;
            ByDay = byDay;
            Times = times;
            Hour = times[0].Hours;
            Minute = times[0].Minutes;
            Count = count;
            Until = until;
        }

        public DateTimeOffset Start { get; }

        /// <summary>DAILY / WEEKLY / MONTHLY。</summary>
        public string Frequency { get; }

        public int Interval { get; }

        public IReadOnlyList<DayOfWeek> ByDay { get; }

        /// <summary>
        /// 一个周期内的所有时刻（升序、去重）：由 BYTIME 精确列表，或 BYHOUR × BYMINUTE 的网格得到；
        /// 两者都不写时就是 DTSTART 的时刻。一个周期可发生多次。
        /// </summary>
        public IReadOnlyList<TimeSpan> Times { get; }

        /// <summary>第一个时刻的小时，保留给只能表达单一时刻的表单与摘要。</summary>
        public int Hour { get; }

        /// <summary>第一个时刻的分钟，保留给只能表达单一时刻的表单与摘要。</summary>
        public int Minute { get; }

        public int? Count { get; }

        public DateTimeOffset? Until { get; }

        public static ScheduleRecurrence Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                throw new ScheduleException("invalid_rrule", "规则不能为空；需要 DTSTART 一行加 RRULE 一行。");
            }

            string startText = null;
            string ruleText = null;
            string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                if (line.StartsWith("DTSTART", StringComparison.OrdinalIgnoreCase))
                {
                    startText = line;
                }
                else if (line.StartsWith("RRULE:", StringComparison.OrdinalIgnoreCase))
                {
                    ruleText = line;
                }
                else
                {
                    throw new ScheduleException("invalid_rrule", "无法识别的规则行：" + line);
                }
            }

            if (startText == null)
            {
                throw new ScheduleException("invalid_rrule", "缺少 DTSTART。");
            }

            if (ruleText == null)
            {
                throw new ScheduleException("invalid_rrule", "缺少 RRULE。");
            }

            DateTimeOffset start = ParseStart(startText);
            var parts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string body = ruleText.Substring(ruleText.IndexOf(':') + 1);
            string[] segments = body.Split(';');
            for (int i = 0; i < segments.Length; i++)
            {
                string segment = segments[i].Trim();
                if (segment.Length == 0)
                {
                    continue;
                }

                int equals = segment.IndexOf('=');
                if (equals <= 0 || equals == segment.Length - 1)
                {
                    throw new ScheduleException("invalid_rrule", "RRULE 片段格式不对：" + segment);
                }

                string key = segment.Substring(0, equals).Trim().ToUpperInvariant();
                string value = segment.Substring(equals + 1).Trim().ToUpperInvariant();
                if (parts.ContainsKey(key))
                {
                    throw new ScheduleException("invalid_rrule", "RRULE 字段重复：" + key);
                }

                parts[key] = value;
            }

            string frequency;
            if (!parts.TryGetValue("FREQ", out frequency))
            {
                throw new ScheduleException("invalid_rrule", "缺少 FREQ。");
            }

            if (frequency != "DAILY" && frequency != "WEEKLY" && frequency != "MONTHLY")
            {
                throw new ScheduleException(
                    "invalid_rrule",
                    "只支持 DAILY / WEEKLY / MONTHLY，收到：" + frequency
                        + "。一次性提醒请用 FREQ=DAILY;COUNT=1，并把 DTSTART 设为目标时间。");
            }

            foreach (string key in parts.Keys)
            {
                if (key != "FREQ" && key != "INTERVAL" && key != "BYDAY" && key != "BYHOUR"
                    && key != "BYMINUTE" && key != "BYTIME" && key != "COUNT" && key != "UNTIL")
                {
                    throw new ScheduleException(
                        "invalid_rrule",
                        "不支持的 RRULE 字段：" + key
                            + "（只支持 INTERVAL / BYDAY / BYHOUR / BYMINUTE / BYTIME / COUNT / UNTIL）。");
                }
            }

            int interval = ParseInt(parts, "INTERVAL", 1, 1, 365);
            int? count = parts.ContainsKey("COUNT") ? ParseInt(parts, "COUNT", 1, 1, MaxCount) : (int?)null;
            IReadOnlyList<TimeSpan> times;
            if (parts.ContainsKey("BYTIME"))
            {
                if (parts.ContainsKey("BYHOUR") || parts.ContainsKey("BYMINUTE"))
                {
                    throw new ScheduleException(
                        "invalid_rrule",
                        "BYTIME 不能与 BYHOUR / BYMINUTE 同时使用；要精确时刻列表就只用 BYTIME。");
                }

                times = ParseTimes(parts["BYTIME"]);
            }
            else
            {
                IReadOnlyList<int> hours = parts.ContainsKey("BYHOUR")
                    ? ParseIntList(parts, "BYHOUR", 0, 23)
                    : new[] { start.Hour };
                IReadOnlyList<int> minutes = parts.ContainsKey("BYMINUTE")
                    ? ParseIntList(parts, "BYMINUTE", 0, 59)
                    : new[] { start.Minute };
                times = BuildTimeGrid(hours, minutes);
            }

            var byDay = new List<DayOfWeek>();
            if (parts.ContainsKey("BYDAY"))
            {
                if (frequency != "WEEKLY")
                {
                    throw new ScheduleException("invalid_rrule", "BYDAY 只用于 WEEKLY。");
                }

                string[] days = parts["BYDAY"].Split(',');
                for (int i = 0; i < days.Length; i++)
                {
                    DayOfWeek day;
                    if (!TryParseDay(days[i], out day))
                    {
                        throw new ScheduleException("invalid_rrule", "无法识别的 BYDAY：" + days[i]);
                    }

                    if (!byDay.Contains(day))
                    {
                        byDay.Add(day);
                    }
                }
            }
            else if (frequency == "WEEKLY")
            {
                byDay.Add(start.DayOfWeek);
            }

            DateTimeOffset? until = null;
            if (parts.ContainsKey("UNTIL"))
            {
                string raw = parts["UNTIL"];
                DateTimeOffset parsed;
                if (!TryParseIcsTime(raw, out parsed))
                {
                    throw new ScheduleException("invalid_rrule", "无法识别的 UNTIL：" + raw);
                }

                if (parsed < start)
                {
                    throw new ScheduleException("invalid_rrule", "UNTIL 不能早于 DTSTART。");
                }

                until = parsed;
            }

            return new ScheduleRecurrence(start, frequency, interval, byDay, times, count, until);
        }

        /// <summary>严格晚于 <paramref name="after"/> 的下一次触发；没有后续时返回 null。</summary>
        public DateTimeOffset? NextAfter(DateTimeOffset after)
        {
            return Find(after, false);
        }

        /// <summary>不早于 <paramref name="after"/> 的下一次触发；用于“从现在开始”的第一次。</summary>
        public DateTimeOffset? FirstOnOrAfter(DateTimeOffset after)
        {
            return Find(after, true);
        }

        private DateTimeOffset? Find(DateTimeOffset after, bool inclusive)
        {
            if (Until.HasValue && after > Until.Value)
            {
                return null;
            }

            // COUNT 决定「还有没有下一次」，必须先知道这是第几次发生：最多 MaxCount 次，从 DTSTART 数即可。
            // 没有 COUNT 时不需要计数，直接按 after 估算周期下标，扫描量与任务建了多久无关——以前两件事
            // 共用同一个 1000 的上限，长期任务枚举到第 1001 次就返回 null，界面静默变成「已结束」。
            int firstPeriod = Count.HasValue ? 0 : Math.Max(0, EstimatePeriodIndex(after) - 1);
            try
            {
                foreach (DateTimeOffset occurrence in Enumerate(firstPeriod))
                {
                    if (inclusive ? occurrence >= after : occurrence > after)
                    {
                        return occurrence;
                    }
                }
            }
            catch (ArgumentOutOfRangeException)
            {
                // after 已经远到 DateTime 表示不了（估算出来的周期下标越界），按没有下一次处理。
                return null;
            }

            return null;
        }

        /// <summary>
        /// <paramref name="after"/> 大致落在第几个周期（0 = DTSTART 所在周期）。只用于跳过前缀，
        /// 有意少算一个周期，最终是否算「下一次」仍由 <see cref="Enumerate"/> 的结果过滤决定。
        /// </summary>
        private int EstimatePeriodIndex(DateTimeOffset after)
        {
            if (after <= Start)
            {
                return 0;
            }

            if (Frequency == "DAILY")
            {
                return (after.Date - Start.Date).Days / Interval;
            }

            if (Frequency == "WEEKLY")
            {
                // 周期以周一为界（见 Period）：两边都先退到所在周的周一，再换算成周数。
                DateTime afterWeek = after.Date.AddDays(-(((int)after.DayOfWeek + 6) % 7));
                DateTime startWeek = Start.Date.AddDays(-(((int)Start.DayOfWeek + 6) % 7));
                return Math.Max(0, (afterWeek - startWeek).Days / 7) / Interval;
            }

            int months = ((after.Year - Start.Year) * 12) + after.Month - Start.Month;
            return Math.Max(0, months) / Interval;
        }

        private IEnumerable<DateTimeOffset> Enumerate(int firstPeriod)
        {
            int produced = 0;
            for (int periods = firstPeriod; periods < firstPeriod + MaxScanPeriods; periods++)
            {
                List<DateTimeOffset> batch = Period(periods);
                for (int i = 0; i < batch.Count; i++)
                {
                    DateTimeOffset occurrence = batch[i];
                    if (occurrence < Start)
                    {
                        continue;
                    }

                    if (Until.HasValue && occurrence > Until.Value)
                    {
                        yield break;
                    }

                    yield return occurrence;
                    produced++;
                    if (Count.HasValue && produced >= Count.Value)
                    {
                        yield break;
                    }
                }
            }
        }

        private List<DateTimeOffset> Period(int periodIndex)
        {
            var list = new List<DateTimeOffset>();
            if (Frequency == "DAILY")
            {
                DateTime date = Start.Date.AddDays(periodIndex * Interval);
                AppendTimes(list, date);
                return list;
            }

            if (Frequency == "WEEKLY")
            {
                DateTime weekStart = Start.Date.AddDays(-(((int)Start.DayOfWeek + 6) % 7))
                    .AddDays(periodIndex * 7 * Interval);
                for (int offset = 0; offset < 7; offset++)
                {
                    DateTime date = weekStart.AddDays(offset);
                    if (ContainsDay(ByDay, date.DayOfWeek))
                    {
                        AppendTimes(list, date);
                    }
                }

                return list;
            }

            DateTime firstOfMonth = new DateTime(Start.Year, Start.Month, 1).AddMonths(periodIndex * Interval);
            int day = Math.Min(Start.Day, DateTime.DaysInMonth(firstOfMonth.Year, firstOfMonth.Month));
            AppendTimes(list, firstOfMonth.AddDays(day - 1));
            return list;
        }

        /// <summary>把该周期的全部时刻按时间顺序追加到同一周期里。</summary>
        private void AppendTimes(List<DateTimeOffset> list, DateTime date)
        {
            for (int i = 0; i < Times.Count; i++)
            {
                list.Add(At(date, Times[i].Hours, Times[i].Minutes));
            }
        }

        private DateTimeOffset At(DateTime date, int hour, int minute)
        {
            DateTime local = new DateTime(date.Year, date.Month, date.Day, hour, minute, 0, DateTimeKind.Unspecified);
            return new DateTimeOffset(local, Start.Offset);
        }

        private static bool ContainsDay(IReadOnlyList<DayOfWeek> days, DayOfWeek day)
        {
            for (int i = 0; i < days.Count; i++)
            {
                if (days[i] == day)
                {
                    return true;
                }
            }

            return false;
        }

        private static DateTimeOffset ParseStart(string line)
        {
            int colon = line.IndexOf(':');
            if (colon < 0)
            {
                throw new ScheduleException("invalid_rrule", "DTSTART 缺少时间：`DTSTART:20260101T090000`。");
            }

            string head = line.Substring(0, colon);
            string raw = line.Substring(colon + 1).Trim();
            string tzid = null;
            int semicolon = head.IndexOf(';');
            if (semicolon > 0)
            {
                string[] parameters = head.Substring(semicolon + 1).Split(';');
                for (int i = 0; i < parameters.Length; i++)
                {
                    int equals = parameters[i].IndexOf('=');
                    if (equals <= 0)
                    {
                        continue;
                    }

                    if (string.Equals(
                        parameters[i].Substring(0, equals).Trim(),
                        "TZID",
                        StringComparison.OrdinalIgnoreCase))
                    {
                        tzid = parameters[i].Substring(equals + 1).Trim().Trim('"');
                    }
                }
            }

            DateTimeOffset parsed;
            if (!TryParseIcsTime(raw, out parsed))
            {
                throw new ScheduleException("invalid_rrule", "无法识别 DTSTART 时间：" + raw);
            }

            bool explicitUtc = raw.EndsWith("Z", StringComparison.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(tzid) || explicitUtc)
            {
                return parsed.ToLocalTime();
            }

            // DTSTART 带 TZID 时按该时区解释墙上时间；以前直接 ToLocalTime() 会把
            // Asia/Tokyo 的 09:00 当成北京时间 09:00，静默差一小时。
            TimeZoneInfo zone;
            if (!ScheduleTimeZones.TryResolve(tzid, out zone))
            {
                throw new ScheduleException(
                    "invalid_rrule",
                    "无法识别时区：" + tzid + "。可用 " + ScheduleTimeZones.DescribeSupported()
                        + "；也可以省略 TZID（按本机时区），或把时间改成 UTC（末尾加 Z）。");
            }

            DateTime wall = DateTime.SpecifyKind(parsed.DateTime, DateTimeKind.Unspecified);
            DateTime utcTime;
            try
            {
                utcTime = TimeZoneInfo.ConvertTimeToUtc(wall, zone);
            }
            catch (ArgumentException)
            {
                throw new ScheduleException(
                    "invalid_rrule",
                    "DTSTART 在 " + tzid + " 里不存在（夏令时跳变）：" + raw);
            }

            return new DateTimeOffset(utcTime, TimeSpan.Zero).ToLocalTime();
        }

        private static bool TryParseIcsTime(string raw, out DateTimeOffset value)
        {
            value = default(DateTimeOffset);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            bool utc = raw.EndsWith("Z", StringComparison.OrdinalIgnoreCase);
            string body = utc ? raw.Substring(0, raw.Length - 1) : raw;
            string[] formats =
            {
                "yyyyMMdd'T'HHmmss",
                "yyyyMMdd'T'HHmm",
                "yyyy-MM-dd'T'HH:mm:ss",
                "yyyy-MM-dd'T'HH:mm"
            };

            DateTime parsed;
            if (DateTime.TryParseExact(
                body,
                formats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out parsed))
            {
                value = utc
                    ? new DateTimeOffset(DateTime.SpecifyKind(parsed, DateTimeKind.Utc))
                    : new DateTimeOffset(parsed, TimeZoneInfo.Local.GetUtcOffset(parsed));
                return true;
            }

            if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out value))
            {
                return true;
            }

            return false;
        }

        /// <summary>
        /// 解析 BYTIME 的精确时刻列表（MiaoWu 扩展）：<c>BYTIME=09:30,10:00,13:00</c>。
        /// 用于「一天里只在任意几个时点运行」——BYHOUR × BYMINUTE 的网格表达不了这种集合。
        /// </summary>
        private static IReadOnlyList<TimeSpan> ParseTimes(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                throw new ScheduleException("invalid_rrule", "BYTIME 不能为空。");
            }

            var values = new List<TimeSpan>();
            string[] segments = raw.Split(',');
            for (int i = 0; i < segments.Length; i++)
            {
                string segment = segments[i].Trim();
                int hour;
                int minute;
                if (!TryParseTimeOfDay(segment, out hour, out minute))
                {
                    throw new ScheduleException(
                        "invalid_rrule",
                        "BYTIME 必须是 HH:mm 形式的时刻列表（逗号分隔，00:00–23:59），收到：" + raw + "。");
                }

                var time = new TimeSpan(hour, minute, 0);
                if (!values.Contains(time))
                {
                    values.Add(time);
                }
            }

            values.Sort();
            return values;
        }

        private static bool TryParseTimeOfDay(string text, out int hour, out int minute)
        {
            hour = 0;
            minute = 0;
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            string[] parts = text.Split(':');
            if (parts.Length == 2)
            {
                return int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out hour)
                    && int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out minute)
                    && hour >= 0 && hour <= 23
                    && minute >= 0 && minute <= 59;
            }

            // 也接受 0930 / 930 这种紧凑写法。
            string digits = text.Trim();
            if (digits.Length == 3 || digits.Length == 4)
            {
                string h = digits.Substring(0, digits.Length - 2);
                string m = digits.Substring(digits.Length - 2);
                return int.TryParse(h, NumberStyles.Integer, CultureInfo.InvariantCulture, out hour)
                    && int.TryParse(m, NumberStyles.Integer, CultureInfo.InvariantCulture, out minute)
                    && hour >= 0 && hour <= 23
                    && minute >= 0 && minute <= 59;
            }

            return false;
        }

        /// <summary>BYHOUR × BYMINUTE 的笛卡尔积，按时间排序。</summary>
        private static IReadOnlyList<TimeSpan> BuildTimeGrid(
            IReadOnlyList<int> hours,
            IReadOnlyList<int> minutes)
        {
            var values = new List<TimeSpan>();
            for (int h = 0; h < hours.Count; h++)
            {
                for (int m = 0; m < minutes.Count; m++)
                {
                    var time = new TimeSpan(hours[h], minutes[m], 0);
                    if (!values.Contains(time))
                    {
                        values.Add(time);
                    }
                }
            }

            values.Sort();
            return values;
        }

        /// <summary>
        /// 解析逗号分隔的整数列表（BYHOUR / BYMINUTE）。升序、去重；空项与越界都按 invalid_rrule 拒绝。
        /// </summary>
        private static IReadOnlyList<int> ParseIntList(
            IDictionary<string, string> parts,
            string key,
            int min,
            int max)
        {
            string raw;
            if (!parts.TryGetValue(key, out raw) || string.IsNullOrWhiteSpace(raw))
            {
                throw new ScheduleException("invalid_rrule", key + " 不能为空。");
            }

            var values = new List<int>();
            string[] segments = raw.Split(',');
            for (int i = 0; i < segments.Length; i++)
            {
                string segment = segments[i].Trim();
                int value;
                if (!int.TryParse(segment, NumberStyles.Integer, CultureInfo.InvariantCulture, out value)
                    || value < min
                    || value > max)
                {
                    throw new ScheduleException(
                        "invalid_rrule",
                        key + " 必须是 " + min + "–" + max + " 的整数（可用逗号列多个），收到：" + raw + "。");
                }

                if (!values.Contains(value))
                {
                    values.Add(value);
                }
            }

            values.Sort();
            return values;
        }

        private static int ParseInt(
            IDictionary<string, string> parts,
            string key,
            int fallback,
            int min,
            int max)
        {
            string raw;
            if (!parts.TryGetValue(key, out raw))
            {
                return fallback;
            }

            int value;
            if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value)
                || value < min
                || value > max)
            {
                throw new ScheduleException(
                    "invalid_rrule",
                    key + " 必须是 " + min + "–" + max + " 的整数，收到：" + raw + "。");
            }

            return value;
        }

        private static bool TryParseDay(string raw, out DayOfWeek day)
        {
            switch ((raw ?? string.Empty).Trim().ToUpperInvariant())
            {
                case "MO": day = DayOfWeek.Monday; return true;
                case "TU": day = DayOfWeek.Tuesday; return true;
                case "WE": day = DayOfWeek.Wednesday; return true;
                case "TH": day = DayOfWeek.Thursday; return true;
                case "FR": day = DayOfWeek.Friday; return true;
                case "SA": day = DayOfWeek.Saturday; return true;
                case "SU": day = DayOfWeek.Sunday; return true;
                default: day = DayOfWeek.Monday; return false;
            }
        }

        /// <summary>人读摘要，用于日程列表与工具返回。</summary>
        public string Describe()
        {
            string span = Frequency == "DAILY"
                ? (Interval == 1 ? "每天" : "每 " + Interval + " 天")
                : Frequency == "WEEKLY"
                    ? (Interval == 1 ? "每周" : "每 " + Interval + " 周")
                    : (Interval == 1 ? "每月" : "每 " + Interval + " 个月");

            string time = DescribeTimes();
            if (Frequency == "WEEKLY")
            {
                var names = new List<string>();
                string[] week = { "日", "一", "二", "三", "四", "五", "六" };
                for (int i = 0; i < ByDay.Count; i++)
                {
                    names.Add("周" + week[(int)ByDay[i]]);
                }

                if (names.Count > 0)
                {
                    span += " " + string.Join("、", names.ToArray());
                }
            }

            span += " " + time;
            if (Count.HasValue)
            {
                span += "，共 " + Count.Value + " 次";
            }
            else if (Until.HasValue)
            {
                span += "，到 " + Until.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            }

            return span;
        }

        /// <summary>摘要里的时刻：单个时刻写成 HH:mm，多时刻按“、”连接（超过 12 个折叠）。</summary>
        private string DescribeTimes()
        {
            int total = Times.Count;
            if (total == 1)
            {
                return FormatTimeOfDay(Times[0]);
            }

            var parts = new List<string>();
            for (int i = 0; i < Times.Count && i < 12; i++)
            {
                parts.Add(FormatTimeOfDay(Times[i]));
            }

            string text = string.Join("、", parts.ToArray());
            return Times.Count > 12 ? text + " 等 " + total + " 个时刻" : text;
        }

        private static string FormatTimeOfDay(TimeSpan time)
        {
            return time.Hours.ToString("00", CultureInfo.InvariantCulture)
                + ":" + time.Minutes.ToString("00", CultureInfo.InvariantCulture);
        }
    }
}
