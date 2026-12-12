using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace MiaoWu.Core.Knowledge
{
    /// <summary>
    /// 21 条确定性体检规则（KL-01 … KL-21）。毫秒级、不调模型、不修改页面；
    /// 语义检查（矛盾 / 过时 / 研究缺口）由模型按技能清单执行，不在宿主里做。
    /// </summary>
    public static class KnowledgeValidator
    {
        private static readonly Regex TemplateVariable = new Regex(@"\{\{\s*([A-Za-z0-9_]+)\s*\}\}", RegexOptions.Compiled);
        private static readonly Regex Citation = new Regex(@"[（(]来源[:：]\s*([^\s）)]+)[）)]", RegexOptions.Compiled);

        public const string FrontMatter = "KL-01";
        public const string Id = "KL-02";
        public const string TypeStatus = "KL-03";
        public const string BrokenLink = "KL-04";
        public const string Orphan = "KL-05";
        public const string IndexMismatch = "KL-06";
        public const string MissingRaw = "KL-07";
        public const string UncompiledRaw = "KL-08";
        public const string CitationMismatch = "KL-09";
        public const string DuplicateTitle = "KL-10";
        public const string EmptyPage = "KL-11";
        public const string OversizedPage = "KL-12";
        public const string Outdated = "KL-13";
        public const string StaleStatus = "KL-14";
        public const string Encoding = "KL-15";
        public const string WrongDirectory = "KL-16";
        public const string UserSectionOrder = "KL-17";
        public const string SelfLink = "KL-18";
        public const string Related = "KL-19";
        public const string IndexDamaged = "KL-20";
        public const string TemplateVariables = "KL-21";

        /// <summary>全部 21 条规则的编号，供设置页与技能手册列出。</summary>
        public static IReadOnlyList<string> AllRules
        {
            get
            {
                return new[]
                {
                    FrontMatter, Id, TypeStatus, BrokenLink, Orphan, IndexMismatch, MissingRaw,
                    UncompiledRaw, CitationMismatch, DuplicateTitle, EmptyPage, OversizedPage,
                    Outdated, StaleStatus, Encoding, WrongDirectory, UserSectionOrder, SelfLink,
                    Related, IndexDamaged, TemplateVariables
                };
            }
        }

        public static KnowledgeLintReport Validate(KnowledgeLibrarySnapshot snapshot)
        {
            if (snapshot == null)
            {
                throw new ArgumentNullException(nameof(snapshot));
            }

            var report = new KnowledgeLintReport
            {
                GeneratedAt = snapshot.Now == default(DateTimeOffset) ? DateTimeOffset.Now : snapshot.Now,
                Scope = "all",
                PageCount = snapshot.Pages == null ? 0 : snapshot.Pages.Count
            };

            List<KnowledgePage> pages = snapshot.Pages ?? new List<KnowledgePage>();
            var byId = new Dictionary<string, KnowledgePage>(StringComparer.OrdinalIgnoreCase);
            var titleCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (KnowledgePage page in pages)
            {
                if (page == null)
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(page.Id) && !byId.ContainsKey(page.Id))
                {
                    byId[page.Id] = page;
                }

                string title = (page.Title ?? string.Empty).Trim();
                if (title.Length > 0)
                {
                    int count;
                    titleCounts.TryGetValue(title, out count);
                    titleCounts[title] = count + 1;
                }
            }

            // 入链统计与全部内链。
            var inbound = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var outgoing = new Dictionary<string, List<KnowledgeLink>>(StringComparer.OrdinalIgnoreCase);
            foreach (KnowledgePage page in pages)
            {
                if (page == null || string.IsNullOrEmpty(page.Id))
                {
                    continue;
                }

                var links = new List<KnowledgeLink>();
                links.AddRange(KnowledgeLinks.Extract(page.Body));
                if (page.Related != null)
                {
                    foreach (string related in page.Related)
                    {
                        if (!string.IsNullOrWhiteSpace(related))
                        {
                            links.Add(new KnowledgeLink(related.Trim(), related.Trim(), string.Empty));
                        }
                    }
                }

                outgoing[page.Id] = links;
                foreach (KnowledgeLink link in links)
                {
                    List<string> sources;
                    if (!inbound.TryGetValue(link.Id, out sources))
                    {
                        sources = new List<string>();
                        inbound[link.Id] = sources;
                    }

                    if (!sources.Contains(page.Id))
                    {
                        sources.Add(page.Id);
                    }
                }
            }

            int maxBytes = snapshot.MaxPageBytes <= 0 ? 65536 : snapshot.MaxPageBytes;
            int staleDays = snapshot.StaleAfterDays <= 0 ? 365 : snapshot.StaleAfterDays;
            DateTimeOffset now = snapshot.Now == default(DateTimeOffset) ? DateTimeOffset.Now : snapshot.Now;

            int overviewCount = 0;
            foreach (KnowledgePage page in pages)
            {
                if (page == null)
                {
                    continue;
                }

                if (page.Type == KnowledgePageType.Overview)
                {
                    overviewCount++;
                }

                // KL-01 frontmatter 完整性与解析错误。
                string frontMatterError = CheckFrontMatter(page);
                if (frontMatterError != null)
                {
                    Add(report, snapshot, FrontMatter, KnowledgeLintSeverity.Error, page, frontMatterError);
                }

                // KL-02 id 格式与类型一致。
                KnowledgePageType idType;
                string slug;
                bool idParsed = KnowledgeSlug.TryParseId(page.Id, out idType, out slug);
                if (!idParsed)
                {
                    Add(report, snapshot, Id, KnowledgeLintSeverity.Error, page, "页面 id 不是 kn_<type>_<slug> 格式：" + (page.Id ?? "（空）"));
                }
                else if (idType != page.Type)
                {
                    Add(report, snapshot, Id, KnowledgeLintSeverity.Error, page,
                        "id 的类型段（" + KnowledgePageTypes.ToText(idType) + "）与 type 字段（" + KnowledgePageTypes.ToText(page.Type) + "）不一致。");
                }

                if (!string.IsNullOrWhiteSpace(page.Id))
                {
                    int sameId = 0;
                    foreach (KnowledgePage other in pages)
                    {
                        if (other != null && string.Equals(other.Id, page.Id, StringComparison.OrdinalIgnoreCase))
                        {
                            sameId++;
                        }
                    }

                    if (sameId > 1)
                    {
                        Add(report, snapshot, Id, KnowledgeLintSeverity.Error, page, "页面 id 全库重复：" + page.Id);
                    }
                }

                // KL-03 type / status 取值合法。
                if (!string.IsNullOrWhiteSpace(page.RawType))
                {
                    KnowledgePageType parsed;
                    if (!KnowledgePageTypes.TryParse(page.RawType, out parsed))
                    {
                        Add(report, snapshot, TypeStatus, KnowledgeLintSeverity.Error, page, "未知的页面类型：" + page.RawType);
                    }
                }

                if (!string.IsNullOrWhiteSpace(page.RawStatus)
                    && !IsKnownStatus(page.RawStatus))
                {
                    Add(report, snapshot, TypeStatus, KnowledgeLintSeverity.Error, page, "未知的页面状态：" + page.RawStatus);
                }

                if (page.Type == KnowledgePageType.Overview && overviewCount > 1)
                {
                    Add(report, snapshot, TypeStatus, KnowledgeLintSeverity.Warning, page, "概览页应当全库唯一。");
                }

                // KL-04 断链。
                List<KnowledgeLink> pageLinks;
                if (outgoing.TryGetValue(page.Id, out pageLinks))
                {
                    foreach (KnowledgeLink link in pageLinks)
                    {
                        if (IsExternal(link.Id) || string.Equals(link.Id, page.Id, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (!byId.ContainsKey(link.Id))
                        {
                            Add(report, snapshot, BrokenLink, KnowledgeLintSeverity.Warning, page, "链接指向不存在的页面：[[" + link.Id + "]]");
                        }
                    }
                }

                // KL-05 孤儿页。
                if (page.Type != KnowledgePageType.Overview
                    && page.Type != KnowledgePageType.Template
                    && page.Type != KnowledgePageType.Query)
                {
                    List<string> sources;
                    bool referenced = inbound.TryGetValue(page.Id, out sources) && sources.Count > 0;
                    if (!referenced)
                    {
                        Add(report, snapshot, Orphan, KnowledgeLintSeverity.Info, page, "没有其他页面链接到这一页。");
                    }
                }

                // KL-06 页面不在 index.md 里。
                if (!string.IsNullOrWhiteSpace(snapshot.IndexMarkdown)
                    && !string.IsNullOrWhiteSpace(page.Id)
                    && snapshot.IndexMarkdown.IndexOf(page.Id, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    Add(report, snapshot, IndexMismatch, KnowledgeLintSeverity.Warning, page, "index.md 里没有这一页。");
                }

                // KL-07 来源路径不存在。
                if (page.Sources != null)
                {
                    foreach (string source in page.Sources)
                    {
                        string normalized = NormalizeRelative(source);
                        if (normalized.Length == 0 || normalized.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (snapshot.RawPaths != null && !snapshot.RawPaths.Contains(normalized))
                        {
                            Add(report, snapshot, MissingRaw, KnowledgeLintSeverity.Error, page, "来源文件不存在：" + source);
                        }
                    }
                }

                // KL-09 引用与 frontmatter 不一致。
                var cited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (Match match in Citation.Matches(page.Body ?? string.Empty))
                {
                    cited.Add(NormalizeRelative(match.Groups[1].Value));
                }

                foreach (string source in page.Sources ?? new List<string>())
                {
                    string normalized = NormalizeRelative(source);
                    if (cited.Count > 0 && !cited.Contains(normalized))
                    {
                        Add(report, snapshot, CitationMismatch, KnowledgeLintSeverity.Info, page, "正文没有引用 frontmatter 里的来源：" + source);
                    }
                }

                // KL-10 标题重复。
                if (!string.IsNullOrWhiteSpace(page.Title)
                    && titleCounts[page.Title.Trim()] > 1)
                {
                    Add(report, snapshot, DuplicateTitle, KnowledgeLintSeverity.Warning, page, "标题重复：" + page.Title);
                }

                // KL-11 空页。
                if (string.IsNullOrWhiteSpace(page.Body) || page.Body.Trim().Length < 40)
                {
                    Add(report, snapshot, EmptyPage, KnowledgeLintSeverity.Warning, page, "正文几乎为空。");
                }

                // KL-12 过大。
                if (page.SizeBytes > maxBytes)
                {
                    Add(report, snapshot, OversizedPage, KnowledgeLintSeverity.Warning, page,
                        "页面超过 " + (maxBytes / 1024) + " KB，建议拆分。");
                }

                // KL-13 过时。
                if (page.Updated != default(DateTimeOffset)
                    && page.Status != KnowledgePageStatus.Archived
                    && (now - page.Updated).TotalDays > staleDays)
                {
                    Add(report, snapshot, Outdated, KnowledgeLintSeverity.Info, page,
                        "超过 " + staleDays + " 天没有更新。");
                }

                // KL-14 stale 状态长期未处理。
                if (page.Status == KnowledgePageStatus.Stale
                    && page.Updated != default(DateTimeOffset)
                    && (now - page.Updated).TotalDays > 180)
                {
                    Add(report, snapshot, StaleStatus, KnowledgeLintSeverity.Info, page, "标记 stale 已超过 180 天，建议复核或归档。");
                }

                // KL-15 编码损坏。
                if ((page.Body ?? string.Empty).IndexOf('\uFFFD') >= 0
                    || (page.Title ?? string.Empty).IndexOf('\uFFFD') >= 0)
                {
                    Add(report, snapshot, Encoding, KnowledgeLintSeverity.Error, page, "页面里出现 U+FFFD 替换字符，可能不是严格 UTF-8。");
                }

                // KL-16 目录建议：实体页放 entities\、问答页放 queries\；wiki\ 内允许任意嵌套，
                // 其余类型不限制目录。旧库（wiki\entities\... 之类）只给提示，不阻断。
                string pagePath = NormalizeRelative(page.RelativePath);
                if (page.Type == KnowledgePageType.Entity
                    && !IsUnderFolder(pagePath, KnowledgeSlug.EntitiesFolder))
                {
                    Add(report, snapshot, WrongDirectory, KnowledgeLintSeverity.Info, page,
                        "实体页建议放在 entities\\ 下，当前在 " + (page.RelativePath ?? "（未知路径）") + "。");
                }
                else if (page.Type == KnowledgePageType.Query
                    && !IsUnderFolder(pagePath, KnowledgeSlug.QueriesFolder))
                {
                    Add(report, snapshot, WrongDirectory, KnowledgeLintSeverity.Info, page,
                        "问答页建议放在 queries\\ 下，当前在 " + (page.RelativePath ?? "（未知路径）") + "。");
                }

                // KL-17 用户段落被放到必备段落之前。
                string firstUser = FirstUserSection(page.Body);
                if (firstUser != null)
                {
                    IReadOnlyList<string> required = KnowledgePageTypes.RequiredSections(page.Type);
                    foreach (string section in required)
                    {
                        int requiredIndex = HeadingIndex(page.Body, section);
                        int userIndex = HeadingIndex(page.Body, firstUser);
                        if (requiredIndex >= 0 && userIndex >= 0 && userIndex < requiredIndex)
                        {
                            Add(report, snapshot, UserSectionOrder, KnowledgeLintSeverity.Info, page,
                                "用户段落「" + firstUser + "」出现在必备段落「" + section + "」之前。");
                            break;
                        }
                    }
                }

                // KL-18 自链。
                if (outgoing.TryGetValue(page.Id, out pageLinks))
                {
                    foreach (KnowledgeLink link in pageLinks)
                    {
                        if (string.Equals(link.Id, page.Id, StringComparison.OrdinalIgnoreCase))
                        {
                            Add(report, snapshot, SelfLink, KnowledgeLintSeverity.Warning, page, "页面链接到自己。");
                            break;
                        }
                    }
                }

                // KL-19 related 指向不存在的页面。
                foreach (string related in page.Related ?? new List<string>())
                {
                    if (!string.IsNullOrWhiteSpace(related) && !byId.ContainsKey(related.Trim()))
                    {
                        Add(report, snapshot, Related, KnowledgeLintSeverity.Warning, page, "related 指向不存在的页面：" + related);
                    }
                }

                // KL-21 模板变量。
                if (page.Type == KnowledgePageType.Template)
                {
                    var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string variable in page.Variables ?? new List<string>())
                    {
                        if (!string.IsNullOrWhiteSpace(variable))
                        {
                            declared.Add(variable.Trim());
                        }
                    }

                    var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (Match match in TemplateVariable.Matches(page.Body ?? string.Empty))
                    {
                        used.Add(match.Groups[1].Value);
                    }

                    // 模板变量属于写作用的元信息，不是页面内容完整性问题：
                    // 两个方向都记提示级，避免内置模板让左栏提醒点常年亮着。
                    foreach (string variable in used)
                    {
                        if (!declared.Contains(variable))
                        {
                            Add(report, snapshot, TemplateVariables, KnowledgeLintSeverity.Info, page, "模板使用了未声明的变量：{{" + variable + "}}");
                        }
                    }

                    foreach (string variable in declared)
                    {
                        if (!used.Contains(variable))
                        {
                            Add(report, snapshot, TemplateVariables, KnowledgeLintSeverity.Info, page, "模板声明了但未使用变量：" + variable);
                        }
                    }
                }
            }

            // KL-08 未编译的 raw。
            if (snapshot.RawPaths != null)
            {
                var compiled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (KnowledgePage page in pages)
                {
                    foreach (string source in page.Sources ?? new List<string>())
                    {
                        compiled.Add(NormalizeRelative(source));
                    }
                }

                foreach (string raw in snapshot.RawPaths)
                {
                    if (!compiled.Contains(NormalizeRelative(raw)))
                    {
                        report.Findings.Add(new KnowledgeLintFinding
                        {
                            Code = UncompiledRaw,
                            Severity = KnowledgeLintSeverity.Info,
                            PageId = null,
                            PagePath = raw,
                            Title = "未编译的来源",
                            Detail = "raw 文件还没有被任何页面引用：" + raw
                        });
                    }
                }
            }

            // KL-20 index.md 损坏 / 缺失。
            string index = snapshot.IndexMarkdown ?? string.Empty;
            if (index.Trim().Length == 0
                || !index.TrimStart().StartsWith("#", StringComparison.Ordinal))
            {
                report.Findings.Add(new KnowledgeLintFinding
                {
                    Code = IndexDamaged,
                    Severity = KnowledgeLintSeverity.Error,
                    Title = "索引损坏",
                    Detail = index.Trim().Length == 0
                        ? "wiki\\index.md 缺失或为空，可按需重建。"
                        : "wiki\\index.md 不是有效的 Markdown 目录（缺少一级标题）。"
                });
            }

            report.Findings.Sort((left, right) =>
            {
                int severity = right.Severity.CompareTo(left.Severity);
                if (severity != 0)
                {
                    return severity;
                }

                int code = string.Compare(left.Code, right.Code, StringComparison.Ordinal);
                return code != 0 ? code : string.Compare(left.PageId, right.PageId, StringComparison.OrdinalIgnoreCase);
            });

            return report;
        }

        private static string CheckFrontMatter(KnowledgePage page)
        {
            if (!string.IsNullOrWhiteSpace(page.FrontMatterError))
            {
                return page.FrontMatterError;
            }

            var missing = new List<string>();
            if (string.IsNullOrWhiteSpace(page.Id))
            {
                missing.Add("id");
            }

            if (string.IsNullOrWhiteSpace(page.Title))
            {
                missing.Add("title");
            }

            if (string.IsNullOrWhiteSpace(page.Summary))
            {
                missing.Add("summary");
            }

            if (string.IsNullOrWhiteSpace(page.RawType))
            {
                missing.Add("type");
            }

            if (string.IsNullOrWhiteSpace(page.RawStatus))
            {
                missing.Add("status");
            }

            if (page.Updated == default(DateTimeOffset))
            {
                missing.Add("updated");
            }

            if (page.Type != KnowledgePageType.Template
                && page.Type != KnowledgePageType.Overview
                && (page.Sources == null || page.Sources.Count == 0))
            {
                missing.Add("sources");
            }

            if (page.UnknownFrontMatter != null && page.UnknownFrontMatter.Count > 0)
            {
                return "frontmatter 含未知键：" + string.Join("、", page.UnknownFrontMatter.ToArray());
            }

            return missing.Count == 0 ? null : "缺少必填字段：" + string.Join("、", missing.ToArray());
        }

        private static bool IsKnownStatus(string status)
        {
            string value = (status ?? string.Empty).Trim();
            return string.Equals(value, "draft", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "stable", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "stale", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "archived", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsExternal(string id)
        {
            return id.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || id.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || id.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsUnderFolder(string relativePath, string folder)
        {
            if (string.IsNullOrEmpty(relativePath) || string.IsNullOrEmpty(folder))
            {
                return false;
            }

            return relativePath.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase)
                || string.Equals(relativePath, folder, StringComparison.OrdinalIgnoreCase);
        }

        private static string FirstUserSection(string body)
        {
            string first = null;
            int best = int.MaxValue;
            foreach (string section in KnowledgePageTypes.UserSections)
            {
                int index = HeadingIndex(body, section);
                if (index >= 0 && index < best)
                {
                    best = index;
                    first = section;
                }
            }

            return first;
        }

        private static int HeadingIndex(string body, string heading)
        {
            if (string.IsNullOrEmpty(body) || string.IsNullOrEmpty(heading))
            {
                return -1;
            }

            string normalized = body.Replace("\r\n", "\n").Replace('\r', '\n');
            return normalized.IndexOf("## " + heading.Trim() + "\n", StringComparison.Ordinal);
        }

        private static string NormalizeRelative(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return string.Empty;
            }

            string text = value.Trim().Replace('/', '\\');
            while (text.StartsWith(".\\", StringComparison.Ordinal))
            {
                text = text.Substring(2);
            }

            return text;
        }

        private static void Add(
            KnowledgeLintReport report,
            KnowledgeLibrarySnapshot snapshot,
            string code,
            KnowledgeLintSeverity severity,
            KnowledgePage page,
            string detail)
        {
            string key = (page == null ? string.Empty : page.Id) + "|" + code;
            if (snapshot.IgnoredCodes != null
                && (snapshot.IgnoredCodes.Contains(key) || snapshot.IgnoredCodes.Contains(code)))
            {
                return;
            }

            report.Findings.Add(new KnowledgeLintFinding
            {
                Code = code,
                Severity = severity,
                PageId = page == null ? null : page.Id,
                PagePath = page == null ? null : page.RelativePath,
                Title = page == null ? null : page.Title,
                Detail = detail
            });
        }
    }
}
