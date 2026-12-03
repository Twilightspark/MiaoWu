using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.Knowledge;
using MiaoWu.Infrastructure.Json;
using MiaoWu.Infrastructure.Knowledge;

namespace MiaoWu.Infrastructure.Tools
{
    /// <summary>
    /// 知识工具的共同外壳：参数解析失败、知识异常与取消都转成结构化结果，
    /// 任何情况下都不把异常抛给调度器。
    /// </summary>
    public abstract class KnowledgeToolBase : IAgentTool
    {
        private readonly IKnowledgeService _service;

        protected KnowledgeToolBase(IKnowledgeService service)
        {
            _service = service;
        }

        protected IKnowledgeService Service
        {
            get { return _service; }
        }

        public abstract string Name { get; }

        public abstract string Description { get; }

        public abstract ToolRisk Risk { get; }

        public abstract bool RequiresApproval { get; }

        public virtual ToolApprovalPreview Describe(ToolCall call, ToolContext context)
        {
            return null;
        }

        public async Task<ToolResult> ExecuteAsync(
            ToolCall call,
            ToolContext context,
            CancellationToken cancellationToken)
        {
            if (_service == null)
            {
                return KnowledgeToolHelpers.Failure(
                    call,
                    ToolResultStatus.Failed,
                    "knowledge_unavailable",
                    "当前会话没有个人知识服务。");
            }

            try
            {
                return await ExecuteCoreAsync(call, context, cancellationToken).ConfigureAwait(false);
            }
            catch (KnowledgeException exception)
            {
                return KnowledgeToolHelpers.Error(call, exception);
            }
            catch (ToolArgumentException exception)
            {
                return KnowledgeToolHelpers.Failure(
                    call,
                    ToolResultStatus.InvalidArguments,
                    exception.Code,
                    exception.Message);
            }
            catch (OperationCanceledException)
            {
                return KnowledgeToolHelpers.Failure(
                    call,
                    ToolResultStatus.Cancelled,
                    "cancelled",
                    "知识操作已取消。");
            }
            catch (Exception exception)
            {
                return KnowledgeToolHelpers.Failure(
                    call,
                    ToolResultStatus.Failed,
                    "knowledge_error",
                    "知识操作失败：" + exception.Message);
            }
        }

        protected abstract Task<ToolResult> ExecuteCoreAsync(
            ToolCall call,
            ToolContext context,
            CancellationToken cancellationToken);

        protected static ToolResult Ok(ToolCall call, string content, string summary, bool untrusted)
        {
            return ToolResult.Success(call, content, summary, untrusted, false);
        }
    }

    /// <summary>knowledge_search：标题 / 别名精确命中 + BM25 检索，返回片段与 id。</summary>
    public sealed class KnowledgeSearchTool : KnowledgeToolBase
    {
        public KnowledgeSearchTool(IKnowledgeService service)
            : base(service)
        {
        }

        public override string Name
        {
            get { return ToolNames.KnowledgeSearch; }
        }

        public override string Description
        {
            get
            {
                return "检索个人知识库页面。参数：query（必填）；types / tags（可选，过滤类型与标签）；limit（默认 8，上限 20）。"
                    + "返回 id、标题、摘要、片段与命中方式（title / alias / bm25）；用 knowledge_read 读全文。";
            }
        }

        public override ToolRisk Risk
        {
            get { return ToolRisk.Low; }
        }

        public override bool RequiresApproval
        {
            get { return false; }
        }

