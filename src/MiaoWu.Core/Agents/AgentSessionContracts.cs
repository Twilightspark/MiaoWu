using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.Errors;
using MiaoWu.Core.Models;
using MiaoWu.Core.Settings;
using MiaoWu.Core.Versions;

namespace MiaoWu.Core.Agents
{
    // Faulted 只用于 loop 任务不可恢复；单次请求失败回 Idle。
    public enum AgentSessionState
    {
        Idle,
        Running,
        Cancelling,
        Faulted,
        Disposed
    }

    public enum AgentSendMode
    {
        /// <summary>开一个新轮次；当前轮次结束后依次执行（pending 上限 4）。</summary>
        Queue,

        /// <summary>
        /// 投到当前轮次的下一步边界（DSH 的 steer）。空闲时退化为 Queue，
        /// 因为不可能插进一个不存在的活动轮次。
        /// </summary>
        Steer
    }

    /// <summary>
    /// 排队区里的一条用户输入：还没真正开始执行的消息。UI 用它在输入卡上方渲染
    /// 「N 条等待」的队列条；<see cref="IsSteering"/> 为 true 表示已经人工插到当前轮次的
    /// 下一步，正在等这一步的工具跑完。
    /// </summary>
    public sealed class AgentQueuedInput
    {
        public string MessageId { get; set; }

        public string Text { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        /// <summary>原始内容块（含图片附件），UI 用它显示缩略图；只读副本。</summary>
        public IReadOnlyList<AgentContentBlock> Blocks { get; set; }

        public bool IsSteering { get; set; }
    }

    public sealed class AgentSessionOptions
    {
        public AgentSessionOptions()
        {
            AutoTitle = true;
        }

        public string SessionId { get; set; }

        public string WorkspaceId { get; set; }

        /// <summary>工作区根（规范化绝对路径）；工具沙箱从它解析。</summary>
        public string WorkspaceRoot { get; set; }

        /// <summary>该工作区的会话存储；为空时用运行时级默认存储。</summary>
        public MiaoWu.Core.Conversations.IConversationStore Store { get; set; }

        public string SystemPrompt { get; set; }

        public string ProviderId { get; set; }

        public string ModelId { get; set; }

        public double? Temperature { get; set; }

        public int? MaxOutputTokens { get; set; }

        /// <summary>
        /// 推理等级：<c>null</c>（默认）/ <c>low</c> / <c>medium</c> / <c>high</c>。
        /// 只有模型声明了思考通道（<c>SupportsReasoning</c>）时才会写进请求。
        /// </summary>
        public string ReasoningEffort { get; set; }

        /// <summary>
        /// 每次构造请求时读取的推理等级（优先于 <see cref="ReasoningEffort"/>）。
        /// 宿主用它把输入框里的选择接成实时生效，而不是等会话重建。
        /// </summary>
        public Func<string> ReasoningEffortProvider { get; set; }

        public int HistoryLimit { get; set; }

        /// <summary>
        /// 上下文管理配置（time-context / 40% 提醒 / 55% 自动压缩 / 最近内容预算）。
        /// 为 <c>null</c> 时不启用尾部注入与自动压缩，请求仍按条数窗口裁剪（兼容旧宿主与测试）。
        /// </summary>
        public ContextSettings Context { get; set; }

        /// <summary>
        /// 每次装配请求时读取的上下文配置（优先于 <see cref="Context"/>）：
        /// 宿主用它让设置页改完立刻作用于下一次请求，而不必等会话重建。
        /// </summary>
        public Func<ContextSettings> ContextProvider { get; set; }

        /// <summary>
        /// 运行时上下文来源；为空时使用默认的五段（工作目录 / 文件策略 / 审批策略 / 计划模式 / 模型路由，
        /// 见 <see cref="MiaoWu.Core.Context.RuntimeContextRegistry.CreateDefault"/>）。
        /// 宿主可以整体替换，用来注入自己的运行时事实。
        /// </summary>
        public IReadOnlyList<MiaoWu.Core.Context.IRuntimeContextSource> RuntimeContextSources { get; set; }

