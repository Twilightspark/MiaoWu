using System;
using System.Collections.Generic;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.Errors;
using MiaoWu.Core.Models;

namespace MiaoWu.Core.Agents
{
    /// <summary>所有会话事件的基类。事件只描述“发生了什么”，不携带 UI 指令。</summary>
    public abstract class AgentEvent
    {
        public string SessionId { get; set; }

        public long Sequence { get; set; }

        public DateTimeOffset Timestamp { get; set; }
    }

    /// <summary>
    /// 模型请求在首 token 之前失败、马上要自动重试。界面据此在标题行写「连接中断，重试 2/5」，
    /// 不让一次网络抖动看起来像整轮结束。
    /// </summary>
    public sealed class LlmRetryEvent : AgentEvent
    {
        public string RunId { get; set; }

        public string MessageId { get; set; }

        /// <summary>即将开始的第几次尝试（从 2 起）。</summary>
        public int Attempt { get; set; }

        public int MaxAttempts { get; set; }

        public int DelayMilliseconds { get; set; }

        public AgentError Error { get; set; }
    }

    public sealed class StateChangedEvent : AgentEvent
    {
        public AgentSessionState State { get; set; }
    }

    public sealed class RunStartedEvent : AgentEvent
    {
        public string RunId { get; set; }

        public string UserMessageId { get; set; }

        public string AssistantMessageId { get; set; }

        public string ProviderId { get; set; }

        public string ModelId { get; set; }
    }

    public sealed class MessageStartedEvent : AgentEvent
    {
        public AgentMessage Message { get; set; }
    }

    public sealed class MessageDeltaEvent : AgentEvent
    {
        public string MessageId { get; set; }

        public int BlockIndex { get; set; }

        public string Delta { get; set; }

        public int TextLength { get; set; }
    }

    public sealed class ThinkingDeltaEvent : AgentEvent
    {
        public string MessageId { get; set; }

        public int BlockIndex { get; set; }

        public string Delta { get; set; }
    }

    public sealed class MessageCompletedEvent : AgentEvent
    {
        public AgentMessage Message { get; set; }

        public TokenUsage Usage { get; set; }

        public StopReason StopReason { get; set; }
    }

    public sealed class RunCompletedEvent : AgentEvent
    {
        public string RunId { get; set; }

        public StopReason StopReason { get; set; }

        public TokenUsage Usage { get; set; }

        /// <summary>本轮已经开始的步骤数。</summary>
        public int StepCount { get; set; }

        /// <summary>
        /// 本轮有步骤停在输出上限（<c>max_tokens</c>）。与 DSH 一致：这是轮次级事实且粘性，
        /// 后面的步骤正常收尾也不会清掉，界面据此提示“已有输出被截断，可继续”。
        /// </summary>
        public bool HitOutputLimit { get; set; }

        /// <summary>
        /// 本轮停在输出上限，而且最后一步只有思考没有正文（推理把 max_tokens 用完了）。
        /// 界面对这种“看起来什么都没发生就结束”的情况要给出可继续的说明。
        /// </summary>
        public bool OutputLimitWithoutText { get; set; }
    }

    public sealed class RunCancelledEvent : AgentEvent
    {
        public string RunId { get; set; }

        public string AssistantMessageId { get; set; }
    }

    public sealed class RunFailedEvent : AgentEvent
    {
        public string RunId { get; set; }

        public string AssistantMessageId { get; set; }

        public AgentError Error { get; set; }

        public bool HasPartialContent { get; set; }
    }

    public sealed class SessionTitleChangedEvent : AgentEvent
    {
        public string Title { get; set; }
    }

    public sealed class UsageChangedEvent : AgentEvent
    {
        public TokenUsage Usage { get; set; }

        public int EstimatedContextTokens { get; set; }

        /// <summary>三条会话读数的聚合；旧订阅方可以继续只读上面两个字段。</summary>
        public SessionMeter Meter { get; set; }
    }

    /// <summary>计划模式切换（UI 用它同步开关状态）。</summary>
    public sealed class PlanModeChangedEvent : AgentEvent
    {
        public bool Active { get; set; }
    }

    /// <summary>会话权限档位切换（UI 用它同步输入框的权限选择器）。</summary>
    public sealed class PermissionModeChangedEvent : AgentEvent
    {
        public PermissionMode Mode { get; set; }
    }

    /// <summary>会话暂停 / 恢复（UI 用它切换输入框的「继续」按钮与组头状态）。</summary>
    public sealed class SessionPausedChangedEvent : AgentEvent
    {
        public bool Paused { get; set; }

        /// <summary><c>user</c>（按钮暂停）或 <c>interrupted</c>（进程中断后补记）。</summary>
        public string Reason { get; set; }
    }

    /// <summary>对话压缩完成。UI 用它插一条“已压缩 N 条消息”的分隔行。</summary>
    public sealed class SessionCompactedEvent : AgentEvent
    {
        public string Summary { get; set; }

        public int CoveredMessages { get; set; }

        /// <summary>压缩后的 Epoch（两次压缩之间为一个 Epoch）。</summary>
        public int Epoch { get; set; }

