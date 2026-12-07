using System;
using System.Collections.Generic;
using MiaoWu.Core.Agents;
using MiaoWu.Core.Errors;
using MiaoWu.Core.Models;

namespace MiaoWu.Core.Conversations
{
    /// <summary>
    /// 会话种类。分叉与委派都写「从哪来」，但语义不同，必须分开：
    /// 分叉是同级的复制，委派是下级的成员，删除与展示规则完全不一样。
    /// </summary>
    public enum ConversationKind
    {
        /// <summary>用户新建（含旧数据里没有 kind 字段的会话）。</summary>
        Root = 0,

        /// <summary>版本分叉（编辑历史提问）。</summary>
        Fork = 1,

        /// <summary>子智能体会话。</summary>
        Subagent = 2
    }

    /// <summary>会话种类的 JSON 文本；未知值回放为 <see cref="ConversationKind.Root"/>。</summary>
    public static class ConversationKindText
    {
        public const string Root = "root";
        public const string Fork = "fork";
        public const string Subagent = "subagent";

        public static string ToJson(ConversationKind kind)
        {
            switch (kind)
            {
                case ConversationKind.Fork:
                    return Fork;
                case ConversationKind.Subagent:
                    return Subagent;
                default:
                    return Root;
            }
        }

        public static ConversationKind Parse(string text)
        {
            if (string.Equals(text, Fork, StringComparison.OrdinalIgnoreCase))
            {
                return ConversationKind.Fork;
            }

            if (string.Equals(text, Subagent, StringComparison.OrdinalIgnoreCase))
            {
                return ConversationKind.Subagent;
            }

            return ConversationKind.Root;
        }
    }

    /// <summary>
    /// 一条会话的完整内容。加载时由 JSONL 事件日志重放得到，
    /// 不是磁盘上的原样结构；写盘只有追加事件一种形式。
    /// </summary>
    public sealed class ConversationTranscript
    {
        public ConversationTranscript()
        {
            Messages = new List<AgentMessage>();
            TurnSnapshots = new Dictionary<string, string>(StringComparer.Ordinal);
            TurnChanges = new Dictionary<int, MiaoWu.Core.Versions.TurnChanges>();
            RuntimeContexts = new List<MiaoWu.Core.Context.RuntimeContextSnapshot>();
            SubagentChildren = new List<MiaoWu.Core.Agents.Subagents.SubagentCatalogEntry>();
        }

        public string SessionId { get; set; }

        public string WorkspaceId { get; set; }

        public string Title { get; set; }

        /// <summary>由哪条会话分叉而来；<see cref="ForkedFromMessageId"/> 是分叉的提问。</summary>
        public string ParentSessionId { get; set; }

        public string ForkedFromMessageId { get; set; }

        // ---- 子智能体（docs/07）：全部可空，旧数据回放为 Root ----

        /// <summary>会话种类；缺省 <see cref="ConversationKind.Root"/>。</summary>
        public ConversationKind Kind { get; set; }

        /// <summary>
        /// <b>直接创建者</b>会话 id（不是树根）。与 <see cref="ParentSessionId"/> 分开：
        /// 后者表达“我复制了谁的前缀”，前者表达“我在谁下面干活”。
        /// </summary>
        public string SubagentParentSessionId { get; set; }

        /// <summary>子级的单段名字（1–32 字符规则同 docs/04 §12.3）；无名子级为 <c>null</c>。</summary>
        public string SubagentName { get; set; }

        /// <summary>深度：根 0，直接子级 1。</summary>
        public int SubagentDepth { get; set; }

        /// <summary>子级后端：<c>spawn</c> / <c>fork</c>。</summary>
        public string SubagentMode { get; set; }

        /// <summary>fork 子级为 true（带父级已完成轮次的前缀）。</summary>
        public bool IsSeeded { get; set; }

        /// <summary>创建时的展示标签（工具参数 description）。</summary>
        public string SubagentLabel { get; set; }