        protected override Task<ToolResult> ExecuteCoreAsync(
            ToolCall call,
            ToolContext context,
            CancellationToken cancellationToken)
        {
            string query;
            List<KnowledgePageType> types = new List<KnowledgePageType>();
            List<string> tags = new List<string>();
            int limit;
            try
            {
                ToolArguments arguments = ToolArguments.Parse(call == null ? null : call.ArgumentsJson);
                query = arguments.GetRequiredString("query", 500);
                types = KnowledgeToolHelpers.ParseTypes(arguments.GetOptionalArray("types"));
                tags = KnowledgeToolHelpers.ParseStringArray(arguments.GetOptionalArray("tags"));
                limit = arguments.GetOptionalInt("limit", 8, 1, 20);
            }
            catch (ToolArgumentException exception)
            {
                return Task.FromResult(KnowledgeToolHelpers.Failure(
                    call,
                    ToolResultStatus.InvalidArguments,
                    exception.Code,
                    exception.Message));
            }

            IReadOnlyList<KnowledgeSearchHit> hits = Service.Search(new KnowledgeSearchRequest
            {
                Query = query,
                Types = types,
                Tags = tags,
                Limit = limit
            });

            var builder = new StringBuilder();
            if (hits.Count == 0)
            {
                builder.Append("没有命中「").Append(query).Append("」。");
                builder.Append("\n可以换更短的关键词，或先用 knowledge_list 看全部页面；确实没有时再导入来源。");
                return Task.FromResult(Ok(call, builder.ToString(), "检索知识库：" + query, true));
            }

            builder.Append("知识库检索「").Append(query).Append("」：").Append(hits.Count).Append(" 条命中\n");
            for (int i = 0; i < hits.Count; i++)
            {
                KnowledgeSearchHit hit = hits[i];
                builder.Append('\n').Append(i + 1).Append(". [").Append(KnowledgeToolHelpers.TypeName(hit.Type)).Append("] ")
                    .Append(hit.Title).Append(" · ").Append(hit.Id)
                    .Append(" · ").Append(KnowledgeToolHelpers.StatusName(hit.Status))
                    .Append(" · 更新 ").Append(KnowledgeToolHelpers.FormatTime(hit.Updated))
                    .Append(" · 命中 ").Append(hit.MatchedBy ?? "bm25")
                    .Append("（score ").Append(hit.Score.ToString("0.###", CultureInfo.InvariantCulture)).Append("）\n");
                if (!string.IsNullOrWhiteSpace(hit.Summary))
                {
                    builder.Append("   摘要：").Append(KnowledgeToolHelpers.Shorten(hit.Summary, 160)).Append('\n');
                }

                if (!string.IsNullOrWhiteSpace(hit.Snippet))
                {
                    builder.Append("   片段：").Append(KnowledgeToolHelpers.Shorten(hit.Snippet, 200)).Append('\n');
                }
            }

            builder.Append("\n下一步：挑 1–3 个最相关的 id 调 knowledge_read。");
            return Task.FromResult(Ok(call, builder.ToString(), "检索知识库：" + query, true));
        }
    }

    /// <summary>knowledge_read：按 id 读单页，返回正文、路径与当前哈希。</summary>
    public sealed class KnowledgeReadTool : KnowledgeToolBase
    {
        private const int DefaultMaxBytes = 16000;
        private const int MaxReadBytes = 64000;

        public KnowledgeReadTool(IKnowledgeService service)
            : base(service)
        {
        }

        public override string Name
        {
            get { return ToolNames.KnowledgeRead; }
        }

        public override string Description
        {
            get
            {
                return "读取一页个人知识。参数：id（必填，kn_ 开头）；maxBytes（可选，默认 16000，上限 64000）。"
                    + "返回 frontmatter 摘要、正文、相对路径与当前哈希（写页面时作为 baseHash）。";
            }
        }

        public override ToolRisk Risk
        {
            get { return ToolRisk.Low; }
        }

        public override bool RequiresApproval
        {
            get { return false; }
        }

        protected override Task<ToolResult> ExecuteCoreAsync(
            ToolCall call,
            ToolContext context,
            CancellationToken cancellationToken)
        {
            string id;
            int maxBytes;
            try
            {
                ToolArguments arguments = ToolArguments.Parse(call == null ? null : call.ArgumentsJson);
                id = arguments.GetRequiredString("id", 200);
                maxBytes = arguments.GetOptionalInt("maxBytes", DefaultMaxBytes, 512, MaxReadBytes);
            }
            catch (ToolArgumentException exception)
            {
                return Task.FromResult(KnowledgeToolHelpers.Failure(
                    call,
                    ToolResultStatus.InvalidArguments,
                    exception.Code,
                    exception.Message));
            }

            KnowledgePage page = Service.Read(id);
            var builder = new StringBuilder();
            builder.Append("# ").Append(page.Title).Append("\n\n");
            builder.Append("- id：").Append(page.Id).Append('\n');
            builder.Append("- 类型：").Append(KnowledgeToolHelpers.TypeName(page.Type))
                .Append(" · 状态：").Append(KnowledgeToolHelpers.StatusName(page.Status))
                .Append(" · 更新：").Append(KnowledgeToolHelpers.FormatTime(page.Updated)).Append('\n');
            builder.Append("- 路径：").Append(page.RelativePath).Append('\n');
            builder.Append("- 哈希：sha256:").Append(page.Hash).Append('\n');
            if (page.Sources != null && page.Sources.Count > 0)
            {
                builder.Append("- 来源：").Append(string.Join("、", page.Sources.ToArray())).Append('\n');
            }

            if (page.Tags != null && page.Tags.Count > 0)
            {
                builder.Append("- 标签：").Append(string.Join("、", page.Tags.ToArray())).Append('\n');
            }

            if (!string.IsNullOrWhiteSpace(page.Summary))
            {
                builder.Append("- 摘要：").Append(KnowledgeToolHelpers.Shorten(page.Summary, 300)).Append('\n');
            }

            builder.Append("\n---\n\n");
            string body = page.Body ?? string.Empty;
            bool truncated;
            builder.Append(TruncateUtf8(body, maxBytes, out truncated));
            if (truncated)
            {
                builder.Append("\n\n（正文已按 maxBytes 截断；需要全文时用更大的 maxBytes 再读一次。）");
            }

            return Task.FromResult(Ok(
                call,
                builder.ToString(),
                "读取知识页 " + page.Id,
                true));
        }