        /// <summary>触发原因：<c>manual</c> / <c>requested</c> / <c>auto</c>。</summary>
        public string Reason { get; set; }

        public int BeforeTokens { get; set; }

        public int AfterTokens { get; set; }
    }

    /// <summary>
    /// 一轮改动统计完成。UI 据此在轮次尾部插入改动卡片；事件不进模型请求，
    /// 也不改变消息计数。
    /// </summary>
    public sealed class TurnChangesReadyEvent : AgentEvent
    {
        public MiaoWu.Core.Versions.TurnChanges Changes { get; set; }
    }

    /// <summary>
    /// 排队区变化（加入 / 撤回 / 插话 / 被循环取走）。UI 用它重绘输入卡上方的队列条；
    /// 事件只给当前快照，不做增量运算。
    /// </summary>
    public sealed class SessionQueueChangedEvent : AgentEvent
    {
        public IReadOnlyList<AgentQueuedInput> Items { get; set; }
    }

    // ---- 子智能体生命周期事件（docs/07 §5.6）----
    //
    // 与 DSH 的 subagent/start、subagent/end 对齐：成对、按 runId 关联，
    // **只供观察，不写进 JSONL**（目录树与冷恢复由 catalog / descriptor 重建）。

    /// <summary>一次委派已经发布（子级已接受任务）。发在<b>父会话</b>的事件流上。</summary>
    public sealed class SubagentStartedEvent : AgentEvent
    {
        public string RunId { get; set; }

        public string ChildSessionId { get; set; }

        /// <summary>子级的单段名字。</summary>
        public string Name { get; set; }

        /// <summary>从根起的完整路径名。</summary>
        public string FullPath { get; set; }

        public string Label { get; set; }

        public int Depth { get; set; }

        /// <summary><c>spawn</c> / <c>fork</c>。</summary>
        public string Mode { get; set; }
    }

    /// <summary>一次委派已结算（完成 / 停止 / 触顶 / 失败）。发在<b>父会话</b>的事件流上。</summary>
    public sealed class SubagentSettledEvent : AgentEvent
    {
        public string RunId { get; set; }

        public string ChildSessionId { get; set; }

        public string Name { get; set; }

        public MiaoWu.Core.Agents.Subagents.SubagentStopReason StopReason { get; set; }

        public bool HasOutput { get; set; }

        /// <summary>失败时的稳定码；成功为空。</summary>
        public string ErrorCode { get; set; }
    }

    // ---- 步骤事件（对齐 DSH 的 step/*）----
    //
    // 术语：一次 run 是一条用户输入开启的「轮次」（turn），轮次内每次模型请求
    // 是一个「步骤」（step）。DSH 的 turn/step 与本模型一一对应，只是 MiaoWu
    // 继续用 Run 作为轮次的对外名字，避免改动既有 UI 与持久化。

    /// <summary>一步结束的原因。与 DSH 的 turn-end 变体对齐，只保留桌面用得到的几种。</summary>
    public enum StepEndReason
    {
        /// <summary>模型没有再请求工具，本轮次收敛。</summary>
        Completed = 0,

        /// <summary>模型请求了工具，执行后进入下一步。</summary>
        ToolCalls = 1,

        /// <summary>本步触顶 max tokens；轮次以粘性 max-tokens 结束。</summary>
        MaxTokens = 2,

        /// <summary>用户取消。</summary>
        Aborted = 3,

        /// <summary>结构化失败。</summary>
        Error = 4
    }

    public sealed class StepStartedEvent : AgentEvent
    {
        public string RunId { get; set; }

        /// <summary>轮次内的步骤序号，从 1 开始。</summary>
        public int StepIndex { get; set; }

        public string AssistantMessageId { get; set; }

        /// <summary>是否本轮次第一步（标题请求、过程组计时起点都依赖它）。</summary>
        public bool IsFirstStep { get; set; }
    }

    public sealed class StepCompletedEvent : AgentEvent
    {
        public string RunId { get; set; }

        public int StepIndex { get; set; }

        public string AssistantMessageId { get; set; }

        public StepEndReason Reason { get; set; }

        public StopReason StopReason { get; set; }

        public TokenUsage Usage { get; set; }

        /// <summary>本步交给调度器的工具调用数（含被上限截断后补结果的调用）。</summary>
        public int ToolCallCount { get; set; }

        /// <summary>是否还会进入下一步。</summary>
        public bool WillContinue { get; set; }
    }

    public sealed class ToolExecutionStartedEvent : AgentEvent
    {
        public ToolExecution Execution { get; set; }
    }

    public sealed class ToolExecutionCompletedEvent : AgentEvent
    {
        public ToolExecution Execution { get; set; }
    }

    /// <summary>会话事件订阅者。发布线程同步调用，实现方不得阻塞。</summary>
    /// <remarks>
    /// 队列溢出由 <see cref="AgentEventQueue"/> 自己记标记，订阅者用 Snapshot() 重同步；
    /// 早期契约里那条「推送溢出通知」的回调没有任何调用点，已删除。
    /// </remarks>
    public interface IAgentEventSink
    {
        void OnEvent(AgentEvent evt);
    }
}
