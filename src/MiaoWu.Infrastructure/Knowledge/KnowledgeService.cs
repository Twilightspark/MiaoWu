using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.Knowledge;
using MiaoWu.Core.Settings;
using MiaoWu.Core.Text;
using MiaoWu.Infrastructure.Json;
using MiaoWu.Infrastructure.Tools;

namespace MiaoWu.Infrastructure.Knowledge
{
    /// <summary>
    /// 知识服务的组合参数。由 App 层在组合根里填好；设置用实时委托，
    /// 用户在设置页改完立刻生效，不需要重建服务。
    /// </summary>
    public sealed class KnowledgeServiceOptions
    {
        public KnowledgeServiceOptions()
        {
            Settings = () => new KnowledgeSettings();
        }

        /// <summary>全局数据根（<c>用户目录\.miaowu</c>）。</summary>
        public string DataDirectory { get; set; }

        /// <summary>全局备份根（<c>用户目录\.miaowu\backups</c>）；知识页备份在其下的 <c>knowledge</c> 子目录。</summary>
        public string BackupsDirectory { get; set; }

        /// <summary>实时读取当前设置；为 null 时按默认值。</summary>
        public Func<KnowledgeSettings> Settings { get; set; }

        /// <summary>编译用的模型接缝；为 null 表示没有模型，编译返回结构化失败。</summary>
        public IKnowledgeModelClient ModelClient { get; set; }

        /// <summary>日志回调（分类, 正文），可以为 null。</summary>
        public Action<string, string> Log { get; set; }
    }

    /// <summary>
    /// <see cref="IKnowledgeService"/> 的宿主实现。所有读写都先解析知识根并做可写校验；
    /// 未启用或根不可用时，只读的 <see cref="GetInfo"/> / <see cref="GetStats"/> 返回空结果，
    /// 其余方法抛 <see cref="KnowledgeException"/>（工具层转成 <c>knowledge_unavailable</c>）。
    /// </summary>
    public sealed class KnowledgeService : IKnowledgeService
    {
        private const int MaxSearchLimit = 20;
        private const int MaxListLimit = 2000;
        private const int MaxIngestFiles = 200;
        private const long MaxIngestFileBytes = 32L * 1024 * 1024;
        private const long MaxUrlBytes = 5L * 1024 * 1024;
        private const int MaxWriteOperations = 24;

        private static readonly Regex HtmlTitle = new Regex(
            "<title[^>]*>(.*?)</title>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

        private static readonly string[] AllowedTextExtensions =
        {
            ".md", ".markdown", ".txt", ".json", ".csv", ".log"
        };

        private static readonly string[] UnsupportedOfficeExtensions =
        {
            ".docx", ".doc", ".pdf", ".pptx", ".ppt", ".xlsx", ".xls"
        };

        private readonly KnowledgeServiceOptions _options;
        private readonly SemaphoreSlim _writeGate = new SemaphoreSlim(1, 1);
        private readonly object _cacheGate = new object();

        private KnowledgeStore _store;
        private List<KnowledgePage> _pages;
        private KnowledgeSearchIndex _index;
        private bool _pagesValid;

        public KnowledgeService(KnowledgeServiceOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
        }

        /// <summary>当前服务参数（只读用途；编译器也会用到同一份）。</summary>
        public KnowledgeServiceOptions Options
        {
            get { return _options; }
        }

        public KnowledgeLibraryInfo GetInfo()
        {
            KnowledgeSettings settings = GetSettings();
            string root = null;
            try
            {
                root = KnowledgeRootPolicy.Resolve(settings.Root, DataDirectory);
                KnowledgeStore store = OpenStore(settings);
                if (store == null)
                {
                    return new KnowledgeLibraryInfo
                    {
                        Root = root,
                        Enabled = settings.Enabled,
                        Available = false,
                        CountsByType = new Dictionary<KnowledgePageType, int>()
                    };
                }

                List<KnowledgePage> pages = GetPages(store);
                var counts = new Dictionary<KnowledgePageType, int>();
                int pageCount = 0;
                int pending = 0;
                foreach (KnowledgePage page in pages)
                {
                    if (page == null)
                    {
                        continue;
                    }

                    int count;
                    counts.TryGetValue(page.Type, out count);
                    counts[page.Type] = count + 1;

                    if (page.Type == KnowledgePageType.Template)
                    {
                        continue;
                    }

                    pageCount++;
                    if (page.Review == KnowledgeReviewState.Pending)
                    {
                        pending++;
                    }
                }

                LintSummary lint = ReadLintSummary(store);
                return new KnowledgeLibraryInfo
                {
                    Root = store.RootPath,
                    Enabled = true,
                    Available = true,
                    PageCount = pageCount,
                    SourceCount = store.LoadRawIndex().Items.Count,
                    PendingReviewCount = pending,
                    LastLintAt = lint.GeneratedAt,
                    LastLintSummary = lint.Summary,
                    CountsByType = counts
                };
            }
            catch (Exception exception)
            {
                Log("读取知识库信息失败：" + exception.Message);
                return new KnowledgeLibraryInfo
                {
                    Root = root,
                    Enabled = settings.Enabled,
                    Available = false,
                    CountsByType = new Dictionary<KnowledgePageType, int>()
                };
            }
        }

        public KnowledgeStats GetStats()
        {
            var stats = new KnowledgeStats();
            try
            {
                KnowledgeLibraryInfo info = GetInfo();
                if (!info.Available)
                {
                    return stats;
                }

                KnowledgeStore store = OpenStore(GetSettings());
                if (store == null)
                {
                    return stats;
                }

                LintSummary lint = ReadLintSummary(store);
                stats.PageCount = info.PageCount;
                stats.SourceCount = info.SourceCount;
                stats.PendingReviewCount = info.PendingReviewCount;
                stats.TemplateCount = CountTemplates(store);
                stats.LastLintAt = lint.GeneratedAt;
                stats.LastLintFindings = lint.Total;
                stats.IgnoredLintFindings = lint.Ignored;
                stats.UnresolvedLintFindings = lint.Unresolved;
                return stats;
            }
            catch (Exception exception)
            {
                Log("读取知识库统计失败：" + exception.Message);
                return stats;
            }
        }

        public IReadOnlyList<KnowledgePageSummary> List(KnowledgeQuery query)
        {
            KnowledgeStore store = RequireStore();
            KnowledgeQuery actual = query ?? new KnowledgeQuery();
            List<KnowledgePage> pages = GetPages(store);

            var typeFilter = new HashSet<KnowledgePageType>();
            if (actual.Type.HasValue)
            {
                typeFilter.Add(actual.Type.Value);
            }

            if (actual.Types != null)
            {
                foreach (KnowledgePageType type in actual.Types)
                {
                    typeFilter.Add(type);
                }
            }

            var tagFilter = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(actual.Tag))
            {
                tagFilter.Add(actual.Tag.Trim());
            }

            if (actual.Tags != null)
            {
                foreach (string tag in actual.Tags)
                {
                    if (!string.IsNullOrWhiteSpace(tag))
                    {
                        tagFilter.Add(tag.Trim());
                    }
                }
            }

            string searchText = (actual.SearchText ?? string.Empty).Trim();
            var result = new List<KnowledgePageSummary>();
            foreach (KnowledgePage page in pages)
            {
                if (page == null || string.IsNullOrWhiteSpace(page.Id))
                {
                    continue;
                }

                if (actual.TemplatesOnly && page.Type != KnowledgePageType.Template)
                {
                    continue;
                }

                if (!actual.TemplatesOnly
                    && page.Type == KnowledgePageType.Template
                    && typeFilter.Count > 0
                    && !typeFilter.Contains(page.Type))
                {
                    continue;
                }

                if (typeFilter.Count > 0 && !typeFilter.Contains(page.Type))
                {
                    continue;
                }

                if (actual.Status.HasValue && page.Status != actual.Status.Value)
                {
                    continue;
                }

                if (tagFilter.Count > 0 && !MatchesTags(page, tagFilter))
                {
                    continue;
                }

                if (searchText.Length > 0 && !MatchesText(page, searchText))
                {
                    continue;
                }

                result.Add(KnowledgePageSummary.FromPage(page));
            }

            result.Sort((left, right) =>
            {
                bool leftTemplate = left.Type == KnowledgePageType.Template;
                bool rightTemplate = right.Type == KnowledgePageType.Template;
                if (leftTemplate != rightTemplate)
                {
                    return leftTemplate ? 1 : -1;
                }

                return right.Updated.CompareTo(left.Updated);
            });

            int limit = actual.Limit <= 0 ? 200 : Math.Min(actual.Limit, MaxListLimit);
            if (result.Count > limit)
            {
                result.RemoveRange(limit, result.Count - limit);
            }

            return result;
        }

        public KnowledgePage Read(string id)
        {
            KnowledgeStore store = RequireStore();
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new KnowledgeException("knowledge_invalid_arguments", "缺少页面 id。");
            }

