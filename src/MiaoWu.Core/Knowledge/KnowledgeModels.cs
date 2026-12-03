using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace MiaoWu.Core.Knowledge
{
    /// <summary>知识页类型。7 类知识页 + 1 类模板，目录与必备段落都由 <see cref="KnowledgePageTypes"/> 固定。</summary>
    public enum KnowledgePageType
    {
        Overview = 0,
        Source = 1,
        Entity = 2,
        Concept = 3,
        Comparison = 4,
        Synthesis = 5,
        Query = 6,
        Template = 7
    }

    /// <summary>页面状态。</summary>
    public enum KnowledgePageStatus
    {
        Draft = 0,
        Stable = 1,
        Stale = 2,
        Archived = 3
    }

    /// <summary>页面置信度；缺省为 None（不输出该字段）。</summary>
    public enum KnowledgeConfidence
    {
        None = 0,
        Low = 1,
        Medium = 2,
        High = 3
    }

    /// <summary>复核状态。</summary>
    public enum KnowledgeReviewState
    {
        None = 0,
        Pending = 1,
        Approved = 2
    }

    /// <summary>体检发现的级别。</summary>
    public enum KnowledgeLintSeverity
    {
        Info = 0,
        Warning = 1,
        Error = 2
    }

    /// <summary>类型与目录 / 显示名 / 必备段落之间的唯一映射。</summary>
    public static class KnowledgePageTypes
    {
        private static readonly KnowledgePageType[] AllTypes =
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

        public static IReadOnlyList<KnowledgePageType> All
        {
            get { return AllTypes; }
        }

        /// <summary>frontmatter 里的 type 文本；Overview 为空串（根目录页由 type=overview 标识）。</summary>
        public static string ToText(KnowledgePageType type)
        {
            switch (type)
            {
                case KnowledgePageType.Source: return "source";
                case KnowledgePageType.Entity: return "entity";
                case KnowledgePageType.Concept: return "concept";
                case KnowledgePageType.Comparison: return "comparison";
                case KnowledgePageType.Synthesis: return "synthesis";
                case KnowledgePageType.Query: return "query";
                case KnowledgePageType.Template: return "template";
                default: return "overview";
            }
        }

        public static bool TryParse(string text, out KnowledgePageType type)
        {
            type = KnowledgePageType.Overview;
            if (string.IsNullOrWhiteSpace(text))
            {
                return true;
            }

            switch (text.Trim().ToLowerInvariant())
            {
                case "overview": type = KnowledgePageType.Overview; return true;
                case "source": type = KnowledgePageType.Source; return true;
                case "entity": type = KnowledgePageType.Entity; return true;
                case "concept": type = KnowledgePageType.Concept; return true;
                case "comparison": type = KnowledgePageType.Comparison; return true;
                case "synthesis": type = KnowledgePageType.Synthesis; return true;
                case "query": type = KnowledgePageType.Query; return true;
                case "template": type = KnowledgePageType.Template; return true;
                default: return false;
            }
        }

        /// <summary>相对 wiki 根的子目录；概览页在根。</summary>
        public static string Folder(KnowledgePageType type)
        {
            switch (type)
            {
                case KnowledgePageType.Source: return "sources";
                case KnowledgePageType.Entity: return "entities";
                case KnowledgePageType.Concept: return "concepts";
                case KnowledgePageType.Comparison: return "comparisons";
                case KnowledgePageType.Synthesis: return "syntheses";
                case KnowledgePageType.Query: return "queries";
                case KnowledgePageType.Template: return "templates";
                default: return string.Empty;
            }
        }

        public static string DisplayName(KnowledgePageType type)
        {
            switch (type)
            {
                case KnowledgePageType.Source: return "来源";
                case KnowledgePageType.Entity: return "实体";
                case KnowledgePageType.Concept: return "概念";
                case KnowledgePageType.Comparison: return "对比";
                case KnowledgePageType.Synthesis: return "综合";
                case KnowledgePageType.Query: return "查询";
                case KnowledgePageType.Template: return "模板";
                default: return "概览";
            }
        }

        /// <summary>必备二级标题（不含 <c>## </c> 前缀）。概览页与模板由固定结构单独校验。</summary>
        public static IReadOnlyList<string> RequiredSections(KnowledgePageType type)
        {
            switch (type)
            {
                case KnowledgePageType.Source:
                    return new[] { "摘要", "要点", "引用", "影响页面" };
                case KnowledgePageType.Entity:
                    return new[] { "是什么", "关键事实", "关系", "来源" };
                case KnowledgePageType.Concept:
                    return new[] { "定义", "要点", "争议与冲突", "相关", "来源" };
                case KnowledgePageType.Comparison:
                    return new[] { "对比表", "结论", "适用条件", "来源" };
                case KnowledgePageType.Synthesis:
                    return new[] { "结论", "论据", "反例", "未决问题", "来源" };
                case KnowledgePageType.Query:
                    return new[] { "问题", "回答", "引用", "生成时间" };
                default:
                    return new string[0];
            }
        }

        /// <summary>用户手写段落；编译器与补丁都不得覆盖。</summary>
        public static IReadOnlyList<string> UserSections
        {
            get { return new[] { "笔记", "我的看法", "待办" }; }
        }

        public static string ToText(KnowledgePageStatus status)
        {
            switch (status)
            {
                case KnowledgePageStatus.Stable: return "stable";
                case KnowledgePageStatus.Stale: return "stale";
                case KnowledgePageStatus.Archived: return "archived";
                default: return "draft";
            }
        }

        public static KnowledgePageStatus ParseStatus(string text)
        {
            if (string.Equals(text, "stable", StringComparison.OrdinalIgnoreCase))
            {
                return KnowledgePageStatus.Stable;
            }

            if (string.Equals(text, "stale", StringComparison.OrdinalIgnoreCase))
            {
                return KnowledgePageStatus.Stale;
            }

            if (string.Equals(text, "archived", StringComparison.OrdinalIgnoreCase))
            {
                return KnowledgePageStatus.Archived;
            }

            return KnowledgePageStatus.Draft;
        }

        public static string ToText(KnowledgeConfidence confidence)
        {
            switch (confidence)
            {
                case KnowledgeConfidence.Low: return "low";
                case KnowledgeConfidence.Medium: return "medium";
                case KnowledgeConfidence.High: return "high";
                default: return null;
            }
        }

        public static KnowledgeConfidence ParseConfidence(string text)
        {
            if (string.Equals(text, "low", StringComparison.OrdinalIgnoreCase))
            {
                return KnowledgeConfidence.Low;
            }

            if (string.Equals(text, "medium", StringComparison.OrdinalIgnoreCase))
            {
                return KnowledgeConfidence.Medium;
            }

            if (string.Equals(text, "high", StringComparison.OrdinalIgnoreCase))
            {
                return KnowledgeConfidence.High;
            }

            return KnowledgeConfidence.None;
        }

        public static string ToText(KnowledgeReviewState review)
        {
            switch (review)
            {
                case KnowledgeReviewState.Pending: return "pending";
                case KnowledgeReviewState.Approved: return "approved";
                default: return null;
            }
        }

        public static KnowledgeReviewState ParseReview(string text)
        {
            if (string.Equals(text, "pending", StringComparison.OrdinalIgnoreCase))
            {
                return KnowledgeReviewState.Pending;
            }

            if (string.Equals(text, "approved", StringComparison.OrdinalIgnoreCase))
            {
                return KnowledgeReviewState.Approved;
            }

            return KnowledgeReviewState.None;
        }
    }

    /// <summary>一页知识。Body 不含 frontmatter。</summary>
    public sealed class KnowledgePage
    {
        public KnowledgePage()
        {
            Aliases = new List<string>();
            Tags = new List<string>();
            Sources = new List<string>();
            Related = new List<string>();
            Variables = new List<string>();
            Body = string.Empty;
            Status = KnowledgePageStatus.Draft;
            Confidence = KnowledgeConfidence.None;
            Review = KnowledgeReviewState.None;
        }

        public string Id { get; set; }

        public KnowledgePageType Type { get; set; }

        /// <summary>frontmatter 里的原始 type 文本；用于体检识别未知值。</summary>
        public string RawType { get; set; }

        /// <summary>frontmatter 里的原始 status 文本；用于体检识别未知值。</summary>
        public string RawStatus { get; set; }

        public string Title { get; set; }

        public string Summary { get; set; }

        public List<string> Aliases { get; set; }

        public List<string> Tags { get; set; }

        public List<string> Sources { get; set; }

        public List<string> Related { get; set; }

        public KnowledgePageStatus Status { get; set; }

        public KnowledgeConfidence Confidence { get; set; }

        public DateTimeOffset Created { get; set; }

        public DateTimeOffset Updated { get; set; }

        public string Scope { get; set; }

        public KnowledgeReviewState Review { get; set; }

        /// <summary>仅模板：markdown。</summary>
        public string Output { get; set; }

        /// <summary>仅模板：变量名。</summary>
        public List<string> Variables { get; set; }

        /// <summary>正文（不含 frontmatter）。</summary>
        public string Body { get; set; }

        /// <summary>相对知识根、使用反斜杠的路径，例如 <c>wiki\concepts\attention.md</c>。</summary>
        public string RelativePath { get; set; }

        /// <summary>绝对路径；从内存构造（尚未落盘）时为空。</summary>
        public string AbsolutePath { get; set; }

        /// <summary>整份文件的 SHA-256（小写十六进制）；用于 <c>knowledge_write</c> 的 BaseHash。</summary>
        public string Hash { get; set; }

        public int SizeBytes { get; set; }

        /// <summary>frontmatter 解析错误；空串表示正常。</summary>
        public string FrontMatterError { get; set; }

        /// <summary>未知 frontmatter 键（原文行），保留并提示。</summary>
        public List<string> UnknownFrontMatter { get; set; }

        public bool IsTemplate
        {
            get { return Type == KnowledgePageType.Template; }
        }

        public string FileName
        {
            get
            {
                return string.IsNullOrEmpty(RelativePath)
                    ? null
                    : Path.GetFileName(RelativePath.Replace('\\', Path.DirectorySeparatorChar));
            }
        }

        /// <summary>取某个二级标题下的正文；不存在返回空串。</summary>
        public string GetSection(string heading)
        {
            return KnowledgeMarkdown.GetSection(Body, heading);
        }

        /// <summary>按标题列出页面里所有二级标题（去掉前缀）。</summary>
        public IReadOnlyList<string> GetSectionHeadings()
        {
            return KnowledgeMarkdown.GetSectionHeadings(Body);
        }
    }

    /// <summary>列表行需要的轻量快照；不携带正文。</summary>
    public sealed class KnowledgePageSummary
    {
        public string Id { get; set; }

        public KnowledgePageType Type { get; set; }

        public string Title { get; set; }

        public string Summary { get; set; }

        public KnowledgePageStatus Status { get; set; }

        public KnowledgeReviewState Review { get; set; }

        public List<string> Tags { get; set; }

        public DateTimeOffset Updated { get; set; }

        public string RelativePath { get; set; }

        public string Hash { get; set; }

        public int SizeBytes { get; set; }

        public bool IsBuiltInTemplate { get; set; }

        public static KnowledgePageSummary FromPage(KnowledgePage page)
        {
            if (page == null)
            {
                return null;
            }

            return new KnowledgePageSummary
            {
                Id = page.Id,
                Type = page.Type,
                Title = page.Title,
                Summary = page.Summary,
                Status = page.Status,
                Review = page.Review,
                Tags = new List<string>(page.Tags ?? new List<string>()),
                Updated = page.Updated,
                RelativePath = page.RelativePath,
                Hash = page.Hash,
                SizeBytes = page.SizeBytes
            };
        }
    }

    /// <summary>页面列表过滤条件。</summary>
    public sealed class KnowledgeQuery
    {
        public KnowledgeQuery()
        {
            Types = new List<KnowledgePageType>();
            Tags = new List<string>();
            Limit = 200;
        }

        /// <summary>为 null 表示全部类型。</summary>
        public KnowledgePageType? Type { get; set; }

        public string Tag { get; set; }

        public KnowledgePageStatus? Status { get; set; }

        public string SearchText { get; set; }

        /// <summary>只列模板。</summary>
        public bool TemplatesOnly { get; set; }

        public int Limit { get; set; }

        /// <summary>兼容列表查询的占位字段，保持契约可扩展。</summary>
        public List<KnowledgePageType> Types { get; set; }

        public List<string> Tags { get; set; }
    }

    /// <summary>知识库顶层信息，供工具与页面显示。</summary>
    public sealed class KnowledgeLibraryInfo
    {
        public string Root { get; set; }

        public bool Enabled { get; set; }

        public bool Available { get; set; }

        public int PageCount { get; set; }

        public int SourceCount { get; set; }

        public int PendingReviewCount { get; set; }

        public DateTimeOffset? LastLintAt { get; set; }

        public string LastLintSummary { get; set; }

        public IReadOnlyDictionary<KnowledgePageType, int> CountsByType { get; set; }
    }

    /// <summary>一次检索请求。</summary>
    public sealed class KnowledgeSearchRequest
    {
        public KnowledgeSearchRequest()
        {
            Types = new List<KnowledgePageType>();
            Tags = new List<string>();
            Limit = 8;
        }

        public string Query { get; set; }

        public List<KnowledgePageType> Types { get; set; }

        public List<string> Tags { get; set; }

        public int Limit { get; set; }
    }

    /// <summary>一条检索命中。</summary>
    public sealed class KnowledgeSearchHit
    {
        public string Id { get; set; }

        public string Title { get; set; }

        public string Summary { get; set; }

        public KnowledgePageType Type { get; set; }

        public KnowledgePageStatus Status { get; set; }

        public DateTimeOffset Updated { get; set; }

        public string Snippet { get; set; }

        public double Score { get; set; }

        public string MatchedBy { get; set; }
    }

    /// <summary>导入来源的请求：path / url / text 三选一。</summary>
    public sealed class KnowledgeIngestRequest
    {
        public KnowledgeIngestRequest()
        {
            Tags = new List<string>();
        }

        /// <summary>工作区内文件或文件夹（受工作区沙箱约束）。</summary>
        public string Path { get; set; }

        public string Url { get; set; }

        public string Text { get; set; }

        public string Title { get; set; }

        public List<string> Tags { get; set; }

        public bool Compile { get; set; }

        /// <summary>工作区根；UI 主动选择的外部文件使用 <see cref="ExternalFiles"/>。</summary>
        public string WorkspaceRoot { get; set; }

        /// <summary>UI 导入面板里用户主动选择的本地文件（不受工作区沙箱约束）。</summary>
        public List<string> ExternalFiles { get; set; }

        public string Scope { get; set; }
    }

    /// <summary>导入结果状态。</summary>
    public enum KnowledgeIngestStatus
    {
        Ingested = 0,
        Duplicate = 1,
        Partial = 2,
        Failed = 3
    }

    /// <summary>导入结果。</summary>
    public sealed class KnowledgeIngestResult
    {
        public KnowledgeIngestResult()
        {
            Items = new List<KnowledgeIngestItem>();
        }

        public KnowledgeIngestStatus Status { get; set; }

        public string ErrorCode { get; set; }

        public string Message { get; set; }

        public bool NeedsCompile { get; set; }

        public List<KnowledgeIngestItem> Items { get; set; }

        /// <summary>单条导入结果；文本 / 单文件导入时取第一条。</summary>
        public KnowledgeIngestItem Primary
        {
            get { return Items.Count == 0 ? null : Items[0]; }
        }
    }

    /// <summary>一个来源的落盘结果。</summary>
    public sealed class KnowledgeIngestItem
    {
        public string RawPath { get; set; }

        public string Sha256 { get; set; }

        public string Title { get; set; }

        public long Bytes { get; set; }

        public bool Duplicate { get; set; }

        public string ErrorCode { get; set; }

        public string Message { get; set; }
    }

    /// <summary>编译请求。</summary>
    public sealed class KnowledgeCompileRequest
    {
        public string RawPath { get; set; }

        /// <summary>忽略已编译标记，强制重新编译。</summary>
        public bool Force { get; set; }

        public string ModelProviderId { get; set; }

        public string ModelId { get; set; }
    }

    /// <summary>编译结果（成功 / 部分成功 / 失败共用）。</summary>
    public sealed class KnowledgeCompileResult
    {
        public KnowledgeCompileResult()
        {
            PagesCreated = new List<string>();
            PagesUpdated = new List<string>();
            Conflicts = new List<string>();
            Warnings = new List<string>();
        }

        public bool Success { get; set; }

        public bool Partial { get; set; }

        public string ErrorCode { get; set; }

        public string Message { get; set; }

        public string JobId { get; set; }

        public string RawPath { get; set; }

        public List<string> PagesCreated { get; set; }

        public List<string> PagesUpdated { get; set; }

        public List<string> Conflicts { get; set; }

        public List<string> Warnings { get; set; }

        public string SourcePageId { get; set; }

        public int TokensIn { get; set; }

        public int TokensOut { get; set; }

        public int Calls { get; set; }

        public long DurationMilliseconds { get; set; }
    }

    /// <summary>受控写入的一个操作。</summary>
    public sealed class KnowledgePatchOperation
    {
        public const string CreatePage = "createPage";
        public const string AppendSection = "appendSection";
        public const string ReplaceSection = "replaceSection";
        public const string SetMeta = "setMeta";
        public const string AddLink = "addLink";

        public string Kind { get; set; }

        public string Section { get; set; }

        public string Markdown { get; set; }

        public string Key { get; set; }

        public string Value { get; set; }

        /// <summary>addLink 的目标页 id。</summary>
        public string Link { get; set; }

        /// <summary>createPage 用：类型 / 标题 / 摘要 / 正文 / 来源。</summary>
        public string Type { get; set; }

        public string Title { get; set; }

        public string Summary { get; set; }

        public string Body { get; set; }

        public string Source { get; set; }
    }

    /// <summary>写入请求。<see cref="BaseHash"/> 为 null 表示新建或不做并发校验。</summary>
    public sealed class KnowledgeWriteRequest
    {
        public KnowledgeWriteRequest()
        {
            Operations = new List<KnowledgePatchOperation>();
        }

        public string PageId { get; set; }

        public string BaseHash { get; set; }

        public List<KnowledgePatchOperation> Operations { get; set; }

        public string Type { get; set; }

        public string Title { get; set; }

        public string Summary { get; set; }
    }

    /// <summary>写入结果。</summary>
    public sealed class KnowledgeWriteResult
    {
        public bool Success { get; set; }

        public string ErrorCode { get; set; }

        public string Message { get; set; }

        public string PageId { get; set; }

        public string CurrentHash { get; set; }

        public bool Created { get; set; }

        public string Diff { get; set; }

        public List<string> AppliedOperations { get; set; }
    }

    /// <summary>一条体检发现。</summary>
    public sealed class KnowledgeLintFinding
    {
        public string Code { get; set; }

        public KnowledgeLintSeverity Severity { get; set; }

        public string PageId { get; set; }

        public string PagePath { get; set; }

        public string Title { get; set; }

        public string Detail { get; set; }
    }

    /// <summary>体检报告。</summary>
    public sealed class KnowledgeLintReport
    {
        public KnowledgeLintReport()
        {
            Findings = new List<KnowledgeLintFinding>();
        }

        public DateTimeOffset GeneratedAt { get; set; }

        public string Scope { get; set; }

        public int PageCount { get; set; }

        public List<KnowledgeLintFinding> Findings { get; set; }

        public int ErrorCount
        {
            get { return Count(KnowledgeLintSeverity.Error); }
        }

        public int WarningCount
        {
            get { return Count(KnowledgeLintSeverity.Warning); }
        }

        public int InfoCount
        {
            get { return Count(KnowledgeLintSeverity.Info); }
        }

        private int Count(KnowledgeLintSeverity severity)
        {
            int count = 0;
            foreach (KnowledgeLintFinding finding in Findings)
            {
                if (finding.Severity == severity)
                {
                    count++;
                }
            }

            return count;
        }
    }

    /// <summary>知识库快照：validator 的唯一输入，便于单测。</summary>
    public sealed class KnowledgeLibrarySnapshot
    {
        public KnowledgeLibrarySnapshot()
        {
            Pages = new List<KnowledgePage>();
            RawPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            IndexMarkdown = string.Empty;
            IgnoredCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        public List<KnowledgePage> Pages { get; set; }

        /// <summary>raw 下所有文件的相对路径（反斜杠，相对知识根）。</summary>
        public HashSet<string> RawPaths { get; set; }

        public string IndexMarkdown { get; set; }

        /// <summary>被忽略的 <c>页面id|KL-xx</c> 组合。</summary>
        public HashSet<string> IgnoredCodes { get; set; }

        public DateTimeOffset Now { get; set; }

        public int MaxPageBytes { get; set; }

        public int StaleAfterDays { get; set; }
    }

    /// <summary>Markdown 二级标题读取的共用实现。</summary>
    public static class KnowledgeMarkdown
    {
        public static IReadOnlyList<string> GetSectionHeadings(string body)
        {
            var headings = new List<string>();
            if (string.IsNullOrEmpty(body))
            {
                return headings;
            }

            string[] lines = body.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            foreach (string line in lines)
            {
                if (line.StartsWith("## ", StringComparison.Ordinal))
                {
                    headings.Add(line.Substring(3).Trim());
                }
            }

            return headings;
        }

        public static string GetSection(string body, string heading)
        {
            if (string.IsNullOrEmpty(body) || string.IsNullOrEmpty(heading))
            {
                return string.Empty;
            }

            string normalized = body.Replace("\r\n", "\n").Replace('\r', '\n');
            string marker = "## " + heading.Trim();
            int start = normalized.IndexOf(marker + "\n", StringComparison.Ordinal);
            if (start < 0)
            {
                if (normalized.EndsWith(marker, StringComparison.Ordinal))
                {
                    return string.Empty;
                }

                return string.Empty;
            }

            int contentStart = start + marker.Length;
            int next = normalized.IndexOf("\n## ", contentStart, StringComparison.Ordinal);
            string text = next < 0
                ? normalized.Substring(contentStart)
                : normalized.Substring(contentStart, next - contentStart);
            return text.Trim('\n', '\r', ' ', '\t');
        }

        /// <summary>给页面补充缺失的必备段落；返回新正文。</summary>
        public static string EnsureSections(KnowledgePageType type, string body)
        {
            string text = (body ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd();
            StringBuilder builder = new StringBuilder(text);
            foreach (string section in KnowledgePageTypes.RequiredSections(type))
            {
                if (!ContainsSection(text, section))
                {
                    builder.Append("\n\n## ").Append(section).Append("\n");
                }
            }

            return builder.ToString().TrimEnd() + "\n";
        }

        public static bool ContainsSection(string body, string heading)
        {
            if (string.IsNullOrEmpty(body))
            {
                return false;
            }

            string normalized = body.Replace("\r\n", "\n").Replace('\r', '\n');
            return normalized.IndexOf("## " + heading.Trim() + "\n", StringComparison.Ordinal) >= 0
                || normalized.EndsWith("## " + heading.Trim(), StringComparison.Ordinal);
        }

        /// <summary>把一段 Markdown 追加到指定二级标题末尾；section 不存在时在文末新建。</summary>
        public static string AppendToSection(string body, string heading, string markdown)
        {
            string normalized = (body ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd();
            string addition = (markdown ?? string.Empty).Trim();
            if (addition.Length == 0)
            {
                return normalized;
            }

            string marker = "## " + (heading ?? string.Empty).Trim();
            int start = normalized.IndexOf(marker + "\n", StringComparison.Ordinal);
            if (start < 0)
            {
                if (normalized.Length > 0)
                {
                    normalized += "\n\n";
                }

                return normalized + marker + "\n" + addition + "\n";
            }

            int sectionStart = start + marker.Length;
            int next = normalized.IndexOf("\n## ", sectionStart, StringComparison.Ordinal);
            string before = next < 0 ? normalized : normalized.Substring(0, next);
            string after = next < 0 ? string.Empty : normalized.Substring(next);
            string trimmed = before.TrimEnd();
            string separator = trimmed.EndsWith(marker, StringComparison.Ordinal) ? "\n" : "\n\n";
            return trimmed + separator + addition + (after.Length == 0 ? "\n" : after);
        }

        /// <summary>替换指定二级标题的正文；用户段落永远拒绝。</summary>
        public static bool TryReplaceSection(string body, string heading, string markdown, out string result)
        {
            result = body;
            string target = (heading ?? string.Empty).Trim();
            foreach (string user in KnowledgePageTypes.UserSections)
            {
                if (string.Equals(user, target, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            string normalized = (body ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd();
            string marker = "## " + target;
            int start = normalized.IndexOf(marker + "\n", StringComparison.Ordinal);
            if (start < 0)
            {
                return false;
            }

            int sectionStart = start + marker.Length;
            int next = normalized.IndexOf("\n## ", sectionStart, StringComparison.Ordinal);
            string head = normalized.Substring(0, start);
            string tail = next < 0 ? string.Empty : normalized.Substring(next);
            string content = (markdown ?? string.Empty).Trim();
            result = head + marker + "\n" + (content.Length == 0 ? string.Empty : content + "\n") + tail;
            return true;
        }

        /// <summary>取一段正文的前若干字符做摘要（去掉 Markdown 标记与多余空白）。</summary>
        public static string MakeSummary(string body, int maxLength)
        {
            if (string.IsNullOrEmpty(body))
            {
                return string.Empty;
            }

            string text = body
                .Replace("\r\n", " ")
                .Replace('\r', ' ')
                .Replace('\n', ' ')
                .Replace("#", string.Empty)
                .Replace("*", string.Empty)
                .Replace("`", string.Empty)
                .Replace(">", string.Empty);
            while (text.IndexOf("  ", StringComparison.Ordinal) >= 0)
            {
                text = text.Replace("  ", " ");
            }

            text = text.Trim();
            if (text.Length <= maxLength)
            {
                return text;
            }

            return text.Substring(0, Math.Max(1, maxLength)) + "…";
        }
    }

    /// <summary>知识工具 / 服务抛出的可预期失败；工具层转成结构化错误码。</summary>
    public sealed class KnowledgeException : Exception
    {
        public KnowledgeException(string code, string message)
            : base(message)
        {
            Code = code ?? "knowledge_error";
        }

        public string Code { get; }
    }
}
