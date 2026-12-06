using System;

namespace MiaoWu.Core.Agents.Subagents
{
    /// <summary>
    /// 委派深度的解析与校验：根深度 0，直接子级 1。<c>maxDepth: 0</c> 表示禁止任何委派；
    /// 达到上限时工具仍然可见，由运行时在每次启动时拒绝（对齐 DSH 的 runtime policy owns rejection）。
    /// </summary>
    public static class SubagentDepth
    {
        public const int DefaultMaxDepth = 1;

        public const int MaxSupportedDepth = 4;

        /// <summary>把配置值夹到 0–4；越界或损坏回落到默认值。</summary>
        public static int Normalize(int configured)
        {
            if (configured < 0)
            {
                return 0;
            }

            return configured > MaxSupportedDepth ? MaxSupportedDepth : configured;
        }

        /// <summary>某一层的下一层深度。</summary>
        public static int Next(int parentDepth)
        {
            int depth = parentDepth < 0 ? 0 : parentDepth;
            return depth + 1;
        }

        /// <summary>这一层还能不能再委派：下一层深度不超过上限。</summary>
        public static bool CanDelegate(int currentDepth, int maxDepth)
        {
            int limit = Normalize(maxDepth);
            return Next(currentDepth) <= limit;
        }

        /// <summary>剩余可委派层数（0 表示不要再调用 <c>subagent</c>）。</summary>
        public static int Remaining(int currentDepth, int maxDepth)
        {
            int limit = Normalize(maxDepth);
            int left = limit - (currentDepth < 0 ? 0 : currentDepth);
            return left < 0 ? 0 : left;
        }

        /// <summary>校验一次委派；超限抛 <see cref="SubagentErrorCodes.DepthExceeded"/>。</summary>
        public static int RequireChildDepth(int parentDepth, int maxDepth)
        {
            int childDepth = Next(parentDepth);
            if (childDepth > Normalize(maxDepth))
            {
                throw new SubagentException(
                    SubagentErrorCodes.DepthExceeded,
                    "委派深度已达上限（当前 "
                        + (parentDepth < 0 ? 0 : parentDepth)
                        + "，上限 "
                        + Normalize(maxDepth)
                        + "），不能再启动子智能体。");
            }

            return childDepth;
        }
    }
}