        /// <summary>
        /// 可用技能目录（一行一个“名称：一句话”）。为空表示前方不放技能目录，
        /// 技能正文仍走 <c>skill</c> 工具按需加载。
        /// </summary>
        public Func<IReadOnlyList<string>> SkillCatalogProvider { get; set; }

        public int MaxToolCallsPerTurn { get; set; }

        /// <summary>一步内并行执行的只读工具上限；对齐 DSH 的 maxParallelToolCalls（默认 10）。</summary>
        public int MaxParallelToolCalls { get; set; }

        /// <summary>
        /// 目标自动续跑：一轮正常结束后，若会话目标仍是进行中且还有轮次预算，
        /// 自动接一轮 continuation。默认开启，由 <c>agent.goalAutoContinue</c> 控制。
        /// </summary>
        public bool GoalContinuation { get; set; }

        /// <summary>
        /// 每次判断是否续跑时读取的策略（优先于 <see cref="GoalContinuation"/>）。
        /// 宿主用它把设置页开关接成实时生效，而不是等会话重建。
        /// </summary>
        public Func<bool> GoalContinuationProvider { get; set; }

        /// <summary>
        /// 每次构造工具上下文时读取的审批策略（优先于 <see cref="ApprovalPolicy"/>）。
        /// 宿主用它让“审批：每次询问 / 从不询问”在设置页改完立刻作用于下一次工具调用。
        /// </summary>
        public Func<ToolApprovalPolicy> ApprovalPolicyProvider { get; set; }

        /// <summary>
        /// 一条用户输入之后最多自动续跑几轮（0 表示不额外限制，只看目标的 maxGoalRounds）。
        /// 默认 8，防止桌面进程连续消耗额度。
        /// </summary>
        public int MaxGoalContinuationRounds { get; set; }

        /// <summary>会话级审批策略，默认 Ask。</summary>
        public ToolApprovalPolicy ApprovalPolicy { get; set; }

        /// <summary>
        /// 会话创建时的权限档位；默认“默认权限”。之后由 <see cref="IAgentSession.SetPermissionMode"/>
        /// 在运行时切换，不写 config.json，也不跨会话共享。
        /// </summary>
        public PermissionMode PermissionMode { get; set; }

        /// <summary>
        /// 会话级目标状态（goal 三件套 + 轮次计数）。为 <c>null</c> 时目标工具返回不可用。
        /// 由宿主按会话创建并注入，运行时只透传到 <see cref="Tools.ToolContext"/>。
        /// </summary>
        public Goals.ISessionGoalState Goals { get; set; }

        /// <summary>
        /// 命令沙箱工厂（参数为工作区根）：宿主返回一个把命令限制在工作区内执行的沙箱。
        /// 为 <c>null</c> 或返回 <c>null</c> 时命令按原有审批策略执行。
        /// </summary>
        public Func<string, Tools.ICommandSandbox> CommandSandboxFactory { get; set; }

        /// <summary>
        /// 是否自动生成标题：首条消息先落一个截断回退标题，等首轮结束后再用
        /// 该轮记录的路由请求一个更短的模型标题。用户手动重命名后不再自动覆盖。
        /// </summary>
        public bool AutoTitle { get; set; }

        /// <summary>
        /// 每轮提问前的工作区检查点钩子：参数是（会话 id, 轮次, 取消令牌），
        /// 返回快照 id；返回 <c>null</c> 表示没有开启版本历史或没有可用版本。
        /// 钩子失败只记日志，不阻塞发送。
        /// </summary>
        public Func<string, int, CancellationToken, Task<string>> TurnCheckpointProvider { get; set; }