        /// <summary>
        /// 父日志里的 <c>subagent.catalog</c>：直接子级成员关系（有序，按记录顺序）。
        /// 它不占消息计数，也不进模型请求；目录树与冷恢复都从这里重建。
        /// </summary>
        public List<MiaoWu.Core.Agents.Subagents.SubagentCatalogEntry> SubagentChildren { get; set; }

        /// <summary>
        /// 子日志里的 <c>subagent.descriptor</c>（首条权威）与 <c>subagent.policy</c>。
        /// 两者都缺失时这个会话按非委派处理（保守：宁可当普通会话，也不凭空加权限限制）。
        /// </summary>
        public MiaoWu.Core.Agents.Subagents.SubagentDescriptor SubagentDescriptor { get; set; }

        public MiaoWu.Core.Agents.Subagents.SubagentDelegatedScope DelegatedScope { get; set; }

        /// <summary>
        /// 重放时把每一轮 <c>turn.checkpoint</c> 绑定到它之后的第一条用户消息，
        /// 得到「消息 id → 提问前的快照 id」。编辑历史提问时用它查目标。
        /// </summary>
        public Dictionary<string, string> TurnSnapshots { get; private set; }

        /// <summary>
        /// 每轮改动摘要（<c>turn.changes</c> 事件），键是轮号。重放时按轮号插回消息流末尾；
        /// 旧会话没有该事件时为空，不影响加载。
        /// </summary>
        public Dictionary<int, MiaoWu.Core.Versions.TurnChanges> TurnChanges { get; private set; }

        public string ProviderId { get; set; }

        public string ModelId { get; set; }

        public bool IsPinned { get; set; }

        public bool IsArchived { get; set; }

        /// <summary>
        /// 会话是否被暂停。暂停会先取消当前轮次，再记下这个标记；崩溃导致的半截轮次
        /// 在重放时也会被识别成暂停，这样重启后输入框仍然给出「继续」。
        /// </summary>
        public bool IsPaused { get; set; }

        /// <summary>暂停原因：<c>user</c>（按钮 / 主动暂停）或 <c>interrupted</c>（进程中断）。</summary>
        public string PauseReason { get; set; }

        /// <summary>
        /// 重放时发现半截轮次（助手仍在流式，或停在用户消息 / 工具结果之后没有下一条助手消息）。
        /// 这只是加载期信号，不在存储层直接改索引：导出等只读重放不应把正在跑的会话标成暂停，
        /// 由运行时在真正创建会话时把它转成暂停并落盘。
        /// </summary>
        public bool HasUnfinishedTurn { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        public DateTimeOffset UpdatedAt { get; set; }

        /// <summary>磁盘上的消息总数（含已被 5000 条内存上限裁掉的更早消息）。</summary>
        public int MessageCount { get; set; }

        /// <summary>加载进内存的消息；最多 5000 条，按时间顺序。</summary>
        public List<AgentMessage> Messages { get; set; }

        /// <summary>
        /// 运行时上下文快照（<c>context.snapshot</c> 事件）。它不是普通消息：
        /// 不占消息计数、不进消息流，只在装配请求时按锚点插回历史原处。
        /// </summary>
        public List<MiaoWu.Core.Context.RuntimeContextSnapshot> RuntimeContexts { get; set; }

        /// <summary>最近一次压缩；为空表示还没有压缩过。压缩不删消息，只改变请求上下文。</summary>
        public AgentCompaction Compaction { get; set; }

        /// <summary>
        /// 会话级工作统计。落盘在 <c>session.meter</c>，消息被 5000 条内存上限裁掉后仍然完整。
        /// 旧会话没有这条记录时为 <c>null</c>，调用方回退到消息折叠。
        /// </summary>
        public SessionStats Stats { get; set; }

        /// <summary>
        /// 会话级 token 分桶。与 <see cref="Stats"/> 同一条记录落盘，同样不受内存裁剪影响。
        /// </summary>
        public SessionTokenUsage Usage { get; set; }

        public string GetPlainText()
        {
            var builder = new System.Text.StringBuilder();
            foreach (AgentMessage message in Messages)
            {
                if (message == null)
                {
                    continue;
                }

                string text = message.GetText();
                if (text.Length == 0)
                {
                    continue;
                }

                if (builder.Length > 0)
                {
                    builder.Append("\n\n");
                }

                builder.Append(text);
            }

            return builder.ToString();
        }
    }

