using System;
using System.Collections.Generic;

namespace MiaoWu.Core.Context
{
    /// <summary>
    /// 一次请求尾部临时注入的上下文块。注入只在装配 <see cref="Models.LlmRequest"/> 时存在：
    /// 不写入会话 JSONL、不进消息流、不占排队区，因此刷新页面或重启后不会“重现”。
    /// </summary>
    public sealed class ContextInjection
    {
        /// <summary>生产者名字，例如 <c>time-context</c> / <c>context-monitor</c>。</summary>
        public string Name { get; set; }

        /// <summary>注入类型，与 <see cref="Name"/> 相同；保留给 UI / 日志区分来源。</summary>
        public string Kind { get; set; }

        /// <summary>模型可见正文；生产者自行套 <c>&lt;time-context&gt;</c> 之类的稳定包装。</summary>
        public string Text { get; set; }

        /// <summary>注入时刻（用于 elapsed 与调试，不发给模型）。</summary>
        public DateTimeOffset CreatedAt { get; set; }

        /// <summary>估算 token，供读数与实际请求对齐。</summary>
        public int EstimatedTokens { get; set; }

        public ContextInjection Clone()
        {
            return new ContextInjection
            {
                Name = Name,
                Kind = Kind,
                Text = Text,
                CreatedAt = CreatedAt,
                EstimatedTokens = EstimatedTokens
            };
        }
    }

    /// <summary>
    /// 一次装配请求时可用的上下文事实。注入源只能读它，不得在内部修改会话。
    /// </summary>
    public sealed class ContextInjectionRequest
    {
        public string SessionId { get; set; }

        /// <summary>本次装配请求的当前时间（来自会话时钟）。</summary>
        public DateTimeOffset Now { get; set; }

        /// <summary>最近一条模型可见消息的时间；没有历史时为 null。</summary>
        public DateTimeOffset? LastModelVisibleAt { get; set; }

        /// <summary>当前请求的估算占用（不含本次注入）。</summary>
        public int UsedTokens { get; set; }

        /// <summary>模型窗口；未知为 0。</summary>
        public int WindowTokens { get; set; }

        /// <summary>当前轮次里已经开始的步骤序号（从 1 开始）。</summary>
        public int StepIndex { get; set; }

        /// <summary>当前压缩 Epoch（两次压缩之间为一个 Epoch，从 1 开始）。</summary>
        public int Epoch { get; set; }

        /// <summary>展示时区；默认取宿主时区。</summary>
        public TimeZoneInfo TimeZone { get; set; }

        /// <summary>占用比例；窗口未知时为 0。</summary>
        public double UsageRatio
        {
            get
            {
                if (WindowTokens <= 0 || UsedTokens <= 0)
                {
                    return 0;
                }

                return Math.Min(1.0, (double)UsedTokens / WindowTokens);
            }
        }
    }

    /// <summary>
    /// 注入源：判断这次请求是否到期，并在到期时给出一个上下文块。
    /// 实现必须无副作用（记忆由 <see cref="ContextInjectionMemory"/> 统一持有），
    /// 异常由管线吞掉并记日志，不能阻断主请求。
    /// </summary>
    public interface IContextInjectionSource
    {
        /// <summary>稳定的生产者名字，也是记忆里的键。</summary>
        string Name { get; }

        /// <summary>是否在本次请求注入。</summary>
        bool IsDue(ContextInjectionRequest request, ContextInjectionMemory memory);

        /// <summary>构造注入块；返回 null 表示这次不注入。</summary>
        ContextInjection Build(ContextInjectionRequest request, ContextInjectionMemory memory);

        /// <summary>注入被接受后更新记忆（时间、Epoch 等）。</summary>
        void Record(ContextInjectionRequest request, ContextInjectionMemory memory);
    }

    /// <summary>
    /// 会话内的注入记忆。只在内存里：重启后 time-context 会重新注一次，
    /// 40% 提醒也会在新进程里重新出现一次——两种行为都符合“临时上下文”的定位。
    /// </summary>
    public sealed class ContextInjectionMemory
    {
        private readonly object _gate = new object();
        private readonly Dictionary<string, DateTimeOffset> _lastInjectedAt =
            new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _lastEpoch =
            new Dictionary<string, int>(StringComparer.Ordinal);

        /// <summary>某个生产者上一次注入的时间；从未注入过为 null。</summary>
        public DateTimeOffset? GetLastInjectedAt(string name)
        {
            lock (_gate)
            {
                DateTimeOffset value;
                return !string.IsNullOrEmpty(name) && _lastInjectedAt.TryGetValue(name, out value)
                    ? value
                    : (DateTimeOffset?)null;
            }
        }

        public void SetLastInjectedAt(string name, DateTimeOffset at)
        {
            if (string.IsNullOrEmpty(name))
            {
                return;
            }

            lock (_gate)
            {
                _lastInjectedAt[name] = at;
            }
        }

        /// <summary>某个生产者上一次注入所在的 Epoch；从未注入过返回 0。</summary>
        public int GetLastEpoch(string name)
        {
            lock (_gate)
            {
                int value;
                return !string.IsNullOrEmpty(name) && _lastEpoch.TryGetValue(name, out value)
                    ? value
                    : 0;
            }
        }

        public void SetLastEpoch(string name, int epoch)
        {
            if (string.IsNullOrEmpty(name))
            {
                return;
            }

            lock (_gate)
            {
                _lastEpoch[name] = epoch;
            }
        }

        /// <summary>压缩后清空提醒记忆，让新 Epoch 的 40% 提醒可以重新出现。</summary>
        public void ResetEpochReminders()
        {
            lock (_gate)
            {
                _lastEpoch.Clear();
            }
        }

        /// <summary>会话关闭 / 重建时丢弃全部记忆。</summary>
        public void Clear()
        {
            lock (_gate)
            {
                _lastInjectedAt.Clear();
                _lastEpoch.Clear();
            }
        }
    }
}