        /// <summary>
        /// 轮末改动统计：参数是这一轮的轮号、基线快照 id 与收尾状态，返回本轮改动摘要；
        /// 返回 <c>null</c> 表示没有改动（不出卡片）。为 <c>null</c> 时不统计。
        /// 统计失败只记日志，不影响这一轮的完成状态。
        /// </summary>
        public Func<TurnChangesRequest, CancellationToken, Task<MiaoWu.Core.Versions.TurnChanges>>
            TurnChangesRecorder { get; set; }
        /// <summary>
        /// 写工具侧的改动捕获（版本扫描排除的路径靠它兜底）。为 <c>null</c> 时只靠快照。
        /// </summary>
        public ITurnChangeCapture TurnChangeCapture { get; set; }

        /// <summary>
        /// 会话事件的旁路观察者（桌宠等）。不进入 <see cref="IAgentSession.Subscribe"/>
        /// 的订阅表，所以不影响热会话淘汰；为 <c>null</c> 时只是多一次判空。
        /// </summary>
        public IAgentActivitySink ActivitySink { get; set; }

        /// <summary>
        /// 本会话是委派子级：审批从不询问、需要审批即拒绝（<see cref="PermissionAccess.Deny"/>）。
        /// 只能由协调器在创建子会话时置位；会话内没有任何工具能改它。
        /// </summary>
        public bool IsDelegatedChild { get; set; }

        /// <summary>
        /// 本会话在协作树里的静态身份（名字 / 深度 / 根名字 / 父名字）。为 <c>null</c> 时
        /// 身份段与深度段都不渲染（例如设置里关掉了子智能体）。
        /// </summary>
        public Subagents.SubagentIdentity Self { get; set; }

        /// <summary>
        /// 固定模型路由：为 <c>true</c> 时 <c>ResolveModel</c> 跳过共享
        /// <see cref="MiaoWu.Core.Models.ModelSelection"/>，只用会话记录与输入覆盖。
        /// 子级用委派时冻结的路由，避免用户中途换模型把正在跑的子智能体一起换掉。
        /// </summary>
        public bool PinModelRoute { get; set; }

        /// <summary>委派通道；宿主注入。为 <c>null</c> 时委派工具返回不可用。</summary>
        public Subagents.ISubagentDelegation Subagents { get; set; }

        /// <summary>
        /// 解析后的委派深度上限（0 表示禁止委派）。只用于运行时上下文里的深度提示；
        /// 真正的准入判断在协调器里（工具仍然可见，由运行时拒绝）。
        /// </summary>
        public int SubagentMaxDepth { get; set; }

        /// <summary>
        /// 会话的初始工作目录（绝对路径，已在协调器里过了路径沙箱）。为空表示工作区根。
        /// 子智能体的 <c>cwd</c> 参数用它落地；用户会话不设置它。
        /// </summary>
        public string InitialWorkingDirectory { get; set; }

        /// <summary>
        /// 建立子会话时写进 <c>session.created</c> 的直接创建者会话 id。
        /// 只在 <see cref="IsDelegatedChild"/> 为 true 时有意义。
        /// </summary>
        public string SubagentParentSessionId { get; set; }

        /// <summary>子级后端（<c>spawn</c> / <c>fork</c>）；用户会话为默认值。</summary>
        public Subagents.SubagentMode SubagentMode { get; set; }

        /// <summary>子级的展示标签（工具参数 description）。</summary>
        public string SubagentLabel { get; set; }

        /// <summary>fork 子级为 true（带父级已完成轮次的前缀）。</summary>
        public bool IsSeeded { get; set; }
    }

    public sealed class AgentSessionSnapshot
    {
        public string SessionId { get; set; }

        public string WorkspaceId { get; set; }

        public AgentSessionState State { get; set; }

        /// <summary>会话是否暂停；暂停时输入框的发送键变成「继续」。</summary>
        public bool IsPaused { get; set; }

        /// <summary>暂停原因：<c>user</c> 或 <c>interrupted</c>。</summary>
        public string PauseReason { get; set; }