    /// <summary>左栏与启动恢复所需的会话摘要。索引里只存这些字段。</summary>
    public sealed class ConversationIndexEntry
    {
        public string SessionId { get; set; }

        public string WorkspaceId { get; set; }

        public string Title { get; set; }

        public DateTimeOffset UpdatedAt { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        public bool IsPinned { get; set; }

        public bool IsArchived { get; set; }

        /// <summary>会话是否处于暂停态；暂停的会话打开后输入框显示「继续」。</summary>
        public bool IsPaused { get; set; }

        public int MessageCount { get; set; }

        /// <summary>"providerId/modelId"；未配置时为空。</summary>
        public string LastModel { get; set; }

        /// <summary>最后一条助手文本的前 80 字，用于列表二次识别。</summary>
        public string Preview { get; set; }

        /// <summary>分叉来源：父会话 id；主干会话为 <c>null</c>。</summary>
        public string ParentSessionId { get; set; }

        /// <summary>分叉来源：被编辑的那条用户消息 id。</summary>
        public string ForkedFromMessageId { get; set; }

        // ---- 子智能体（docs/07）：全部可空，旧数据回放为 Root ----

        /// <summary>会话种类；缺省 <see cref="ConversationKind.Root"/>。</summary>
        public ConversationKind Kind { get; set; }

        /// <summary>子智能体的直接创建者会话 id；普通会话为空。</summary>
        public string SubagentParentSessionId { get; set; }

        /// <summary>子智能体的单段名字。</summary>
        public string SubagentName { get; set; }

        /// <summary>子智能体的深度（根 0，直接子级 1）。</summary>
        public int SubagentDepth { get; set; }

        /// <summary>子智能体的展示标签。</summary>
        public string SubagentLabel { get; set; }

        /// <summary>
        /// 这个会话有多少个直接子级（catalog 成员数）。左栏父行的计数用它，
        /// 避免每次展开都读盘；索引是派生数据，损坏可从 JSONL 重建。
        /// </summary>
        public int SubagentCount { get; set; }

        public ConversationIndexEntry Clone()
        {
            return new ConversationIndexEntry
            {
                SessionId = SessionId,
                WorkspaceId = WorkspaceId,
                Title = Title,
                UpdatedAt = UpdatedAt,
                CreatedAt = CreatedAt,
                IsPinned = IsPinned,
                IsArchived = IsArchived,
                IsPaused = IsPaused,
                MessageCount = MessageCount,
                LastModel = LastModel,
                Preview = Preview,
                ParentSessionId = ParentSessionId,
                ForkedFromMessageId = ForkedFromMessageId,
                Kind = Kind,
                SubagentParentSessionId = SubagentParentSessionId,
                SubagentName = SubagentName,
                SubagentDepth = SubagentDepth,
                SubagentLabel = SubagentLabel,
                SubagentCount = SubagentCount
            };
        }
    }

    /// <summary>每个工作区一份 <c>.miaowu/sessions/index.json</c>。</summary>
    public sealed class ConversationIndex
    {
        public const int CurrentSchemaVersion = 1;

        public ConversationIndex()
        {
            SchemaVersion = CurrentSchemaVersion;
            Sessions = new List<ConversationIndexEntry>();
        }

        public int SchemaVersion { get; set; }

        public List<ConversationIndexEntry> Sessions { get; set; }

        public ConversationIndex Clone()
        {
            var copy = new ConversationIndex { SchemaVersion = SchemaVersion };
            if (Sessions != null)
            {
                foreach (ConversationIndexEntry entry in Sessions)
                {
                    if (entry != null)
                    {
                        copy.Sessions.Add(entry.Clone());
                    }
                }
            }

            return copy;
        }
    }