        private static string TruncateUtf8(string text, int maxBytes, out bool truncated)
        {
            truncated = false;
            if (string.IsNullOrEmpty(text) || Encoding.UTF8.GetByteCount(text) <= maxBytes)
            {
                return text ?? string.Empty;
            }

            int bytes = 0;
            int index = 0;
            while (index < text.Length)
            {
                int size = Encoding.UTF8.GetByteCount(text.Substring(index, 1));
                if (bytes + size > maxBytes)
                {
                    break;
                }

                bytes += size;
                index++;
            }

            truncated = true;
            return text.Substring(0, index);
        }
    }

    /// <summary>knowledge_list：按类型 / 标签 / 状态列页，不读正文。</summary>
    public sealed class KnowledgeListTool : KnowledgeToolBase
    {
        public KnowledgeListTool(IKnowledgeService service)
            : base(service)
        {
        }

        public override string Name
        {
            get { return ToolNames.KnowledgeList; }
        }

        public override string Description
        {
            get
            {
                return "列出个人知识页面（不读正文）。参数：type（单个类型）、types（类型数组）、tag / tags、status、"
                    + "templates（只看模板）、limit（默认 50，上限 500）。按更新时间倒序，模板排最后。";
            }
        }

        public override ToolRisk Risk
        {
            get { return ToolRisk.Low; }
        }

        public override bool RequiresApproval
        {
            get { return false; }
        }

        protected override Task<ToolResult> ExecuteCoreAsync(
            ToolCall call,
            ToolContext context,
            CancellationToken cancellationToken)
        {
            var query = new KnowledgeQuery();
            try
            {
                ToolArguments arguments = ToolArguments.Parse(call == null ? null : call.ArgumentsJson);

                string typeText = arguments.GetOptionalString("type", null, 40);
                if (!string.IsNullOrWhiteSpace(typeText))
                {
                    KnowledgePageType type;
                    if (!KnowledgePageTypes.TryParse(typeText, out type))
                    {
                        throw new ToolArgumentException("invalid_arguments", "未知的页面类型：" + typeText);
                    }

                    query.Type = type;
                }

                query.Types = KnowledgeToolHelpers.ParseTypes(arguments.GetOptionalArray("types"));
                query.Tag = arguments.GetOptionalString("tag", null, 80);
                query.Tags = KnowledgeToolHelpers.ParseStringArray(arguments.GetOptionalArray("tags"));

                string statusText = arguments.GetOptionalString("status", null, 40);
                if (!string.IsNullOrWhiteSpace(statusText))
                {
                    switch (statusText.Trim().ToLowerInvariant())
                    {
                        case "draft": query.Status = KnowledgePageStatus.Draft; break;
                        case "stable": query.Status = KnowledgePageStatus.Stable; break;
                        case "stale": query.Status = KnowledgePageStatus.Stale; break;
                        case "archived": query.Status = KnowledgePageStatus.Archived; break;
                        default:
                            throw new ToolArgumentException("invalid_arguments", "未知的状态：" + statusText);
                    }
                }

                query.TemplatesOnly = arguments.GetOptionalBool("templates", false);
                query.Limit = arguments.GetOptionalInt("limit", 50, 1, 500);
            }
            catch (ToolArgumentException exception)
            {
                return Task.FromResult(KnowledgeToolHelpers.Failure(
                    call,
                    ToolResultStatus.InvalidArguments,
                    exception.Code,
                    exception.Message));
            }

            IReadOnlyList<KnowledgePageSummary> pages = Service.List(query);
            if (pages.Count == 0)
            {
                return Task.FromResult(Ok(
                    call,
                    "没有匹配的知识页。可以用 knowledge_search 换关键词，或先导入来源并编译。",
                    "列出知识页",
                    true));
            }

            var builder = new StringBuilder();
            builder.Append("知识页：").Append(pages.Count).Append(" 条\n");
            for (int i = 0; i < pages.Count; i++)
            {
                KnowledgePageSummary page = pages[i];
                builder.Append('\n').Append(i + 1).Append(". [").Append(KnowledgeToolHelpers.TypeName(page.Type)).Append("] ")
                    .Append(page.Title).Append(" · ").Append(page.Id)
                    .Append(" · ").Append(KnowledgeToolHelpers.StatusName(page.Status))
                    .Append(" · 更新 ").Append(KnowledgeToolHelpers.FormatTime(page.Updated));
                if (page.Type == KnowledgePageType.Template)
                {
                    builder.Append(" · 模板");
                }

                builder.Append('\n');
                if (!string.IsNullOrWhiteSpace(page.Summary))
                {
                    builder.Append("   ").Append(KnowledgeToolHelpers.Shorten(page.Summary, 160)).Append('\n');
                }
            }

            return Task.FromResult(Ok(call, builder.ToString(), "列出知识页", true));
        }
    }

