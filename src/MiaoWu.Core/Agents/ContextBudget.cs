using System;
using System.Collections.Generic;
using MiaoWu.Core.Text;

namespace MiaoWu.Core.Agents
{
    /// <summary>
    /// 上下文预算：把“最近 20K 工作内容”按完整消息 / 轮次选择，而不是按 <c>HistoryLimit</c>
    /// 条数硬切。切点永远落在 user 消息上，因此不会把助手 tool call 与 tool result 拆开。
    /// </summary>
    public static class ContextBudget
    {
        /// <summary>一条消息进入请求时的估算 token（含 thinking、工具参数与工具结果）。</summary>
        public static int EstimateMessageTokens(AgentMessage message)
        {
            if (message == null || message.Blocks == null || message.Blocks.Count == 0)
            {
                return 0;
            }

            int total = 4;
            foreach (AgentContentBlock block in message.Blocks)
            {
                if (block == null)
                {
                    continue;
                }

                switch (block.Type)
                {
                    case "text":
                        total += TokenEstimator.Estimate(block.Text);
                        break;
                    case "thinking":
                        total += TokenEstimator.Estimate(block.Thinking);
                        break;
                    case "toolCall":
                        total += TokenEstimator.Estimate(block.ToolName)
                            + TokenEstimator.Estimate(block.ArgumentsJson)
                            + 8;
                        break;
                    case "toolResult":
                        total += TokenEstimator.Estimate(block.ResultContent) + 8;
                        break;
                    case "image":
                    case "toolImage":
                        // 图片按一个固定成本估算；不重复读 data。1280×800 JPEG 约 1.2–1.6K token。
                        total += 1400;
                        break;
                }
            }

            return total;
        }

        public static int EstimateMessagesTokens(IReadOnlyList<AgentMessage> messages, int fromIndex)
        {
            if (messages == null)
            {
                return 0;
            }

            int total = 0;
            for (int i = Math.Max(0, fromIndex); i < messages.Count; i++)
            {
                total += EstimateMessageTokens(messages[i]);
            }

            return total;
        }

        /// <summary>
        /// 从末尾往前保留约 <paramref name="budgetTokens"/> 个 token 的完整轮次，返回切点下标。
        ///
        /// 规则：
        /// - 切点必须是 user 消息（或 <paramref name="fromIndex"/>）；
        /// - 不切断一个助手步骤里的 tool call 与 tool result；
        /// - 最新一条用户消息即使自己就超过预算也保留（至少让模型看到当前问题）。
        /// </summary>
        public static int SelectRecentStartIndex(
            IReadOnlyList<AgentMessage> messages,
            int fromIndex,
            int budgetTokens)
        {
            if (messages == null || messages.Count == 0)
            {
                return Math.Max(0, fromIndex);
            }

            int from = Math.Max(0, Math.Min(fromIndex, messages.Count - 1));
            if (budgetTokens <= 0)
            {
                return LatestUserIndex(messages, from);
            }

            int tokens = 0;
            int candidate = -1;
            for (int i = messages.Count - 1; i >= from; i--)
            {
                tokens += EstimateMessageTokens(messages[i]);
                bool user = messages[i] != null && messages[i].Role == AgentMessageRole.User;
                if (tokens > budgetTokens)
                {
                    break;
                }

                if (user)
                {
                    candidate = i;
                }
            }

            if (candidate >= 0)
            {
                return candidate;
            }

            // 预算连最新一轮都放不下：仍然保留最新用户消息到最后，避免模型看不到当前问题。
            return LatestUserIndex(messages, from);
        }

        private static int LatestUserIndex(IReadOnlyList<AgentMessage> messages, int from)
        {
            for (int i = messages.Count - 1; i >= from; i--)
            {
                if (messages[i] != null && messages[i].Role == AgentMessageRole.User)
                {
                    return i;
                }
            }

            return from;
        }
    }
}