    /// <summary>创建会话时由 UI 提供的描述信息。</summary>
    public sealed class ConversationDescriptor
    {
        public string SessionId { get; set; }

        public string WorkspaceId { get; set; }

        public string Title { get; set; }

        public string ProviderId { get; set; }

        public string ModelId { get; set; }

        public DateTimeOffset? CreatedAt { get; set; }

        /// <summary>会话种类；<see cref="ConversationKind.Root"/> 时不写额外字段。</summary>
        public ConversationKind Kind { get; set; }

        /// <summary>子智能体的直接创建者会话 id。</summary>
        public string SubagentParentSessionId { get; set; }

        public string SubagentName { get; set; }

        public int SubagentDepth { get; set; }

        /// <summary><c>spawn</c> / <c>fork</c>；仅 <see cref="ConversationKind.Subagent"/> 时有意义。</summary>
        public string SubagentMode { get; set; }

        public bool IsSeeded { get; set; }

        public string SubagentLabel { get; set; }
    }

    /// <summary>
    /// 会话存储。所有实现都必须满足：单写者追加、完成消息先落盘再发布、
    /// 崩溃最多丢当前正在生成的一条、索引损坏可重建。
    /// </summary>
    public interface IConversationStore
    {
        /// <summary>加载（必要时重建）索引；不加载消息正文。</summary>
        System.Threading.Tasks.Task<ConversationIndex> LoadIndexAsync(
            System.Threading.CancellationToken cancellationToken);

        /// <summary>创建会话；对已存在的会话幂等。</summary>
        System.Threading.Tasks.Task CreateAsync(
            ConversationDescriptor descriptor,
            System.Threading.CancellationToken cancellationToken);

        /// <summary>重放一条会话；不存在时返回 <c>null</c>。</summary>
        System.Threading.Tasks.Task<ConversationTranscript> LoadAsync(
            string sessionId,
            System.Threading.CancellationToken cancellationToken);

        System.Threading.Tasks.Task AppendMessageAsync(
            string sessionId,
            AgentMessage message,
            System.Threading.CancellationToken cancellationToken);

        /// <summary>
        /// 追加一条运行时上下文快照（<c>context.snapshot</c>）。它不改变消息计数，
        /// 只把“模型在某个时间点被告知了哪些运行时事实”持久化，供回放与去重使用。
        /// </summary>
        System.Threading.Tasks.Task AppendRuntimeContextAsync(
            string sessionId,
            MiaoWu.Core.Context.RuntimeContextSnapshot snapshot,
            System.Threading.CancellationToken cancellationToken);

        System.Threading.Tasks.Task CompleteMessageAsync(
            string sessionId,
            AgentMessage message,
            System.Threading.CancellationToken cancellationToken);

        System.Threading.Tasks.Task FailMessageAsync(
            string sessionId,
            AgentMessage message,
            AgentError error,
            System.Threading.CancellationToken cancellationToken);

        /// <summary>移除一条消息（重试 / 编辑截断）。磁盘上追加 removed 事件。</summary>
        System.Threading.Tasks.Task RemoveMessageAsync(
            string sessionId,
            string messageId,
            string reason,
            System.Threading.CancellationToken cancellationToken);

        System.Threading.Tasks.Task RenameAsync(
            string sessionId,
            string title,
            System.Threading.CancellationToken cancellationToken);

        /// <summary>追加一条压缩记录（<c>session.compacted</c>）；消息本身不删除。</summary>
        System.Threading.Tasks.Task CompactAsync(
            string sessionId,
            AgentCompaction compaction,
            System.Threading.CancellationToken cancellationToken);

        /// <summary>
        /// 追加一条会话读数快照（<c>session.meter</c>）：累计统计与 token 分桶。
        /// 只保留最后一次，重放时覆盖。
        /// </summary>
        System.Threading.Tasks.Task SaveMeterAsync(
            string sessionId,
            SessionStats stats,
            SessionTokenUsage usage,
            System.Threading.CancellationToken cancellationToken);