            KnowledgePageType type;
            string slug;
            if (KnowledgeSlug.TryParseId(id.Trim(), out type, out slug))
            {
                string relative = KnowledgeSlug.RelativeWikiPath(type, slug);
                KnowledgePage direct = null;
                try
                {
                    direct = store.LoadPage(relative);
                }
                catch (KnowledgeException)
                {
                    direct = null;
                }

                if (direct != null && string.Equals(direct.Id, id.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return direct;
                }
            }

            foreach (KnowledgePage page in GetPages(store))
            {
                if (page != null && string.Equals(page.Id, id.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return page;
                }
            }

            throw new KnowledgeException("knowledge_not_found", "找不到知识页：" + id);
        }

        public IReadOnlyList<KnowledgeSearchHit> Search(KnowledgeSearchRequest request)
        {
            KnowledgeStore store = RequireStore();
            KnowledgeSearchRequest actual = request ?? new KnowledgeSearchRequest();
            string query = (actual.Query ?? string.Empty).Trim();
            if (query.Length == 0)
            {
                return new List<KnowledgeSearchHit>();
            }

            int limit = actual.Limit <= 0 ? 8 : Math.Min(actual.Limit, MaxSearchLimit);
            List<KnowledgePage> pages = GetPages(store);
            var hits = new List<KnowledgeSearchHit>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1) 标题 / 别名精确命中给固定 100 分，保证「注意力机制」这种短词稳定排前。
            foreach (KnowledgePage page in pages)
            {
                if (page == null || string.IsNullOrWhiteSpace(page.Id))
                {
                    continue;
                }

                if (!PassesFilters(page, actual.Types, actual.Tags))
                {
                    continue;
                }

                string matchedBy = null;
                if (string.Equals((page.Title ?? string.Empty).Trim(), query, StringComparison.OrdinalIgnoreCase))
                {
                    matchedBy = "title";
                }
                else if (page.Aliases != null)
                {
                    foreach (string alias in page.Aliases)
                    {
                        if (string.Equals((alias ?? string.Empty).Trim(), query, StringComparison.OrdinalIgnoreCase))
                        {
                            matchedBy = "alias";
                            break;
                        }
                    }
                }

                if (matchedBy == null)
                {
                    continue;
                }

                hits.Add(new KnowledgeSearchHit
                {
                    Id = page.Id,
                    Title = page.Title,
                    Summary = page.Summary,
                    Type = page.Type,
                    Status = page.Status,
                    Updated = page.Updated,
                    Snippet = BuildSnippet(page),
                    Score = 100,
                    MatchedBy = matchedBy
                });
                seen.Add(page.Id);
            }

            // 2) 其余走宿主 BM25 倒排索引。
            KnowledgeSearchIndex index = GetSearchIndex(store);
            IReadOnlyList<KnowledgeSearchHit> bm25 = index.Search(query, actual.Types, actual.Tags, limit + hits.Count);
            foreach (KnowledgeSearchHit hit in bm25)
            {
                if (hit == null || string.IsNullOrWhiteSpace(hit.Id) || seen.Contains(hit.Id))
                {
                    continue;
                }

                KnowledgePage page = FindById(pages, hit.Id);
                if (page != null)
                {
                    hit.Snippet = BuildSnippet(page);
                }

                hits.Add(hit);
                seen.Add(hit.Id);
            }

            if (hits.Count > limit)
            {
                hits.RemoveRange(limit, hits.Count - limit);
            }

            return hits;
        }

        public KnowledgePageRelations GetRelations(string pageId)
        {
            KnowledgeStore store = RequireStore();
            var relations = new KnowledgePageRelations();
            if (string.IsNullOrWhiteSpace(pageId))
            {
                throw new KnowledgeException("knowledge_invalid_arguments", "缺少页面 id。");
            }

            List<KnowledgePage> pages = GetPages(store);
            KnowledgePage page = FindById(pages, pageId.Trim());
            if (page == null)
            {
                throw new KnowledgeException("knowledge_not_found", "找不到知识页：" + pageId);
            }

            var outboundIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (KnowledgeLink link in KnowledgeLinks.Extract(page.Body))
            {
                if (outboundIds.Add(link.Id))
                {
                    KnowledgePage target = FindById(pages, link.Id);
                    if (target != null)
                    {
                        relations.Outbound.Add(KnowledgePageSummary.FromPage(target));
                    }
                }
            }

            foreach (string related in page.Related ?? new List<string>())
            {
                if (string.IsNullOrWhiteSpace(related) || !outboundIds.Add(related.Trim()))
                {
                    continue;
                }

                KnowledgePage target = FindById(pages, related.Trim());
                if (target != null)
                {
                    relations.Outbound.Add(KnowledgePageSummary.FromPage(target));
                    relations.Related.Add(KnowledgePageSummary.FromPage(target));
                }
            }

            var sameSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string source in page.Sources ?? new List<string>())
            {
                if (!string.IsNullOrWhiteSpace(source))
                {
                    sameSources.Add(KnowledgeStore.NormalizeRelative(source));
                }
            }

