using System;

namespace MiaoWu.Core.Pets
{
    /// <summary>
    /// 动作包 id 的白名单规则：小写字母、数字与连字符，不以连字符开头或结尾，最长 64。
    /// 这个 id 会直接变成 <c>用户目录\.miaowu\pets\{id}</c> 的目录名，所以不接受
    /// 分隔符、盘符、<c>..</c> 或任何大小写变体——同一个包在大小写不敏感的文件系统上
    /// 必须是同一个目录。
    /// </summary>
    public static class PetPackIds
    {
        public const int MaxLength = 64;

        public static bool IsValid(string id)
        {
            if (string.IsNullOrWhiteSpace(id) || id.Length > MaxLength)
            {
                return false;
            }

            for (int i = 0; i < id.Length; i++)
            {
                char c = id[i];
                bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-';
                if (!ok)
                {
                    return false;
                }
            }

            return id[0] != '-' && id[id.Length - 1] != '-';
        }
    }
}