        public long Revision { get; set; }

        public List<AgentMessage> Messages { get; set; }

        public string ActiveRunId { get; set; }

        public string ActiveAssistantMessageId { get; set; }

        public int ActiveTextLength { get; set; }

        public TokenUsage LastUsage { get; set; }

        public AgentError LastError { get; set; }

        public int PendingCount { get; set; }

        /// <summary>
        /// 排队等待下一轮的用户输入（不含重试与目标自动续跑）。快照是只读投影，
        /// 用于切换会话 / 订阅落后时重建输入卡上方的队列条。
        /// </summary>
        public IReadOnlyList<AgentQueuedInput> QueuedInputs { get; set; }

        public string Title { get; set; }

        /// <summary>当前（或最近一轮）轮次内已经开始的步骤数。</summary>
        public int StepIndex { get; set; }

        public IReadOnlyList<ToolExecution> ToolExecutions { get; set; }

        public string ProviderId { get; set; }

        public string ModelId { get; set; }

        public int EstimatedContextTokens { get; set; }

        /// <summary>是否处于计划模式；开启时只暴露只读工具。</summary>
        public bool PlanMode { get; set; }

        /// <summary>当前会话权限档位；新会话默认“默认权限”。</summary>
        public PermissionMode PermissionMode { get; set; }

        /// <summary>最近一次压缩；为空表示还没有压缩过。</summary>
        public AgentCompaction Compaction { get; set; }

        /// <summary>输入框下方三个读数的快照：会话统计、Token 用量、上下文占用。</summary>
        public SessionMeter Meter { get; set; }

        /// <summary>
        /// 已统计完的每轮改动（按轮号升序）。重放时 UI 用它把卡片插回该轮末尾；
        /// 它不占消息计数，也不进模型请求。
        /// </summary>
        public IReadOnlyList<MiaoWu.Core.Versions.TurnChanges> TurnChanges { get; set; }
    }

    public sealed class AgentRun
    {
        public string RunId { get; set; }

        public string UserMessageId { get; set; }

        public string AssistantMessageId { get; set; }

        /// <summary>run 结束（完成/失败/取消）时完成；不因失败而 fault。</summary>
        public Task Completion { get; set; }
    }

    public interface IAgentSession
    {
        string Id { get; }

        string WorkspaceId { get; }

        AgentSessionState State { get; }

        /// <summary>会话是否处于暂停态。暂停会取消当前轮次，但不丢历史。</summary>
        bool IsPaused { get; }

        AgentSessionSnapshot Snapshot();

        /// <summary>是否处于计划模式。</summary>
        bool PlanMode { get; }

        /// <summary>
        /// 切换计划模式；下一步开始前生效（不会打断正在进行的步骤）。
        /// 进入时只暴露只读工具，退出后恢复完整工具集；进出只由权限菜单驱动。
        /// </summary>
        void SetPlanMode(bool active);

        /// <summary>当前权限档位；默认“默认权限”。</summary>
        PermissionMode PermissionMode { get; }

        /// <summary>
        /// 切换权限档位；下一次工具调用开始生效（不会打断已经在等待审批的调用，
        /// 调度器据此按实时档位裁决，不依赖调用开始时的快照）。
        /// </summary>
        void SetPermissionMode(PermissionMode mode);

        Task<AgentRun> SendAsync(AgentInput input, AgentSendMode mode, CancellationToken cancellationToken);

        /// <summary>
        /// 排队区快照：等待下一轮的输入在前，已人工插到当前轮次下一步的在后。
        /// 只包含用户自己发起的消息，不含重试与目标自动续跑。
        /// </summary>
        IReadOnlyList<AgentQueuedInput> GetQueuedInputs();

        /// <summary>
        /// 从排队区撤回一条还没开始执行的消息。返回 false 表示它已经被循环取走。
        /// 撤回不会留下用户消息，也不会进入下一轮请求。
        /// </summary>
        bool RemoveQueuedInput(string messageId);

