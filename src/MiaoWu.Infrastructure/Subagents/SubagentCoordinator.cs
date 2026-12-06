using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Abstractions;
using MiaoWu.Core.Agents;
using MiaoWu.Core.Agents.Subagents;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.Conversations;
using MiaoWu.Core.Models;
using MiaoWu.Core.Settings;
using MiaoWu.Core.Workspaces;

namespace MiaoWu.Infrastructure.Subagents
{
    /// <summary>协调器需要的装配知识。全部由 <see cref="AppServices"/> 注入，避免反向依赖。</summary>
    public sealed class SubagentCoordinatorServices
    {
        public IAgentRuntime Runtime { get; set; }

        public IAgentLogger Logger { get; set; }

        public IClock Clock { get; set; }

        /// <summary>每次准入都重读设置（关掉后新委派立即被拒绝，不用重启）。</summary>
        public Func<SubagentSettings> Settings { get; set; }

        public Func<string, Workspace> FindWorkspaceById { get; set; }

        /// <summary>按会话 id 找它所属工作区（扫各工作区索引）；找不到返回 <c>null</c>。</summary>
        public Func<string, Workspace> FindWorkspaceBySession { get; set; }

        public Func<Workspace, IConversationStore> GetStore { get; set; }

        /// <summary>构造会话选项：<c>(工作区, 会话 id, providerId, modelId)</c>。</summary>
        public Func<Workspace, string, string, string, AgentSessionOptions> CreateSessionOptions { get; set; }

        /// <summary>子智能体生命周期事件的旁路观察者（UI 树模型、日志）。可为空。</summary>
        public ISubagentObserver Observer { get; set; }
    }

    /// <summary>
    /// 子智能体协调器：准入（开关 / 深度 / 容量 / 命名）、建会话、写 catalog / descriptor /
    /// policy、投递任务、等结算、写通知与释放名额。
    /// </summary>
    /// <remarks>
    /// 不订阅子级事件：只等 <see cref="AgentRun.Completion"/>，结算后读 <c>Snapshot()</c>。
    /// 这不是省事，是不让子级的每一步都穿过父级的观察者——也避免 <c>SubscriberCount</c>
    /// 让子级永远留在热池。
    /// </remarks>
    public sealed class SubagentCoordinator : ISubagentService, IDisposable
    {
        /// <summary>父会话收件箱上限（与 <c>AgentSession.MaxPendingInputs</c> 一致）。</summary>
        private const int ParentInboxLimit = 4;

        private readonly SubagentCoordinatorServices _services;
        private readonly object _gate = new object();
        private readonly Dictionary<string, ActivationState> _activations =
            new Dictionary<string, ActivationState>(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _activeByRoot =
            new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _namesByRoot =
            new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        private readonly Dictionary<string, SubagentIdentity> _identities =
            new Dictionary<string, SubagentIdentity>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _parentOf =
            new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, List<PendingNotice>> _pendingNotices =
            new Dictionary<string, List<PendingNotice>>(StringComparer.Ordinal);
        private readonly HashSet<string> _messagedParent = new HashSet<string>(StringComparer.Ordinal);
        private bool _disposed;

        public SubagentCoordinator(SubagentCoordinatorServices services)
        {
            _services = services ?? throw new ArgumentNullException(nameof(services));
            if (_services.Clock == null)
            {
                _services.Clock = SystemClock.Instance;
            }

            // 只订阅运行时的轻量汇总事件（不是每会话的 Subscribe），用来在父级回到 Idle 时
            // 补投“当时收件箱满了”的完成通知。
            if (_services.Runtime != null)
            {
                _services.Runtime.SessionChanged += OnSessionChanged;
            }
        }

        public event EventHandler<SubagentTreeChangedEventArgs> TreeChanged;

        public bool Enabled
        {
            get { return ReadSettings().Enabled && _services.Runtime != null; }
        }

        public int MaxDepth
        {
            get { return SubagentDepth.Normalize(ReadSettings().MaxDepth); }
        }

        public int MaxActive
        {
            get { return Math.Max(1, ReadSettings().MaxActive); }
        }

        // ---------------------------------------------------------------- 准入与启动

        public async Task<SubagentActivation> StartAsync(
            SubagentStartRequest request,
            CancellationToken cancellationToken)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.ParentSessionId))
            {
                throw new SubagentException(SubagentErrorCodes.StartFailed, "委派缺少父会话。");
            }

            SubagentSettings settings = ReadSettings();
            if (!settings.Enabled)
            {
                throw new SubagentException(
                    SubagentErrorCodes.Disabled,
                    "子智能体已在设置里关闭。");
            }

            if (_services.Runtime == null)
            {
                throw new SubagentException(
                    SubagentErrorCodes.StartFailed,
                    "运行时未就绪，无法启动子智能体。");
            }

            IAgentSession parent;
            try
            {
                parent = _services.Runtime.Find(request.ParentSessionId);
            }
            catch (Exception exception)
            {
                throw new SubagentException(
                    SubagentErrorCodes.StartFailed,
                    "查找父会话失败：" + exception.Message);
            }

            if (parent == null)
            {
                throw new SubagentException(
                    SubagentErrorCodes.StartFailed,
                    "父会话不在线（可能已关闭）；请在本会话里重新委派。");
            }

            Workspace workspace = _services.FindWorkspaceById == null
                ? null
                : _services.FindWorkspaceById(parent.WorkspaceId);
            if (workspace == null)
            {
                throw new SubagentException(
                    SubagentErrorCodes.StartFailed,
                    "找不到父会话的工作区。");
            }

            // 深度上限以设置为准（工具填进来的 MaxDepth 同样来自设置；调用方给更大的值不能放宽）。
            int maxDepth = SubagentDepth.Normalize(settings.MaxDepth);
            SubagentIdentity parentIdentity = ResolveIdentity(request.ParentSessionId);
            int depth = SubagentDepth.RequireChildDepth(parentIdentity.Depth, maxDepth);

            string rootId = ResolveRootId(request.ParentSessionId);
            string name;
            lock (_gate)
            {
                int active;
                _activeByRoot.TryGetValue(rootId, out active);
                if (active + 1 > Math.Max(1, settings.MaxActive))
                {
                    throw new SubagentException(
                        SubagentErrorCodes.CapacityExceeded,
                        "这棵协作树已经有 "
                            + active
                            + " 个子智能体在跑（上限 "
                            + Math.Max(1, settings.MaxActive)
                            + "）。");
                }

                HashSet<string> taken = GetNamesUnsafe(rootId);
                if (!string.IsNullOrWhiteSpace(request.Name))
                {
                    if (!SubagentNames.IsValid(request.Name.Trim()))
                    {
                        throw new SubagentException(
                            SubagentErrorCodes.InvalidName,
                            "名字不合法：" + request.Name
                                + "（只能是小写字母 / 数字 / 连字符，字母开头，最多 32 字符，且不能是 lead）。");
                    }

                    name = request.Name.Trim();
                    if (taken.Contains(name))
                    {
                        throw new SubagentException(
                            SubagentErrorCodes.DuplicateName,
                            "这棵协作树里已经有叫 " + name + " 的成员。");
                    }
                }
                else
                {
                    name = SubagentNames.NextDefault(taken);
                }

                // 名字在准入时同步预留（防止并发抢名），之后永不回收、永不复用。
                taken.Add(name);
                _activeByRoot[rootId] = active + 1;
            }