    /// <summary>knowledge_ingest：把文件 / 文件夹 / URL / 粘贴文本落成 raw。</summary>
    public sealed class KnowledgeIngestTool : KnowledgeToolBase, IToolAuditRedactor
    {
        public KnowledgeIngestTool(IKnowledgeService service)
            : base(service)
        {
        }

        public override string Name
        {
            get { return ToolNames.KnowledgeIngest; }
        }

        public override string Description
        {
            get
            {
                return "导入来源到知识库 raw（不直接写知识页）。参数：path（工作区文件 / 文件夹，受工作区沙箱约束）、"
                    + "url（http/https 公网地址）或 text（粘贴内容）三选一；title、tags、compile（导入后立即编译）。"
                    + "重复内容按 SHA-256 去重并返回既有 raw 路径。";
            }
        }

        public override ToolRisk Risk
        {
            get { return ToolRisk.Medium; }
        }

        public override bool RequiresApproval
        {
            get { return true; }
        }

        public override ToolApprovalPreview Describe(ToolCall call, ToolContext context)
        {
            string target = "粘贴内容";
            string title = null;
            bool compile = false;
            try
            {
                ToolArguments arguments = ToolArguments.Parse(call == null ? null : call.ArgumentsJson);
                string path = arguments.GetOptionalString("path", null, 500);
                string url = arguments.GetOptionalString("url", null, 2000);
                title = arguments.GetOptionalString("title", null, 200);
                compile = arguments.GetOptionalBool("compile", false);
                if (!string.IsNullOrWhiteSpace(path))
                {
                    target = path;
                }
                else if (!string.IsNullOrWhiteSpace(url))
                {
                    target = url;
                }
                else if (!string.IsNullOrWhiteSpace(title))
                {
                    target = "粘贴内容：" + title;
                }
            }
            catch (ToolArgumentException)
            {
            }

            return new ToolApprovalPreview
            {
                Title = "导入知识来源",
                Target = target,
                Summary = "写入知识库 raw" + (compile ? "，并立即编译成知识页" : "（暂不编译）"),
                CanApproveForSession = false,
                CanShowDiff = false
            };
        }

