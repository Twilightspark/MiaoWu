using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Infrastructure.Json;

namespace MiaoWu.Infrastructure.Tools
{
    /// <summary>
    /// request_compaction：模型申请压缩上下文。工具本身只登记申请，真正的压缩发生在
    /// 当前工具批次结束、下一个 LLM 请求之前（不能停在 tool call 与 result 中间）。
    /// 宿主保留否决权：剩余步骤很少且未到强制线时可以拒绝。
    /// </summary>
    public sealed class RequestCompactionTool : IAgentTool
    {
        private static readonly string[] AllowedReasons =
        {
            "phase_done", "too_long", "task_switch", "quality"
        };

        public string Name
        {
            get { return ToolNames.RequestCompaction; }
        }

        public string Description
        {
            get
            {
                return "申请压缩较早的对话上下文；受理后在本步结束后执行，不会打断工具对。";
            }
        }

        public ToolRisk Risk
        {
            get { return ToolRisk.Low; }
        }

        public bool RequiresApproval
        {
            get { return false; }
        }

        public ToolApprovalPreview Describe(ToolCall call, ToolContext context)
        {
            return null;
        }

        public Task<ToolResult> ExecuteAsync(
            ToolCall call,
            ToolContext context,
            CancellationToken cancellationToken)
        {
            string reason;
            int? keepRecent;
            IReadOnlyList<string> mustKeep;
            try
            {
                ToolArguments arguments = ToolArguments.Parse(call == null ? null : call.ArgumentsJson);
                reason = arguments.GetOptionalString("reason", "phase_done", 40);
                int requested = arguments.GetOptionalInt(
                    "keep_recent_tokens",
                    0,
                    0,
                    200000);
                keepRecent = requested > 0 ? (int?)requested : null;
                mustKeep = ReadStringArray(arguments, "must_keep", 20, 500);
            }
            catch (ToolArgumentException exception)
            {
                return Task.FromResult(ToolResult.Failure(
                    call,
                    ToolResultStatus.InvalidArguments,
                    exception.Code,
                    exception.Message));
            }

            string normalized = NormalizeReason(reason);
            if (normalized == null)
            {
                return Task.FromResult(ToolResult.Failure(
                    call,
                    ToolResultStatus.InvalidArguments,
                    "invalid_arguments",
                    "reason 只能是 phase_done / too_long / task_switch / quality。"));
            }

            ISessionCompaction compaction = context == null ? null : context.Compaction;
            if (compaction == null)
            {
                return Task.FromResult(ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    "compaction_unavailable",
                    "当前会话没有压缩通道。"));
            }

            CompactionRequestResult result;
            try
            {
                result = compaction.RequestCompaction(normalized, keepRecent, mustKeep)
                    ?? CompactionRequestResult.Reject("already compacting");
            }
            catch (Exception exception)
            {
                return Task.FromResult(ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    "compaction_failed",
                    "压缩申请失败：" + exception.Message));
            }

            var builder = new StringBuilder();
            builder.Append(result.Accepted ? "accepted=true" : "accepted=false");
            if (result.Accepted)
            {
                builder.Append(", epoch=").Append(result.Epoch);
                builder.AppendLine();
                builder.Append("压缩将在本步工具结果写入后、下一次模型请求之前执行；本轮其余步骤继续。");
            }
            else
            {
                builder.Append(", reason=\"").Append(Escape(result.Reason ?? "unknown")).Append('"');
                builder.AppendLine();
                builder.Append("宿主没有受理这次申请，按当前上下文继续；达到 55% 会在步骤边界强制压缩。");
            }

            return Task.FromResult(ToolResult.Success(
                call,
                builder.ToString(),
                result.Accepted ? "已受理压缩申请" : "未受理压缩申请",
                false,
                false));
        }

        private static IReadOnlyList<string> ReadStringArray(
            ToolArguments arguments,
            string name,
            int maxItems,
            int maxLength)
        {
            IReadOnlyList<JsonValue> items = arguments.GetOptionalArray(name);
            if (items == null)
            {
                return null;
            }

            var result = new List<string>();
            foreach (JsonValue item in items)
            {
                if (item == null || item.IsNull)
                {
                    continue;
                }

                string text = item.AsString(null);
                if (text == null)
                {
                    throw new ToolArgumentException(
                        "invalid_arguments",
                        "参数 " + name + " 的每一项都必须是字符串。");
                }

                text = text.Trim();
                if (text.Length == 0)
                {
                    continue;
                }

                if (maxLength > 0 && text.Length > maxLength)
                {
                    text = text.Substring(0, maxLength);
                }

                result.Add(text);
                if (result.Count >= maxItems)
                {
                    break;
                }
            }

            return result.Count == 0 ? null : result;
        }

        private static string NormalizeReason(string reason)
        {
            if (string.IsNullOrWhiteSpace(reason))
            {
                return "phase_done";
            }

            string value = reason.Trim().ToLowerInvariant();
            foreach (string allowed in AllowedReasons)
            {
                if (string.Equals(value, allowed, StringComparison.Ordinal))
                {
                    return allowed;
                }
            }

            return null;
        }

        private static string Escape(string text)
        {
            return (text ?? string.Empty).Replace("\"", "'");
        }
    }
}