        /// <summary>
        /// 修改一条还没开始执行的排队消息的文字（图片附件保留）。
        /// 返回 false 表示它已经被循环取走，或新文字为空。
        /// </summary>
        bool UpdateQueuedInput(string messageId, string text);

        /// <summary>
        /// 把一条排队输入人工插到当前轮次的下一步（DSH 的 steer）。
        /// 轮次不在运行中、或消息已不在排队区时返回 false。
        /// </summary>
        bool SteerQueuedInput(string messageId);

        Task CancelAsync(bool clearPending, CancellationToken cancellationToken);

        /// <summary>
        /// 暂停会话：标记暂停并取消当前轮次（默认清空排队输入），历史保留。
        /// 暂停的会话在下一次发送新消息时自动恢复。
        /// </summary>
        Task PauseAsync(bool clearPending, CancellationToken cancellationToken);

        /// <summary>
        /// 暂停会话并指定原因。<c>user</c> 是用户主动暂停，<c>interrupted</c> 是中断兜底，
        /// <c>shutdown</c> 是退出应用时的收尾；只有自动原因会在尾轮已完成时被打开流程清掉。
        /// </summary>
        Task PauseAsync(bool clearPending, string reason, CancellationToken cancellationToken);

        /// <summary>恢复暂停的会话（不发送消息）；下一次发送同样会自动恢复。</summary>
        Task ResumeAsync(CancellationToken cancellationToken);

        /// <summary>移除指定 assistant 消息并从同一条用户消息重跑。</summary>
        Task RetryAsync(string assistantMessageId, CancellationToken cancellationToken);

        /// <summary>
        /// 切换模型。宿主注入了共享 <see cref="MiaoWu.Core.Models.ModelSelection"/> 时，
        /// 改的是所有会话共用的默认模型（运行中的会话本轮保持原模型、下一条消息生效）；
        /// 没有共享选择时只改本会话，且生成中调用会抛错。
        /// </summary>
        Task SetModelAsync(string providerId, string modelId, CancellationToken cancellationToken);

        /// <summary>订阅后必须先 Snapshot() 再消费实时事件。</summary>
        IDisposable Subscribe(IAgentEventSink sink);

        Task WaitForIdleAsync(CancellationToken cancellationToken);

        Task RenameAsync(string title, CancellationToken cancellationToken);

        /// <summary>
        /// `/compact`：请当前模型把较早的对话压成摘要并落盘。消息本身保留（界面可回看），
        /// 下一次请求只送摘要与最近消息；运行中调用会返回失败而不是打断当前轮次。
        /// </summary>
        Task<AgentCompactionResult> CompactAsync(CancellationToken cancellationToken);
    }

    public interface IAgentRuntime : IDisposable
    {
        void Start();

        Task<IAgentSession> GetOrCreateAsync(AgentSessionOptions options, CancellationToken cancellationToken);

        IAgentSession Find(string sessionId);

        Task CloseAsync(string sessionId, CancellationToken cancellationToken);

        Task ShutdownAsync(TimeSpan timeout);

        IReadOnlyList<AgentSessionSnapshot> GetActiveSnapshots();

        /// <summary>轻量汇总事件：标题/状态/完成时间变化。</summary>
        event EventHandler<AgentSessionSummaryEventArgs> SessionChanged;
    }

    public sealed class AgentSessionSummaryEventArgs : EventArgs
    {
        public string SessionId { get; set; }

        public string WorkspaceId { get; set; }

        public string Title { get; set; }

        public AgentSessionState State { get; set; }

        /// <summary>汇总事件发生时会话是否处于暂停态；暂停结束不应提示“回答完成”。</summary>
        public bool IsPaused { get; set; }

        public DateTimeOffset UpdatedAt { get; set; }

        public StopReason? LastStopReason { get; set; }
    }
}
