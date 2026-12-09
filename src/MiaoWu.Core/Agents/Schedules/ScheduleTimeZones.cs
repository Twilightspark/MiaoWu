using System;
using System.Collections.Generic;

namespace MiaoWu.Core.Agents.Schedules
{
    /// <summary>
    /// DTSTART 的 TZID 解析：.NET Framework 只认 Windows 时区名（如 China Standard Time），
    /// 而模型与人习惯写 IANA 名（如 Asia/Shanghai）。这里先把常用 IANA 名映射到 Windows 名，
    /// 再交给 <see cref="TimeZoneInfo.FindSystemTimeZoneById(string)"/>；原生 Windows 名照旧可用。
    /// </summary>
    public static class ScheduleTimeZones
    {
        private static readonly Dictionary<string, string> IanaToWindows =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "UTC", "UTC" },
                { "Etc/UTC", "UTC" },
                { "Etc/GMT", "UTC" },
                { "Asia/Shanghai", "China Standard Time" },
                { "Asia/Chongqing", "China Standard Time" },
                { "Asia/Harbin", "China Standard Time" },
                { "Asia/Macau", "China Standard Time" },
                { "Asia/Hong_Kong", "Hong Kong Standard Time" },
                { "Asia/Taipei", "Taipei Standard Time" },
                { "Asia/Tokyo", "Tokyo Standard Time" },
                { "Asia/Seoul", "Korea Standard Time" },
                { "Asia/Singapore", "Singapore Standard Time" },
                { "Asia/Kuala_Lumpur", "Singapore Standard Time" },
                { "Asia/Bangkok", "SE Asia Standard Time" },
                { "Asia/Jakarta", "SE Asia Standard Time" },
                { "Asia/Kolkata", "India Standard Time" },
                { "Asia/Calcutta", "India Standard Time" },
                { "Asia/Dubai", "Arabian Standard Time" },
                { "Asia/Karachi", "Pakistan Standard Time" },
                { "Europe/London", "GMT Standard Time" },
                { "Europe/Dublin", "GMT Standard Time" },
                { "Europe/Lisbon", "GMT Standard Time" },
                { "Europe/Paris", "Romance Standard Time" },
                { "Europe/Madrid", "Romance Standard Time" },
                { "Europe/Berlin", "W. Europe Standard Time" },
                { "Europe/Amsterdam", "W. Europe Standard Time" },
                { "Europe/Brussels", "W. Europe Standard Time" },
                { "Europe/Rome", "W. Europe Standard Time" },
                { "Europe/Zurich", "W. Europe Standard Time" },
                { "Europe/Moscow", "Russian Standard Time" },
                { "Europe/Istanbul", "Turkey Standard Time" },
                { "America/New_York", "Eastern Standard Time" },
                { "America/Toronto", "Eastern Standard Time" },
                { "America/Chicago", "Central Standard Time" },
                { "America/Denver", "Mountain Standard Time" },
                { "America/Los_Angeles", "Pacific Standard Time" },
                { "America/Vancouver", "Pacific Standard Time" },
                { "America/Sao_Paulo", "E. South America Standard Time" },
                { "Australia/Sydney", "AUS Eastern Standard Time" },
                { "Australia/Melbourne", "AUS Eastern Standard Time" },
                { "Australia/Brisbane", "E. Australia Standard Time" },
                { "Pacific/Auckland", "New Zealand Standard Time" },
                { "Africa/Cairo", "Egypt Standard Time" },
                { "Africa/Johannesburg", "South Africa Standard Time" }
            };

        /// <summary>解析 TZID：先按 IANA 名映射，再按 Windows 时区名查找。</summary>
        public static bool TryResolve(string tzid, out TimeZoneInfo zone)
        {
            zone = null;
            if (string.IsNullOrWhiteSpace(tzid))
            {
                return false;
            }

            string trimmed = tzid.Trim();
            string windowsId;
            if (IanaToWindows.TryGetValue(trimmed, out windowsId))
            {
                return TryFind(windowsId, out zone);
            }

            return TryFind(trimmed, out zone);
        }

        /// <summary>报错时给出的可写时区清单（只列常用项，避免错误信息过长）。</summary>
        public static string DescribeSupported()
        {
            return "常用 IANA 时区（如 Asia/Shanghai、Asia/Tokyo、Europe/London）或 Windows 时区名（如 China Standard Time）";
        }

        private static bool TryFind(string id, out TimeZoneInfo zone)
        {
            try
            {
                zone = TimeZoneInfo.FindSystemTimeZoneById(id);
                return zone != null;
            }
            catch (TimeZoneNotFoundException)
            {
                zone = null;
                return false;
            }
            catch (InvalidTimeZoneException)
            {
                zone = null;
                return false;
            }
        }
    }
}
