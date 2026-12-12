using System;
using System.Collections.Generic;
using MiaoWu.Core.Models;

namespace MiaoWu.Core.Agents
{
    /// <summary>用户消息的来源标记；持久化在 JSONL 的 <c>source</c> 字段上。</summary>
    public static class AgentMessageSources
    {
        /// <summary>
        /// 「继续」请求：暂停后点继续发出去的空用户消息。它只用来开新一轮，
        /// 不带任何文本（DSH 的手动继续也是空 user/message，不写「继续」两个字）。
        /// </summary>
        public const string Continue = "continue";

        /// <summary>
        /// 运行时汇报子智能体结算的通知（form: notice）。它必须是 user 角色，
        /// 模型才看得到；但界面不能把它画成用户气泡（用户没说过这句话）。
        /// </summary>
        public const string SubagentSettled = "subagent-settled";

        /// <summary>同树另一个智能体发来的消息（form: relay）。</summary>
        public const string AgentMessage = "agent-message";

        /// <summary>消息来源是否由运行时生成（不是用户亲手发的）。</summary>
        public static bool IsRuntimeGenerated(string source)
        {
            return string.Equals(source, SubagentSettled, StringComparison.Ordinal)
                || string.Equals(source, AgentMessage, StringComparison.Ordinal)
                || string.Equals(source, Continue, StringComparison.Ordinal);
        }
    }

    public enum AgentMessageRole
    {
        User,
        Assistant,

        /// <summary>工具结果消息。不直接显示为气泡，渲染成工具卡。</summary>
        ToolResult
    }

    /// <summary>
    /// 消息状态。磁盘上只持久化 Pending / Streaming / Completed / Failed；
    /// 加载时仍为 Streaming 的助手消息会被重放为 <see cref="Interrupted"/>。
    /// </summary>
    public enum AgentMessageStatus
    {
        Pending,
        Streaming,
        Completed,
        Interrupted,
        Failed
    }

    /// <summary>
    /// 消息内容块。text / thinking / image / toolCall 都是活跃路径（图片附件、工具回合都会用到），
    /// 序列化时保留未知字段，避免旧版本读写新版本会话时丢数据。
    /// </summary>
    public sealed class AgentContentBlock
    {
        /// <summary>"text" | "thinking" | "image" | "toolCall"。</summary>
        public string Type { get; set; }

        public string Text { get; set; }

        public string Thinking { get; set; }

        public string MimeType { get; set; }

        public string Data { get; set; }

        public string ToolCallId { get; set; }

        public string ToolName { get; set; }

        public string ArgumentsJson { get; set; }

        /// <summary>toolResult 块：结果正文、是否错误、截断与完整输出路径。</summary>
        public string ResultContent { get; set; }

        public bool IsError { get; set; }

        public bool Truncated { get; set; }

        public string FullOutputPath { get; set; }

        /// <summary>toolImage 块：截图缓存路径、哈希与尺寸；<see cref="Data"/> 不落盘。</summary>
        public string ImagePath { get; set; }

        public string ImageSha256 { get; set; }

        public int ImageWidth { get; set; }

        public int ImageHeight { get; set; }

        /// <summary>toolImage 块的说明（窗口标题等）。</summary>
        public string Caption { get; set; }

        /// <summary>
        /// toolImage 块的分组键（窗口 ID / 屏幕）。装配请求时同一分组只保留最近
        /// <see cref="ToolImageHistoryPolicy.MaxImagesPerGroup"/> 张截图。
        /// </summary>
        public string ImageGroup { get; set; }

        /// <summary>thinking signature / thoughtSignature，原样回放。</summary>
        public string Signature { get; set; }

        public AgentContentBlock Clone()
        {
            return new AgentContentBlock
            {
                Type = Type,
                Text = Text,
                Thinking = Thinking,
                MimeType = MimeType,
                Data = Data,
                ToolCallId = ToolCallId,
                ToolName = ToolName,
                ArgumentsJson = ArgumentsJson,
                ResultContent = ResultContent,
                IsError = IsError,
                Truncated = Truncated,
                FullOutputPath = FullOutputPath,
                ImagePath = ImagePath,
                ImageSha256 = ImageSha256,
                ImageWidth = ImageWidth,
                ImageHeight = ImageHeight,
                Caption = Caption,
                ImageGroup = ImageGroup,
                Signature = Signature
            };
        }
    }