            string childId = "s_" + Guid.NewGuid().ToString("N").Substring(0, 12);
            string fullPath = SubagentNames.FullPath(parentIdentity.FullPath, name);
            ActivationState state = null;
            IAgentSession child = null;
            bool catalogWritten = false;
            try
            {
                SubagentStartOptions options = request.Options ?? new SubagentStartOptions();
                AgentSessionOptions childOptions = _services.CreateSessionOptions(
                    workspace,
                    childId,
                    options.ProviderId,
                    options.ModelId);

                var identity = new SubagentIdentity
                {
                    SessionId = childId,
                    Name = name,
                    FullPath = fullPath,
                    Depth = depth,
                    ParentName = parentIdentity.Name,
                    RootName = parentIdentity.Depth <= 0
                        ? parentIdentity.Name
                        : parentIdentity.RootName,
                    RootSessionId = rootId
                };

                // 冻结父级在委派边界上的权限与路由：之后父级切档 / 换模型不影响这个子级。
                childOptions.IsDelegatedChild = true;
                childOptions.Self = identity;
                childOptions.SubagentParentSessionId = request.ParentSessionId;
                childOptions.SubagentMode = request.Mode;
                childOptions.SubagentLabel = request.Label;
                childOptions.IsSeeded = request.Mode == SubagentMode.Fork;
                childOptions.PinModelRoute = true;
                childOptions.AutoTitle = false;
                childOptions.PermissionMode = parent.PermissionMode;
                childOptions.SubagentMaxDepth = maxDepth;
                // 子级一轮一个检查点会把 .miaowu\versions 撑爆，改动应由父级那一轮汇总。
                childOptions.TurnCheckpointProvider = null;
                childOptions.TurnChangesRecorder = null;
                childOptions.TurnChangeCapture = null;
                childOptions.InitialWorkingDirectory = ResolveChildWorkingDirectory(
                    workspace,
                    childOptions,
                    request.Cwd,
                    parent);
                childOptions.Subagents = new Delegation(this, identity, maxDepth, settings.MaxPromptChars);

                child = await _services.Runtime
                    .GetOrCreateAsync(childOptions, cancellationToken)
                    .ConfigureAwait(false);

                IConversationStore parentStore = GetStore(workspace);
                var catalogEntry = new SubagentCatalogEntry
                {
                    Version = SubagentCatalogEntry.CurrentVersion,
                    ChildSessionId = childId,
                    ChildCreatedAt = _services.Clock.UtcNow,
                    Mode = request.Mode,
                    Name = name,
                    Label = string.IsNullOrWhiteSpace(request.Label) ? name : request.Label.Trim(),
                    Depth = depth,
                    Seeded = request.Mode == SubagentMode.Fork
                };

                await parentStore
                    .AppendSubagentCatalogAsync(request.ParentSessionId, catalogEntry, cancellationToken)
                    .ConfigureAwait(false);
                catalogWritten = true;

                var descriptor = new SubagentDescriptor
                {
                    Version = SubagentDescriptor.CurrentVersion,
                    Mode = request.Mode,
                    Provider = SubagentModeText.ToWire(request.Mode),
                    Label = catalogEntry.Label,
                    Name = name,
                    ParentSessionId = request.ParentSessionId,
                    Depth = depth,
                    Seeded = catalogEntry.Seeded,
                    AgentProvider = childOptions.ProviderId,
                    AgentModel = childOptions.ModelId,
                    AgentReasoningEffort = options.ReasoningEffort ?? childOptions.ReasoningEffort
                };

                await parentStore
                    .AppendSubagentDescriptorAsync(childId, descriptor, cancellationToken)
                    .ConfigureAwait(false);
                await parentStore
                    .AppendSubagentPolicyAsync(
                        childId,
                        SubagentDelegatedScope.FromParent(parent.PermissionMode),
                        cancellationToken)
                    .ConfigureAwait(false);

                var resultSource = new TaskCompletionSource<SubagentResult>();
                string prompt = BuildChildPrompt(request.Prompt);
                var input = new AgentInput
                {
                    ClientMessageId = "m_" + Guid.NewGuid().ToString("N").Substring(0, 10),
                    Blocks = new List<AgentContentBlock>
                    {
                        new AgentContentBlock { Type = "text", Text = prompt }
                    }
                };

                AgentRun run = await child
                    .SendAsync(input, AgentSendMode.Queue, cancellationToken)
                    .ConfigureAwait(false);

                state = new ActivationState
                {
                    ChildSessionId = childId,
                    ParentSessionId = request.ParentSessionId,
                    RootSessionId = rootId,
                    Name = name,
                    FullPath = fullPath,
                    Label = catalogEntry.Label,
                    Depth = depth,
                    Mode = request.Mode,
                    RunId = run == null ? null : run.RunId,
                    Workspace = workspace,
                    Result = resultSource,
                    StartedAt = _services.Clock.UtcNow
                };

                lock (_gate)
                {
                    _activations[childId] = state;
                    _identities[childId] = identity;
                    _parentOf[childId] = request.ParentSessionId;
                }

                Publish(
                    request.ParentSessionId,
                    new SubagentStartedEvent
                    {
                        RunId = state.RunId,
                        ChildSessionId = childId,
                        Name = name,
                        FullPath = fullPath,
                        Label = state.Label,
                        Depth = depth,
                        Mode = SubagentModeText.ToWire(request.Mode)
                    });

                RaiseTreeChanged(rootId);

                // 结算在后台推进：工具结果只回 "started subagent <name>"，父级继续干活。
                TrackSettlement(state, child, run);
                return new SubagentActivation
                {
                    ChildSessionId = childId,
                    Name = name,
                    FullPath = fullPath,
                    RunId = state.RunId,
                    Depth = depth,
                    Result = resultSource.Task
                };
            }
            catch (Exception exception)
            {
                // 回滚：释放名额、取消子会话、清掉内存记录（父级看不到半成品）。
                ReleaseSlot(rootId, exception is SubagentException ? name : null);
                if (state != null)
                {
                    lock (_gate)
                    {
                        _activations.Remove(childId);
                    }
                }

                if (child != null)
                {
                    try
                    {
                        await _services.Runtime.CloseAsync(childId, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                    }
                }

                if (catalogWritten && _services.FindWorkspaceById != null)
                {
                    try
                    {
                        // catalog 已经落盘但子级没能接活：把成员关系删掉，避免目录里留孤儿。
                        GetStore(workspace)
                            .DeleteAsync(childId, CancellationToken.None)
                            .GetAwaiter()
                            .GetResult();
                    }
                    catch (Exception cleanupError)
                    {
                        LogWarn("subagent.rollback", "回滚子会话失败：" + cleanupError.Message);
                    }
                }

                if (exception is SubagentException)
                {
                    throw;
                }

                throw new SubagentException(
                    SubagentErrorCodes.StartFailed,
                    "启动子智能体失败：" + exception.Message);
            }
        }

