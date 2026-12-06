using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace MiaoWu.Core.Agents.Subagents
{
    /// <summary>
    /// 子智能体名字规则（对齐 DSH）：1–32 个小写字母 / 数字 / 连字符，字母开头，
    /// 且不能占用根名 <c>lead</c>。名字在准入时同步预留，永不回收、永不复用。
    /// </summary>
    public static class SubagentNames
    {
        public const string Root = "lead";

        public const int MaxLength = 32;

        /// <summary>名字是否合法（不含路径拼装）。</summary>
        public static bool IsValid(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return false;
            }

            if (name.Length > MaxLength)
            {
                return false;
            }

            char first = name[0];
            if (first < 'a' || first > 'z')
            {
                return false;
            }

            if (string.Equals(name, Root, StringComparison.Ordinal))
            {
                return false;
            }

            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                bool ok = (c >= 'a' && c <= 'z')
                    || (c >= '0' && c <= '9')
                    || c == '-';
                if (!ok)
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>在已占用集合之外取第一个 <c>agent-N</c>（N 从 1 起，跳过 <c>lead</c>）。</summary>
        public static string NextDefault(ISet<string> taken)
        {
            var used = taken ?? new HashSet<string>(StringComparer.Ordinal);
            for (int n = 1; n < 100000; n++)
            {
                string candidate = "agent-" + n.ToString(CultureInfo.InvariantCulture);
                if (!used.Contains(candidate))
                {
                    return candidate;
                }
            }

            // 理论上不可达；返回一个仍满足命名规则的名字，避免上层拿到空串。
            return "agent-" + Guid.NewGuid().ToString("N").Substring(0, 8);
        }

        /// <summary>
        /// 完整路径名：根是 <c>lead</c>；子级是「从根起的斜杠路径」——**不带 <c>lead/</c> 前缀**
        /// （与 DSH 一致：<c>reviewer</c>、<c>reviewer/checker</c>）。父名就是根名时直接返回自身名。
        /// </summary>
        public static string FullPath(string parentFullName, string self)
        {
            string name = string.IsNullOrWhiteSpace(self) ? string.Empty : self.Trim();
            string parent = string.IsNullOrWhiteSpace(parentFullName)
                ? string.Empty
                : parentFullName.Trim();
            if (parent.Length == 0)
            {
                return name;
            }

            if (string.Equals(parent, Root, StringComparison.Ordinal))
            {
                // 根名不作为前缀：直接子级就是它的单段名字。
                return name.Length == 0 ? parent : name;
            }

            if (name.Length == 0)
            {
                return parent;
            }

            return parent + "/" + name;
        }

        /// <summary>完整路径的最后一段（界面在窄栏里只显示它）。</summary>
        public static string LastSegment(string fullPath)
        {
            if (string.IsNullOrEmpty(fullPath))
            {
                return string.Empty;
            }

            int index = fullPath.LastIndexOf('/');
            return index < 0 ? fullPath : fullPath.Substring(index + 1);
        }

        /// <summary>完整路径的深度：<c>lead</c>（根）为 0，<c>reviewer</c> 为 1。</summary>
        public static int DepthOf(string fullPath)
        {
            if (string.IsNullOrEmpty(fullPath))
            {
                return 0;
            }

            if (string.Equals(fullPath, Root, StringComparison.Ordinal))
            {
                return 0;
            }

            int depth = 1;
            for (int i = 0; i < fullPath.Length; i++)
            {
                if (fullPath[i] == '/')
                {
                    depth++;
                }
            }

            return depth;
        }

        /// <summary>把任意文本清洗成一个可用的名字片段（用于从 label 推导名字）。</summary>
        public static string Slug(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return string.Empty;
            }

            var builder = new StringBuilder();
            bool lastDash = false;
            foreach (char raw in text.Trim().ToLowerInvariant())
            {
                char c = raw;
                bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');
                if (ok)
                {
                    builder.Append(c);
                    lastDash = false;
                }
                else if (!lastDash && builder.Length > 0)
                {
                    builder.Append('-');
                    lastDash = true;
                }

                if (builder.Length >= MaxLength)
                {
                    break;
                }
            }

            string value = builder.ToString().Trim('-');
            if (value.Length > 0 && (value[0] < 'a' || value[0] > 'z'))
            {
                value = "a-" + value;
            }

            return value.Length > MaxLength ? value.Substring(0, MaxLength) : value;
        }
    }
}