    /// <summary>
    /// 会话中的一条消息。助手占位先以 Streaming 落盘，完成/失败时再追加
    /// 权威内容，因此“正在生成”的消息在崩溃后可以恢复成“已中断”。
    /// </summary>
    public sealed class AgentMessage
    {
        public AgentMessage()
        {
            Blocks = new List<AgentContentBlock>();
            CreatedAt = DateTimeOffset.UtcNow;
            Status = AgentMessageStatus.Pending;
        }

        public string Id { get; set; }

        public AgentMessageRole Role { get; set; }

        public AgentMessageStatus Status { get; set; }

        public List<AgentContentBlock> Blocks { get; set; }

        public string ProviderId { get; set; }

        public string ModelId { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        /// <summary>
        /// 助手消息完成 / 失败的落定时刻。运行时由会话写入、回放时由
        /// <c>message.completed</c> 事件时间补齐；旧数据可能为空，调用方回退 <see cref="CreatedAt"/>。
        /// </summary>
        public DateTimeOffset? CompletedAt { get; set; }

        public TokenUsage Usage { get; set; }

        public StopReason? StopReason { get; set; }

        /// <summary>失败时给用户看的短句；详细诊断在会话事件里。</summary>
        public string ErrorMessage { get; set; }

        /// <summary>role = ToolResult 时必填，关联助手消息里的 ToolCall.Id。</summary>
        public string ToolCallId { get; set; }

        public string ToolName { get; set; }

        public bool IsError { get; set; }

        /// <summary>
        /// 这条消息的来源。普通用户输入为空；「继续」请求是
        /// <see cref="AgentMessageSources.Continue"/>——它带着这条空用户消息开新一轮、
        /// 给轮次计时与执行过程组当锚点，但不含任何文本，也绝不会补一个「继续」字。
        /// 子智能体结算通知是 <see cref="AgentMessageSources.SubagentSettled"/>，
        /// 同树成员发来的话是 <see cref="AgentMessageSources.AgentMessage"/>。
        /// </summary>
        public string Source { get; set; }

        /// <summary>
        /// 通知类消息的一行摘要（界面折叠行用）。只为
        /// <see cref="AgentMessageSources.SubagentSettled"/> 写；普通用户消息为空。
        /// </summary>
        public string SourceSummary { get; set; }

        /// <summary>relay 类消息的发送者会话 id；其余为空。</summary>
        public string SenderSessionId { get; set; }

        public AgentMessage Clone()
        {
            var copy = new AgentMessage
            {
                Id = Id,
                Role = Role,
                Status = Status,
                ProviderId = ProviderId,
                ModelId = ModelId,
                CreatedAt = CreatedAt,
                CompletedAt = CompletedAt,
                Usage = Usage == null ? null : Usage.Clone(),
                StopReason = StopReason,
                ErrorMessage = ErrorMessage,
                ToolCallId = ToolCallId,
                ToolName = ToolName,
                IsError = IsError,
                Source = Source,
                SourceSummary = SourceSummary,
                SenderSessionId = SenderSessionId,
                Blocks = new List<AgentContentBlock>()
            };

            if (Blocks != null)
            {
                foreach (AgentContentBlock block in Blocks)
                {
                    if (block != null)
                    {
                        copy.Blocks.Add(block.Clone());
                    }
                }
            }

            return copy;
        }

        /// <summary>拼接所有文本块，供标题、预览与纯文本导出使用。</summary>
        public string GetText()
        {
            if (Blocks == null || Blocks.Count == 0)
            {
                return string.Empty;
            }

            var builder = new System.Text.StringBuilder();
            foreach (AgentContentBlock block in Blocks)
            {
                if (block == null)
                {
                    continue;
                }

                if (string.Equals(block.Type, "text", StringComparison.Ordinal)
                    && !string.IsNullOrEmpty(block.Text))
                {
                    builder.Append(block.Text);
                }
                else if (string.Equals(block.Type, "toolResult", StringComparison.Ordinal)
                    && !string.IsNullOrEmpty(block.ResultContent))
                {
                    builder.Append(block.ResultContent);
                }
            }

            return builder.ToString();
        }

        public static AgentMessage CreateUser(string id, string text)
        {
            var message = new AgentMessage
            {
                Id = id,
                Role = AgentMessageRole.User,
                Status = AgentMessageStatus.Completed
            };

            message.Blocks.Add(new AgentContentBlock
            {
                Type = "text",
                Text = text ?? string.Empty
            });

            return message;
        }

        /// <summary>
        /// 「继续」请求的用户消息：没有内容块，因此在装配请求时被 <c>ToLlmMessage</c> 跳过，
        /// 模型看到的上下文与暂停前完全一样，不会凭空多出一句「继续」。
        /// 对齐 DSH 的手动继续（空 user/message，source.kind = retry）。
        /// </summary>
        public static AgentMessage CreateContinuationUser(string id)
        {
            return new AgentMessage
            {
                Id = id,
                Role = AgentMessageRole.User,
                Status = AgentMessageStatus.Completed,
                Source = AgentMessageSources.Continue
            };
        }

        /// <summary>
        /// 带来源的用户消息：子智能体结算通知（notice）与同树成员发来的话（relay）。
        /// 仍是 user 角色——模型必须看得到，否则通知等于被吞掉。
        /// </summary>
        public static AgentMessage CreateSourcedUser(
            string id,
            string text,
            string source,
            string sourceSummary,
            string senderSessionId)
        {
            AgentMessage message = CreateUser(id, text);
            message.Source = source;
            message.SourceSummary = string.IsNullOrWhiteSpace(sourceSummary) ? null : sourceSummary.Trim();
            message.SenderSessionId = string.IsNullOrWhiteSpace(senderSessionId) ? null : senderSessionId;
            return message;
        }

        public static AgentMessage CreateAssistantPlaceholder(
            string id,
            string providerId,
            string modelId)
        {
            return new AgentMessage
            {
                Id = id,
                Role = AgentMessageRole.Assistant,
                Status = AgentMessageStatus.Streaming,
                ProviderId = providerId,
                ModelId = modelId
            };
        }

        public static AgentMessage CreateToolResult(
            string id,
            string toolCallId,
            string toolName,
            string content,
            bool isError,
            bool truncated,
            string fullOutputPath)
        {
            var message = new AgentMessage
            {
                Id = id,
                Role = AgentMessageRole.ToolResult,
                Status = AgentMessageStatus.Completed,
                ToolCallId = toolCallId,
                ToolName = toolName,
                IsError = isError
            };

            message.Blocks.Add(new AgentContentBlock
            {
                Type = "toolResult",
                ToolCallId = toolCallId,
                ToolName = toolName,
                ResultContent = content ?? string.Empty,
                IsError = isError,
                Truncated = truncated,
                FullOutputPath = fullOutputPath
            });

            return message;
        }
    }