        /// <summary>
        /// 追加一条暂停 / 恢复记录（<c>session.paused</c>），同时更新索引里的暂停标记。
        /// 暂停状态必须能跨进程保留，重启后输入框才会继续给出「继续」。
        /// </summary>
        System.Threading.Tasks.Task SetPausedAsync(
            string sessionId,
            bool paused,
            string reason,
            System.Threading.CancellationToken cancellationToken);

        /// <summary>把脏索引与未刷新的尾部写到磁盘。</summary>
        System.Threading.Tasks.Task FlushAsync(
            string sessionId,
            System.Threading.CancellationToken cancellationToken);

        /// <summary>
        /// 追加一条轮次检查点（<c>turn.checkpoint</c>）：记录这一轮提问前的工作区快照。
        /// 未知事件类型在旧版本重放时会被跳过，因此向后兼容；它不改变消息计数。
        /// </summary>
        System.Threading.Tasks.Task AppendTurnCheckpointAsync(
            string sessionId,
            MiaoWu.Core.Versions.TurnCheckpoint checkpoint,
            System.Threading.CancellationToken cancellationToken);

        /// <summary>
        /// 追加一条轮次改动摘要（<c>turn.changes</c>）：只存路径、类型与两个快照 id，
        /// 不存 diff 正文与文件内容。同一轮重复统计时以最后一条为准。
        /// </summary>
        System.Threading.Tasks.Task AppendTurnChangesAsync(
            string sessionId,
            MiaoWu.Core.Versions.TurnChanges changes,
            System.Threading.CancellationToken cancellationToken);

        /// <summary>
        /// 从某条用户提问处分叉出一个新会话：复制这条提问之前的消息前缀，
        /// 新文件首行带 <c>fork</c> 元数据。返回新会话 id；找不到目标消息时返回 <c>null</c>。
        /// </summary>
        System.Threading.Tasks.Task<string> ForkAsync(
            string sessionId,
            string atMessageId,
            string title,
            System.Threading.CancellationToken cancellationToken);

        /// <summary>
        /// 删除会话。如果它是某个分支或子智能体树的父会话，会连同整棵子树一起删除
        /// （见 docs/04 §11.3 与 docs/01 §16）。
        /// </summary>
        System.Threading.Tasks.Task DeleteAsync(
            string sessionId,
            System.Threading.CancellationToken cancellationToken);

        /// <summary>
        /// 追加一条父日志的成员记录（<c>subagent.catalog</c>）：一次创建写一条，
        /// 只记成员关系、不记状态。它不占消息计数，也不进模型请求。
        /// </summary>
        System.Threading.Tasks.Task AppendSubagentCatalogAsync(
            string parentSessionId,
            MiaoWu.Core.Agents.Subagents.SubagentCatalogEntry entry,
            System.Threading.CancellationToken cancellationToken);

        /// <summary>
        /// 追加一条子会话身份记录（<c>subagent.descriptor</c>）：写在子会话自己的日志里，
        /// log-only，首条权威（后写的同类型记录不改写组装）。
        /// </summary>
        System.Threading.Tasks.Task AppendSubagentDescriptorAsync(
            string childSessionId,
            MiaoWu.Core.Agents.Subagents.SubagentDescriptor descriptor,
            System.Threading.CancellationToken cancellationToken);

        /// <summary>
        /// 追加一条子会话策略快照（<c>subagent.policy</c>）：委派边界上抓到的权限档位与
        /// 固定的 <c>approval = deny</c>。子级的有效策略只从它自己的日志就能重建。
        /// </summary>
        System.Threading.Tasks.Task AppendSubagentPolicyAsync(
            string childSessionId,
            MiaoWu.Core.Agents.Subagents.SubagentDelegatedScope scope,
            System.Threading.CancellationToken cancellationToken);
    }
}