            foreach (KnowledgePage other in pages)
            {
                if (other == null
                    || string.IsNullOrWhiteSpace(other.Id)
                    || string.Equals(other.Id, page.Id, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                bool inbound = false;
                foreach (KnowledgeLink link in KnowledgeLinks.Extract(other.Body))
                {
                    if (string.Equals(link.Id, page.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        inbound = true;
                        break;
                    }
                }

                if (!inbound && other.Related != null)
                {
                    foreach (string related in other.Related)
                    {
                        if (string.Equals((related ?? string.Empty).Trim(), page.Id, StringComparison.OrdinalIgnoreCase))
                        {
                            inbound = true;
                            break;
                        }
                    }
                }

                if (inbound)
                {
                    relations.Inbound.Add(KnowledgePageSummary.FromPage(other));
                }

                if (sameSources.Count > 0 && other.Sources != null)
                {
                    foreach (string source in other.Sources)
                    {
                        if (sameSources.Contains(KnowledgeStore.NormalizeRelative(source)))
                        {
                            relations.SameSource.Add(KnowledgePageSummary.FromPage(other));
                            break;
                        }
                    }
                }
            }

            return relations;
        }

        public async Task<KnowledgeIngestResult> IngestAsync(
            KnowledgeIngestRequest request,
            CancellationToken cancellationToken)
        {
            if (request == null)
            {
                throw new KnowledgeException("knowledge_invalid_arguments", "导入请求为空。");
            }

            KnowledgeStore store = RequireStore();
            var result = new KnowledgeIngestResult();
            var tags = NormalizeTags(request.Tags);
            DateTimeOffset now = DateTimeOffset.Now;
            bool changed = false;
            int failures = 0;
            int duplicates = 0;
            int newItems = 0;
            KnowledgeRawIndex rawIndex;

            await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                rawIndex = store.LoadRawIndex();
                var sources = new List<SourceInput>();

                if (!string.IsNullOrWhiteSpace(request.Text))
                {
                    sources.Add(new SourceInput
                    {
                        Content = request.Text,
                        Title = string.IsNullOrWhiteSpace(request.Title) ? "粘贴内容" : request.Title.Trim(),
                        Source = "text",
                        Tags = tags
                    });
                }
                else if (!string.IsNullOrWhiteSpace(request.Url))
                {
                    string url = request.Url.Trim();
                    Uri uri;
                    if (!Uri.TryCreate(url, UriKind.Absolute, out uri)
                        || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                    {
                        result.Status = KnowledgeIngestStatus.Failed;
                        result.ErrorCode = "knowledge_invalid_url";
                        result.Message = "只支持 http/https 网页地址：" + url;
                        return result;
                    }

                    if (IsPrivateHost(uri))
                    {
                        result.Status = KnowledgeIngestStatus.Failed;
                        result.ErrorCode = "knowledge_invalid_url";
                        result.Message = "拒绝回环 / 私网 / 链路本地地址：" + uri.Host;
                        return result;
                    }

                    string pageContent;
                    try
                    {
                        pageContent = await FetchUrlAsync(uri, cancellationToken).ConfigureAwait(false);
                    }
                    catch (WebFetchException exception)
                    {
                        result.Status = KnowledgeIngestStatus.Failed;
                        result.ErrorCode = "knowledge_fetch_error";
                        result.Message = "抓取网页失败：" + exception.Message;
                        return result;
                    }

                    string title = request.Title;
                    if (string.IsNullOrWhiteSpace(title))
                    {
                        title = ExtractTitle(pageContent);
                    }

                    if (string.IsNullOrWhiteSpace(title))
                    {
                        title = uri.Host;
                    }

                    sources.Add(new SourceInput
                    {
                        Content = pageContent,
                        Title = title.Trim(),
                        Source = uri.ToString(),
                        Tags = tags
                    });
                }
                else if (!string.IsNullOrWhiteSpace(request.Path))
                {
                    var collected = new IngestCollection();
                    CollectWorkspaceSources(request, collected);
                    if (collected.ErrorCode != null)
                    {
                        result.Status = KnowledgeIngestStatus.Failed;
                        result.ErrorCode = collected.ErrorCode;
                        result.Message = collected.Message;
                        return result;
                    }

                    sources.AddRange(collected.Sources);
                    failures += collected.Failed.Count;
                    foreach (KnowledgeIngestItem failed in collected.Failed)
                    {
                        result.Items.Add(failed);
                    }
                }
                else if (request.ExternalFiles != null && request.ExternalFiles.Count > 0)
                {
                    foreach (string file in request.ExternalFiles)
                    {
                        SourceInput input;
                        string errorCode;
                        string errorMessage;
                        if (!TryReadExternalFile(file, request.Title, tags, out input, out errorCode, out errorMessage))
                        {
                            result.Items.Add(new KnowledgeIngestItem
                            {
                                Title = Path.GetFileName(file),
                                ErrorCode = errorCode,
                                Message = errorMessage
                            });
                            failures++;
                            continue;
                        }

                        sources.Add(input);
                    }
                }
                else
                {
                    result.Status = KnowledgeIngestStatus.Failed;
                    result.ErrorCode = "knowledge_invalid_arguments";
                    result.Message = "需要 path（工作区内文件 / 文件夹）、url 或 text 之一。";
                    return result;
                }

                if (sources.Count == 0)
                {
                    result.Status = failures > 0 ? KnowledgeIngestStatus.Failed : KnowledgeIngestStatus.Duplicate;
                    result.ErrorCode = failures > 0 ? "knowledge_no_source" : null;
                    result.Message = failures > 0
                        ? "没有可导入的文本文件（已跳过不支持或无法读取的条目）。"
                        : "没有新的来源。";
                    return result;
                }

                if (sources.Count > MaxIngestFiles)
                {
                    sources.RemoveRange(MaxIngestFiles, sources.Count - MaxIngestFiles);
                }

                foreach (SourceInput source in sources)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    KnowledgeIngestItem item = IngestOne(
                        store,
                        rawIndex,
                        source,
                        now,
                        tags,
                        string.IsNullOrWhiteSpace(request.Scope) ? "personal" : request.Scope.Trim());
                    result.Items.Add(item);
                    if (item.ErrorCode != null)
                    {
                        failures++;
                    }
                    else if (item.Duplicate)
                    {
                        duplicates++;
                    }
                    else
                    {
                        newItems++;
                        changed = true;
                    }
                }

                if (changed)
                {
                    store.SaveRawIndex(rawIndex);
                }
            }
            finally
            {
                _writeGate.Release();
            }

            result.NeedsCompile = newItems > 0;
            if (failures > 0 && newItems == 0 && duplicates == 0)
            {
                result.Status = KnowledgeIngestStatus.Failed;
            }
            else if (failures > 0 || (newItems > 0 && duplicates > 0))
            {
                result.Status = KnowledgeIngestStatus.Partial;
            }
            else if (newItems == 0)
            {
                result.Status = KnowledgeIngestStatus.Duplicate;
            }
            else
            {
                result.Status = KnowledgeIngestStatus.Ingested;
            }

            if (result.ErrorCode == null && failures > 0)
            {
                foreach (KnowledgeIngestItem item in result.Items)
                {
                    if (item.ErrorCode != null)
                    {
                        result.ErrorCode = item.ErrorCode;
                        break;
                    }
                }
            }

            var message = new StringBuilder();
            message.Append("导入完成：新增 ").Append(newItems)
                .Append(" 个来源，重复 ").Append(duplicates)
                .Append(" 个，失败 ").Append(failures).Append(" 个。");
            KnowledgeIngestItem primary = result.Primary;
            if (primary != null && !string.IsNullOrWhiteSpace(primary.RawPath))
            {
                message.Append("\n首个来源：").Append(primary.RawPath);
            }

            if (result.NeedsCompile)
            {
                message.Append("\n下一步：用 knowledge_compile 编译这些 raw 才会生成知识页。");
            }

            if (request.Compile && newItems > 0)
            {
                var compileInfo = new StringBuilder();
                int compiled = 0;
                int partial = 0;
                bool compileFailed = false;
                foreach (KnowledgeIngestItem item in result.Items)
                {
                    if (item.Duplicate || string.IsNullOrWhiteSpace(item.RawPath) || item.ErrorCode != null)
                    {
                        continue;
                    }

                    KnowledgeCompileResult compile;
                    try
                    {
                        compile = await CompileAsync(
                            new KnowledgeCompileRequest { RawPath = item.RawPath },
                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (KnowledgeException exception)
                    {
                        compile = new KnowledgeCompileResult
                        {
                            Success = false,
                            ErrorCode = exception.Code,
                            Message = exception.Message
                        };
                    }

                    if (compile.Success && !compile.Partial)
                    {
                        compiled++;
                    }
                    else
                    {
                        partial++;
                        compileFailed = true;
                    }

                    compileInfo.Append("\n- ").Append(item.RawPath).Append("：")
                        .Append(compile.Success ? (compile.Partial ? "部分成功" : "成功") : "失败")
                        .Append("（新增 ").Append(compile.PagesCreated.Count)
                        .Append(" 页，更新 ").Append(compile.PagesUpdated.Count).Append(" 页）");
                    if (!compile.Success && !string.IsNullOrWhiteSpace(compile.Message))
                    {
                        compileInfo.Append("；").Append(compile.Message);
                    }

                    if (partial > 0 && compile.ErrorCode != null && result.ErrorCode == null)
                    {
                        result.ErrorCode = compile.ErrorCode;
                    }
                }

                message.Append("\n编译：成功 ").Append(compiled).Append(" 个，部分 / 失败 ").Append(partial).Append(" 个")
                    .Append(compileInfo);

                result.NeedsCompile = compileFailed;
                if (compileFailed && result.Status == KnowledgeIngestStatus.Ingested)
                {
                    result.Status = KnowledgeIngestStatus.Partial;
                }
            }

            result.Message = message.ToString();
            InvalidateCache();
            return result;
        }

        public async Task<KnowledgeCompileResult> CompileAsync(
            KnowledgeCompileRequest request,
            CancellationToken cancellationToken)
        {
            KnowledgeStore store = RequireStore();
            if (request == null || string.IsNullOrWhiteSpace(request.RawPath))
            {
                throw new KnowledgeException("knowledge_invalid_arguments", "缺少 raw 路径。");
            }

            if (_options.ModelClient == null)
            {
                return new KnowledgeCompileResult
                {
                    Success = false,
                    ErrorCode = "knowledge_model_unavailable",
                    Message = "没有可用的编译模型；请先在设置 → 模型里选择默认模型。",
                    RawPath = request.RawPath
                };
            }

            await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var compiler = new KnowledgeCompiler(_options, store);
                KnowledgeCompileResult result = await compiler
                    .CompileAsync(request, cancellationToken)
                    .ConfigureAwait(false);
                return result;
            }
            finally
            {
                InvalidateCache();
                _writeGate.Release();
            }
        }

        public async Task<KnowledgeWriteResult> WriteAsync(
            KnowledgeWriteRequest request,
            CancellationToken cancellationToken)
        {
            if (request == null)
            {
                throw new KnowledgeException("knowledge_invalid_arguments", "写入请求为空。");
            }

            KnowledgeStore store = RequireStore();
            List<KnowledgePatchOperation> operations = request.Operations ?? new List<KnowledgePatchOperation>();
            if (operations.Count > MaxWriteOperations)
            {
                return new KnowledgeWriteResult
                {
                    Success = false,
                    ErrorCode = "knowledge_too_many_operations",
                    Message = "单次最多 " + MaxWriteOperations + " 个操作。"
                };
            }

            await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                List<KnowledgePage> pages = GetPages(store);
                KnowledgePage page = null;
                string pageId = (request.PageId ?? string.Empty).Trim();
                if (pageId.Length > 0)
                {
                    page = FindById(pages, pageId);
                    if (page == null)
                    {
                        return new KnowledgeWriteResult
                        {
                            Success = false,
                            ErrorCode = "knowledge_not_found",
                            Message = "找不到知识页：" + pageId
                        };
                    }
                }

                string currentHash = page == null ? null : (page.Hash ?? store.ComputeHash(page.RelativePath));
                if (page != null && !string.IsNullOrWhiteSpace(request.BaseHash))
                {
                    if (!string.Equals(
                        NormalizeHash(request.BaseHash),
                        NormalizeHash(currentHash),
                        StringComparison.OrdinalIgnoreCase))
                    {
                        return new KnowledgeWriteResult
                        {
                            Success = false,
                            ErrorCode = "knowledge_conflict",
                            PageId = page.Id,
                            CurrentHash = currentHash,
                            Message = "页面在读取后被修改过；请重新 knowledge_read 拿到当前哈希再试。"
                        };
                    }
                }

                bool created = false;
                string oldText = page == null ? string.Empty : KnowledgeFrontMatter.Compose(page);
                var applied = new List<string>();
                KnowledgePage working = page;

                for (int i = 0; i < operations.Count; i++)
                {
                    KnowledgePatchOperation operation = operations[i];
                    if (operation == null || string.IsNullOrWhiteSpace(operation.Kind))
                    {
                        return FailedWrite("knowledge_invalid_operation", "第 " + (i + 1) + " 个操作缺少 kind。", working);
                    }

                    string kind = operation.Kind.Trim();
                    if (string.Equals(kind, KnowledgePatchOperation.CreatePage, StringComparison.OrdinalIgnoreCase))
                    {
                        if (working != null)
                        {
                            return FailedWrite(
                                "knowledge_invalid_operation",
                                "createPage 只能用于新建，当前已有页面：" + working.Id,
                                working);
                        }

                        string typeText = !string.IsNullOrWhiteSpace(operation.Type) ? operation.Type : request.Type;
                        string title = !string.IsNullOrWhiteSpace(operation.Title) ? operation.Title : request.Title;
                        KnowledgePageType type;
                        if (string.IsNullOrWhiteSpace(typeText) || !KnowledgePageTypes.TryParse(typeText, out type)
                            || type == KnowledgePageType.Overview)
                        {
                            return FailedWrite(
                                "knowledge_invalid_operation",
                                "createPage 需要合法 type（entity / concept / comparison / synthesis / query / template）。",
                                null);
                        }

                        if (string.IsNullOrWhiteSpace(title))
                        {
                            return FailedWrite("knowledge_invalid_operation", "createPage 需要 title。", null);
                        }

                        int maxPages = GetSettings().MaxPages;
                        if (CountUserPages(pages) >= maxPages)
                        {
                            return FailedWrite(
                                "knowledge_page_limit",
                                "知识库已达页数上限 " + maxPages + "；请先在设置里调高上限或归档旧页。",
                                null);
                        }

                        KnowledgePage fresh = CreatePage(pages, type, title.Trim(),
                            !string.IsNullOrWhiteSpace(operation.Summary) ? operation.Summary : request.Summary,
                            operation.Body,
                            new[] { operation.Source });
                        pages.Add(fresh);
                        working = fresh;
                        created = true;
                        applied.Add("createPage " + fresh.Id);
                        continue;
                    }

                    if (working == null)
                    {
                        return FailedWrite(
                            "knowledge_invalid_operation",
                            "缺少 pageId：先用 createPage 新建，其余操作必须指定目标页。",
                            null);
                    }

                    if (string.Equals(kind, KnowledgePatchOperation.AppendSection, StringComparison.OrdinalIgnoreCase))
                    {
                        if (string.IsNullOrWhiteSpace(operation.Section))
                        {
                            return FailedWrite("knowledge_invalid_operation", "appendSection 需要 section。", working);
                        }

                        working.Body = KnowledgeMarkdown.AppendToSection(
                            working.Body, operation.Section, operation.Markdown);
                        applied.Add("appendSection ## " + operation.Section.Trim());
                        continue;
                    }

                    if (string.Equals(kind, KnowledgePatchOperation.ReplaceSection, StringComparison.OrdinalIgnoreCase))
                    {
                        if (string.IsNullOrWhiteSpace(operation.Section))
                        {
                            return FailedWrite("knowledge_invalid_operation", "replaceSection 需要 section。", working);
                        }

                        if (IsUserSection(operation.Section))
                        {
                            return FailedWrite(
                                "knowledge_user_section",
                                "「## " + operation.Section.Trim() + "」是用户手写段落，不允许替换（只能 appendSection）。",
                                working);
                        }

                        string replaced;
                        if (!KnowledgeMarkdown.TryReplaceSection(
                            working.Body, operation.Section, operation.Markdown, out replaced))
                        {
                            return FailedWrite(
                                "knowledge_invalid_operation",
                                "找不到段落「## " + operation.Section.Trim() + "」。",
                                working);
                        }

                        working.Body = replaced;
                        applied.Add("replaceSection ## " + operation.Section.Trim());
                        continue;
                    }

                    if (string.Equals(kind, KnowledgePatchOperation.SetMeta, StringComparison.OrdinalIgnoreCase))
                    {
                        string error = ApplySetMeta(working, operation.Key, operation.Value);
                        if (error != null)
                        {
                            return FailedWrite("knowledge_invalid_operation", error, working);
                        }

                        applied.Add("setMeta " + (operation.Key ?? string.Empty).Trim());
                        continue;
                    }

                    if (string.Equals(kind, KnowledgePatchOperation.AddLink, StringComparison.OrdinalIgnoreCase))
                    {
                        string targetId = (operation.Link ?? operation.Value ?? string.Empty).Trim();
                        if (targetId.Length == 0)
                        {
                            return FailedWrite("knowledge_invalid_operation", "addLink 需要 link（目标页面 id）。", working);
                        }

                        KnowledgePage target = FindById(pages, targetId);
                        string label = target == null ? targetId : target.Title;
                        AddLink(working, targetId, label);
                        if (target != null)
                        {
                            AddRelated(working, target.Id);
                        }

                        applied.Add("addLink " + targetId);
                        continue;
                    }

                    return FailedWrite(
                        "knowledge_invalid_operation",
                        "未知操作 kind：" + kind + "（支持 createPage / appendSection / replaceSection / setMeta / addLink）。",
                        working);
                }

                if (working == null)
                {
                    return FailedWrite("knowledge_invalid_operation", "没有任何可执行的操作。", null);
                }

                working.Body = KnowledgeMarkdown.EnsureSections(working.Type, working.Body);
                working.Updated = DateTimeOffset.Now;
                if (created)
                {
                    working.Created = working.Updated;
                    working.Status = KnowledgePageStatus.Draft;
                    working.Review = KnowledgeReviewState.Approved;
                }

                string newText = KnowledgeFrontMatter.Compose(working);
                int bytes = Encoding.UTF8.GetByteCount(newText);
                if (bytes > KnowledgeStore.MaxPageBytes)
                {
                    return FailedWrite(
                        "knowledge_page_too_large",
                        "页面超过 " + (KnowledgeStore.MaxPageBytes / 1024) + " KB，请拆分或缩短内容。",
                        working);
                }

                if (created && string.IsNullOrWhiteSpace(working.RelativePath))
                {
                    working.RelativePath = KnowledgeSlug.RelativeWikiPath(working.Type, KnowledgeSlug.SlugFromId(working.Id));
                }

                if (page != null)
                {
                    store.BackupFile(page.RelativePath, null);
                }

                store.WritePage(working, false);
                store.WritePagesIndex(pages);

                UnifiedDiffResult diff = UnifiedDiffBuilder.Build(
                    oldText,
                    newText,
                    string.IsNullOrWhiteSpace(working.RelativePath) ? working.Id : working.RelativePath);
                return new KnowledgeWriteResult
                {
                    Success = true,
                    PageId = working.Id,
                    CurrentHash = working.Hash,
                    Created = created,
                    Diff = diff.Text,
                    AppliedOperations = applied,
                    Message = created
                        ? "已创建 " + working.Id + "。"
                        : "已更新 " + working.Id + "（" + applied.Count + " 个操作）。"
                };
            }
            catch (KnowledgeException exception)
            {
                return new KnowledgeWriteResult
                {
                    Success = false,
                    ErrorCode = exception.Code,
                    Message = exception.Message
                };
            }
            finally
            {
                InvalidateCache();
                _writeGate.Release();
            }
        }

        public KnowledgeLintReport Lint(string scope)
        {
            KnowledgeStore store = RequireStore();
            List<KnowledgePage> pages = store.ScanPages();
            HashSet<string> ignored = store.LoadLintIgnore();

            var snapshot = new KnowledgeLibrarySnapshot
            {
                Pages = pages,
                RawPaths = new HashSet<string>(store.EnumerateRawFiles(), StringComparer.OrdinalIgnoreCase),
                IndexMarkdown = store.ReadTextOrEmpty("wiki\\index.md"),
                IgnoredCodes = ignored,
                Now = DateTimeOffset.Now,
                MaxPageBytes = KnowledgeStore.MaxPageBytes,
                StaleAfterDays = 365
            };

            KnowledgeLintReport report = KnowledgeValidator.Validate(snapshot);
            report.Scope = string.IsNullOrWhiteSpace(scope) ? "all" : scope.Trim();

            // 旧的 <页面id|规则> / 裸规则键由 validator 过滤；精确键（含发现正文）在这里统一剔除，
            // 这样「忽略」只压掉真正点过的那一条，同一页同规则的其他发现仍然出现。
            if (ignored.Count > 0)
            {
                report.Findings.RemoveAll(finding => IsIgnored(ignored, finding));
            }

            var root = JsonValue.NewObject();
            root["version"] = JsonValue.From(1);
            root["generatedAt"] = JsonValue.From(
                report.GeneratedAt.ToLocalTime().ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture));
            root["scope"] = JsonValue.From(report.Scope);
            root["pageCount"] = JsonValue.From((double)report.PageCount);
            JsonValue counts = JsonValue.NewObject();
            counts["error"] = JsonValue.From((double)report.ErrorCount);
            counts["warning"] = JsonValue.From((double)report.WarningCount);
            counts["info"] = JsonValue.From((double)report.InfoCount);
            root["counts"] = counts;
            JsonValue findings = JsonValue.NewArray();
            foreach (KnowledgeLintFinding finding in report.Findings)
            {
                if (finding == null)
                {
                    continue;
                }

                var item = JsonValue.NewObject();
                item["code"] = JsonValue.From(finding.Code);
                item["severity"] = JsonValue.From(SeverityText(finding.Severity));
                item["pageId"] = JsonValue.From(finding.PageId);
                item["pagePath"] = JsonValue.From(finding.PagePath);
                item["title"] = JsonValue.From(finding.Title);
                item["detail"] = JsonValue.From(finding.Detail);
                findings.Add(item);
            }

            root["findings"] = findings;
            store.WriteText(".state\\lint\\latest.json", JsonWriter.WriteIndented(root) + "\n", false);
            return report;
        }

