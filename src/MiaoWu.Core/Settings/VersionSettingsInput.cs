using System;
using System.Collections.Generic;
using System.Globalization;

namespace MiaoWu.Core.Settings
{
    /// <summary>
    /// 设置页「工作区」组两个数字输入的范围与解析。UI 与单测共用同一份规则，
    /// 避免页面里再写一套魔法数字。
    /// </summary>
    /// <remarks>
    /// 「自动保存间隔」的输入允许 5–120 分钟，但 <see cref="WorkspaceVersionSettings.Normalize"/>
    /// 当前的夹取上限更低（60）：超出部分保存后由设置页把夹取后的真实值写回输入框并提示，
    /// 不做静默改写。上限以后放宽时只需要改这里的常量。
    /// </remarks>
    public static class VersionSettingsInput
    {
        public const int MinIntervalMinutes = 5;
        public const int MaxIntervalMinutes = 120;
        public const int MinMaxSnapshots = 50;
        public const int MaxMaxSnapshots = 2000;

        /// <summary>
        /// 解析一个闭区间内的整数：前后空白忽略、不接受小数 / 千分位 / 单位后缀，
        /// 空串、越界与非数字都返回 <c>false</c>（调用方回退成当前配置值并提示）。
        /// </summary>
        public static bool TryParse(string text, int min, int max, out int value)
        {
            value = 0;
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            int parsed;
            if (!int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
            {
                return false;
            }

            if (parsed < min || parsed > max)
            {
                return false;
            }

            value = parsed;
            return true;
        }
    }

    /// <summary>
    /// 设置页「磁盘上限」下拉的档位：1 / 2 / 5 / 10 GB。
    /// 配置里允许任意字节数（Normalize 夹在 256 MB–20 GB），下拉只提供四档，
    /// 打开设置时把当前值折算到最近的档位显示。
    /// </summary>
    public static class VersionStorageSizes
    {
        /// <summary>下拉里的档位（GB），按从小到大排列。</summary>
        public static readonly IReadOnlyList<int> Gigabytes = new[] { 1, 2, 5, 10 };

        /// <summary>GB → 字节；非正数返回 0，由调用方决定是否回退默认值。</summary>
        public static long ToBytes(int gigabytes)
        {
            if (gigabytes <= 0)
            {
                return 0;
            }

            return gigabytes * 1024L * 1024L * 1024L;
        }

        /// <summary>
        /// 字节 → 最接近的档位（绝对值相同取较小档）。配置里是 3 GB 这类中间值时，
        /// 下拉显示 2 GB；用户不碰它就不会回写，避免只看一眼设置页就改掉配置。
        /// </summary>
        public static int NearestGigabytes(long bytes)
        {
            int best = Gigabytes[0];
            long bestDistance = long.MaxValue;
            foreach (int gigabytes in Gigabytes)
            {
                long distance = Math.Abs(bytes - ToBytes(gigabytes));
                if (distance < bestDistance)
                {
                    best = gigabytes;
                    bestDistance = distance;
                }
            }

            return best;
        }
    }
}
