using System;

namespace MiaoWu.Core.Models
{
    /// <summary>
    /// 单次请求的输出预算策略。
    ///
    /// DSH 的做法是不给“8K”这种固定值：DeepSeek 适配器的默认输出上限是 256K、
    /// OpenAI 兼容（pi-ai）适配器是 128K，模型在 <c>/models</c> 里自报
    /// <c>max_output_tokens</c> 时取 <c>min(路由上限, 自报值)</c>，设置页里每个模型
    /// 还能单独填「最大输出 token 数」（接受 <c>8192</c> / <c>64K</c> / <c>1M</c>）。
    ///
    /// MiaoWu 面向的是任意 OpenAI 兼容端点，把 256K 直接写进 <c>max_tokens</c>
    /// 会被不少端点用 400 拒绝，所以默认值按窗口推导，取更保守的一档：
    /// 窗口的一半、最高 32K、并且至少给输入留 <see cref="InputReserve"/> 个 token。
    /// 模型自报或用户手工填写的值优先，只在超过窗口时才被夹小。
    /// </summary>
    public static class ModelOutputBudget
    {
        /// <summary>端点没有披露参数时假定的上下文窗口。</summary>
        public const int DefaultContextWindow = 128000;

        /// <summary>自动推导的上限不再超过这个值：更大的值交给用户或端点自报。</summary>
        public const int AutoCeiling = 32768;

        /// <summary>自动推导的下限：窗口再小也至少给 8K 的输出预算。</summary>
        public const int AutoFloor = 8192;

        /// <summary>总得给输入留一点位置，否则请求本身就是“满窗”。</summary>
        public const int InputReserve = 4096;

        /// <summary>任何情况下都不低于这个输出预算，避免把 <c>max_tokens</c> 压成 0。</summary>
        public const int Minimum = 1024;

        /// <summary>
        /// 按上下文窗口推导默认输出上限：<c>clamp(窗口 / 2, 8K, 32K)</c>，再被
        /// <c>窗口 - 4K</c> 夹一次。<paramref name="contextWindow"/> 未知时按
        /// <see cref="DefaultContextWindow"/> 计算。
        /// </summary>
        public static int ForContext(int contextWindow)
        {
            int window = contextWindow > 0 ? contextWindow : DefaultContextWindow;
            int cap = Math.Max(window / 2, AutoFloor);
            if (cap > AutoCeiling)
            {
                cap = AutoCeiling;
            }

            return Math.Max(Minimum, Math.Min(cap, Ceiling(window)));
        }

        /// <summary>
        /// 把一次请求的输出预算夹进窗口：小于等于 0 时回落到 <see cref="ForContext"/>；
        /// 窗口未知（小于等于 0）时原样返回，不做猜测。
        /// </summary>
        public static int Clamp(int maxOutputTokens, int contextWindow)
        {
            if (contextWindow <= 0)
            {
                return maxOutputTokens > 0 ? maxOutputTokens : 0;
            }

            int requested = maxOutputTokens > 0 ? maxOutputTokens : ForContext(contextWindow);
            return Math.Max(Minimum, Math.Min(requested, Ceiling(contextWindow)));
        }

        /// <summary>输出预算的硬上界：窗口减去输入预留。</summary>
        private static int Ceiling(int window)
        {
            int ceiling = window - InputReserve;
            return ceiling < Minimum ? Minimum : ceiling;
        }
    }
}