        public IReadOnlyList<string> GetIgnoredLintKeys()
        {
            KnowledgeStore store = RequireStore();
            var keys = new List<string>(store.LoadLintIgnore());
            keys.Sort(StringComparer.Ordinal);
            return keys;
        }

        public void IgnoreLintFinding(KnowledgeLintFinding finding)
        {
            if (finding == null)
            {
                return;
            }

            KnowledgeStore store = RequireStore();
            HashSet<string> keys = store.LoadLintIgnore();
            if (keys.Add(KnowledgeLintKeys.For(finding)))
            {
                store.SaveLintIgnore(keys);
            }
        }

        public bool EnsurePageIndex()
        {
            KnowledgeStore store = RequireStore();
            List<KnowledgePage> pages = GetPages(store);
            if (pages == null || pages.Count == 0)
            {
                return false;
            }

            string built = KnowledgeIndexMarkdown.Build(pages);
            string current = store.ReadTextOrEmpty("wiki\\index.md") ?? string.Empty;
            if (string.Equals(
                current.Replace("\r\n", "\n"),
                built.Replace("\r\n", "\n"),
                StringComparison.Ordinal))
            {
                return false;
            }

            store.WriteText("wiki\\index.md", built, false);
            return true;
        }

        private static bool IsIgnored(HashSet<string> keys, KnowledgeLintFinding finding)
        {
            if (keys == null || keys.Count == 0 || finding == null)
            {
                return false;
            }

            foreach (string key in keys)
            {
                if (KnowledgeLintKeys.Matches(key, finding))
                {
                    return true;
                }
            }

            return false;
        }

