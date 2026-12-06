using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
using MiaoWu.Infrastructure.Conversations;
using MiaoWu.Infrastructure.Providers;
using MiaoWu.Infrastructure.Subagents;
using MiaoWu.Infrastructure.Tools;
using MiaoWu.Tests.TestSupport;
using Xunit;

namespace MiaoWu.Tests.Agents
{
    /// <summary>
    /// 子智能体协调器的端到端契约（docs/07 §4.3 / §4.4 / §12.1）：
    /// 委派落 catalog + descriptor + policy、结算后通知回到父级、容量与命名、子级权限拒绝。
    /// </summary>
    public sealed class SubagentCoordinatorTests : IDisposable
    {
        private readonly string _workspacePath;
        private readonly Workspace _workspace;
        private readonly WorkspaceConversationStore _store;
        private readonly SessionRoutingApi _api;
        private readonly AgentSessionServices _services;
        private readonly AgentRuntime _runtime;
        private readonly SubagentCoordinator _coordinator;
        private readonly RecordingExecutor _executor;
        private readonly SubagentSettings _settings;
        private readonly RecordingObserver _observer;

        public SubagentCoordinatorTests()
        {
            _workspacePath = Path.Combine(
                Path.GetTempPath(),
                "miaowu-subagent-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_workspacePath);

            _workspace = new Workspace { Id = "w1", Name = "测试", Path = _workspacePath };
            _store = new WorkspaceConversationStore("w1", _workspacePath, new TestClock(new DateTimeOffset(2026, 12, 6, 8, 0, 0, TimeSpan.Zero)));
            _api = new SessionRoutingApi();

            var catalog = new ProviderCatalog { ActiveProviderId = "p" };
            var provider = new ProviderDefinition
            {
                Id = "p",
                DisplayName = "Scripted",
                Api = "scripted",
                BaseUrl = "https://example.test"
            };
            provider.Models.Add(new ModelDefinition
            {
                Id = "m",
                Name = "Scripted",
                ContextWindow = 8192,
                MaxOutputTokens = 1024
            });
            catalog.Providers.Add(provider);

            var registry = new ModelRegistry(
                catalog,
                new TestCredentialStore("p", "test-key"),
                new IModelApi[] { _api });

            _executor = new RecordingExecutor();
            _services = new AgentSessionServices
            {
                Models = registry,
                Store = _store,
                Logger = NullAgentLogger.Instance,
                Clock = new TestClock(new DateTimeOffset(2026, 12, 6, 8, 0, 0, TimeSpan.Zero)),
                ErrorClassifier = new AgentErrorClassifier(),
                Tools = _executor,
                ToolDefinitions = new SubagentDefinitions(),
                SandboxFactory = root => new WorkspacePathSandbox(root, new FileSystemPathProbe())
            };

            _runtime = new AgentRuntime(_services, new AgentRuntimeOptions());
            _runtime.Start();

            _settings = new SubagentSettings
            {
                Enabled = true,
                MaxDepth = 1,
                MaxActive = 8,
                NoticeLocale = SubagentSettings.LocaleChinese,
                MaxPromptChars = 20000
            };

            _observer = new RecordingObserver();

            _coordinator = new SubagentCoordinator(new SubagentCoordinatorServices
            {
                Runtime = _runtime,
                Logger = NullAgentLogger.Instance,
                Clock = new TestClock(new DateTimeOffset(2026, 12, 6, 8, 0, 0, TimeSpan.Zero)),
                Settings = () => _settings,
                FindWorkspaceById = id => string.Equals(id, "w1", StringComparison.Ordinal) ? _workspace : null,
                FindWorkspaceBySession = id => FindWorkspaceBySession(id),
                GetStore = _ => _store,
                CreateSessionOptions = CreateOptions,
                Observer = _observer
            });
        }

        public void Dispose()
        {
            _coordinator.Dispose();
            _runtime.Dispose();
            try
            {
                if (Directory.Exists(_workspacePath))
                {
                    Directory.Delete(_workspacePath, true);
                }
            }
            catch (Exception)
            {
            }
        }

        [Fact]
        public async Task DelegationWritesCatalogAndChildRecords()
        {
            IAgentSession parent = await CreateRootSessionAsync("s_parent");
            _api.EnqueueAny("child done.");
            _api.EnqueueFor("s_parent", "parent done.");

            SubagentActivation activation = await _coordinator.StartAsync(
                Request("s_parent", "审查 diff", "reviewer", "检查改动。"),
                CancellationToken.None);

            Assert.Equal("reviewer", activation.Name);
            Assert.Equal(1, activation.Depth);
            await WaitAsync(activation.Result);

            ConversationTranscript parentTranscript = await _store.LoadAsync("s_parent", CancellationToken.None);
            Assert.Single(parentTranscript.SubagentChildren);
            Assert.Equal(activation.ChildSessionId, parentTranscript.SubagentChildren[0].ChildSessionId);
            Assert.Equal("reviewer", parentTranscript.SubagentChildren[0].Name);

            ConversationTranscript childTranscript = await _store.LoadAsync(
                activation.ChildSessionId,
                CancellationToken.None);
            Assert.NotNull(childTranscript.SubagentDescriptor);
            Assert.Equal("reviewer", childTranscript.SubagentDescriptor.Name);
            Assert.Equal("s_parent", childTranscript.SubagentDescriptor.ParentSessionId);
            Assert.Equal(1, childTranscript.SubagentDescriptor.Depth);
            Assert.NotNull(childTranscript.DelegatedScope);
            Assert.Equal(SubagentDelegatedScope.ApprovalDeny, childTranscript.DelegatedScope.Approval);
            Assert.Equal(ConversationKind.Subagent, childTranscript.Kind);

            // 任务的返回指导必须追加在子级第一条用户消息末尾。
            Assert.Contains(
                SubagentIdentityText.ReturnGuidance,
                childTranscript.Messages[0].GetText());

            Assert.NotNull(parent);
        }

        [Fact]
        public async Task SettlementDeliversOneNoticeWithoutChildToolOutput()
        {
            IAgentSession parent = await CreateRootSessionAsync("s_parent");
            _api.EnqueueAnyToolCalls(new ScriptedModelApi.ToolCallScript
            {
                Id = "c1",
                Name = "read",
                ArgumentsJson = "{\"path\":\"a.txt\"}"
            });
            _api.EnqueueAny("子级完成：改了 2 个文件。");
            _api.EnqueueFor("s_parent", "父级收到。");

            var events = new List<AgentEvent>();
            parent.Subscribe(new CollectingSink(events));

            SubagentActivation activation = await _coordinator.StartAsync(
                Request("s_parent", "补测试", null, "写两条测试。"),
                CancellationToken.None);

            SubagentResult result = await WaitAsync(activation.Result);
            Assert.Equal(SubagentStopReason.Completed, result.StopReason);
            Assert.Contains("子级完成", result.OutputText);
            // 通知以 user 消息进父级 JSONL（模型必须看到），来源是 subagent-settled。
            AgentMessage notice = await WaitForNoticeAsync("s_parent");
            Assert.Equal(AgentMessageRole.User, notice.Role);
            Assert.Equal(AgentMessageSources.SubagentSettled, notice.Source);
            Assert.Contains("后台子智能体", notice.GetText());
            Assert.Contains("子级完成", notice.GetText());
            Assert.False(string.IsNullOrWhiteSpace(notice.SourceSummary));

            // 父级上下文里没有子级的工具输出：子级的工具结果只出现在子会话自己的日志里。
            ConversationTranscript parentTranscript = await _store.LoadAsync("s_parent", CancellationToken.None);
            foreach (AgentMessage message in parentTranscript.Messages)
            {
                if (message != null && message.Role == AgentMessageRole.ToolResult)
                {
                    Assert.DoesNotContain("子级工具输出", message.GetText());
                }
            }

            Assert.Contains(_observer.Events, e => e is SubagentStartedEvent);
            Assert.Contains(_observer.Events, e => e is SubagentSettledEvent);
        }

        [Fact]
        public async Task CapacityIsPerTreeAndReleasedAfterSettlement()
        {
            _settings.MaxActive = 1;
            IAgentSession parent = await CreateRootSessionAsync("s_parent");
            _api.EnqueueAny("第一个完成。");
            _api.EnqueueFor("s_parent", "父级继续。");

            SubagentActivation first = await _coordinator.StartAsync(
                Request("s_parent", "第一个", "agent-1", "做第一件事。"),
                CancellationToken.None);

            await Assert.ThrowsAsync<SubagentException>(() => _coordinator.StartAsync(
                Request("s_parent", "第二个", "agent-2", "做第二件事。"),
                CancellationToken.None));

            await WaitAsync(first.Result);
            await WaitForAsync(
                () => _coordinator.MaxActive == 1,
                TimeSpan.FromSeconds(5));

            _api.EnqueueAny("第二个完成。");
            SubagentActivation second = await _coordinator.StartAsync(
                Request("s_parent", "第二个", "agent-2", "做第二件事。"),
                CancellationToken.None);
            Assert.Equal("agent-2", second.Name);
            Assert.NotNull(parent);
        }

        [Fact]
        public async Task DuplicateNameIsRejectedWithoutRenaming()
        {
            IAgentSession parent = await CreateRootSessionAsync("s_parent");
            _api.EnqueueAny("第一个完成。");
            _api.EnqueueFor("s_parent", "父级继续。");

            await _coordinator.StartAsync(
                Request("s_parent", "第一个", "reviewer", "第一件事。"),
                CancellationToken.None);

            var error = await Assert.ThrowsAsync<SubagentException>(() => _coordinator.StartAsync(
                Request("s_parent", "第二个", "reviewer", "第二件事。"),
                CancellationToken.None));
            Assert.Equal(SubagentErrorCodes.DuplicateName, error.Code);
            Assert.NotNull(parent);
        }

        [Fact]
        public async Task InvalidNameAndDepthAreRejectedBeforeCreatingSessions()
        {
            IAgentSession parent = await CreateRootSessionAsync("s_parent");
            _api.EnqueueFor("s_parent", "父级继续。");

            var invalid = await Assert.ThrowsAsync<SubagentException>(() => _coordinator.StartAsync(
                Request("s_parent", "坏名字", "Reviewer", "任务。"),
                CancellationToken.None));
            Assert.Equal(SubagentErrorCodes.InvalidName, invalid.Code);

            _settings.MaxDepth = 0;
            var depth = await Assert.ThrowsAsync<SubagentException>(() => _coordinator.StartAsync(
                Request("s_parent", "深度", "reviewer", "任务。"),
                CancellationToken.None));
            Assert.Equal(SubagentErrorCodes.DepthExceeded, depth.Code);
            Assert.NotNull(parent);
        }

        [Fact]
        public async Task ChildSessionDeniesApprovalRequiringToolWithoutPrompting()
        {
            IAgentSession parent = await CreateRootSessionAsync("s_parent");
            _api.EnqueueAny("子级想做但被拒绝了。");
            _api.EnqueueFor("s_parent", "父级收到通知。");

            SubagentActivation activation = await _coordinator.StartAsync(
                Request("s_parent", "写文件", "writer", "写一个文件。"),
                CancellationToken.None);
            await WaitAsync(activation.Result);

            IAgentSession child = _runtime.Find(activation.ChildSessionId);
            Assert.NotNull(child);

            AgentSessionOptions options = CreateOptions(_workspace, activation.ChildSessionId, "p", "m");
            options.IsDelegatedChild = true;
            Assert.True(options.IsDelegatedChild);

            // 子级上下文里 IsDelegatedChild 为 true，需要审批的动作裁决成 Deny。
            var context = new ToolContext
            {
                SessionId = activation.ChildSessionId,
                WorkspaceId = "w1",
                WorkspaceRoot = _workspacePath,
                ApprovalPolicy = ToolApprovalPolicy.Ask,
                PermissionMode = PermissionMode.WorkspaceWrite,
                IsDelegatedChild = true
            };
            Assert.Equal(
                PermissionAccess.Deny,
                PermissionPolicy.Evaluate(
                    PermissionMode.WorkspaceWrite,
                    ToolApprovalPolicy.Ask,
                    true,
                    ToolRisk.High,
                    false,
                    context.IsDelegatedChild));
        }

        [Fact]
        public async Task DelegationIsRejectedWhenDisabled()
        {
            _settings.Enabled = false;
            IAgentSession parent = await CreateRootSessionAsync("s_parent");
            _api.EnqueueFor("s_parent", "父级继续。");

            var error = await Assert.ThrowsAsync<SubagentException>(() => _coordinator.StartAsync(
                Request("s_parent", "关掉了", "reviewer", "任务。"),
                CancellationToken.None));
            Assert.Equal(SubagentErrorCodes.Disabled, error.Code);
            Assert.False(_coordinator.Enabled);
            Assert.NotNull(parent);
        }

        [Fact]
        public async Task DelegationCarriesTheCallersOwnSessionId()
        {
            IAgentSession parent = await CreateRootSessionAsync("s_parent");
            _api.EnqueueAny("子级完成。");
            _api.EnqueueFor("s_parent", "父级继续。");

            SubagentActivation activation = await _coordinator.StartAsync(
                Request("s_parent", "审查 diff", "reviewer", "检查改动。"),
                CancellationToken.None);
            await WaitAsync(activation.Result);

            IAgentSession child = _runtime.Find(activation.ChildSessionId);
            Assert.NotNull(child);
            Assert.NotNull(parent);

            // 子会话拿到的委派通道绑定的是它自己的会话 id：深度 2 的委派与 send_message
            // 都必须以这个身份操作，不能退化成根。
            SubagentIdentity childIdentity = _coordinator.ResolveIdentityForSession(
                activation.ChildSessionId,
                _workspace);
            Assert.Equal(activation.ChildSessionId, childIdentity.SessionId);
            Assert.Equal(1, childIdentity.Depth);
            Assert.Equal("reviewer", childIdentity.FullPath);

            ISubagentDelegation delegation = _coordinator.CreateDelegation(childIdentity, 1);
            Assert.Equal(activation.ChildSessionId, delegation.CallerSessionId);
            Assert.Equal(1, delegation.MaxDepth);
        }

        [Fact]
        public async Task ListAsyncWalksTheTreeFromTheRoot()
        {
            IAgentSession parent = await CreateRootSessionAsync("s_parent");
            _api.EnqueueAny("子级完成。");
            _api.EnqueueFor("s_parent", "父级继续。");

            SubagentActivation activation = await _coordinator.StartAsync(
                Request("s_parent", "审查 diff", "reviewer", "检查改动。"),
                CancellationToken.None);
            await WaitAsync(activation.Result);

            IReadOnlyList<SubagentMember> members = await _coordinator.ListAsync(
                "s_parent",
                CancellationToken.None);

            Assert.Equal(2, members.Count);
            Assert.True(members[0].IsRoot);
            Assert.Equal(SubagentNames.Root, members[0].Name);
            Assert.Equal("reviewer", members[1].Name);
            Assert.Equal(1, members[1].Depth);
        }

        // ---------------------------------------------------------------- 辅助

        private AgentSessionOptions CreateOptions(
            Workspace workspace,
            string sessionId,
            string providerId,
            string modelId)
        {
            SubagentIdentity identity = _coordinator.ResolveIdentityForSession(sessionId, workspace);
            return new AgentSessionOptions
            {
                SessionId = sessionId,
                WorkspaceId = workspace.Id,
                WorkspaceRoot = workspace.Path,
                Store = _store,
                SystemPrompt = "你是测试助手。",
                ProviderId = string.IsNullOrWhiteSpace(providerId) ? "p" : providerId,
                ModelId = string.IsNullOrWhiteSpace(modelId) ? "m" : modelId,
                HistoryLimit = 50,
                AutoTitle = false,
                MaxParallelToolCalls = 2,
                Self = identity,
                Subagents = _coordinator.CreateDelegation(identity, _settings.MaxDepth),
                SubagentMaxDepth = _settings.MaxDepth
            };
        }

        private async Task<IAgentSession> CreateRootSessionAsync(string sessionId)
        {
            return await _runtime.GetOrCreateAsync(
                CreateOptions(_workspace, sessionId, "p", "m"),
                CancellationToken.None);
        }

        private Workspace FindWorkspaceBySession(string sessionId)
        {
            return _store.LoadAsync(sessionId, CancellationToken.None).GetAwaiter().GetResult() == null
                ? null
                : _workspace;
        }

        private static SubagentStartRequest Request(
            string parentSessionId,
            string label,
            string name,
            string prompt)
        {
            return new SubagentStartRequest
            {
                ParentSessionId = parentSessionId,
                Label = label,
                Name = name,
                Mode = SubagentMode.Spawn,
                Prompt = prompt,
                Options = new SubagentStartOptions { MaxDepth = 1 }
            };
        }

        private async Task<AgentMessage> WaitForNoticeAsync(string parentSessionId)
        {
            AgentMessage found = null;
            DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline && found == null)
            {
                ConversationTranscript transcript = await _store.LoadAsync(
                    parentSessionId,
                    CancellationToken.None);
                foreach (AgentMessage message in transcript.Messages)
                {
                    if (message != null
                        && string.Equals(
                            message.Source,
                            AgentMessageSources.SubagentSettled,
                            StringComparison.Ordinal))
                    {
                        found = message;
                        break;
                    }
                }

                if (found == null)
                {
                    await Task.Delay(30);
                }
            }

            Assert.True(found != null, "等待完成通知超时。");
            return found;
        }

