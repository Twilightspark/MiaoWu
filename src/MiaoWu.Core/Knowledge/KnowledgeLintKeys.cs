using System;
using System.Text;

namespace MiaoWu.Core.Knowledge
{
    /// <summary>
    /// 体检忽略项的稳定键：<c>页面id|规则代码|发现正文</c>。
    /// 页面、服务与持久化文件共用同一份算法，忽略一条发现后重启仍然匹配。
    /// 兼容旧键：<c>页面id|规则代码</c>（整页忽略该规则）与裸规则代码（全库忽略该规则）。
    /// </summary>
    public static class KnowledgeLintKeys
    {
        /// <summary>一条发现的精确键。</summary>
        public static string For(KnowledgeLintFinding finding)
        {
            if (finding == null)
            {
                return string.Empty;
            }

            return For(finding.PageId, finding.Code, finding.Detail);
        }

        /// <summary>用发现的三段内容拼精确键；正文会先做空白归一化。</summary>
        public static string For(string pageId, string code, string detail)
        {
            return (pageId ?? string.Empty).Trim()
                + "|" + (code ?? string.Empty).Trim()
                + "|" + NormalizeDetail(detail);
        }

        /// <summary>
        /// 忽略集合里是否有命中这条发现的键：精确键优先，其次整页规则键，最后全库规则键。
        /// </summary>
        public static bool Matches(string key, KnowledgeLintFinding finding)
        {
            if (string.IsNullOrEmpty(key) || finding == null)
            {
                return false;
            }

            if (string.Equals(key, For(finding), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string pageRule = (finding.PageId ?? string.Empty).Trim()
                + "|" + (finding.Code ?? string.Empty).Trim();
            if (string.Equals(key, pageRule, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return string.Equals(key, (finding.Code ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>把多行正文压成单行，避免同一发现因换行差异生成不同键。</summary>
        public static string NormalizeDetail(string detail)
        {
            if (string.IsNullOrEmpty(detail))
            {
                return string.Empty;
            }

            var builder = new StringBuilder(detail.Length);
            bool pendingSpace = false;
            foreach (char ch in detail)
            {
                if (char.IsWhiteSpace(ch))
                {
                    pendingSpace = builder.Length > 0;
                    continue;
                }

                if (pendingSpace)
                {
                    builder.Append(' ');
                    pendingSpace = false;
                }

                builder.Append(ch);
            }

            return builder.ToString();
        }
    }
}
