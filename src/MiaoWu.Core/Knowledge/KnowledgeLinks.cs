using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace MiaoWu.Core.Knowledge
{
    /// <summary>一条 wiki 内链。</summary>
    public sealed class KnowledgeLink
    {
        public KnowledgeLink(string id, string label, string section)
        {
            Id = id ?? string.Empty;
            Label = label ?? string.Empty;
            Section = section ?? string.Empty;
        }

        public string Id { get; }

        public string Label { get; }

        /// <summary>锚点（<c>[[id#section]]</c>），没有时为空串。</summary>
        public string Section { get; }

        public string DisplayText
        {
            get { return string.IsNullOrWhiteSpace(Label) ? Id : Label; }
        }
    }

    /// <summary>
    /// 内链语法：<c>[[id]]</c>、<c>[[id|label]]</c>、<c>[[id#section]]</c>。
    /// wiki 内不使用相对路径；外链仍是标准 Markdown，交给浏览器。
    /// </summary>
    public static class KnowledgeLinks
    {
        private static readonly Regex Pattern = new Regex(
            @"\[\[([^\[\]\|#\r\n]+)(?:#([^\[\]\|\r\n]+))?(?:\|([^\[\]\r\n]+))?\]\]",
            RegexOptions.Compiled);

        public static IReadOnlyList<KnowledgeLink> Extract(string markdown)
        {
            var links = new List<KnowledgeLink>();
            if (string.IsNullOrEmpty(markdown))
            {
                return links;
            }

            foreach (Match match in Pattern.Matches(markdown))
            {
                string id = match.Groups[1].Value.Trim();
                if (id.Length == 0)
                {
                    continue;
                }

                links.Add(new KnowledgeLink(
                    id,
                    match.Groups[3].Success ? match.Groups[3].Value.Trim() : string.Empty,
                    match.Groups[2].Success ? match.Groups[2].Value.Trim() : string.Empty));
            }

            return links;
        }

        public static string Render(string id, string label)
        {
            string target = (id ?? string.Empty).Trim();
            string text = (label ?? string.Empty).Trim();
            if (text.Length == 0 || string.Equals(text, target, StringComparison.Ordinal))
            {
                return "[[" + target + "]]";
            }

            return "[[" + target + "|" + text + "]]";
        }

        /// <summary>取一条 Markdown 里的纯文本外链与内链的目标；供关系页签显示。</summary>
        public static IReadOnlyList<string> ExtractLinkTargets(string markdown)
        {
            var targets = new List<string>();
            foreach (KnowledgeLink link in Extract(markdown))
            {
                targets.Add(link.Id);
            }

            return targets;
        }

        /// <summary>把 <c>[[id]]</c> 替换成人类可读文本（导出、摘要用）。</summary>
        public static string StripToText(string markdown)
        {
            if (string.IsNullOrEmpty(markdown))
            {
                return string.Empty;
            }

            return Pattern.Replace(markdown, match => match.Groups[3].Success
                ? match.Groups[3].Value
                : match.Groups[1].Value);
        }

        public static string NormalizeLinkText(string markdown)
        {
            if (string.IsNullOrEmpty(markdown))
            {
                return string.Empty;
            }

            var builder = new StringBuilder(markdown);
            return builder.ToString();
        }
    }
}