        protected override async Task<ToolResult> ExecuteCoreAsync(
            ToolCall call,
            ToolContext context,
            CancellationToken cancellationToken)
        {
            var request = new KnowledgeIngestRequest();
            try
            {
                ToolArguments arguments = ToolArguments.Parse(call == null ? null : call.ArgumentsJson);
                request.Path = arguments.GetOptionalString("path", null, 500);
                request.Url = arguments.GetOptionalString("url", null, 2000);
                request.Text = arguments.GetOptionalString("text", null, 4000000);
                request.Title = arguments.GetOptionalString("title", null, 200);
                request.Tags = KnowledgeToolHelpers.ParseStringArray(arguments.GetOptionalArray("tags"));
                request.Compile = arguments.GetOptionalBool("compile", false);
                request.Scope = arguments.GetOptionalString("scope", null, 80);
                request.WorkspaceRoot = context == null ? null : context.WorkspaceRoot;
            }
            catch (ToolArgumentException exception)
            {
                return KnowledgeToolHelpers.Failure(
                    call,
                    ToolResultStatus.InvalidArguments,
                    exception.Code,
                    exception.Message);
            }

            int sourceCount = 0;
            if (!string.IsNullOrWhiteSpace(request.Path))
            {
                sourceCount++;
            }

            if (!string.IsNullOrWhiteSpace(request.Url))
            {
                sourceCount++;
            }

            if (!string.IsNullOrWhiteSpace(request.Text))
            {
                sourceCount++;
            }

            if (sourceCount != 1)
            {
                return KnowledgeToolHelpers.Failure(
                    call,
                    ToolResultStatus.InvalidArguments,
                    "invalid_arguments",
                    "path / url / text 必须且只能给一个。");
            }

            KnowledgeIngestResult result = await Service
                .IngestAsync(request, cancellationToken)
                .ConfigureAwait(false);

            var builder = new StringBuilder();
            builder.Append(StatusText(result.Status)).Append("：")
                .Append(result.Message ?? string.Empty).Append('\n');
            foreach (KnowledgeIngestItem item in result.Items)
            {
                builder.Append("- ");
                if (!string.IsNullOrWhiteSpace(item.RawPath))
                {
                    builder.Append('`').Append(item.RawPath).Append("` ");
                }

                if (!string.IsNullOrWhiteSpace(item.Title))
                {
                    builder.Append(item.Title);
                }

                if (item.Duplicate)
                {
                    builder.Append("（重复，未写入）");
                }

                if (!string.IsNullOrWhiteSpace(item.ErrorCode))
                {
                    builder.Append("（").Append(item.ErrorCode).Append("：")
                        .Append(item.Message ?? string.Empty).Append("）");
                }

                builder.Append('\n');
            }

            if (result.NeedsCompile)
            {
                builder.Append("\n下一步：用 knowledge_compile 编译这些 raw（或在导入时传 compile=true）。");
            }
            else if (result.Status == KnowledgeIngestStatus.Duplicate
                || (result.Primary != null && result.Primary.Duplicate))
            {
                builder.Append(KnowledgeToolHelpers.NextStepMarker)
                    .Append(KnowledgeToolHelpers.GuidanceFor("duplicate"));
            }

            string summary = "导入 " + (request.Title ?? request.Path ?? request.Url ?? "粘贴内容");
            if (result.Status == KnowledgeIngestStatus.Failed || result.Status == KnowledgeIngestStatus.Partial)
            {
                return KnowledgeToolHelpers.Failure(
                    call,
                    ToolResultStatus.Failed,
                    result.ErrorCode ?? "knowledge_ingest_failed",
                    builder.ToString());
            }

            return Ok(call, builder.ToString(), summary, false);
        }

        private static string StatusText(KnowledgeIngestStatus status)
        {
            switch (status)
            {
                case KnowledgeIngestStatus.Ingested: return "导入成功";
                case KnowledgeIngestStatus.Duplicate: return "已存在（未重复写入）";
                case KnowledgeIngestStatus.Partial: return "部分导入";
                default: return "导入失败";
            }
        }

        /// <summary>
        /// 审计只记来源类型与标题，不记粘贴正文 / 网页正文；正文可能包含密钥、证件号等敏感信息。
        /// </summary>
        public string GetAuditArguments(ToolCall call, ToolContext context)
        {
            try
            {
                ToolArguments arguments = ToolArguments.Parse(call == null ? null : call.ArgumentsJson);
                string path = arguments.GetOptionalString("path", null, 500);
                string url = arguments.GetOptionalString("url", null, 2000);
                string title = arguments.GetOptionalString("title", null, 200);
                string text = arguments.GetOptionalString("text", null, 4000000);
                string kind = !string.IsNullOrWhiteSpace(path)
                    ? "path=" + path
                    : (!string.IsNullOrWhiteSpace(url) ? "url=" + url : "text=" + (text ?? string.Empty).Length + "chars");
                return kind + (string.IsNullOrWhiteSpace(title) ? string.Empty : " title=" + title);
            }
            catch (ToolArgumentException)
            {
                return "knowledge_ingest";
            }
        }
    }

    /// <summary>knowledge_compile：把一份 raw 编译成知识页。</summary>
    public sealed class KnowledgeCompileTool : KnowledgeToolBase
    {
        public KnowledgeCompileTool(IKnowledgeService service)
            : base(service)
        {
        }

        public override string Name
        {
            get { return ToolNames.KnowledgeCompile; }
        }

        public override string Description
        {
            get
            {
                return "编译一份 raw：宿主分块（≤12 块）、逐块抽取、匹配实体 / 概念页并应用补丁，"
                    + "同时更新 index.md / log.md / overview.md。参数：raw（raw 目录下的相对路径）；force（已编译过时强制重编）。";
            }
        }

        public override ToolRisk Risk
        {
            get { return ToolRisk.Medium; }
        }

        public override bool RequiresApproval
        {
            get { return true; }
        }