    /// <summary>
    /// UI 交给运行时的一条输入。ClientMessageId 由 UI 生成，用于乐观回显去重。
    /// </summary>
    public sealed class AgentInput
    {
        public string ClientMessageId { get; set; }

        public List<AgentContentBlock> Blocks { get; set; }

        /// <summary>为空表示使用会话默认 Provider。</summary>
        public string ProviderId { get; set; }

        /// <summary>为空表示使用会话默认模型。</summary>
        public string ModelId { get; set; }

        /// <summary>单条输入的推理等级覆盖；为空表示沿用会话 / 设置的默认档。</summary>
        public string ReasoningEffort { get; set; }

        /// <summary>
        /// 这条输入是暂停后的「继续」请求：允许没有文本，落盘成一条空用户消息，
        /// 但不往模型请求里加任何内容（DSH 的手动继续同样不添加继续文本）。
        /// </summary>
        public bool IsContinuation { get; set; }

        /// <summary>
        /// 消息来源（可选）：子智能体结算通知写 <c>subagent-settled</c>，
        /// 同树成员发来的消息写 <c>agent-message</c>。为空表示用户亲手发的。
        /// </summary>
        public string Source { get; set; }

        /// <summary>通知类输入的一行摘要（界面折叠行用）。</summary>
        public string SourceSummary { get; set; }

        /// <summary>relay 类输入的发送者会话 id。</summary>
        public string SenderSessionId { get; set; }

        public string GetText()
        {
            if (Blocks == null)
            {
                return string.Empty;
            }

            var builder = new System.Text.StringBuilder();
            foreach (AgentContentBlock block in Blocks)
            {
                if (block != null && !string.IsNullOrEmpty(block.Text))
                {
                    builder.Append(block.Text);
                }
            }

            return builder.ToString();
        }
    }
}