        /// <summary>任务正文 + 返回指导（子级必须知道结果怎么回去）。</summary>
        private static string BuildChildPrompt(string prompt)
        {
            string body = string.IsNullOrWhiteSpace(prompt) ? string.Empty : prompt.Trim();
            return body + "\n\n---\n\n" + SubagentIdentityText.ReturnGuidance;
        }

        private static string ResolveChildWorkingDirectory(
            Workspace workspace,
            AgentSessionOptions childOptions,
            string cwd,
            IAgentSession parent)
        {
            if (string.IsNullOrWhiteSpace(cwd) || workspace == null)
            {
                return null;
            }

            try
            {
                var probe = new Tools.FileSystemPathProbe();
                var sandbox = new WorkspacePathSandbox(workspace.Path, probe);
                MiaoWu.Core.Agents.Tools.PathSandboxResult resolved = sandbox.Resolve(
                    cwd.Trim(),
                    MiaoWu.Core.Agents.Tools.PathAccessKind.Directory,
                    false);
                return resolved.IsAllowed && System.IO.Directory.Exists(resolved.NormalizedPath)
                    ? resolved.NormalizedPath
                    : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        // ---------------------------------------------------------------- 结算与通知

        private void TrackSettlement(ActivationState state, IAgentSession child, AgentRun run)
        {
            Task ignored = SettleAsync(state, child, run);
            // 结算任务自己吞掉全部异常；这里只观察完成，避免未观察任务异常。
            GC.KeepAlive(ignored);
        }

        private async Task SettleAsync(ActivationState state, IAgentSession child, AgentRun run)
        {
            SubagentResult result = new SubagentResult
            {
                ChildSessionId = state.ChildSessionId,
                Name = state.Name,
                StopReason = SubagentStopReason.Completed,
                OutputText = string.Empty
            };

            try
            {
                if (run != null && run.Completion != null)
                {
                    await run.Completion.ConfigureAwait(false);
                }

                AgentSessionSnapshot snapshot = child == null ? null : child.Snapshot();
                string output;
                SubagentStopReason reason = ClassifyStopReason(snapshot, out output);
                result.OutputText = output;
                result.StopReason = reason;
                result.Diagnostic = BuildDiagnostic(snapshot, reason);

                bool messagedParent;
                lock (_gate)
                {
                    messagedParent = _messagedParent.Remove(state.ChildSessionId);
                }

                result.MessagedParent = messagedParent;
            }
            catch (Exception exception)
            {
                result.StopReason = SubagentStopReason.Error;
                result.Diagnostic = "结算时读取子会话失败：" + exception.Message;
                LogWarn("subagent.settle", "结算子智能体失败：" + exception.Message);
            }
            finally
            {
                // 先释放容量，再投通知：名额归还放在 finally，启动失败 / 父级取消 / 关停都不会漏。
                ReleaseSlot(state.RootSessionId, null);
                lock (_gate)
                {
                    _activations.Remove(state.ChildSessionId);
                }
            }

            try
            {
                SubagentNotice notice = SubagentNotices.Build(
                    state.FullPath,
                    result.StopReason,
                    result.OutputText,
                    result.MessagedParent,
                    result.Diagnostic,
                    ReadSettings().NoticeLocale);

                Publish(
                    state.ParentSessionId,
                    new SubagentSettledEvent
                    {
                        RunId = state.RunId,
                        ChildSessionId = state.ChildSessionId,
                        Name = state.Name,
                        StopReason = result.StopReason,
                        HasOutput = !string.IsNullOrWhiteSpace(result.OutputText),
                        ErrorCode = result.StopReason == SubagentStopReason.Error
                            ? SubagentErrorCodes.StartFailed
                            : null
                    });

                await DeliverNoticeAsync(
                    state.ParentSessionId,
                    state.ChildSessionId,
                    notice,
                    null)
                    .ConfigureAwait(false);

                RaiseTreeChanged(state.RootSessionId);
            }
            catch (Exception exception)
            {
                LogWarn("subagent.notice", "投递完成通知失败：" + exception.Message);
            }
            finally
            {
                if (state.Result != null)
                {
                    state.Result.TrySetResult(result);
                }
            }
        }

        /// <summary>
        /// 把通知投给父级：空闲走 Queue、运行中走 Steer；收件箱满时进待投队列，
        /// 父级下一次进 Idle 再补投一次（绝不重投第二次，避免同一份结果到两次）。
        /// </summary>
        private async Task DeliverNoticeAsync(
            string parentSessionId,
            string childSessionId,
            SubagentNotice notice,
            string senderSessionId)
        {
            if (_services.Runtime == null || notice == null)
            {
                return;
            }

            IAgentSession parent = _services.Runtime.Find(parentSessionId);
            if (parent == null)
            {
                // 父会话已经不在热池：进待投队列，等它重新打开（或丢弃，见下）。
                EnqueuePending(parentSessionId, childSessionId, notice, senderSessionId, null);
                return;
            }

            AgentSendMode mode = parent.State == AgentSessionState.Running
                ? AgentSendMode.Steer
                : AgentSendMode.Queue;

            if (parent.GetQueuedInputs() != null && parent.Snapshot().PendingCount >= ParentInboxLimit)
            {
                EnqueuePending(parentSessionId, childSessionId, notice, senderSessionId, null);
                return;
            }

            try
            {
                await parent
                    .SendAsync(BuildNoticeInput(notice, childSessionId, senderSessionId), mode, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                // 入队失败（收件箱满 / 会话已关闭）：进待投队列，由下一次 Idle 补投。
                LogWarn("subagent.deliver", "通知投递失败，转入待投队列：" + exception.Message);
                EnqueuePending(parentSessionId, childSessionId, notice, senderSessionId, null);
            }
        }

        private static AgentInput BuildNoticeInput(
            SubagentNotice notice,
            string childSessionId,
            string senderSessionId)
        {
            return new AgentInput
            {
                ClientMessageId = "m_" + Guid.NewGuid().ToString("N").Substring(0, 10),
                Blocks = new List<AgentContentBlock>
                {
                    new AgentContentBlock { Type = "text", Text = notice.Text }
                },
                Source = senderSessionId != null
                    ? AgentMessageSources.AgentMessage
                    : AgentMessageSources.SubagentSettled,
                SourceSummary = notice.SourceSummary,
                SenderSessionId = senderSessionId ?? childSessionId
            };
        }

        private void EnqueuePending(
            string parentSessionId,
            string childSessionId,
            SubagentNotice notice,
            string senderSessionId,
            string message)
        {
            lock (_gate)
            {
                List<PendingNotice> queue;
                if (!_pendingNotices.TryGetValue(parentSessionId, out queue))
                {
                    queue = new List<PendingNotice>();
                    _pendingNotices[parentSessionId] = queue;
                }

                // 同一份结果最多保留一条。
                foreach (PendingNotice existing in queue)
                {
                    if (existing != null
                        && string.Equals(existing.ChildSessionId, childSessionId, StringComparison.Ordinal)
                        && string.Equals(existing.SenderSessionId, senderSessionId, StringComparison.Ordinal))
                    {
                        return;
                    }
                }

                queue.Add(new PendingNotice
                {
                    ChildSessionId = childSessionId,
                    SenderSessionId = senderSessionId,
                    Notice = notice,
                    Text = message
                });
            }
        }

        private void OnSessionChanged(object sender, AgentSessionSummaryEventArgs args)
        {
            if (args == null
                || string.IsNullOrEmpty(args.SessionId)
                || args.State != AgentSessionState.Idle)
            {
                return;
            }

            List<PendingNotice> pending;
            lock (_gate)
            {
                if (!_pendingNotices.TryGetValue(args.SessionId, out pending) || pending.Count == 0)
                {
                    return;
                }

                _pendingNotices.Remove(args.SessionId);
            }

            Task ignored = FlushPendingAsync(args.SessionId, pending);
            GC.KeepAlive(ignored);
        }

        private async Task FlushPendingAsync(string parentSessionId, List<PendingNotice> pending)
        {
            if (pending == null || pending.Count == 0)
            {
                return;
            }

            IAgentSession parent = _services.Runtime == null
                ? null
                : _services.Runtime.Find(parentSessionId);
            if (parent == null || parent.State == AgentSessionState.Running)
            {
                // 父级又忙起来了：放回队列，等下一次 Idle。
                lock (_gate)
                {
                    foreach (PendingNotice item in pending)
                    {
                        EnqueuePending(
                            parentSessionId,
                            item.ChildSessionId,
                            item.Notice,
                            item.SenderSessionId,
                            item.Text);
                    }
                }

                return;
            }

            foreach (PendingNotice item in pending)
            {
                try
                {
                    await parent
                        .SendAsync(
                            item.Text == null
                                ? BuildNoticeInput(item.Notice, item.ChildSessionId, item.SenderSessionId)
                                : BuildRelayInput(item),
                            AgentSendMode.Queue,
                            CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    LogWarn("subagent.deliver", "补投通知失败（不再重试）：" + exception.Message);
                }
            }
        }

        private static AgentInput BuildRelayInput(PendingNotice item)
        {
            return new AgentInput
            {
                ClientMessageId = "m_" + Guid.NewGuid().ToString("N").Substring(0, 10),
                Blocks = new List<AgentContentBlock>
                {
                    new AgentContentBlock { Type = "text", Text = item.Text }
                },
                Source = AgentMessageSources.AgentMessage,
                SourceSummary = item.Notice == null ? null : item.Notice.SourceSummary,
                SenderSessionId = item.SenderSessionId
            };
        }

        // ---------------------------------------------------------------- 控制面

        public async Task<string> SendMessageAsync(
            string senderSessionId,
            string target,
            string text,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(senderSessionId) || string.IsNullOrWhiteSpace(target))
            {
                throw new SubagentException(SubagentErrorCodes.NameNotFound, "缺少发送者或目标。");
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                throw new SubagentException(SubagentErrorCodes.StartFailed, "消息不能为空。");
            }

            string targetId = ResolveTarget(senderSessionId, target);
            if (string.IsNullOrEmpty(targetId))
            {
                throw new SubagentException(
                    SubagentErrorCodes.NameNotFound,
                    "在这棵协作树里找不到 \"" + target + "\"。");
            }

            if (_services.Runtime == null)
            {
                throw new SubagentException(SubagentErrorCodes.StartFailed, "运行时未就绪。");
            }

            IAgentSession session = _services.Runtime.Find(targetId);
            if (session == null)
            {
                SubagentResumeInfo resume = LoadResumeInfo(targetId);
                if (resume == null || !resume.Found)
                {
                    throw new SubagentException(
                        SubagentErrorCodes.NotResumable,
                        "目标会话无法恢复：" + (resume == null ? "记录缺失" : resume.Diagnostic));
                }

                session = await ResumeAsync(targetId, resume, cancellationToken).ConfigureAwait(false);
            }

            AgentSendMode mode = session.State == AgentSessionState.Running
                ? AgentSendMode.Steer
                : AgentSendMode.Queue;

            var input = new AgentInput
            {
                ClientMessageId = "m_" + Guid.NewGuid().ToString("N").Substring(0, 10),
                Blocks = new List<AgentContentBlock>
                {
                    new AgentContentBlock { Type = "text", Text = text }
                },
                Source = AgentMessageSources.AgentMessage,
                SourceSummary = "来自智能体 " + ResolveIdentity(senderSessionId).Name + " 的消息",
                SenderSessionId = senderSessionId
            };

            await session.SendAsync(input, mode, cancellationToken).ConfigureAwait(false);

            // 子级给直接父级发过消息：完成通知要省略它的收尾消息（避免重复投递同一份内容）。
            lock (_gate)
            {
                string directParent;
                if (_parentOf.TryGetValue(senderSessionId, out directParent)
                    && string.Equals(directParent, targetId, StringComparison.Ordinal))
                {
                    _messagedParent.Add(senderSessionId);
                }
            }

            return targetId;
        }

        public void Interrupt(string callerSessionId, string target)
        {
            if (_services.Runtime == null)
            {
                return;
            }

            string targetId = ResolveTarget(callerSessionId, target);
            if (string.IsNullOrEmpty(targetId))
            {
                throw new SubagentException(
                    SubagentErrorCodes.NameNotFound,
                    "在这棵协作树里找不到 \"" + target + "\"。");
            }

            if (string.Equals(targetId, callerSessionId, StringComparison.Ordinal))
            {
                throw new SubagentException(SubagentErrorCodes.Unauthorized, "不能中断自己。");
            }

            if (!IsAncestor(callerSessionId, targetId))
            {
                throw new SubagentException(
                    SubagentErrorCodes.Unauthorized,
                    "只能中断自己的后代：" + target + " 不在你的下面。");
            }

            IAgentSession session = _services.Runtime.Find(targetId);
            if (session == null || session.State != AgentSessionState.Running)
            {
                // 已结束 / 未运行的目标是成功的空操作（DSH 同）。
                return;
            }

            Task ignored = session.CancelAsync(false, CancellationToken.None);
            GC.KeepAlive(ignored);
        }

        public Task<IReadOnlyList<SubagentMember>> ListAsync(
            string callerSessionId,
            CancellationToken cancellationToken)
        {
            var members = new List<SubagentMember>();
            if (string.IsNullOrWhiteSpace(callerSessionId))
            {
                return Task.FromResult<IReadOnlyList<SubagentMember>>(members);
            }

            string rootId = ResolveRootId(callerSessionId);
            SubagentIdentity rootIdentity = ResolveIdentity(rootId);
            members.Add(new SubagentMember
            {
                SessionId = rootId,
                Name = rootIdentity.FullPath,
                ShortName = rootIdentity.Name,
                Label = "根智能体",
                Status = RuntimeStatus(rootId),
                Depth = 0,
                ParentSessionId = null,
                IsRoot = true
            });

            AppendChildren(rootId, members, 1);
            return Task.FromResult<IReadOnlyList<SubagentMember>>(members);
        }

        public async Task DrainAsync(string rootSessionId, CancellationToken cancellationToken)
        {
            if (_services.Runtime == null || string.IsNullOrWhiteSpace(rootSessionId))
            {
                return;
            }

            List<string> members = CollectMemberIds(rootSessionId);
            var tasks = new List<Task>();
            foreach (string member in members)
            {
                IAgentSession session = _services.Runtime.Find(member);
                if (session == null || session.State != AgentSessionState.Running)
                {
                    continue;
                }

                tasks.Add(session.CancelAsync(false, CancellationToken.None));
            }

            if (tasks.Count == 0)
            {
                return;
            }

            Task all = Task.WhenAll(tasks);
            Task timeout = Task.Delay(TimeSpan.FromSeconds(3));
            await Task.WhenAny(all, timeout).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }
        }

        /// <summary>
        /// 应用退出：对所有树做 <see cref="DrainAsync"/>（取消全部成员、等停稳，最多 3 秒）。
        /// 必须在 <c>Runtime.ShutdownAsync</c> 之前调用——否则子级的 loop 会先被拆掉，
        /// 它们自己的收尾（补工具结果、写暂停）就来不及落盘。
        /// </summary>
        public async Task ShutdownAsync()
        {
            if (_services.Runtime == null)
            {
                return;
            }

            List<string> roots = new List<string>();
            try
            {
                IReadOnlyList<AgentSessionSnapshot> snapshots = _services.Runtime.GetActiveSnapshots();
                if (snapshots != null)
                {
                    foreach (AgentSessionSnapshot snapshot in snapshots)
                    {
                        if (snapshot == null || string.IsNullOrWhiteSpace(snapshot.SessionId))
                        {
                            continue;
                        }

                        string root = ResolveRootId(snapshot.SessionId);
                        if (!roots.Contains(root))
                        {
                            roots.Add(root);
                        }
                    }
                }
            }
            catch (Exception exception)
            {
                LogWarn("subagent.shutdown", "枚举会话失败：" + exception.Message);
            }

            foreach (string root in roots)
            {
                try
                {
                    await DrainAsync(root, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    LogWarn("subagent.shutdown", "停树失败：" + exception.Message);
                }
            }
        }

        /// <summary>
        /// 删除会话时的级联收尾：把整棵树里除根以外的在线会话从运行时摘掉，并清掉内存里的
        /// 身份 / 成员缓存。存储层的 <c>DeleteAsync</c> 负责删文件，这里负责不让运行时留下
        /// 指向已删除文件的会话实例。
        /// </summary>
        public async Task CloseSubtreeAsync(string rootSessionId, CancellationToken cancellationToken)
        {
            if (_services.Runtime == null || string.IsNullOrWhiteSpace(rootSessionId))
            {
                return;
            }

            List<string> members;
            try
            {
                members = CollectMemberIds(rootSessionId);
            }
            catch (Exception)
            {
                members = new List<string> { rootSessionId };
            }

            foreach (string member in members)
            {
                if (string.Equals(member, rootSessionId, StringComparison.Ordinal))
                {
                    continue;
                }

                try
                {
                    await _services.Runtime.CloseAsync(member, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    LogWarn("subagent.close", "关闭子会话失败：" + exception.Message);
                }

                lock (_gate)
                {
                    _activations.Remove(member);
                    _identities.Remove(member);
                    _parentOf.Remove(member);
                    _messagedParent.Remove(member);
                }
            }

            lock (_gate)
            {
                _identities.Remove(rootSessionId);
                _parentOf.Remove(rootSessionId);
            }
        }

        // ---------------------------------------------------------------- 通知父级（relay 用）

        /// <summary>
        /// 树内成员之间的消息投递（不走 <c>send_message</c> 工具时使用）。
        /// 目前只有完成通知会用到，保留公开入口方便 UI 的「回一句话」。
        /// </summary>
        public async Task RelayToParentAsync(
            string childSessionId,
            string text,
            CancellationToken cancellationToken)
        {
            string parentId;
            lock (_gate)
            {
                _parentOf.TryGetValue(childSessionId, out parentId);
            }

            if (string.IsNullOrEmpty(parentId) || string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            var notice = new SubagentNotice
            {
                Text = text,
                SourceSummary = SubagentNotices.BuildSummary(text)
            };

            await DeliverNoticeAsync(parentId, childSessionId, notice, childSessionId)
                .ConfigureAwait(false);
        }

        // ---------------------------------------------------------------- 身份与树

        /// <summary>
        /// 给宿主用的身份解析入口：先看内存缓存，再看这个工作区的索引里它是不是子级；
        /// 不是子级就直接返回根身份（<c>lead</c>），不读全量 JSONL——每次新建会话都读一遍
        /// 会话文件代价太大，而绝大多数会话都是根。
        /// </summary>
        public SubagentIdentity ResolveIdentityForSession(string sessionId, Workspace workspace)
        {
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                return SubagentIdentity.CreateRoot(sessionId);
            }

            lock (_gate)
            {
                SubagentIdentity cached;
                if (_identities.TryGetValue(sessionId, out cached))
                {
                    return cached;
                }
            }

            bool isChild = false;
            if (workspace != null && _services.GetStore != null)
            {
                try
                {
                    IConversationStore store = _services.GetStore(workspace);
                    ConversationIndex index = store == null
                        ? null
                        : store.LoadIndexAsync(CancellationToken.None).GetAwaiter().GetResult();
                    if (index != null && index.Sessions != null)
                    {
                        foreach (ConversationIndexEntry entry in index.Sessions)
                        {
                            if (entry != null
                                && string.Equals(entry.SessionId, sessionId, StringComparison.Ordinal)
                                && entry.Kind == ConversationKind.Subagent)
                            {
                                isChild = true;
                                break;
                            }
                        }
                    }
                }
                catch (Exception exception)
                {
                    LogWarn("subagent.identity", "读取会话索引失败：" + exception.Message);
                }
            }

            SubagentIdentity identity = isChild
                ? LoadIdentity(sessionId, 0)
                : SubagentIdentity.CreateRoot(sessionId);
            lock (_gate)
            {
                _identities[sessionId] = identity;
            }

            return identity;
        }

        /// <summary>给宿主用的委派通道工厂：绑定身份、深度上限与任务正文上限。</summary>
        public ISubagentDelegation CreateDelegation(SubagentIdentity identity, int maxDepth)
        {
            if (identity == null)
            {
                return null;
            }

            return new Delegation(
                this,
                identity,
                SubagentDepth.Normalize(maxDepth),
                ReadSettings().MaxPromptChars);
        }

        /// <summary>会话在树里的身份（内存缓存 → descriptor → 根）。</summary>
        private SubagentSettings ReadSettings()
        {
            try
            {
                SubagentSettings settings = _services.Settings == null ? null : _services.Settings();
                return SubagentSettings.Normalize(settings);
            }
            catch (Exception)
            {
                return new SubagentSettings();
            }
        }

        private IConversationStore GetStore(Workspace workspace)
        {
            if (workspace == null || _services.GetStore == null)
            {
                throw new SubagentException(SubagentErrorCodes.StartFailed, "会话存储未配置。");
            }

            IConversationStore store = _services.GetStore(workspace);
            if (store == null)
            {
                throw new SubagentException(SubagentErrorCodes.StartFailed, "会话存储未配置。");
            }

            return store;
        }

        /// <summary>会话在树里的身份（内存缓存 → descriptor → 根）。</summary>
        private SubagentIdentity ResolveIdentity(string sessionId)
        {
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                return SubagentIdentity.CreateRoot(sessionId);
            }

            lock (_gate)
            {
                SubagentIdentity cached;
                if (_identities.TryGetValue(sessionId, out cached))
                {
                    return cached;
                }
            }

            SubagentIdentity identity = LoadIdentity(sessionId, 0);
            lock (_gate)
            {
                _identities[sessionId] = identity;
            }

            return identity;
        }

        private SubagentIdentity LoadIdentity(string sessionId, int depthGuard)
        {
            if (depthGuard > SubagentDepth.MaxSupportedDepth + 1)
            {
                return SubagentIdentity.CreateRoot(sessionId);
            }

            ConversationTranscript transcript = LoadTranscript(sessionId);
            SubagentDescriptor descriptor = transcript == null ? null : transcript.SubagentDescriptor;
            string parentId = descriptor != null
                ? descriptor.ParentSessionId
                : (transcript == null ? null : transcript.SubagentParentSessionId);
            if (string.IsNullOrEmpty(parentId))
            {
                string name = transcript != null && !string.IsNullOrWhiteSpace(transcript.SubagentName)
                    ? transcript.SubagentName
                    : SubagentNames.Root;
                return SubagentIdentity.CreateRoot(sessionId);
            }

            SubagentIdentity parent = LoadIdentity(parentId, depthGuard + 1);
            lock (_gate)
            {
                _identities[parentId] = parent;
                _parentOf[sessionId] = parentId;
            }

            string selfName = descriptor != null
                ? descriptor.Name
                : (transcript == null ? null : transcript.SubagentName);
            if (string.IsNullOrWhiteSpace(selfName))
            {
                selfName = "agent";
            }

            int depth = descriptor != null
                ? descriptor.Depth
                : (transcript != null && transcript.SubagentDepth > 0 ? transcript.SubagentDepth : parent.Depth + 1);
            return new SubagentIdentity
            {
                SessionId = sessionId,
                Name = selfName,
                FullPath = SubagentNames.FullPath(parent.FullPath, selfName),
                Depth = depth,
                ParentName = parent.Name,
                RootName = parent.Depth <= 0 ? parent.Name : parent.RootName,
                RootSessionId = parent.RootSessionId ?? ResolveRootId(parentId)
            };
        }

        private string ResolveRootId(string sessionId)
        {
            string current = sessionId;
            for (int guard = 0; guard < SubagentDepth.MaxSupportedDepth + 2; guard++)
            {
                string parent = null;
                lock (_gate)
                {
                    _identities.TryGetValue(current, out _);
                    _parentOf.TryGetValue(current, out parent);
                }

                if (string.IsNullOrEmpty(parent))
                {
                    ConversationTranscript transcript = LoadTranscript(current);
                    parent = transcript == null ? null : transcript.SubagentParentSessionId;
                    if (transcript != null && transcript.SubagentDescriptor != null)
                    {
                        parent = transcript.SubagentDescriptor.ParentSessionId;
                    }

                    if (string.IsNullOrEmpty(parent))
                    {
                        return current;
                    }

                    lock (_gate)
                    {
                        _parentOf[current] = parent;
                    }
                }

                current = parent;
            }

            return sessionId;
        }

        private ConversationTranscript LoadTranscript(string sessionId)
        {
            try
            {
                Workspace workspace = _services.FindWorkspaceBySession == null
                    ? null
                    : _services.FindWorkspaceBySession(sessionId);
                if (workspace == null || _services.GetStore == null)
                {
                    return null;
                }

                IConversationStore store = _services.GetStore(workspace);
                if (store == null)
                {
                    return null;
                }

                return store.LoadAsync(sessionId, CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (Exception exception)
            {
                LogWarn("subagent.load", "读取会话记录失败：" + exception.Message);
                return null;
            }
        }

        private SubagentResumeInfo LoadResumeInfo(string sessionId)
        {
            ConversationTranscript transcript = LoadTranscript(sessionId);
            if (transcript == null)
            {
                return new SubagentResumeInfo { Found = false, Diagnostic = "unavailable" };
            }

            if (transcript.SubagentDescriptor == null)
            {
                return new SubagentResumeInfo { Found = false, Diagnostic = "corrupt" };
            }

            return new SubagentResumeInfo
            {
                Found = true,
                Descriptor = transcript.SubagentDescriptor,
                Scope = transcript.DelegatedScope
            };
        }

        private async Task<IAgentSession> ResumeAsync(
            string sessionId,
            SubagentResumeInfo resume,
            CancellationToken cancellationToken)
        {
            SubagentDescriptor descriptor = resume.Descriptor;
            Workspace workspace = _services.FindWorkspaceBySession == null
                ? null
                : _services.FindWorkspaceBySession(sessionId);
            if (workspace == null)
            {
                throw new SubagentException(SubagentErrorCodes.NotResumable, "找不到子会话的工作区。");
            }

            AgentSessionOptions options = _services.CreateSessionOptions(
                workspace,
                sessionId,
                descriptor.AgentProvider,
                descriptor.AgentModel);
            options.ReasoningEffort = descriptor.AgentReasoningEffort;
            options.ReasoningEffortProvider = null;
            options.IsDelegatedChild = true;
            options.Self = ResolveIdentity(sessionId);
            options.SubagentParentSessionId = descriptor.ParentSessionId;
            options.SubagentMode = descriptor.Mode;
            options.SubagentLabel = descriptor.Label;
            options.IsSeeded = descriptor.Seeded;
            options.PinModelRoute = true;
            options.AutoTitle = false;
            options.TurnCheckpointProvider = null;
            options.TurnChangesRecorder = null;
            options.TurnChangeCapture = null;
            options.PermissionMode = resume.Scope == null
                ? PermissionMode.WorkspaceWrite
                : resume.Scope.PermissionMode;
            SubagentSettings settings = ReadSettings();
            options.SubagentMaxDepth = SubagentDepth.Normalize(settings.MaxDepth);
            options.Subagents = new Delegation(
                this,
                options.Self,
                options.SubagentMaxDepth,
                settings.MaxPromptChars);

            lock (_gate)
            {
                _parentOf[sessionId] = descriptor.ParentSessionId;
            }

            return await _services.Runtime
                .GetOrCreateAsync(options, cancellationToken)
                .ConfigureAwait(false);
        }

        private string ResolveTarget(string callerSessionId, string target)
        {
            if (string.IsNullOrWhiteSpace(target))
            {
                return null;
            }

            string value = target.Trim();

            // 单 token：先当名字找，找不到再当会话 id（可能是 id）。
            if (value.IndexOf('/') < 0)
            {
                if (string.Equals(value, SubagentNames.Root, StringComparison.Ordinal)
                    || string.Equals(value, ResolveIdentity(callerSessionId).Name, StringComparison.Ordinal))
                {
                    return string.Equals(value, ResolveIdentity(callerSessionId).Name, StringComparison.Ordinal)
                        ? callerSessionId
                        : ResolveRootId(callerSessionId);
                }

                string byName = FindSessionByName(callerSessionId, value);
                if (!string.IsNullOrEmpty(byName))
                {
                    return byName;
                }

                if (AgentWorkspaceLayout.IsValidSessionId(value))
                {
                    return value;
                }

                return null;
            }

            // 斜杠路径：按完整路径匹配树内成员。
            return FindSessionByPath(callerSessionId, value);
        }

        private string FindSessionByName(string callerSessionId, string name)
        {
            string rootId = ResolveRootId(callerSessionId);
            if (string.Equals(ResolveIdentity(rootId).Name, name, StringComparison.Ordinal))
            {
                return rootId;
            }

            List<string> members = CollectMemberIds(rootId);
            foreach (string member in members)
            {
                if (string.Equals(member, rootId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (string.Equals(ResolveIdentity(member).Name, name, StringComparison.Ordinal))
                {
                    return member;
                }
            }

            return null;
        }

        private string FindSessionByPath(string callerSessionId, string path)
        {
            string rootId = ResolveRootId(callerSessionId);
            List<string> members = CollectMemberIds(rootId);
            foreach (string member in members)
            {
                if (string.Equals(ResolveIdentity(member).FullPath, path, StringComparison.Ordinal))
                {
                    return member;
                }
            }

            return null;
        }

        /// <summary>整棵树（含根）的会话 id，先序稳定。</summary>
        private List<string> CollectMemberIds(string rootId)
        {
            var ordered = new List<string> { rootId };
            AppendChildIds(rootId, ordered, 1);
            return ordered;
        }

        private void AppendChildIds(string parentId, List<string> ordered, int depthGuard)
        {
            if (depthGuard > SubagentDepth.MaxSupportedDepth + 1)
            {
                return;
            }

            ConversationTranscript transcript = LoadTranscript(parentId);
            if (transcript == null || transcript.SubagentChildren == null)
            {
                return;
            }

            foreach (SubagentCatalogEntry child in transcript.SubagentChildren)
            {
                if (child == null || ordered.Contains(child.ChildSessionId))
                {
                    continue;
                }

                ordered.Add(child.ChildSessionId);
                AppendChildIds(child.ChildSessionId, ordered, depthGuard + 1);
            }
        }

        private void AppendChildren(string parentId, List<SubagentMember> members, int depthGuard)
        {
            if (depthGuard > SubagentDepth.MaxSupportedDepth + 1)
            {
                return;
            }

            ConversationTranscript transcript = LoadTranscript(parentId);
            if (transcript == null || transcript.SubagentChildren == null)
            {
                return;
            }

            foreach (SubagentCatalogEntry child in transcript.SubagentChildren)
            {
                if (child == null)
                {
                    continue;
                }

                SubagentIdentity identity = ResolveIdentity(child.ChildSessionId);
                members.Add(new SubagentMember
                {
                    SessionId = child.ChildSessionId,
                    Name = identity.FullPath,
                    ShortName = identity.Name,
                    Label = child.Label,
                    Status = RuntimeStatus(child.ChildSessionId),
                    Depth = child.Depth,
                    ParentSessionId = parentId,
                    IsRoot = false
                });

                AppendChildren(child.ChildSessionId, members, depthGuard + 1);
            }
        }

        private SubagentStatus RuntimeStatus(string sessionId)
        {
            if (_services.Runtime == null)
            {
                return SubagentStatus.Inactive;
            }

            IAgentSession session = _services.Runtime.Find(sessionId);
            if (session == null)
            {
                return SubagentStatus.Inactive;
            }

            switch (session.State)
            {
                case AgentSessionState.Running:
                    return SubagentStatus.Running;
                case AgentSessionState.Cancelling:
                    return SubagentStatus.Running;
                case AgentSessionState.Disposed:
                    return SubagentStatus.Unavailable;
                default:
                    return SubagentStatus.Inactive;
            }
        }

        private bool IsAncestor(string ancestorId, string descendantId)
        {
            string current = descendantId;
            for (int guard = 0; guard < SubagentDepth.MaxSupportedDepth + 2; guard++)
            {
                string parent = null;
                lock (_gate)
                {
                    _parentOf.TryGetValue(current, out parent);
                }

                if (string.IsNullOrEmpty(parent))
                {
                    ConversationTranscript transcript = LoadTranscript(current);
                    parent = transcript == null ? null : transcript.SubagentParentSessionId;
                }

                if (string.IsNullOrEmpty(parent))
                {
                    return false;
                }

                if (string.Equals(parent, ancestorId, StringComparison.Ordinal))
                {
                    return true;
                }

                current = parent;
            }

            return false;
        }

        private HashSet<string> GetNamesUnsafe(string rootId)
        {
            HashSet<string> taken;
            if (_namesByRoot.TryGetValue(rootId, out taken))
            {
                return taken;
            }

            taken = new HashSet<string>(StringComparer.Ordinal) { SubagentNames.Root };
            foreach (string member in CollectMemberIds(rootId))
            {
                if (string.Equals(member, rootId, StringComparison.Ordinal))
                {
                    continue;
                }

                SubagentIdentity identity = ResolveIdentity(member);
                if (!string.IsNullOrWhiteSpace(identity.Name))
                {
                    taken.Add(identity.Name);
                }
            }

            _namesByRoot[rootId] = taken;
            return taken;
        }

        private void ReleaseSlot(string rootId, string reservedName)
        {
            if (string.IsNullOrEmpty(rootId))
            {
                return;
            }

            lock (_gate)
            {
                int active;
                if (_activeByRoot.TryGetValue(rootId, out active))
                {
                    if (active <= 1)
                    {
                        _activeByRoot.Remove(rootId);
                    }
                    else
                    {
                        _activeByRoot[rootId] = active - 1;
                    }
                }

                if (reservedName != null)
                {
                    HashSet<string> names;
                    if (_namesByRoot.TryGetValue(rootId, out names))
                    {
                        // 名字失败后可以再被用：它没有落进 catalog，不算“占用”。
                        names.Remove(reservedName);
                    }
                }
            }
        }

        private static SubagentStopReason ClassifyStopReason(
            AgentSessionSnapshot snapshot,
            out string output)
        {
            output = string.Empty;
            if (snapshot == null)
            {
                return SubagentStopReason.Error;
            }

            List<AgentMessage> messages = snapshot.Messages;
            AgentMessage last = null;
            if (messages != null)
            {
                for (int i = messages.Count - 1; i >= 0; i--)
                {
                    AgentMessage message = messages[i];
                    if (message != null
                        && message.Role == AgentMessageRole.Assistant
                        && (message.Status == AgentMessageStatus.Completed
                            || message.Status == AgentMessageStatus.Interrupted
                            || message.Status == AgentMessageStatus.Failed)
                        && !string.IsNullOrWhiteSpace(message.GetText()))
                    {
                        last = message;
                        break;
                    }
                }
            }

            output = last != null ? last.GetText() : string.Empty;

            if (snapshot.LastError != null)
            {
                return SubagentStopReason.Error;
            }

            AgentMessage tail = null;
            if (messages != null)
            {
                for (int i = messages.Count - 1; i >= 0; i--)
                {
                    if (messages[i] != null && messages[i].Role == AgentMessageRole.Assistant)
                    {
                        tail = messages[i];
                        break;
                    }
                }
            }

            if (tail == null)
            {
                return SubagentStopReason.Error;
            }

            if (tail.Status == AgentMessageStatus.Failed)
            {
                return SubagentStopReason.Error;
            }

            if (tail.Status == AgentMessageStatus.Interrupted)
            {
                return SubagentStopReason.Aborted;
            }

            if (tail.StopReason == StopReason.Length)
            {
                return SubagentStopReason.MaxTokens;
            }

            return SubagentStopReason.Completed;
        }

        private static string BuildDiagnostic(AgentSessionSnapshot snapshot, SubagentStopReason reason)
        {
            if (snapshot == null)
            {
                return "子会话不可读。";
            }

            if (reason == SubagentStopReason.Completed || reason == SubagentStopReason.MaxTokens)
            {
                return null;
            }

            if (snapshot.LastError != null && !string.IsNullOrWhiteSpace(snapshot.LastError.Message))
            {
                return snapshot.LastError.Message;
            }

            if (reason == SubagentStopReason.Aborted)
            {
                return "这一轮被停止（用户中断或会话关闭）。";
            }

            return null;
        }

        // ---------------------------------------------------------------- 事件与清理

        private void Publish(string parentSessionId, AgentEvent evt)
        {
            if (evt == null || string.IsNullOrEmpty(parentSessionId))
            {
                return;
            }

            evt.SessionId = parentSessionId;
            evt.Timestamp = _services.Clock.UtcNow;
            ISubagentObserver observer = _services.Observer;
            if (observer == null)
            {
                return;
            }

            try
            {
                observer.OnSubagentEvent(parentSessionId, evt);
            }
            catch (Exception exception)
            {
                LogWarn("subagent.event", "转发子智能体事件失败：" + exception.Message);
            }
        }

        private void RaiseTreeChanged(string rootId)
        {
            EventHandler<SubagentTreeChangedEventArgs> handler = TreeChanged;
            if (handler == null || string.IsNullOrEmpty(rootId))
            {
                return;
            }

            int running = 0;
            int total = 0;
            try
            {
                List<string> members = CollectMemberIds(rootId);
                total = Math.Max(0, members.Count - 1);
                foreach (string member in members)
                {
                    if (RuntimeStatus(member) == SubagentStatus.Running)
                    {
                        running++;
                    }
                }
            }
            catch (Exception)
            {
            }

            try
            {
                handler(this, new SubagentTreeChangedEventArgs
                {
                    RootSessionId = rootId,
                    Running = running,
                    Total = total
                });
            }
            catch (Exception)
            {
            }
        }

        private void LogWarn(string category, string message)
        {
            if (_services.Logger != null)
            {
                _services.Logger.Warn(category, message);
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_services.Runtime != null)
            {
                _services.Runtime.SessionChanged -= OnSessionChanged;
            }
        }

        private sealed class ActivationState
        {
            public string ChildSessionId;
            public string ParentSessionId;
            public string RootSessionId;
            public string Name;
            public string FullPath;
            public string Label;
            public int Depth;
            public SubagentMode Mode;
            public string RunId;
            public Workspace Workspace;
            public TaskCompletionSource<SubagentResult> Result;
            public DateTimeOffset StartedAt;
        }

        private sealed class PendingNotice
        {
            public string ChildSessionId;
            public string SenderSessionId;
            public SubagentNotice Notice;
            public string Text;
        }

        /// <summary>绑定调用者的窄接口实现：工具只看到自己的身份与限额。</summary>
        internal sealed class Delegation : ISubagentDelegation
        {
            private readonly SubagentCoordinator _coordinator;
            private readonly SubagentIdentity _self;
            private readonly int _maxDepth;
            private readonly int _maxPromptChars;

            public Delegation(
                SubagentCoordinator coordinator,
                SubagentIdentity self,
                int maxDepth,
                int maxPromptChars)
            {
                _coordinator = coordinator;
                _self = self;
                _maxDepth = maxDepth;
                _maxPromptChars = maxPromptChars;
            }

            public bool Enabled
            {
                get { return _coordinator.Enabled; }
            }

            public string CallerSessionId
            {
                // 调用者自己的会话 id（不是树根）：深度 2 的委派要挂在自己的父级下面，
                // send_message / interrupt / list 也只能以这个身份操作。
                get { return _self == null ? null : _self.SessionId; }
            }

            public string CallerName
            {
                get { return _self == null ? SubagentNames.Root : _self.Name; }
            }

            public string CallerFullPath
            {
                get { return _self == null ? SubagentNames.Root : _self.FullPath; }
            }

            public int Depth
            {
                get { return _self == null ? 0 : _self.Depth; }
            }

            public int MaxDepth
            {
                get { return _maxDepth; }
            }

            public int MaxPromptChars
            {
                get { return _maxPromptChars <= 0 ? 20000 : _maxPromptChars; }
            }

            public Task<SubagentActivation> StartAsync(
                SubagentStartRequest request,
                CancellationToken cancellationToken)
            {
                if (request != null)
                {
                    if (request.Options == null)
                    {
                        request.Options = new SubagentStartOptions();
                    }

                    // 深度上限由协调器按设置裁决；工具只是把调用者的身份带进来。
                    request.Options.MaxDepth = _maxDepth;
                }

                return _coordinator.StartAsync(request, cancellationToken);
            }

            public Task<string> SendMessageAsync(
                string target,
                string text,
                CancellationToken cancellationToken)
            {
                return _coordinator.SendMessageAsync(
                    _self == null ? null : _self.SessionId,
                    target,
                    text,
                    cancellationToken);
            }

            public void Interrupt(string target)
            {
                _coordinator.Interrupt(_self == null ? null : _self.SessionId, target);
            }

            public Task<IReadOnlyList<SubagentMember>> ListAsync(CancellationToken cancellationToken)
            {
                return _coordinator.ListAsync(
                    _self == null ? null : _self.SessionId,
                    cancellationToken);
            }
        }
    }
}