        public override ToolApprovalPreview Describe(ToolCall call, ToolContext context)
        {
            string raw = null;
            bool force = false;
            try
            {
                ToolArguments arguments = ToolArguments.Parse(call == null ? null : call.ArgumentsJson);
                raw = arguments.GetOptionalString("raw", null, 500);
                force = arguments.GetOptionalBool("force", false);
            }
            catch (ToolArgumentException)
            {
            }

            return new ToolApprovalPreview
            {
                Title = "编译知识来源",
                Target = raw ?? string.Empty,
                Summary = "分块抽取并写知识页（单次 ≤ 24 页）" + (force ? "；强制重编" : string.Empty),
                CanApproveForSession = false,
                CanShowDiff = false
            };
        }

        protected override async Task<ToolResult> ExecuteCoreAsync(
            ToolCall call,
            ToolContext context,
            CancellationToken cancellationToken)
        {
            string raw;
            bool force;
            try
            {
                ToolArguments arguments = ToolArguments.Parse(call == null ? null : call.ArgumentsJson);
                raw = arguments.GetRequiredString("raw", 500);
                force = arguments.GetOptionalBool("force", false);
            }
            catch (ToolArgumentException exception)
            {
                return KnowledgeToolHelpers.Failure(
                    call,
                    ToolResultStatus.InvalidArguments,
                    exception.Code,
                    exception.Message);
            }

            KnowledgeCompileResult result = await Service.CompileAsync(
                new KnowledgeCompileRequest { RawPath = raw, Force = force },
                cancellationToken).ConfigureAwait(false);

            if (!result.Success)
            {
                return KnowledgeToolHelpers.Failure(
                    call,
                    ToolResultStatus.Failed,
                    result.ErrorCode ?? "knowledge_compile_failed",
                    result.Message ?? "编译失败。");
            }

            var builder = new StringBuilder();
            builder.Append(result.Message ?? "编译完成。").Append("\n\n");
            builder.Append("- jobId：").Append(result.JobId ?? "无").Append('\n');
            builder.Append("- raw：").Append(result.RawPath ?? raw).Append('\n');
            builder.Append("- 来源页：").Append(result.SourcePageId ?? "无").Append('\n');
            builder.Append("- 新增页：").Append(KnowledgeToolHelpers.JoinIds(result.PagesCreated)).Append('\n');
            builder.Append("- 更新页：").Append(KnowledgeToolHelpers.JoinIds(result.PagesUpdated)).Append('\n');
            if (result.Conflicts.Count > 0)
            {
                builder.Append("- 待复核（review: pending，已跳过）：")
                    .Append(KnowledgeToolHelpers.JoinIds(result.Conflicts)).Append('\n');
            }

            builder.Append("- 用量：").Append(result.TokensIn).Append(" → ").Append(result.TokensOut)
                .Append(" tokens，").Append(result.Calls).Append(" 次模型调用，")
                .Append(result.DurationMilliseconds).Append(" ms\n");
            if (!string.IsNullOrWhiteSpace(result.JobId))
            {
                builder.Append("- 任务记录：.state/jobs/").Append(result.JobId).Append(".json\n");
            }

            if (result.Warnings.Count > 0)
            {
                builder.Append("\n提醒：\n");
                foreach (string warning in result.Warnings)
                {
                    builder.Append("- ").Append(warning).Append('\n');
                }
            }

            if (result.Partial)
            {
                builder.Append("\n本次为部分成功；失败的块可缩小来源后重编，或稍后用同一 raw 重试。");
            }

            return Ok(call, builder.ToString(), "编译 " + raw, false);
        }
    }

    /// <summary>knowledge_write：应用受控补丁（createPage / appendSection / replaceSection / setMeta / addLink）。</summary>
    public sealed class KnowledgeWriteTool : KnowledgeToolBase, IToolAuditRedactor
    {
        private const int MaxOperations = 24;

        public KnowledgeWriteTool(IKnowledgeService service)
            : base(service)
        {
        }

        public override string Name
        {
            get { return ToolNames.KnowledgeWrite; }
        }

        public override string Description
        {
            get
            {
                return "受控写入知识页。参数：pageId（更新时必填；新建时为空）、baseHash（知识 read 返回的哈希，"
                    + "可带 sha256: 前缀）、operations（数组，最多 24 个，支持 createPage / appendSection / "
                    + "replaceSection / setMeta / addLink）。replaceSection 不能碰「笔记 / 我的看法 / 待办」。"
                    + "返回 diff 与新的当前哈希。";
            }
        }

        public override ToolRisk Risk
        {
            get { return ToolRisk.Medium; }
        }

        public override bool RequiresApproval
        {
            get { return true; }
        }

