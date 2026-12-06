using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MiaoWu.Core.Agents.Subagents
{
    /// <summary>
    /// 子智能体 seam：准入（开关 / 深度 / 容量 / 命名）、建会话、写记录、投递任务、
    /// 等结算、写通知与释放名额。MiaoWu 只有 spawn / fork 两个本地后端，
    /// 不暴露“命名提供方”，所以接口里没有 provider 参数。
    /// </summary>
    /// <remarks>
    /// 工具层只调用窄接口 <see cref="ISubagentDelegation"/>，从不直接建会话；
    /// 实现放在 App（需要把子会话投进 UI 事件流、读设置、拿工作区与存储工厂）。
    /// </remarks>
    public interface ISubagentService
    {
        bool Enabled { get; }

        int MaxDepth { get; }

        int MaxActive { get; }

        /// <summary>发布一次委派；返回的 activation 已接收任务，失败时不留残留。</summary>
        Task<SubagentActivation> StartAsync(
            SubagentStartRequest request,
            CancellationToken cancellationToken);

        /// <summary>按名字或 Session id 给树内成员发消息；返回投递目标的 Session id。</summary>
        Task<string> SendMessageAsync(
            string senderSessionId,
            string target,
            string text,
            CancellationToken cancellationToken);

        /// <summary>中断一个成员的当前轮次（只停这一轮，后代继续）。</summary>
        void Interrupt(string callerSessionId, string target);

        /// <summary>列出调用者所在树的成员（含根，先序稳定）。</summary>
        Task<IReadOnlyList<SubagentMember>> ListAsync(
            string callerSessionId,
            CancellationToken cancellationToken);

        /// <summary>树根关停前：取消并等待全部成员停稳。</summary>
        Task DrainAsync(string rootSessionId, CancellationToken cancellationToken);

        /// <summary>树内在线数变化（UI 用，避免每次刷新都读盘）。</summary>
        event EventHandler<SubagentTreeChangedEventArgs> TreeChanged;
    }

    /// <summary>
    /// 绑定调用者的委派窄接口，由 <see cref="AgentSession"/> 构造
    /// <see cref="Tools.ToolContext"/> 时填入（与 <see cref="Tools.ISessionCompaction"/> 同一个模式）。
    /// </summary>
    public interface ISubagentDelegation
    {
        bool Enabled { get; }

        string CallerSessionId { get; }

        /// <summary>调用者的单段名字；根是 <c>lead</c>。</summary>
        string CallerName { get; }

        /// <summary>调用者在树里的完整路径名。</summary>
        string CallerFullPath { get; }

        /// <summary>调用者的深度（根 0）。</summary>
        int Depth { get; }

        /// <summary>解析后的深度上限（0 表示禁止委派）。</summary>
        int MaxDepth { get; }

        /// <summary>单次委派任务正文上限（字符数）；工具层据此直接拒绝过长任务。</summary>
        int MaxPromptChars { get; }

        Task<SubagentActivation> StartAsync(
            SubagentStartRequest request,
            CancellationToken cancellationToken);

        Task<string> SendMessageAsync(string target, string text, CancellationToken cancellationToken);

        void Interrupt(string target);

        Task<IReadOnlyList<SubagentMember>> ListAsync(CancellationToken cancellationToken);
    }

    /// <summary>
    /// 父会话事件的旁路观察者：协调器把 <c>SubagentStartedEvent</c> /
    /// <c>SubagentSettledEvent</c> 交给宿主，由事件泵分发给 UI 的树模型。
    /// </summary>
    public interface ISubagentObserver
    {
        void OnSubagentEvent(string parentSessionId, AgentEvent evt);
    }
}