        public void RebuildIndex()
        {
            KnowledgeStore store = RequireStore();
            List<KnowledgePage> pages = store.ScanPages();
            store.WritePagesIndex(pages);
            store.WriteLinksIndex(pages);
            store.WriteSearchIndex(pages);

            if (string.IsNullOrWhiteSpace(store.ReadTextOrEmpty("wiki\\index.md")))
            {
                store.WriteText(
                    "wiki\\index.md",
                    "# 知识索引\n\n> 由编译器维护；请勿手工编辑本文件。\n",
                    false);
            }

            if (string.IsNullOrWhiteSpace(store.ReadTextOrEmpty("wiki\\overview.md")))
            {
                store.EnsureOverviewPage();
            }

            InvalidateCache();
        }

        public int EnsureTemplates()
        {
            KnowledgeStore store = RequireStore();
            List<KnowledgePage> pages = GetPages(store);
            var existingIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var existingPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (KnowledgePage page in pages)
            {
                if (page == null)
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(page.Id))
                {
                    existingIds.Add(page.Id);
                }

                if (!string.IsNullOrWhiteSpace(page.RelativePath))
                {
                    existingPaths.Add(KnowledgeStore.NormalizeRelative(page.RelativePath));
                }
            }

            int written = 0;
            foreach (KnowledgePage template in KnowledgeTemplates.CreateAll())
            {
                string slug = KnowledgeSlug.SlugFromId(template.Id);
                if (string.IsNullOrWhiteSpace(slug))
                {
                    slug = KnowledgeSlug.FromTitle(template.Title);
                }

                string relative = KnowledgeSlug.RelativeWikiPath(KnowledgePageType.Template, slug);
                if (existingIds.Contains(template.Id) || existingPaths.Contains(relative))
                {
                    continue;
                }

                template.RelativePath = relative;
                try
                {
                    store.WritePage(template, false);
                    existingIds.Add(template.Id);
                    existingPaths.Add(relative);
                    written++;
                }
                catch (KnowledgeException exception)
                {
                    Log("写入模板失败 " + template.Id + "：" + exception.Message);
                }
            }

            if (written > 0)
            {
                RebuildIndex();
            }

            // 模板与概览页是宿主直接落盘的，不经过编译器；索引页因此可能一直是空壳，
            // 让每条页面都被体检判成「不在 index.md 里」。这里按实际页面补一次。
            EnsurePageIndex();
            return written;
        }

        // ------------------------------------------------------------------ 内部实现

        private KnowledgeSettings GetSettings()
        {
            KnowledgeSettings settings = null;
            try
            {
                settings = _options.Settings == null ? null : _options.Settings();
            }
            catch (Exception exception)
            {
                Log("读取知识设置失败：" + exception.Message);
            }

            return KnowledgeSettings.Normalize(settings == null
                ? new KnowledgeSettings()
                : settings.Clone());
        }

