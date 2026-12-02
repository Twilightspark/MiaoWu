using System;

namespace MiaoWu.Core.Agents
{
    /// <summary>
    /// 一次对话压缩的结果。消息本身不删：界面上仍能回看，只是下一次请求不再把它们
    /// 逐条送给模型，而是用 <see cref="Summary"/> 代替。
    ///
    /// v1 额外记录 Epoch（两次压缩之间为一个 Epoch）、切点、压缩前后的估算 token 与触发原因，
    /// 供读数、自动压缩节流与「压缩失败可回退」的诊断使用。
    /// </summary>
    public sealed class AgentCompaction
    {
        /// <summary>模型写的结构化摘要（七段：目标 / 硬约束 / 决策 / 失败与坑 / 产物 / 未决问题 / 下一步）。</summary>
        public string Summary { get; set; }

        /// <summary>压缩时消息列表里已被摘要覆盖的消息总数（绝对条数）。</summary>
        public int CoveredMessages { get; set; }

        /// <summary>被覆盖的最后一条消息 id；重放时优先按它定位切点，避免条数漂移。</summary>
        public string LastCoveredMessageId { get; set; }

        /// <summary>本次压缩之后的 Epoch 序号（从 1 开始）；每次压缩 +1。</summary>
        public int Epoch { get; set; }

        /// <summary>压缩前的估算上下文 token。</summary>
        public int BeforeTokens { get; set; }

        /// <summary>压缩后的估算上下文 token（摘要 + 最近内容 + 稳定前缀）。</summary>
        public int AfterTokens { get; set; }

        /// <summary>触发原因：<c>manual</c> / <c>requested</c> / <c>auto</c>。</summary>
        public string Reason { get; set; }

        public DateTimeOffset CompactedAt { get; set; }

        public AgentCompaction Clone()
        {
            return new AgentCompaction
            {
                Summary = Summary,
                CoveredMessages = CoveredMessages,
                LastCoveredMessageId = LastCoveredMessageId,
                Epoch = Epoch,
                BeforeTokens = BeforeTokens,
                AfterTokens = AfterTokens,
                Reason = Reason,
                CompactedAt = CompactedAt
            };
        }
    }

    /// <summary>`/compact` / 自动压缩 / 模型申请压缩的返回值；失败时带一句可展示的中文原因。</summary>
    public sealed class AgentCompactionResult
    {
        public bool Succeeded { get; set; }

        public string Summary { get; set; }

        /// <summary>本次新收进摘要的消息条数。</summary>
        public int CoveredMessages { get; set; }

        /// <summary>压缩后的 Epoch。</summary>
        public int Epoch { get; set; }

        public int BeforeTokens { get; set; }

        public int AfterTokens { get; set; }

        public string Reason { get; set; }

        public string Error { get; set; }

        public static AgentCompactionResult Success(
            string summary,
            int coveredMessages,
            int epoch = 0,
            int beforeTokens = 0,
            int afterTokens = 0,
            string reason = null)
        {
            return new AgentCompactionResult
            {
                Succeeded = true,
                Summary = summary,
                CoveredMessages = coveredMessages,
                Epoch = epoch,
                BeforeTokens = beforeTokens,
                AfterTokens = afterTokens,
                Reason = reason
            };
        }

        public static AgentCompactionResult Failure(string error)
        {
            return new AgentCompactionResult
            {
                Succeeded = false,
                Error = error ?? "压缩失败。"
            };
        }
    }
}
