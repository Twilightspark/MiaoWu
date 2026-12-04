using System;
using System.Collections.Generic;
using System.IO;

namespace MiaoWu.Core.Workspaces
{
    /// <summary>
    /// Windows 文件名规则：非法字符（含控制字符）、保留设备名、仅用于命名规范化。
    /// 文件重命名与发布资产本地命名共用一份，避免两处名单各漏一项
    /// （以前 <see cref="FileEditPolicy"/> 漏了控制字符，<see cref="Updates.UpdateAssets"/>
    /// 又自己维护了一份保留名）。
    /// </summary>
    public static class FileNameRules
    {
        /// <summary>Windows 文件名里不允许出现的字符（不含控制字符，后者单独判断）。</summary>
        private static readonly char[] InvalidChars = { '<', '>', ':', '"', '/', '\\', '|', '?', '*' };

        /// <summary>保留设备名（比较时不区分大小写，且只看主干、忽略扩展名）。</summary>
        private static readonly HashSet<string> ReservedNames = new HashSet<string>(
            new[]
            {
                "CON", "PRN", "AUX", "NUL",
                "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
                "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
            },
            StringComparer.OrdinalIgnoreCase);

        /// <summary>是否非法文件名字符：控制字符与 <c>&lt; &gt; : " / \ | ? *</c>。</summary>
        public static bool IsInvalidChar(char c)
        {
            return c < 32 || Array.IndexOf(InvalidChars, c) >= 0;
        }

        /// <summary>是否系统保留设备名（只看主干，忽略扩展名）。</summary>
        public static bool IsReservedName(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return false;
            }

            return ReservedNames.Contains(Path.GetFileNameWithoutExtension(name));
        }

        /// <summary>名字里是否含任意非法字符。</summary>
        public static bool ContainsInvalidChar(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return false;
            }

            for (int i = 0; i < name.Length; i++)
            {
                if (IsInvalidChar(name[i]))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