        public override ToolApprovalPreview Describe(ToolCall call, ToolContext context)
        {
            string pageId = null;
            int operations = 0;
            string kinds = null;
            try
            {
                ToolArguments arguments = ToolArguments.Parse(call == null ? null : call.ArgumentsJson);
                pageId = arguments.GetOptionalString("pageId", null, 200);
                IReadOnlyList<JsonValue> array = arguments.GetOptionalArray("operations");
                if (array != null)
                {
                    operations = array.Count;
                    var names = new List<string>();
                    foreach (JsonValue item in array)
                    {
                        string kind = item == null ? null : KindOf(item);
                        if (!string.IsNullOrWhiteSpace(kind))
                        {
                            names.Add(kind);
                        }
                    }

                    kinds = string.Join(" / ", names.ToArray());
                }
            }
            catch (ToolArgumentException)
            {
            }

            return new ToolApprovalPreview
            {
                Title = string.IsNullOrWhiteSpace(pageId) ? "新建知识页" : "修改知识页",
                Target = string.IsNullOrWhiteSpace(pageId) ? "（createPage）" : pageId,
                Summary = operations == 0
                    ? "没有操作"
                    : operations + " 个操作" + (string.IsNullOrWhiteSpace(kinds) ? string.Empty : "：" + kinds),
                CanApproveForSession = false,
                CanShowDiff = false
            };
        }

        protected override async Task<ToolResult> ExecuteCoreAsync(
            ToolCall call,
            ToolContext context,
            CancellationToken cancellationToken)
        {
            var request = new KnowledgeWriteRequest();
            try
            {
                ToolArguments arguments = ToolArguments.Parse(call == null ? null : call.ArgumentsJson);
                request.PageId = arguments.GetOptionalString("pageId", null, 200);
                request.BaseHash = arguments.GetOptionalString("baseHash", null, 200);
                request.Type = arguments.GetOptionalString("type", null, 40);
                request.Title = arguments.GetOptionalString("title", null, 200);
                request.Summary = arguments.GetOptionalString("summary", null, 4000);

                IReadOnlyList<JsonValue> array = arguments.GetOptionalArray("operations");
                if (array != null)
                {
                    foreach (JsonValue item in array)
                    {
                        if (item == null || item.Kind != JsonKind.Object)
                        {
                            return KnowledgeToolHelpers.Failure(
                                call,
                                ToolResultStatus.InvalidArguments,
                                "invalid_arguments",
                                "operations 里每一项都必须是对象。");
                        }

                        request.Operations.Add(ReadOperation(item));
                    }
                }
            }
            catch (ToolArgumentException exception)
            {
                return KnowledgeToolHelpers.Failure(
                    call,
                    ToolResultStatus.InvalidArguments,
                    exception.Code,
                    exception.Message);
            }

            if (request.Operations.Count == 0)
            {
                return KnowledgeToolHelpers.Failure(
                    call,
                    ToolResultStatus.InvalidArguments,
                    "invalid_arguments",
                    "operations 不能为空。");
            }

            if (request.Operations.Count > MaxOperations)
            {
                return KnowledgeToolHelpers.Failure(
                    call,
                    ToolResultStatus.InvalidArguments,
                    "knowledge_too_many_operations",
                    "单次最多 " + MaxOperations + " 个操作，请拆成多次。");
            }

            KnowledgeWriteResult result = await Service
                .WriteAsync(request, cancellationToken)
                .ConfigureAwait(false);

            if (!result.Success)
            {
                string message = result.Message ?? "写入失败。";
                if (!string.IsNullOrWhiteSpace(result.CurrentHash))
                {
                    message += "\n当前哈希：sha256:" + result.CurrentHash;
                }

                return KnowledgeToolHelpers.Failure(
                    call,
                    KnowledgeToolHelpers.StatusFor(result.ErrorCode),
                    result.ErrorCode ?? "knowledge_write_failed",
                    message);
            }

            var builder = new StringBuilder();
            builder.Append(result.Created ? "已新建知识页：" : "已更新知识页：")
                .Append(result.PageId).Append('\n');
            builder.Append("- 当前哈希：sha256:").Append(result.CurrentHash).Append("（下次写入的 baseHash）\n");
            builder.Append("- 操作：").Append(KnowledgeToolHelpers.JoinIds(result.AppliedOperations)).Append('\n');
            if (string.IsNullOrWhiteSpace(result.Diff))
            {
                builder.Append("- diff：内容没有变化\n");
            }
            else
            {
                builder.Append("\n```diff\n").Append(Truncate(result.Diff, 4000)).Append("\n```\n");
            }

            builder.Append("\n下一步：需要再改时用新的 baseHash 调 knowledge_write；新的 id 可直接 knowledge_read。");
            return Ok(call, builder.ToString(), "写入知识页 " + result.PageId, false);
        }

