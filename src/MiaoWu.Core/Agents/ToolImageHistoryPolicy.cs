using System;
using System.Collections.Generic;

namespace MiaoWu.Core.Agents
{
    /// <summary>
    /// 同一窗口 / 同一张图片只保留最近 2 张的裁剪策略。长会话里每轮观察或看图都带一张图，
    /// 不裁剪的话上下文很快被历史图片占满；这里只影响“发给模型的请求”，
    /// 会话 JSONL 与缓存文件原样保留。
    /// </summary>
    public static class ToolImageHistoryPolicy
    {
        /// <summary>同一分组保留的图片张数。</summary>
        public const int MaxImagesPerGroup = 2;

        /// <summary>
        /// 从最新往旧数，同一分组只保留最近 <paramref name="maxPerGroup"/> 张；
        /// 返回需要从请求里省略的块（引用相等）。
        /// </summary>
        public static HashSet<AgentContentBlock> SelectElided(
            IReadOnlyList<AgentMessage> history,
            int maxPerGroup)
        {
            var elided = new HashSet<AgentContentBlock>();
            if (history == null || history.Count == 0)
            {
                return elided;
            }

            int keep = maxPerGroup <= 0 ? 0 : maxPerGroup;
            var seen = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = history.Count - 1; i >= 0; i--)
            {
                AgentMessage message = history[i];
                if (message == null || message.Blocks == null)
                {
                    continue;
                }

                // 同一条消息里也从后往前数：后出现的截图更新。
                for (int b = message.Blocks.Count - 1; b >= 0; b--)
                {
                    AgentContentBlock block = message.Blocks[b];
                    if (block == null
                        || !string.Equals(block.Type, "toolImage", StringComparison.Ordinal)
                        || string.IsNullOrWhiteSpace(block.ImagePath))
                    {
                        continue;
                    }

                    string group = GroupKeyOf(block);
                    int count;
                    seen.TryGetValue(group, out count);
                    if (count >= keep)
                    {
                        elided.Add(block);
                    }
                    else
                    {
                        seen[group] = count + 1;
                    }
                }
            }

            return elided;
        }

        /// <summary>分组键：优先用工具给的窗口 ID；旧数据退回截图说明 / 固定分组。</summary>
        public static string GroupKeyOf(AgentContentBlock block)
        {
            if (block == null)
            {
                return "image";
            }

            if (!string.IsNullOrWhiteSpace(block.ImageGroup))
            {
                return block.ImageGroup.Trim();
            }

            if (!string.IsNullOrWhiteSpace(block.Caption))
            {
                return "caption:" + block.Caption.Trim();
            }

            return "image";
        }
    }
}