        private string DataDirectory
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(_options.DataDirectory))
                {
                    return _options.DataDirectory;
                }

                string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                return Path.Combine(profile, ".miaowu");
            }
        }

        /// <summary>打开（或复用）当前根对应的 store；不可用时返回 null 并填 info。</summary>
        private KnowledgeStore OpenStore(KnowledgeSettings settings)
        {
            if (settings == null || !settings.Enabled)
            {
                return null;
            }

            string root;
            try
            {
                root = KnowledgeRootPolicy.Resolve(settings.Root, DataDirectory);
            }
            catch (Exception exception)
            {
                Log("知识根不合法：" + exception.Message);
                return null;
            }

            string rootError = ValidateRuntimeRoot(root);
            if (rootError != null)
            {
                Log(rootError);
                return null;
            }

            lock (_cacheGate)
            {
                if (_store != null
                    && string.Equals(_store.RootPath, root, StringComparison.OrdinalIgnoreCase))
                {
                    return _store.EnsureLayout() ? _store : null;
                }

                KnowledgeStore store;
                try
                {
                    store = new KnowledgeStore(root, BackupsRoot, _options.Log);
                }
                catch (Exception exception)
                {
                    Log("创建知识库失败：" + exception.Message);
                    return null;
                }

                if (!store.EnsureLayout())
                {
                    return null;
                }

                _store = store;
                _pagesValid = false;
                _pages = null;
                _index = null;
                return store;
            }
        }

        private string BackupsRoot
        {
            get
            {
                return string.IsNullOrWhiteSpace(_options.BackupsDirectory)
                    ? Path.Combine(DataDirectory, "backups")
                    : _options.BackupsDirectory;
            }
        }

        /// <summary>运行期根校验：绝对、非 UNC、非盘符根、长度受限；其余交给可写探测。</summary>
        private static string ValidateRuntimeRoot(string root)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                return "知识库位置为空。";
            }

            if (root.Length > KnowledgeRootPolicy.MaxRootLength)
            {
                return "知识库路径超过 " + KnowledgeRootPolicy.MaxRootLength + " 个字符。";
            }

            if (!Path.IsPathRooted(root))
            {
                return "知识库路径必须是绝对路径。";
            }

            if (root.StartsWith("\\\\", StringComparison.Ordinal))
            {
                return "知识库不能放在 UNC 或设备路径上。";
            }

            string pathRoot = Path.GetPathRoot(root);
            if (!string.IsNullOrEmpty(pathRoot)
                && string.Equals(
                    root.TrimEnd('\\', '/'),
                    pathRoot.TrimEnd('\\', '/'),
                    StringComparison.OrdinalIgnoreCase))
            {
                return "知识库不能直接放在盘符根目录。";
            }

            return null;
        }

        private KnowledgeStore RequireStore()
        {
            KnowledgeSettings settings = GetSettings();
            KnowledgeStore store = OpenStore(settings);
            if (store == null)
            {
                throw new KnowledgeException(
                    "knowledge_unavailable",
                    "知识库不可用；请检查知识位置（设置 → 通用 → 知识库 → 知识位置），并确认 agent.knowledge.enabled 未被关闭。");
            }

            return store;
        }

        private List<KnowledgePage> GetPages(KnowledgeStore store)
        {
            lock (_cacheGate)
            {
                if (_pagesValid && _pages != null && ReferenceEquals(_store, store))
                {
                    return _pages;
                }

                _pages = store.ScanPages();
                _pagesValid = true;
                _index = null;
                return _pages;
            }
        }

        private KnowledgeSearchIndex GetSearchIndex(KnowledgeStore store)
        {
            List<KnowledgePage> pages = GetPages(store);
            lock (_cacheGate)
            {
                if (_index != null)
                {
                    return _index;
                }

                var documents = new List<KnowledgeSearchDocument>();
                foreach (KnowledgePage page in pages)
                {
                    if (page == null || string.IsNullOrWhiteSpace(page.Id))
                    {
                        continue;
                    }

                    documents.Add(new KnowledgeSearchDocument
                    {
                        Id = page.Id,
                        Title = page.Title,
                        Summary = page.Summary,
                        Body = page.Body,
                        Tags = page.Tags,
                        Type = page.Type,
                        Status = page.Status,
                        Updated = page.Updated
                    });
                }

                _index = KnowledgeSearchIndex.Build(documents);
                return _index;
            }
        }

        private void InvalidateCache()
        {
            lock (_cacheGate)
            {
                _pagesValid = false;
                _pages = null;
                _index = null;
            }
        }

        private static KnowledgePage FindById(IReadOnlyList<KnowledgePage> pages, string id)
        {
            if (pages == null || string.IsNullOrWhiteSpace(id))
            {
                return null;
            }

            string target = id.Trim();
            foreach (KnowledgePage page in pages)
            {
                if (page != null && string.Equals(page.Id, target, StringComparison.OrdinalIgnoreCase))
                {
                    return page;
                }
            }

            return null;
        }

        private static int CountTemplates(KnowledgeStore store)
        {
            int count = 0;
            foreach (KnowledgePage page in store.ScanPages())
            {
                if (page != null && page.Type == KnowledgePageType.Template)
                {
                    count++;
                }
            }

            return count;
        }

        private static int CountUserPages(IReadOnlyList<KnowledgePage> pages)
        {
            int count = 0;
            foreach (KnowledgePage page in pages)
            {
                if (page != null && page.Type != KnowledgePageType.Template)
                {
                    count++;
                }
            }

            return count;
        }

        private static KnowledgeWriteResult FailedWrite(string code, string message, KnowledgePage page)
        {
            return new KnowledgeWriteResult
            {
                Success = false,
                ErrorCode = code,
                PageId = page == null ? null : page.Id,
                CurrentHash = page == null ? null : page.Hash,
                Message = message
            };
        }

        private static bool IsUserSection(string section)
        {
            string target = (section ?? string.Empty).Trim();
            foreach (string user in KnowledgePageTypes.UserSections)
            {
                if (string.Equals(user, target, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        private static string ApplySetMeta(KnowledgePage page, string key, string value)
        {
            string name = (key ?? string.Empty).Trim().ToLowerInvariant();
            string text = (value ?? string.Empty).Trim();
            switch (name)
            {
                case "status":
                    if (text.Length == 0)
                    {
                        return "setMeta status 需要 value（draft / stable / stale / archived）。";
                    }

                    if (!string.Equals(text, "draft", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(text, "stable", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(text, "stale", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(text, "archived", StringComparison.OrdinalIgnoreCase))
                    {
                        return "未知页面状态：" + text;
                    }

                    page.Status = KnowledgePageTypes.ParseStatus(text);
                    page.RawStatus = text.ToLowerInvariant();
                    return null;

                case "confidence":
                    page.Confidence = KnowledgePageTypes.ParseConfidence(text);
                    return null;

                case "review":
                    page.Review = KnowledgePageTypes.ParseReview(text);
                    return null;

                case "summary":
                    page.Summary = text;
                    return null;

                case "title":
                    if (text.Length == 0)
                    {
                        return "setMeta title 不能为空。";
                    }

                    page.Title = text;
                    return null;

                case "scope":
                    page.Scope = text.Length == 0 ? null : text;
                    return null;

                case "tags":
                    page.Tags = SplitList(text);
                    return null;

                case "aliases":
                    page.Aliases = SplitList(text);
                    return null;

                case "related":
                    page.Related = SplitList(text);
                    return null;

                default:
                    return "setMeta 不支持字段：" + (key ?? string.Empty) + "（支持 status / confidence / review / summary / tags / aliases / title / scope / related）。";
            }
        }

        private static List<string> SplitList(string text)
        {
            var list = new List<string>();
            if (string.IsNullOrWhiteSpace(text))
            {
                return list;
            }

            string normalized = text.Trim();
            if (normalized.StartsWith("[", StringComparison.Ordinal)
                && normalized.EndsWith("]", StringComparison.Ordinal))
            {
                normalized = normalized.Substring(1, normalized.Length - 2);
            }

            string[] parts = normalized.Split(new[] { ',', '，', '、', ';', '；' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string part in parts)
            {
                string value = part.Trim().Trim('"', '\'');
                if (value.Length > 0 && !list.Contains(value))
                {
                    list.Add(value);
                }
            }

            return list;
        }

        private static void AddLink(KnowledgePage page, string targetId, string label)
        {
            string link = KnowledgeLinks.Render(targetId, label ?? targetId);
            if ((page.Body ?? string.Empty).IndexOf(link, StringComparison.Ordinal) >= 0)
            {
                return;
            }

            string section = KnowledgeMarkdown.ContainsSection(page.Body, "相关")
                ? "相关"
                : (KnowledgeMarkdown.ContainsSection(page.Body, "来源") ? "来源" : "关系");
            page.Body = KnowledgeMarkdown.AppendToSection(page.Body, section, "- " + link);
        }

        private static void AddRelated(KnowledgePage page, string targetId)
        {
            if (string.IsNullOrWhiteSpace(targetId))
            {
                return;
            }

            foreach (string related in page.Related ?? new List<string>())
            {
                if (string.Equals(related, targetId, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }

            if (page.Related == null)
            {
                page.Related = new List<string>();
            }

            page.Related.Add(targetId);
        }

        private static KnowledgePage CreatePage(
            IReadOnlyList<KnowledgePage> pages,
            KnowledgePageType type,
            string title,
            string summary,
            string body,
            IEnumerable<string> sources)
        {
            var usedSlugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (KnowledgePage page in pages)
            {
                if (page == null)
                {
                    continue;
                }

                string slugFromId = KnowledgeSlug.SlugFromId(page.Id);
                if (!string.IsNullOrEmpty(slugFromId))
                {
                    usedSlugs.Add(slugFromId);
                }

                string slugFromPath = KnowledgeSlug.SlugFromPath(page.RelativePath);
                if (!string.IsNullOrEmpty(slugFromPath))
                {
                    usedSlugs.Add(slugFromPath);
                }
            }

            string slug = KnowledgeSlug.Unique(title, usedSlugs);
            DateTimeOffset now = DateTimeOffset.Now;
            var created = new KnowledgePage
            {
                Id = KnowledgeSlug.BuildId(type, slug),
                Type = type,
                Title = title,
                Summary = string.IsNullOrWhiteSpace(summary) ? KnowledgeMarkdown.MakeSummary(body, 160) : summary.Trim(),
                Status = KnowledgePageStatus.Draft,
                Review = KnowledgeReviewState.Approved,
                Created = now,
                Updated = now,
                RelativePath = KnowledgeSlug.RelativeWikiPath(type, slug)
            };

            if (sources != null)
            {
                foreach (string source in sources)
                {
                    if (!string.IsNullOrWhiteSpace(source))
                    {
                        created.Sources.Add(KnowledgeStore.NormalizeRelative(source));
                    }
                }
            }

            created.Body = KnowledgeMarkdown.EnsureSections(type, body ?? string.Empty);
            return created;
        }

        private static bool ContainsText(string text, string query)
        {
            return (text ?? string.Empty).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool MatchesText(KnowledgePage page, string searchText)
        {
            if (ContainsText(page.Title, searchText) || ContainsText(page.Summary, searchText))
            {
                return true;
            }

            foreach (string tag in page.Tags ?? new List<string>())
            {
                if (ContainsText(tag, searchText))
                {
                    return true;
                }
            }

            foreach (string alias in page.Aliases ?? new List<string>())
            {
                if (ContainsText(alias, searchText))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool MatchesTags(KnowledgePage page, HashSet<string> tags)
        {
            foreach (string tag in page.Tags ?? new List<string>())
            {
                if (!string.IsNullOrWhiteSpace(tag) && tags.Contains(tag.Trim()))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool PassesFilters(
            KnowledgePage page,
            IReadOnlyList<KnowledgePageType> types,
            IReadOnlyList<string> tags)
        {
            if (types != null && types.Count > 0)
            {
                bool matched = false;
                foreach (KnowledgePageType type in types)
                {
                    if (page.Type == type)
                    {
                        matched = true;
                        break;
                    }
                }

                if (!matched)
                {
                    return false;
                }
            }

            if (tags != null && tags.Count > 0)
            {
                var filter = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string tag in tags)
                {
                    if (!string.IsNullOrWhiteSpace(tag))
                    {
                        filter.Add(tag.Trim());
                    }
                }

                if (filter.Count > 0 && !MatchesTags(page, filter))
                {
                    return false;
                }
            }

            return true;
        }

        private static string BuildSnippet(KnowledgePage page)
        {
            string body = page == null ? string.Empty : (page.Body ?? string.Empty);
            if (body.Trim().Length == 0)
            {
                return page == null ? string.Empty : (page.Summary ?? string.Empty);
            }

            return KnowledgeMarkdown.MakeSummary(body, 160);
        }

        private static string NormalizeHash(string hash)
        {
            string text = (hash ?? string.Empty).Trim();
            if (text.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            {
                text = text.Substring(7).Trim();
            }

            return text;
        }

        private static string SeverityText(KnowledgeLintSeverity severity)
        {
            switch (severity)
            {
                case KnowledgeLintSeverity.Error: return "error";
                case KnowledgeLintSeverity.Warning: return "warning";
                default: return "info";
            }
        }

        private static List<string> NormalizeTags(IReadOnlyList<string> tags)
        {
            var list = new List<string>();
            if (tags == null)
            {
                return list;
            }

            foreach (string tag in tags)
            {
                if (!string.IsNullOrWhiteSpace(tag) && !list.Contains(tag.Trim()))
                {
                    list.Add(tag.Trim());
                }
            }

            return list;
        }

        private static bool IsPrivateHost(Uri uri)
        {
            if (uri == null)
            {
                return true;
            }

            if (uri.IsLoopback)
            {
                return true;
            }

            string host = (uri.Host ?? string.Empty).Trim().Trim('[', ']').ToLowerInvariant();
            if (host.Length == 0)
            {
                return true;
            }

            if (host == "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal)
                || host.EndsWith(".local", StringComparison.Ordinal)
                || host.EndsWith(".internal", StringComparison.Ordinal))
            {
                return true;
            }

            IPAddress address;
            if (!IPAddress.TryParse(host, out address))
            {
                return false;
            }

            if (IPAddress.IsLoopback(address))
            {
                return true;
            }

            byte[] bytes = address.GetAddressBytes();
            if (bytes.Length == 4)
            {
                return bytes[0] == 10
                    || bytes[0] == 127
                    || bytes[0] == 0
                    || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
                    || (bytes[0] == 192 && bytes[1] == 168)
                    || (bytes[0] == 169 && bytes[1] == 254)
                    || (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127);
            }

            if (bytes.Length == 16)
            {
                if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal)
                {
                    return true;
                }

                // fc00::/7（unique local）
                if ((bytes[0] & 0xFE) == 0xFC)
                {
                    return true;
                }
            }

            return false;
        }

        private static async Task<string> FetchUrlAsync(Uri uri, CancellationToken cancellationToken)
        {
            using (var fetcher = new HttpWebPageFetcher())
            {
                WebPageContent page = await fetcher.FetchAsync(uri, cancellationToken).ConfigureAwait(false);
                string body = page.Body ?? string.Empty;
                string contentType = page.ContentType ?? string.Empty;
                if (contentType.IndexOf("html", StringComparison.OrdinalIgnoreCase) >= 0
                    || body.TrimStart().StartsWith("<", StringComparison.Ordinal))
                {
                    string title = ExtractHtmlTitle(body);
                    string text = HtmlText.Convert(body);
                    if (!string.IsNullOrWhiteSpace(title))
                    {
                        text = "# " + title.Trim() + "\n\n" + text;
                    }

                    body = text;
                }

                if (Encoding.UTF8.GetByteCount(body) > MaxUrlBytes)
                {
                    throw new WebFetchException("too_large", "网页正文超过 5 MB。", null);
                }

                return body.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd();
            }
        }

        private static string ExtractHtmlTitle(string html)
        {
            if (string.IsNullOrEmpty(html))
            {
                return null;
            }

            Match match = HtmlTitle.Match(html);
            return match.Success ? WebUtility.HtmlDecode(match.Groups[1].Value).Trim() : null;
        }

        private static string ExtractTitle(string text)
        {
            foreach (string line in (text ?? string.Empty).Replace("\r\n", "\n").Split('\n'))
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith("# ", StringComparison.Ordinal))
                {
                    return trimmed.Substring(2).Trim();
                }
            }

            return null;
        }

        private void CollectWorkspaceSources(
            KnowledgeIngestRequest request,
            IngestCollection collection)
        {
            string workspaceRoot = request.WorkspaceRoot;
            if (string.IsNullOrWhiteSpace(workspaceRoot))
            {
                collection.ErrorCode = "knowledge_invalid_path";
                collection.Message = "读取工作区文件需要工作区根；请让调用方带上 WorkspaceRoot。";
                return;
            }

            WorkspacePathSandbox sandbox;
            try
            {
                sandbox = new WorkspacePathSandbox(workspaceRoot, FileSystemPathProbe.Instance);
            }
            catch (Exception exception)
            {
                collection.ErrorCode = "knowledge_invalid_path";
                collection.Message = "工作区路径不合法：" + exception.Message;
                return;
            }

            PathSandboxResult resolved = sandbox.Resolve(request.Path, PathAccessKind.Any, false);
            if (!resolved.IsAllowed)
            {
                collection.ErrorCode = "knowledge_invalid_path";
                collection.Message = resolved.Detail;
                return;
            }

            var files = new List<string>();
            bool officeSeen = false;
            bool isDirectory;
            try
            {
                FileAttributes attributes = File.GetAttributes(resolved.NormalizedPath);
                isDirectory = (attributes & FileAttributes.Directory) == FileAttributes.Directory;
            }
            catch (Exception exception) when (
                exception is IOException || exception is UnauthorizedAccessException)
            {
                collection.ErrorCode = "knowledge_io_error";
                collection.Message = "读取路径属性失败：" + exception.Message;
                return;
            }

            if (isDirectory)
            {
                IEnumerable<string> enumerated;
                try
                {
                    enumerated = Directory.EnumerateFiles(
                        resolved.NormalizedPath,
                        "*",
                        SearchOption.AllDirectories);
                }
                catch (Exception exception) when (
                    exception is IOException || exception is UnauthorizedAccessException)
                {
                    collection.ErrorCode = "knowledge_io_error";
                    collection.Message = "枚举目录失败：" + exception.Message;
                    return;
                }

                foreach (string file in enumerated)
                {
                    if (files.Count >= MaxIngestFiles)
                    {
                        break;
                    }

                    PathSandboxResult fileResolved = sandbox.Resolve(file, PathAccessKind.File, false);
                    if (!fileResolved.IsAllowed)
                    {
                        continue;
                    }

                    if (!IsAllowedTextFile(file) || IsExcluded(file))
                    {
                        if (IsOfficeExtension(Path.GetExtension(file)))
                        {
                            officeSeen = true;
                        }

                        continue;
                    }

                    files.Add(fileResolved.NormalizedPath);
                }
            }
            else
            {
                string extension = Path.GetExtension(resolved.NormalizedPath);
                if (IsOfficeExtension(extension))
                {
                    collection.ErrorCode = "unsupported_format";
                    collection.Message = "不支持直接导入 " + extension + "；请先转成 Markdown / 文本（可用 office-wps 技能）。";
                    return;
                }

                if (!IsAllowedTextFile(resolved.NormalizedPath))
                {
                    collection.ErrorCode = "unsupported_format";
                    collection.Message = "只支持 .md / .markdown / .txt / .json / .csv / .log 文本文件。";
                    return;
                }

                files.Add(resolved.NormalizedPath);
            }

            if (files.Count == 0)
            {
                if (officeSeen)
                {
                    collection.ErrorCode = "unsupported_format";
                    collection.Message = "目录里只有 docx / pdf / pptx 等文档；请先转成 Markdown / 文本。";
                    return;
                }

                collection.ErrorCode = "knowledge_no_source";
                collection.Message = "目录里没有可导入的文本文件（已跳过排除项、二进制与不支持的类型）。";
                return;
            }

            foreach (string file in files)
            {
                SourceInput input;
                string errorCode;
                string errorMessage;
                string title = files.Count == 1 ? request.Title : null;
                if (TryReadFile(file, title, null, out input, out errorCode, out errorMessage))
                {
                    input.Source = file;
                    collection.Sources.Add(input);
                }
                else
                {
                    collection.LastErrorCode = errorCode;
                    collection.LastErrorMessage = errorMessage;
                    collection.Failed.Add(new KnowledgeIngestItem
                    {
                        Title = Path.GetFileName(file),
                        ErrorCode = errorCode,
                        Message = errorMessage
                    });
                }
            }

            if (collection.Sources.Count == 0)
            {
                collection.ErrorCode = collection.LastErrorCode ?? "knowledge_no_source";
                collection.Message = collection.LastErrorMessage ?? "没有可导入的文本文件。";
            }
        }

        private bool TryReadExternalFile(
            string file,
            string title,
            IReadOnlyList<string> tags,
            out SourceInput input,
            out string errorCode,
            out string errorMessage)
        {
            return TryReadFile(file, title, tags, out input, out errorCode, out errorMessage);
        }

        private bool TryReadFile(
            string absolutePath,
            string title,
            IReadOnlyList<string> tags,
            out SourceInput input,
            out string errorCode,
            out string errorMessage)
        {
            input = null;
            errorCode = null;
            errorMessage = null;

            if (string.IsNullOrWhiteSpace(absolutePath) || !File.Exists(absolutePath))
            {
                errorCode = "knowledge_invalid_path";
                errorMessage = "文件不存在：" + absolutePath;
                return false;
            }

            string extension = Path.GetExtension(absolutePath);
            if (IsOfficeExtension(extension))
            {
                errorCode = "unsupported_format";
                errorMessage = "不支持直接导入 " + extension + "；请先转成 Markdown / 文本（可用 office-wps 技能）。";
                return false;
            }

            if (!IsAllowedTextFile(absolutePath))
            {
                errorCode = "unsupported_format";
                errorMessage = "只支持 .md / .markdown / .txt / .json / .csv / .log 文本文件。";
                return false;
            }

            byte[] bytes;
            try
            {
                var info = new FileInfo(absolutePath);
                if (info.Length > MaxIngestFileBytes)
                {
                    errorCode = "knowledge_file_too_large";
                    errorMessage = "文件超过 32 MB：" + info.Name;
                    return false;
                }

                bytes = File.ReadAllBytes(absolutePath);
            }
            catch (Exception exception) when (
                exception is IOException || exception is UnauthorizedAccessException)
            {
                errorCode = "knowledge_io_error";
                errorMessage = "读取文件失败：" + exception.Message;
                return false;
            }

            if (ToolText.LooksBinary(bytes, bytes.Length))
            {
                errorCode = "knowledge_binary_file";
                errorMessage = "看起来是二进制文件，已跳过：" + Path.GetFileName(absolutePath);
                return false;
            }

            Utf8TextInfo text = Utf8Text.Read(bytes);
            if (!text.IsValid)
            {
                errorCode = "knowledge_invalid_encoding";
                errorMessage = "不是严格 UTF-8 文本，请先转换编码：" + Path.GetFileName(absolutePath);
                return false;
            }

            input = new SourceInput
            {
                Content = text.Text,
                Title = string.IsNullOrWhiteSpace(title)
                    ? Path.GetFileNameWithoutExtension(absolutePath)
                    : title.Trim(),
                Source = absolutePath,
                Tags = tags == null ? new List<string>() : new List<string>(tags)
            };
            return true;
        }

        private static bool IsAllowedTextFile(string path)
        {
            string extension = Path.GetExtension(path);
            foreach (string allowed in AllowedTextExtensions)
            {
                if (string.Equals(extension, allowed, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsOfficeExtension(string extension)
        {
            foreach (string blocked in UnsupportedOfficeExtensions)
            {
                if (string.Equals(extension, blocked, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private bool IsExcluded(string path)
        {
            KnowledgeSettings settings = GetSettings();
            string name = Path.GetFileName(path);
            string relative = path;
            foreach (string pattern in settings.Excludes ?? new List<string>())
            {
                if (string.IsNullOrWhiteSpace(pattern))
                {
                    continue;
                }

                if (GlobMatches(name, pattern.Trim()) || GlobMatches(relative, pattern.Trim()))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool GlobMatches(string text, string pattern)
        {
            string value = (text ?? string.Empty).Replace('/', '\\');
            string normalized = (pattern ?? string.Empty).Replace('/', '\\');
            if (normalized.Length == 0)
            {
                return false;
            }

            string name = value;
            int slash = name.LastIndexOf('\\');
            if (slash >= 0)
            {
                name = name.Substring(slash + 1);
            }

            return WildcardMatch(name, normalized) || WildcardMatch(value, normalized);
        }

        private static bool WildcardMatch(string text, string pattern)
        {
            int t = 0;
            int p = 0;
            int star = -1;
            int mark = 0;
            while (t < text.Length)
            {
                if (p < pattern.Length
                    && (pattern[p] == '?' || char.ToLowerInvariant(pattern[p]) == char.ToLowerInvariant(text[t])))
                {
                    t++;
                    p++;
                    continue;
                }

                if (p < pattern.Length && pattern[p] == '*')
                {
                    star = p++;
                    mark = t;
                    continue;
                }

                if (star >= 0)
                {
                    p = star + 1;
                    t = ++mark;
                    continue;
                }

                return false;
            }

            while (p < pattern.Length && pattern[p] == '*')
            {
                p++;
            }

            return p == pattern.Length;
        }

        private KnowledgeIngestItem IngestOne(
            KnowledgeStore store,
            KnowledgeRawIndex rawIndex,
            SourceInput source,
            DateTimeOffset now,
            IReadOnlyList<string> tags,
            string scope)
        {
            string content = (source.Content ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd();
            if (content.Length == 0)
            {
                return new KnowledgeIngestItem
                {
                    Title = source.Title,
                    ErrorCode = "knowledge_empty_source",
                    Message = "来源内容为空。"
                };
            }

            if (Encoding.UTF8.GetByteCount(content) > MaxIngestFileBytes)
            {
                return new KnowledgeIngestItem
                {
                    Title = source.Title,
                    ErrorCode = "knowledge_file_too_large",
                    Message = "来源超过 32 MB，请拆分后再导入。"
                };
            }

            string sha = ToolHashing.Sha256Hex(Encoding.UTF8.GetBytes(content));
            KnowledgeRawEntry duplicate = rawIndex.FindBySha(sha);
            if (duplicate != null)
            {
                return new KnowledgeIngestItem
                {
                    RawPath = duplicate.Path,
                    Sha256 = sha,
                    Title = duplicate.Title,
                    Bytes = duplicate.Bytes,
                    Duplicate = true,
                    Message = "已存在（" + duplicate.Path + "），未重复写入。"
                };
            }

            string title = string.IsNullOrWhiteSpace(source.Title) ? "未命名来源" : source.Title.Trim();
            string slug = KnowledgeSlug.FromTitle(title);
            string sha8 = sha.Length >= 8 ? sha.Substring(0, 8) : sha;
            string relative = "raw\\"
                + now.ToString("yyyy", CultureInfo.InvariantCulture) + "\\"
                + now.ToString("MM", CultureInfo.InvariantCulture) + "\\"
                + sha8 + "-" + slug + ".md";

            PathSandboxResult resolved = store.Resolve(relative, PathAccessKind.File, true);
            if (!resolved.IsAllowed)
            {
                return new KnowledgeIngestItem
                {
                    Title = title,
                    Sha256 = sha,
                    ErrorCode = "knowledge_invalid_path",
                    Message = resolved.Detail
                };
            }

            if (File.Exists(resolved.NormalizedPath))
            {
                relative = relative.Substring(0, relative.Length - 3) + "-" + sha.Substring(0, 4) + ".md";
                resolved = store.Resolve(relative, PathAccessKind.File, true);
                if (!resolved.IsAllowed)
                {
                    return new KnowledgeIngestItem
                    {
                        Title = title,
                        Sha256 = sha,
                        ErrorCode = "knowledge_invalid_path",
                        Message = resolved.Detail
                    };
                }
            }

            var mergedTags = new List<string>(tags ?? new List<string>());
            if (source.Tags != null)
            {
                foreach (string tag in source.Tags)
                {
                    if (!string.IsNullOrWhiteSpace(tag) && !mergedTags.Contains(tag))
                    {
                        mergedTags.Add(tag.Trim());
                    }
                }
            }

            var raw = new StringBuilder();
            raw.Append("---\n");
            raw.Append("title: ").Append(Quote(title)).Append('\n');
            raw.Append("source: ").Append(Quote(source.Source ?? string.Empty)).Append('\n');
            raw.Append("sha256: ").Append(sha).Append('\n');
            raw.Append("scope: ").Append(Quote(scope ?? "personal")).Append('\n');
            raw.Append("tags: [").Append(string.Join(", ", mergedTags.ToArray())).Append("]\n");
            raw.Append("ingested: ").Append(now.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture)).Append('\n');
            raw.Append("---\n\n");
            raw.Append(content).Append('\n');

            string rawText = raw.ToString();
            store.WriteText(relative, rawText, false);

            var entry = new KnowledgeRawEntry
            {
                Sha = sha,
                Path = relative,
                Title = title,
                Tags = mergedTags,
                Source = source.Source,
                Bytes = Encoding.UTF8.GetByteCount(content),
                IngestedAt = now
            };
            rawIndex.Upsert(entry);

            return new KnowledgeIngestItem
            {
                RawPath = relative,
                Sha256 = sha,
                Title = title,
                Bytes = entry.Bytes
            };
        }

        private static string Quote(string value)
        {
            string text = (value ?? string.Empty).Replace("\r", " ").Replace('\n', ' ').Trim();
            return text.Length == 0 ? "\"\"" : "\"" + text.Replace("\"", "'") + "\"";
        }

        private LintSummary ReadLintSummary(KnowledgeStore store)
        {
            var summary = new LintSummary();
            string text = store.ReadTextOrEmpty(".state\\lint\\latest.json");
            if (string.IsNullOrWhiteSpace(text))
            {
                return summary;
            }

            try
            {
                JsonValue root = JsonParser.Parse(text);
                JsonValue generated = root.Get("generatedAt");
                string generatedText = generated == null ? null : generated.AsString(null);
                DateTimeOffset parsed;
                if (!string.IsNullOrWhiteSpace(generatedText)
                    && DateTimeOffset.TryParse(
                        generatedText,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeLocal,
                        out parsed))
                {
                    summary.GeneratedAt = parsed;
                }

                JsonValue counts = root.Get("counts");
                int errors = GetInt(counts, "error");
                int warnings = GetInt(counts, "warning");
                int infos = GetInt(counts, "info");
                summary.Total = errors + warnings + infos;
                summary.Summary = summary.Total == 0
                    ? "没有发现问题"
                    : summary.Total + " 条发现（" + errors + " 错误 / " + warnings + " 警告 / " + infos + " 提示）";

                HashSet<string> ignored = store.LoadLintIgnore();
                JsonValue findings = root.Get("findings");
                if (findings != null && findings.Kind == JsonKind.Array)
                {
                    foreach (JsonValue item in findings.Items)
                    {
                        if (item == null)
                        {
                            continue;
                        }

                        var finding = new KnowledgeLintFinding
                        {
                            Code = GetText(item, "code"),
                            Severity = ParseSeverity(GetText(item, "severity")),
                            PageId = GetText(item, "pageId"),
                            PagePath = GetText(item, "pagePath"),
                            Title = GetText(item, "title"),
                            Detail = GetText(item, "detail")
                        };

                        if (IsIgnored(ignored, finding))
                        {
                            summary.Ignored++;
                        }
                        else if (finding.Severity != KnowledgeLintSeverity.Info)
                        {
                            summary.Unresolved++;
                        }
                    }
                }
                else
                {
                    // 早于 findings 明细的旧报告：没有忽略信息可用，只按严重级别兜底。
                    summary.Unresolved = errors + warnings;
                }
            }
            catch (JsonParseException)
            {
                return summary;
            }

            return summary;
        }

        private static string GetText(JsonValue value, string name)
        {
            JsonValue member = value == null ? null : value.Get(name);
            return member == null ? null : member.AsString(null);
        }

        private static KnowledgeLintSeverity ParseSeverity(string text)
        {
            if (string.Equals(text, "error", StringComparison.OrdinalIgnoreCase))
            {
                return KnowledgeLintSeverity.Error;
            }

            if (string.Equals(text, "warning", StringComparison.OrdinalIgnoreCase))
            {
                return KnowledgeLintSeverity.Warning;
            }

            return KnowledgeLintSeverity.Info;
        }

        private void Log(string message)
        {
            if (_options.Log != null)
            {
                _options.Log("knowledge", message);
            }
        }

        private static int GetInt(JsonValue value, string name)
        {
            JsonValue member = value == null ? null : value.Get(name);
            return member == null ? 0 : member.AsInt(0);
        }

        private sealed class SourceInput
        {
            public string Content { get; set; }

            public string Title { get; set; }

            public string Source { get; set; }

            public List<string> Tags { get; set; }
        }

        private sealed class IngestCollection
        {
            public IngestCollection()
            {
                Sources = new List<SourceInput>();
                Failed = new List<KnowledgeIngestItem>();
            }

            public List<SourceInput> Sources { get; }

            public List<KnowledgeIngestItem> Failed { get; }

            public string ErrorCode { get; set; }

            public string Message { get; set; }

            public string LastErrorCode { get; set; }

            public string LastErrorMessage { get; set; }
        }

        private sealed class LintSummary
        {
            public DateTimeOffset? GeneratedAt { get; set; }

            public int Total { get; set; }

            public int Ignored { get; set; }

            public int Unresolved { get; set; }

            public string Summary { get; set; }
        }
    }
}
