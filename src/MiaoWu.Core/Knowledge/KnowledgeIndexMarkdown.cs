using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace MiaoWu.Core.Knowledge
{
    /// <summary>
    /// <c>wiki/index.md</c> 的唯一生成器：编译流程与首次释放模板、索引自愈都走这里，
    /// 保证同一条页面集合永远得到同一份目录正文。
    /// </summary>
    public static class KnowledgeIndexMarkdown
    {
        private static readonly KnowledgePageType[] Order =
        {
            KnowledgePageType.Overview,
            KnowledgePageType.Source,
            KnowledgePageType.Entity,
            KnowledgePageType.Concept,
            KnowledgePageType.Comparison,
            KnowledgePageType.Synthesis,
            KnowledgePageType.Query,
            KnowledgePageType.Template
        };

        /// <summary>按页面类型分组（组内按标题排序）拼出知识索引全文。</summary>
        public static string Build(IReadOnlyList<KnowledgePage> pages)
        {
            var builder = new StringBuilder();
            builder.Append("# 知识索引\n\n> 由编译器维护；请勿手工编辑本文件。\n");
            if (pages == null)
            {
                return builder.ToString();
            }

            foreach (KnowledgePageType type in Order)
            {
                var group = new List<KnowledgePage>();
                foreach (KnowledgePage page in pages)
                {
                    if (page != null
                        && page.Type == type
                        && !string.IsNullOrWhiteSpace(page.Id))
                    {
                        group.Add(page);
                    }
                }

                if (group.Count == 0)
                {
                    continue;
                }

                group.Sort(delegate(KnowledgePage left, KnowledgePage right)
                {
                    return string.Compare(left.Title, right.Title, StringComparison.CurrentCulture);
                });

                builder.Append("\n## ").Append(KnowledgePageTypes.DisplayName(type))
                    .Append("（").Append(group.Count).Append("）\n");
                foreach (KnowledgePage page in group)
                {
                    builder.Append("- ").Append(KnowledgeLinks.Render(page.Id, page.Title));
                    if (!string.IsNullOrWhiteSpace(page.Summary))
                    {
                        builder.Append(" — ").Append(page.Summary);
                    }

                    if (page.Updated != default(DateTimeOffset))
                    {
                        builder.Append("（更新 ")
                            .Append(page.Updated.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                            .Append("）");
                    }

                    builder.Append('\n');
                }
            }

            return builder.ToString();
        }
    }
}
