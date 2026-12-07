using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MiaoWu.Core.Knowledge
{
    /// <summary>页面关系（详情「关系」页签）：反向链接、出链、同来源页与相关页。</summary>
    public sealed class KnowledgePageRelations
    {
        public KnowledgePageRelations()
        {
            Inbound = new List<KnowledgePageSummary>();
            Outbound = new List<KnowledgePageSummary>();
            SameSource = new List<KnowledgePageSummary>();
            Related = new List<KnowledgePageSummary>();
        }

        public List<KnowledgePageSummary> Inbound { get; set; }

        public List<KnowledgePageSummary> Outbound { get; set; }

        public List<KnowledgePageSummary> SameSource { get; set; }

        public List<KnowledgePageSummary> Related { get; set; }
    }

    /// <summary>知识库统计，供页面页头显示。</summary>
    public sealed class KnowledgeStats
    {
        public int PageCount { get; set; }

        public int SourceCount { get; set; }

        public int PendingReviewCount { get; set; }

        public int TemplateCount { get; set; }

        public DateTimeOffset? LastLintAt { get; set; }

        /// <summary>最近一次体检报告里的发现总数（写入报告时已排除当时的忽略项）。</summary>
        public int LastLintFindings { get; set; }

        /// <summary>最近一次体检里已被忽略的发现数（详情面板与入口提醒都不再计入）。</summary>
        public int IgnoredLintFindings { get; set; }

        /// <summary>
        /// 未处理的体检发现数：只算错误与警告，且排除已忽略项。
        /// 提示级（孤儿页、模板变量说明这类）不进这个计数，避免默认库常年亮着提醒点。
        /// </summary>
        public int UnresolvedLintFindings { get; set; }

        /// <summary>是否有未处理体检结果（左栏入口琥珀点）。</summary>
        public bool HasUnresolvedLint
        {
            get { return UnresolvedLintFindings > 0; }
        }
    }

    /// <summary>
    /// 知识库的唯一访问面。工具、页面与编译器都通过它读写，
    /// 路径校验、索引、备份与落盘细节全部在实现里，调用方不直接接触文件。
    /// </summary>
    public interface IKnowledgeService
    {
        /// <summary>当前知识库信息；未启用或根不可用时 <see cref="KnowledgeLibraryInfo.Available"/> 为 false。</summary>
        KnowledgeLibraryInfo GetInfo();

        KnowledgeStats GetStats();

        IReadOnlyList<KnowledgePageSummary> List(KnowledgeQuery query);

        KnowledgePage Read(string id);

        IReadOnlyList<KnowledgeSearchHit> Search(KnowledgeSearchRequest request);

        KnowledgePageRelations GetRelations(string pageId);

        /// <summary>导入来源（文件 / 文件夹 / URL / 文本）。不调模型。</summary>
        Task<KnowledgeIngestResult> IngestAsync(
            KnowledgeIngestRequest request,
            CancellationToken cancellationToken);

        /// <summary>编译一份 raw；由宿主分块、抽取、匹配并应用补丁。</summary>
        Task<KnowledgeCompileResult> CompileAsync(
            KnowledgeCompileRequest request,
            CancellationToken cancellationToken);

        /// <summary>应用受控补丁；BaseHash 不一致返回 <c>knowledge_conflict</c>。</summary>
        Task<KnowledgeWriteResult> WriteAsync(
            KnowledgeWriteRequest request,
            CancellationToken cancellationToken);

        /// <summary>跑 21 条确定性体检并把报告写到 <c>.state/lint/latest.json</c>。</summary>
        KnowledgeLintReport Lint(string scope);

        /// <summary>
        /// 已忽略的体检发现键（<see cref="KnowledgeLintKeys.For(KnowledgeLintFinding)"/>），
        /// 持久化在 <c>.state/lint-ignore.json</c>，重启后仍然生效。
        /// </summary>
        IReadOnlyList<string> GetIgnoredLintKeys();

        /// <summary>持久化忽略一条体检发现；同一条再次出现时不再计入报告与提醒点。</summary>
        void IgnoreLintFinding(KnowledgeLintFinding finding);

        /// <summary>
        /// 按实际页面重建 <c>wiki/index.md</c>（只在内容不一致时写入），返回是否发生写入。
        /// 首次释放模板、或索引页还是空壳时由页面调用，避免每条页面都被体检判成「不在索引里」。
        /// </summary>
        bool EnsurePageIndex();

        /// <summary>重建派生索引（pages / links / search）；损坏时页面与工具都会调用。</summary>
        void RebuildIndex();

        /// <summary>创建或补齐内置模板，返回实际写入的模板数。</summary>
        int EnsureTemplates();
    }

    /// <summary>一次编译模型调用的结果。</summary>
    public sealed class KnowledgeModelResponse
    {
        public bool Success { get; set; }

        public string Text { get; set; }

        public int TokensIn { get; set; }

        public int TokensOut { get; set; }

        public string ErrorCode { get; set; }

        public string ErrorMessage { get; set; }
    }

    /// <summary>
    /// 编译器的单次模型调用接缝：返回严格 JSON 文本。实现负责选模型、鉴权与超时；
    /// 编译器只做分块、提示词与补丁，不直接接触 Provider。
    /// </summary>
    public interface IKnowledgeModelClient
    {
        Task<KnowledgeModelResponse> CompleteAsync(
            string systemPrompt,
            string userPrompt,
            CancellationToken cancellationToken);
    }
}
