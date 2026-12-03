using System;
using System.Text.RegularExpressions;

namespace MiaoWu.Core.Knowledge
{
    /// <summary>
    /// 编译前的最小脱敏：把常见的密钥 / 令牌 / 私钥 / 密码赋值替换成占位符，避免原样发给模型。
    /// 不追求覆盖全部格式——知识库本身不加密，用户仍应把真正的机密文件排除在外。
    /// </summary>
    public static class KnowledgeRedactor
    {
        private static readonly Regex PrivateKey = new Regex(
            "-----BEGIN [A-Z ]*PRIVATE KEY-----[\\s\\S]*?-----END [A-Z ]*PRIVATE KEY-----",
            RegexOptions.Compiled);

        private static readonly Regex Assignments = new Regex(
            @"(?i)\b(api[_-]?key|access[_-]?key|secret|token|password|passwd|pwd)\b\s*[:=]\s*[""']?[^\s""',;]{6,}",
            RegexOptions.Compiled);

        private static readonly Regex CommonTokens = new Regex(
            @"\b(sk-[A-Za-z0-9]{16,}|ghp_[A-Za-z0-9]{20,}|AKIA[0-9A-Z]{16}|xox[baprs]-[A-Za-z0-9-]{10,})\b",
            RegexOptions.Compiled);

        /// <summary>返回脱敏后的文本；<paramref name="redacted"/> 表示是否命中。</summary>
        public static string Redact(string text, out bool redacted)
        {
            redacted = false;
            if (string.IsNullOrEmpty(text))
            {
                return text ?? string.Empty;
            }

            string value = text;
            value = Replace(PrivateKey, value, ref redacted, "[已脱敏：私钥]");
            value = Replace(Assignments, value, ref redacted, "[已脱敏：凭据]");
            value = Replace(CommonTokens, value, ref redacted, "[已脱敏：令牌]");
            return value;
        }

        private static string Replace(Regex pattern, string text, ref bool redacted, string replacement)
        {
            if (!pattern.IsMatch(text))
            {
                return text;
            }

            redacted = true;
            return pattern.Replace(text, replacement);
        }
    }
}