        private static KnowledgePatchOperation ReadOperation(JsonValue item)
        {
            return new KnowledgePatchOperation
            {
                Kind = StringOf(item, "kind"),
                Section = StringOf(item, "section"),
                Markdown = StringOf(item, "markdown"),
                Key = StringOf(item, "key"),
                Value = StringOf(item, "value"),
                Link = StringOf(item, "link"),
                Type = StringOf(item, "type"),
                Title = StringOf(item, "title"),
                Summary = StringOf(item, "summary"),
                Body = StringOf(item, "body"),
                Source = StringOf(item, "source")
            };
        }

        private static string KindOf(JsonValue item)
        {
            return StringOf(item, "kind");
        }

        private static string StringOf(JsonValue item, string name)
        {
            JsonValue value = item == null ? null : item.Get(name);
            return value == null ? null : value.AsString(null);
        }

        private static string Truncate(string text, int maxChars)
        {
            string value = text ?? string.Empty;
            return value.Length <= maxChars ? value : value.Substring(0, maxChars) + "\n…（diff 已截断）";
        }

        /// <summary>审计只记页面与操作个数，不记 markdown 正文。</summary>
        public string GetAuditArguments(ToolCall call, ToolContext context)
        {
            try
            {
                ToolArguments arguments = ToolArguments.Parse(call == null ? null : call.ArgumentsJson);
                string pageId = arguments.GetOptionalString("pageId", null, 200);
                var operations = arguments.GetOptionalArray("operations");
                return "pageId=" + (pageId ?? "（新建）") + " operations=" + (operations == null ? 0 : operations.Count);
            }
            catch (ToolArgumentException)
            {
                return "knowledge_write";
            }
        }
    }

    /// <summary>knowledge_lint：跑 21 条确定性体检，报告写入 .state/lint/latest.json。</summary>
    public sealed class KnowledgeLintTool : KnowledgeToolBase
    {
        public KnowledgeLintTool(IKnowledgeService service)
            : base(service)
        {
        }

        public override string Name
        {
            get { return ToolNames.KnowledgeLint; }
        }

        public override string Description
        {
            get
            {
                return "跑 21 条确定性体检（frontmatter、断链、孤儿、索引、raw、编码、模板变量等），"
                    + "只读、毫秒级、不改页面。参数：scope（默认 all）。报告写入 .state/lint/latest.json。";
            }
        }

        public override ToolRisk Risk
        {
            get { return ToolRisk.Low; }
        }

        public override bool RequiresApproval
        {
            get { return false; }
        }

        protected override Task<ToolResult> ExecuteCoreAsync(
            ToolCall call,
            ToolContext context,
            CancellationToken cancellationToken)
        {
            string scope = "all";
            try
            {
                ToolArguments arguments = ToolArguments.Parse(call == null ? null : call.ArgumentsJson);
                scope = arguments.GetOptionalString("scope", "all", 40);
            }
            catch (ToolArgumentException exception)
            {
                return Task.FromResult(KnowledgeToolHelpers.Failure(
                    call,
                    ToolResultStatus.InvalidArguments,
                    exception.Code,
                    exception.Message));
            }

            KnowledgeLintReport report = Service.Lint(scope);
            var builder = new StringBuilder();
            builder.Append("体检完成：").Append(report.PageCount).Append(" 页，")
                .Append(report.ErrorCount).Append(" 错误 / ")
                .Append(report.WarningCount).Append(" 警告 / ")
                .Append(report.InfoCount).Append(" 提示")
                .Append("（生成于 ").Append(KnowledgeToolHelpers.FormatTime(report.GeneratedAt)).Append("）\n");

            if (report.Findings.Count == 0)
            {
                builder.Append("\n没有发现问题。");
            }
            else
            {
                int limit = Math.Min(report.Findings.Count, 40);
                builder.Append("\n");
                for (int i = 0; i < limit; i++)
                {
                    KnowledgeLintFinding finding = report.Findings[i];
                    builder.Append("- [").Append(finding.Code).Append("][")
                        .Append(SeverityText(finding.Severity)).Append("] ");
                    if (!string.IsNullOrWhiteSpace(finding.PageId))
                    {
                        builder.Append(finding.PageId).Append(" · ");
                    }

                    builder.Append(KnowledgeToolHelpers.Shorten(finding.Detail, 200)).Append('\n');
                }

                if (report.Findings.Count > limit)
                {
                    builder.Append("…还有 ").Append(report.Findings.Count - limit).Append(" 条，见报告文件。\n");
                }
            }

            builder.Append("\n报告：.state/lint/latest.json");
            return Task.FromResult(Ok(call, builder.ToString(), "知识体检", false));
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
    }
}
