using System;
using System.Globalization;
using MiaoWu.Infrastructure.Json;

namespace MiaoWu.Infrastructure.Versions
{
    /// <summary>
    /// 版本历史两份 JSON 存储（<c>index.json</c> 与快照清单头）共用的读值助手。
    /// </summary>
    /// <remarks>
    /// 两处原先各写一套 <c>GetString / GetInt / GetLong / GetBoolean</c> 与时间戳格式，
    /// 字段缺失或类型不符时的兜底行为必须完全一致，否则同一份数据换个读取入口就会得到不同结果。
    /// 新增读取约定请只改这里。
    /// </remarks>
    internal static class VersionJson
    {
        /// <summary>把可空字符串写成 JSON 值（null → JSON null）。</summary>
        public static JsonValue StringValue(string value)
        {
            return value == null ? JsonValue.Null : JsonValue.From(value);
        }

        /// <summary>读字符串字段；缺失或不是字符串时返回 <c>null</c>。</summary>
        public static string GetString(JsonValue node, string name)
        {
            JsonValue value = node == null ? null : node.Get(name);
            return value == null || value.Kind != JsonKind.String ? null : value.AsString();
        }

        /// <summary>读整数字段；缺失或不是数字时返回兜底值。</summary>
        public static int GetInt(JsonValue node, string name, int fallback)
        {
            JsonValue value = node == null ? null : node.Get(name);
            return value == null || value.Kind != JsonKind.Number ? fallback : value.AsInt(fallback);
        }

        /// <summary>读长整数字段；缺失或不是数字时返回兜底值。</summary>
        public static long GetLong(JsonValue node, string name, long fallback)
        {
            JsonValue value = node == null ? null : node.Get(name);
            return value == null || value.Kind != JsonKind.Number ? fallback : value.AsLong(fallback);
        }

        /// <summary>读布尔字段；缺失或不是布尔时返回兜底值。</summary>
        public static bool GetBoolean(JsonValue node, string name, bool fallback)
        {
            JsonValue value = node == null ? null : node.Get(name);
            return value == null || value.Kind != JsonKind.Boolean ? fallback : value.AsBoolean(fallback);
        }

        /// <summary>读毫秒精度时间戳（<c>yyyy-MM-ddTHH:mm:ss.fffZ</c>）。</summary>
        public static DateTimeOffset ParseTimestamp(JsonValue node, DateTimeOffset fallback)
        {
            if (node == null || node.Kind != JsonKind.String)
            {
                return fallback;
            }

            DateTimeOffset parsed;
            return DateTimeOffset.TryParse(
                node.AsString(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out parsed)
                ? parsed
                : fallback;
        }

        /// <summary>
        /// 读快照条目的完整精度时间戳。字符串是当前格式（round-trip）；
        /// 数字是旧清单里的 Ticks（精度已丢，但按 UTC 仍可读）。
        /// </summary>
        public static DateTimeOffset ParseEntryTimestamp(JsonValue node)
        {
            if (node == null || node.Kind == JsonKind.Null)
            {
                return DateTimeOffset.MinValue;
            }

            if (node.Kind == JsonKind.String)
            {
                DateTimeOffset parsed;
                return DateTimeOffset.TryParse(
                    node.AsString(),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind | DateTimeStyles.AdjustToUniversal,
                    out parsed)
                    ? parsed.ToUniversalTime()
                    : DateTimeOffset.MinValue;
            }

            long ticks = node.Kind == JsonKind.Number ? node.AsLong(0) : 0;
            try
            {
                return ticks > 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : DateTimeOffset.MinValue;
            }
            catch (ArgumentOutOfRangeException)
            {
                return DateTimeOffset.MinValue;
            }
        }

        /// <summary>毫秒精度时间戳文本（索引与清单头沿用同一格式）。</summary>
        public static string FormatTimestamp(DateTimeOffset value)
        {
            return value.ToUniversalTime().ToString(
                "yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
                CultureInfo.InvariantCulture);
        }

        /// <summary>条目时间戳：完整 round-trip 格式，保证与磁盘 <c>LastWriteTimeUtc</c> 的 tick 相等。</summary>
        public static string FormatFullTimestamp(DateTimeOffset value)
        {
            return value.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
        }
    }
}