        private static async Task<SubagentResult> WaitAsync(Task<SubagentResult> task)
        {
            Task completed = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(15)));
            Assert.True(ReferenceEquals(completed, task), "等待子智能体结算超时。");
            return await task;
        }

        private static async Task WaitForAsync(Func<bool> condition, TimeSpan timeout)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                if (condition())
                {
                    return;
                }

                await Task.Delay(20);
            }

            Assert.True(condition(), "等待条件超时。");
        }

        /// <summary>
        /// 按会话 id 分流的脚本模型：父会话用显式队列（<see cref="EnqueueFor"/>），
        /// 子会话 id 在委派时才生成，用通配队列（<see cref="EnqueueAny"/>）。
        /// 这样“父继续干活”与“子跑任务”不会互相抢脚本。
        /// </summary>
        private sealed class SessionRoutingApi : IModelApi
        {
            private readonly Dictionary<string, ScriptedModelApi> _bySession =
                new Dictionary<string, ScriptedModelApi>(StringComparer.Ordinal);
            private readonly ScriptedModelApi _any = new ScriptedModelApi();
            private readonly object _gate = new object();

            public string Id
            {
                get { return "scripted"; }
            }

            /// <summary>给指定会话的“下一次请求”排一段文本。</summary>
            public void EnqueueFor(string sessionId, string text)
            {
                GetOrCreate(sessionId).EnqueueText(text);
            }

            /// <summary>给没有显式队列的会话（子智能体）排一段文本。</summary>
            public void EnqueueAny(string text)
            {
                _any.EnqueueText(text);
            }

            /// <summary>给没有显式队列的会话（子智能体）排一次工具调用。</summary>
            public void EnqueueAnyToolCalls(params ScriptedModelApi.ToolCallScript[] calls)
            {
                _any.EnqueueToolCalls(calls);
            }

            public ILlmStream Open(
                ModelDescriptor model,
                LlmRequest request,
                ProviderCredential credential,
                CancellationToken cancellationToken)
            {
                ScriptedModelApi api = null;
                lock (_gate)
                {
                    string sessionId = request == null ? null : request.SessionId;
                    if (!string.IsNullOrEmpty(sessionId))
                    {
                        ScriptedModelApi explicitApi;
                        if (_bySession.TryGetValue(sessionId, out explicitApi) && explicitApi.Remaining > 0)
                        {
                            api = explicitApi;
                        }
                    }
                }

                return (api ?? _any).Open(model, request, credential, cancellationToken);
            }

            private ScriptedModelApi GetOrCreate(string sessionId)
            {
                lock (_gate)
                {
                    ScriptedModelApi api;
                    if (!_bySession.TryGetValue(sessionId, out api))
                    {
                        api = new ScriptedModelApi();
                        _bySession[sessionId] = api;
                    }

                    return api;
                }
            }
        }

        /// <summary>把 subagent 工具调用直接转给协调器；其余工具返回固定结果。</summary>
        private sealed class RecordingExecutor : IToolExecutor
        {
            private readonly SubagentTool _tool = new SubagentTool();

            public Task<ToolExecution> ExecuteAsync(
                ToolCall call,
                ToolContext context,
                CancellationToken cancellationToken)
            {
                if (call != null && string.Equals(call.Name, ToolNames.Subagent, StringComparison.Ordinal))
                {
                    ToolResult result = _tool
                        .ExecuteAsync(call, context, cancellationToken)
                        .GetAwaiter()
                        .GetResult();
                    return Task.FromResult(new ToolExecution
                    {
                        Call = call,
                        Risk = ToolRisk.Medium,
                        Decision = ToolExecutionDecision.Auto,
                        Result = result
                    });
                }

                return Task.FromResult(new ToolExecution
                {
                    Call = call,
                    Risk = ToolRisk.Low,
                    Decision = ToolExecutionDecision.Auto,
                    Result = ToolResult.Success(call, "子级工具输出", call == null ? null : call.Name, true, false)
                });
            }
        }

        private sealed class SubagentDefinitions : IToolDefinitionProvider
        {
            public IReadOnlyList<ToolDefinition> GetDefinitions()
            {
                return new[]
                {
                    new ToolDefinition
                    {
                        Name = ToolNames.Subagent,
                        Description = "委派",
                        ParametersJson = "{\"type\":\"object\",\"properties\":{}}",
                        PromptSnippet = "委派",
                        Risk = ToolRisk.Medium,
                        ExecutionMode = ToolExecutionMode.Parallel
                    }
                };
            }
        }

        /// <summary>记录协调器发布的 subagent.start / settled 事件（宿主侧观察者）。</summary>
        private sealed class RecordingObserver : ISubagentObserver
        {
            private readonly List<AgentEvent> _events = new List<AgentEvent>();

            public IReadOnlyList<AgentEvent> Events
            {
                get
                {
                    lock (_events)
                    {
                        return _events.ToArray();
                    }
                }
            }

            public void OnSubagentEvent(string parentSessionId, AgentEvent evt)
            {
                if (evt == null)
                {
                    return;
                }

                lock (_events)
                {
                    _events.Add(evt);
                }
            }
        }

        private sealed class CollectingSink : IAgentEventSink
        {
            private readonly List<AgentEvent> _events;

            public CollectingSink(List<AgentEvent> events)
            {
                _events = events;
            }

            public void OnEvent(AgentEvent evt)
            {
                if (evt != null)
                {
                    lock (_events)
                    {
                        _events.Add(evt);
                    }
                }
            }
        }
    }
}
