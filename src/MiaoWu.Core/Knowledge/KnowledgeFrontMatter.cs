using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace MiaoWu.Core.Knowledge
{
    /// <summary>
    /// 知识页 frontmatter（YAML 子集）解析与序列化。
    /// 支持 <c>key: scalar</c>、<c>key: [a, b]</c>、缩进块列表与 ISO 时间；
    /// 未知键保留在 <see cref="UnknownLines"/> 里并在体检中提示，不静默丢弃。
    /// </summary>
    public sealed class KnowledgeFrontMatter
    {
        private static readonly string[] KnownKeys =
        {
            "schema", "id", "type", "title", "summary", "aliases", "tags", "status",
            "confidence", "created", "updated", "sources", "related", "scope", "review",
            "output", "variables"
        };

        public KnowledgeFrontMatter()
        {
            Scalars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Lists = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            UnknownLines = new List<string>();
            Errors = new List<string>();
            Body = string.Empty;
        }

        public Dictionary<string, string> Scalars { get; }

        public Dictionary<string, List<string>> Lists { get; }

        /// <summary>无法识别或解析失败的原文行。</summary>
        public List<string> UnknownLines { get; }

        public List<string> Errors { get; }

        /// <summary>frontmatter 之后的正文；不含分隔线。</summary>
        public string Body { get; set; }

        public bool IsEmpty
        {
            get { return Scalars.Count == 0 && Lists.Count == 0; }
        }

        public string GetString(string key)
        {
            string value;
            return Scalars.TryGetValue(key, out value) ? value : null;
        }

        public IReadOnlyList<string> GetList(string key)
        {
            List<string> value;
            return Lists.TryGetValue(key, out value) ? value : new List<string>();
        }

        public bool Has(string key)
        {
            return Scalars.ContainsKey(key) || Lists.ContainsKey(key);
        }

        public void Set(string key, string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                Scalars.Remove(key);
                Lists.Remove(key);
                return;
            }

            Scalars[key] = value;
            Lists.Remove(key);
        }

        public void SetList(string key, IEnumerable<string> values)
        {
            var list = new List<string>();
            if (values != null)
            {
                foreach (string value in values)
                {
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        list.Add(value.Trim());
                    }
                }
            }

            Lists[key] = list;
            Scalars.Remove(key);
        }

        /// <summary>解析整份页面文本。分会失败时仍尽量返回可用信息并把原因写进 <see cref="Errors"/>。</summary>
        public static KnowledgeFrontMatter Parse(string text)
        {
            var result = new KnowledgeFrontMatter();
            if (text == null)
            {
                result.Errors.Add("页面内容为空。");
                return result;
            }

            string normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
            if (!normalized.StartsWith("---", StringComparison.Ordinal))
            {
                result.Errors.Add("缺少 frontmatter（文件必须以 --- 开头）。");
                result.Body = normalized;
                return result;
            }

            int firstBreak = normalized.IndexOf('\n');
            if (firstBreak < 0)
            {
                result.Errors.Add("frontmatter 没有结束分隔线。");
                result.Body = string.Empty;
                return result;
            }

            int end = normalized.IndexOf("\n---", firstBreak, StringComparison.Ordinal);
            while (end >= 0)
            {
                int after = end + 4;
                if (after >= normalized.Length || normalized[after] == '\n')
                {
                    break;
                }

                end = normalized.IndexOf("\n---", end + 1, StringComparison.Ordinal);
            }

            string header;
            if (end < 0)
            {
                // 没有结束线：仍然尽量读出已有的键值，方便体检指出问题；正文为空。
                result.Errors.Add("frontmatter 没有结束分隔线。");
                header = normalized.Substring(firstBreak + 1);
            }
            else
            {
                header = normalized.Substring(firstBreak + 1, end - firstBreak - 1);
                int bodyStart = end + 4;
                while (bodyStart < normalized.Length && normalized[bodyStart] == '\n')
                {
                    bodyStart++;
                }

                result.Body = bodyStart >= normalized.Length
                    ? string.Empty
                    : normalized.Substring(bodyStart);
            }

            string[] lines = header.Split('\n');
            string activeKey = null;
            var activeList = new List<string>();
            bool activeIsList = false;

            Action flush = () =>
            {
                if (activeKey == null)
                {
                    return;
                }

                if (activeIsList)
                {
                    result.Lists[activeKey] = new List<string>(activeList);
                }

                activeKey = null;
                activeList.Clear();
                activeIsList = false;
            };

            foreach (string rawLine in lines)
            {
                string line = rawLine ?? string.Empty;
                if (line.Trim().Length == 0)
                {
                    continue;
                }

                string trimmed = line.TrimStart();
                if (trimmed.StartsWith("#", StringComparison.Ordinal))
                {
                    continue;
                }

                // 缩进的 "- item" 属于上一行的块列表。
                if (trimmed.StartsWith("- ", StringComparison.Ordinal))
                {
                    if (activeKey == null)
                    {
                        result.UnknownLines.Add(line);
                        continue;
                    }

                    activeIsList = true;
                    activeList.Add(Unquote(trimmed.Substring(2).Trim()));
                    continue;
                }

                int colon = line.IndexOf(':');
                if (colon <= 0)
                {
                    result.UnknownLines.Add(line);
                    continue;
                }

                flush();

                string key = line.Substring(0, colon).Trim();
                string value = line.Substring(colon + 1).Trim();
                if (key.Length == 0)
                {
                    result.UnknownLines.Add(line);
                    continue;
                }

                if (value.Length == 0)
                {
                    // 可能是块列表；下一行决定。
                    activeKey = key;
                    activeIsList = false;
                    continue;
                }

                if (value.StartsWith("[", StringComparison.Ordinal) && value.EndsWith("]", StringComparison.Ordinal))
                {
                    result.Lists[key] = ParseInlineList(value);
                    continue;
                }

                result.Scalars[key] = Unquote(value);
            }

            flush();

            foreach (string key in result.Scalars.Keys)
            {
                if (!IsKnownKey(key))
                {
                    result.UnknownLines.Add(key + ": " + result.Scalars[key]);
                }
            }

            foreach (string key in result.Lists.Keys)
            {
                if (!IsKnownKey(key))
                {
                    result.UnknownLines.Add(key + ": [" + string.Join(", ", result.Lists[key].ToArray()) + "]");
                }
            }

            // 空值的块列表（key 后面没有任何 "- item"）也要保留成空列表。
            if (result.Scalars.ContainsKey("sources") || result.Lists.ContainsKey("sources"))
            {
                if (!result.Lists.ContainsKey("sources"))
                {
                    result.Lists["sources"] = new List<string>();
                }
            }

            return result;
        }

        private static bool IsKnownKey(string key)
        {
            for (int i = 0; i < KnownKeys.Length; i++)
            {
                if (string.Equals(KnownKeys[i], key, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static List<string> ParseInlineList(string value)
        {
            var list = new List<string>();
            string inner = value.Substring(1, value.Length - 2);
            bool quoted = false;
            char quote = '\0';
            var current = new StringBuilder();

            foreach (char c in inner)
            {
                if (quoted)
                {
                    if (c == quote)
                    {
                        quoted = false;
                    }
                    else
                    {
                        current.Append(c);
                    }

                    continue;
                }

                if (c == '"' || c == '\'')
                {
                    quoted = true;
                    quote = c;
                    continue;
                }

                if (c == ',')
                {
                    Add(list, current.ToString());
                    current.Length = 0;
                    continue;
                }

                current.Append(c);
            }

            Add(list, current.ToString());
            return list;
        }

        private static void Add(List<string> list, string value)
        {
            string text = Unquote((value ?? string.Empty).Trim());
            if (text.Length > 0)
            {
                list.Add(text);
            }
        }

        private static string Unquote(string value)
        {
            string text = value ?? string.Empty;
            if (text.Length >= 2)
            {
                if ((text[0] == '"' && text[text.Length - 1] == '"')
                    || (text[0] == '\'' && text[text.Length - 1] == '\''))
                {
                    return text.Substring(1, text.Length - 2);
                }
            }

            return text;
        }

        /// <summary>从 frontmatter 组装页面模型。</summary>
        public KnowledgePage ToPage(string relativePath, string absolutePath, string hash, int sizeBytes)
        {
            var page = new KnowledgePage
            {
                Id = GetString("id"),
                Title = GetString("title"),
                Summary = GetString("summary"),
                Status = KnowledgePageTypes.ParseStatus(GetString("status")),
                Confidence = KnowledgePageTypes.ParseConfidence(GetString("confidence")),                Review = KnowledgePageTypes.ParseReview(GetString("review")),
                Scope = GetString("scope"),
                Output = GetString("output"),
                Body = Body ?? string.Empty,
                RelativePath = relativePath,
                AbsolutePath = absolutePath,
                Hash = hash,
                SizeBytes = sizeBytes,
                FrontMatterError = Errors.Count == 0 ? null : string.Join("；", Errors.ToArray()),
                UnknownFrontMatter = new List<string>(UnknownLines)
            };

            KnowledgePageType type;
            page.Type = KnowledgePageTypes.TryParse(GetString("type"), out type)
                ? type
                : KnowledgePageType.Overview;
            page.RawType = GetString("type");
            page.RawStatus = GetString("status");

            page.Aliases.AddRange(GetList("aliases"));
            page.Tags.AddRange(GetList("tags"));
            page.Sources.AddRange(GetList("sources"));
            page.Related.AddRange(GetList("related"));
            page.Variables.AddRange(GetList("variables"));
            page.Created = ParseTime(GetString("created"));
            page.Updated = ParseTime(GetString("updated"));

            if (page.Created == default(DateTimeOffset))
            {
                page.Created = page.Updated;
            }

            if (page.Updated == default(DateTimeOffset))
            {
                page.Updated = page.Created;
            }

            return page;
        }

        private static DateTimeOffset ParseTime(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return default(DateTimeOffset);
            }

            DateTimeOffset value;
            if (DateTimeOffset.TryParse(
                text.Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal,
                out value))
            {
                return value;
            }

            return default(DateTimeOffset);
        }

        /// <summary>把页面序列化为完整文件文本（frontmatter + 正文）。</summary>
        public static string Compose(KnowledgePage page)
        {
            if (page == null)
            {
                throw new ArgumentNullException(nameof(page));
            }

            var builder = new StringBuilder();
            builder.Append("---\n");
            builder.Append("schema: 1\n");

            if (!string.IsNullOrWhiteSpace(page.Id))
            {
                AppendScalar(builder, "id", page.Id);
            }

            AppendScalar(builder, "type", KnowledgePageTypes.ToText(page.Type));
            AppendScalar(builder, "title", page.Title ?? string.Empty);
            AppendScalar(builder, "summary", page.Summary ?? string.Empty);

            if (page.Aliases != null && page.Aliases.Count > 0)
            {
                AppendInlineList(builder, "aliases", page.Aliases);
            }

            if (page.Tags != null && page.Tags.Count > 0)
            {
                AppendInlineList(builder, "tags", page.Tags);
            }

            AppendScalar(builder, "status", KnowledgePageTypes.ToText(page.Status));
            string confidence = KnowledgePageTypes.ToText(page.Confidence);
            if (confidence != null)
            {
                AppendScalar(builder, "confidence", confidence);
            }

            AppendScalar(builder, "created", FormatTime(page.Created));
            AppendScalar(builder, "updated", FormatTime(page.Updated));

            if (page.Sources != null && page.Sources.Count > 0)
            {
                AppendBlockList(builder, "sources", page.Sources);
            }
            else
            {
                builder.Append("sources: []\n");
            }

            if (page.Related != null && page.Related.Count > 0)
            {
                AppendBlockList(builder, "related", page.Related);
            }

            if (!string.IsNullOrWhiteSpace(page.Scope))
            {
                AppendScalar(builder, "scope", page.Scope);
            }

            string review = KnowledgePageTypes.ToText(page.Review);
            if (review != null)
            {
                AppendScalar(builder, "review", review);
            }

            if (page.Type == KnowledgePageType.Template)
            {
                AppendScalar(builder, "output", string.IsNullOrWhiteSpace(page.Output) ? "markdown" : page.Output);
                if (page.Variables != null && page.Variables.Count > 0)
                {
                    AppendBlockList(builder, "variables", page.Variables);
                }
            }

            if (page.UnknownFrontMatter != null)
            {
                foreach (string line in page.UnknownFrontMatter)
                {
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        builder.Append(line.TrimEnd()).Append('\n');
                    }
                }
            }

            builder.Append("---\n\n");
            builder.Append((page.Body ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Trim());
            builder.Append('\n');
            return builder.ToString();
        }

        private static void AppendScalar(StringBuilder builder, string key, string value)
        {
            builder.Append(key).Append(": ").Append(QuoteIfNeeded(value)).Append('\n');
        }

        private static void AppendInlineList(StringBuilder builder, string key, IReadOnlyList<string> values)
        {
            builder.Append(key).Append(": [");
            for (int i = 0; i < values.Count; i++)
            {
                if (i > 0)
                {
                    builder.Append(", ");
                }

                builder.Append(QuoteIfNeeded(values[i]));
            }

            builder.Append("]\n");
        }

        private static void AppendBlockList(StringBuilder builder, string key, IReadOnlyList<string> values)
        {
            builder.Append(key).Append(":\n");
            foreach (string value in values)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    builder.Append("  - ").Append(QuoteIfNeeded(value)).Append('\n');
                }
            }
        }

        private static string QuoteIfNeeded(string value)
        {
            string text = value ?? string.Empty;
            if (text.Length == 0)
            {
                return "\"\"";
            }

            bool needsQuote = text.IndexOf(':') >= 0
                || text.IndexOf('#') >= 0
                || text.StartsWith(" ", StringComparison.Ordinal)
                || text.EndsWith(" ", StringComparison.Ordinal)
                || text.StartsWith("[", StringComparison.Ordinal)
                || text.StartsWith("-", StringComparison.Ordinal);
            if (!needsQuote)
            {
                return text;
            }

            return "\"" + text.Replace("\"", "'") + "\"";
        }

        private static string FormatTime(DateTimeOffset value)
        {
            DateTimeOffset actual = value == default(DateTimeOffset) ? DateTimeOffset.Now : value;
            return actual.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
        }
    }
}
