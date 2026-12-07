using System;

namespace MiaoWu.Core.Settings
{
    /// <summary>
    /// 系统语言（<c>ui.language</c>）：<c>zh</c> / <c>en</c>。当前只有中文文案真正落地，
    /// 英文仍是开发中；子智能体的完成通知语言跟随这里，不再单独配置。
    /// </summary>
    public static class UiLanguage
    {
        public const string Chinese = "zh";
        public const string English = "en";

        /// <summary>非法 / 缺失值一律回落中文。</summary>
        public static string Normalize(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return Chinese;
            }

            return string.Equals(value.Trim(), English, StringComparison.OrdinalIgnoreCase)
                ? English
                : Chinese;
        }
    }
}
