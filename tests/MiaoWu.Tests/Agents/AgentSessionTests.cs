using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Abstractions;
using MiaoWu.Core.Agents;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.Conversations;
using MiaoWu.Core.Errors;
using MiaoWu.Core.Models;
using MiaoWu.Infrastructure;
using MiaoWu.Infrastructure.Conversations;
using MiaoWu.Infrastructure.Providers;
using MiaoWu.Infrastructure.Tools;
using Xunit;

namespace MiaoWu.Tests.Agents
{
    public sealed class AgentSessionTests : IDisposable
    {
        private readonly string _workspace;
        private readonly WorkspaceConversationStore _store;
        private readonly ScriptedModelApi _api;
        private readonly ModelRegistry _registry;
        private readonly AgentSessionServices _services;
        private readonly AgentRuntime _runtime;

        public AgentSessionTests()
        {
            _workspace = Path.Combine(Path.GetTempPath(), "miaowu-agent-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_workspace);

            _store = new WorkspaceConversationStore("w1", _workspace, SystemClock.Instance);
            _api = new ScriptedModelApi();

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

            _registry = new ModelRegistry(
                catalog,
                new MemoryCredentialStore("p", "test-key"),
                new IModelApi[] { _api });

            _services = new AgentSessionServices
            {
                Models = _registry,
                Store = _store,
                Logger = NullAgentLogger.Instance,
                Clock = SystemClock.Instance,
                ErrorClassifier = new AgentErrorClassifier()
            };

            _runtime = new AgentRuntime(_services, new AgentRuntimeOptions());
            _runtime.Start();
        }

        public void Dispose()
        {
            _runtime.Dispose();
            try
            {
                if (Directory.Exists(_workspace))
                {
                    Directory.Delete(_workspace, true);
                }
            }
            catch (Exception)
            {
            }
        }

        [Fact]
        public async Task SendProducesCompletedAssistantAndPersists()
        {
            _api.EnqueueText("你好，我是脚本模型。");

            IAgentSession session = await CreateSessionAsync("s1");
            var sink = new CollectingSink();
            session.Subscribe(sink);

            AgentRun run = await session.SendAsync(TextInput("你好"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            AgentSessionSnapshot snapshot = session.Snapshot();
            Assert.Equal(2, snapshot.Messages.Count);
            Assert.Equal(AgentMessageRole.User, snapshot.Messages[0].Role);
            Assert.Equal(AgentMessageRole.Assistant, snapshot.Messages[1].Role);
            Assert.Equal(AgentMessageStatus.Completed, snapshot.Messages[1].Status);
            Assert.Equal("你好，我是脚本模型。", snapshot.Messages[1].GetText());
            Assert.Equal("你好", snapshot.Title);
            Assert.Equal(AgentSessionState.Idle, snapshot.State);

            AgentEvent[] events = sink.Events.ToArray();
            Assert.Contains(events, e => e is RunStartedEvent);
            Assert.Contains(events, e => e is MessageStartedEvent);
            Assert.Contains(events, e => e is MessageDeltaEvent);
            Assert.Contains(events, e => e is MessageCompletedEvent);
            Assert.Contains(events, e => e is RunCompletedEvent);

            long[] sequences = events.Select(e => e.Sequence).ToArray();
            for (int i = 1; i < sequences.Length; i++)
            {
                Assert.True(sequences[i] > sequences[i - 1], "事件序号必须单调递增。");
            }

            MiaoWu.Core.Conversations.ConversationTranscript transcript =
                await _store.LoadAsync("s1", CancellationToken.None);
            Assert.Equal(2, transcript.Messages.Count);
            Assert.Equal("你好，我是脚本模型。", transcript.Messages[1].GetText());
        }

        [Fact]
        public async Task UserRenameIsNotOverwrittenByFirstMessageAutoTitle()
        {
            _api.EnqueueText("收到。");

            IAgentSession session = await CreateSessionAsync("s_rename");
            await session.RenameAsync("我的标题", CancellationToken.None);

            AgentRun run = await session.SendAsync(
                TextInput("这是一条很长的用户消息，不应该覆盖标题"),
                AgentSendMode.Queue,
                CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            Assert.Equal("我的标题", session.Snapshot().Title);
            MiaoWu.Core.Conversations.ConversationTranscript transcript =
                await _store.LoadAsync("s_rename", CancellationToken.None);
            Assert.Equal("我的标题", transcript.Title);
        }

        [Fact]
        public async Task ModelTitleReplacesFallbackUsingRecordedRoute()
        {
            // 标题请求在首轮执行中先于主回答发出，脚本按 先标题 / 后主回答 排队。
            _api.EnqueueText("**修复构建失败**");
            _api.EnqueueText("收到。");

            IAgentSession session = await CreateSessionAsync("s_title", autoTitle: true);
            AgentRun run = await session.SendAsync(
                TextInput("帮我修复构建失败的问题"),
                AgentSendMode.Queue,
                CancellationToken.None);
            await WaitAsync(run.Completion);

            await WaitForAsync(
                () => string.Equals(session.Snapshot().Title, "修复构建失败", StringComparison.Ordinal),
                TimeSpan.FromSeconds(5));

            MiaoWu.Core.Conversations.ConversationTranscript transcript =
                await _store.LoadAsync("s_title", CancellationToken.None);
            Assert.Equal("修复构建失败", transcript.Title);
        }

        [Fact]
        public async Task ModelTitleIsAppliedBeforeRunCompletes()
        {
            _api.EnqueueText("**修复构建失败**");
            _api.EnqueueText("收到。");

            IAgentSession session = await CreateSessionAsync("s_title_sync", autoTitle: true);
            string titleAtRunCompleted = null;
            session.Subscribe(new RunCompletedProbe(
                session,
                title => titleAtRunCompleted = title));

            AgentRun run = await session.SendAsync(
                TextInput("帮我修复构建失败的问题"),
                AgentSendMode.Queue,
                CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            // 同步语义：本轮结束（RunCompleted）时模型标题已经落定，不再是跑完之后的后台任务。
            Assert.Equal("修复构建失败", titleAtRunCompleted);
        }

        [Fact]
        public async Task ModelTitleFailureKeepsFallback()
        {
            _api.EnqueueFailure(new AgentError
            {
                Kind = AgentErrorKind.Server,
                Message = "标题服务暂不可用。",
                Retryable = false
            });
            _api.EnqueueText("收到。");

            IAgentSession session = await CreateSessionAsync("s_title_fail", autoTitle: true);
            AgentRun run = await session.SendAsync(
                TextInput("帮我检查一下发布脚本"),
                AgentSendMode.Queue,
                CancellationToken.None);
            await WaitAsync(run.Completion);

            await WaitForAsync(() => _api.Remaining == 0, TimeSpan.FromSeconds(5));
            await Task.Delay(100);

            Assert.Equal("帮我检查一下发布脚本", session.Snapshot().Title);
        }

        [Fact]
        public async Task ModelTitleIsSkippedWhenAutoTitleDisabled()
        {
            _api.EnqueueText("收到。");

            IAgentSession session = await CreateSessionAsync("s_title_off");
            AgentRun run = await session.SendAsync(
                TextInput("只保留回退标题"),
                AgentSendMode.Queue,
                CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            Assert.Equal("只保留回退标题", session.Snapshot().Title);
            // 关闭后不会再发标题请求，队列里没有第二个脚本回合。
            Assert.Equal(0, _api.Remaining);
        }

        [Fact]
        public async Task ModelTitleDoesNotOverrideUserRename()
        {
            _api.EnqueueText("收到。");

            IAgentSession session = await CreateSessionAsync("s_title_pinned", autoTitle: true);
            await session.RenameAsync("我的标题", CancellationToken.None);

            AgentRun run = await session.SendAsync(
                TextInput("这是一条会被标题化但已经钉住的消息"),
                AgentSendMode.Queue,
                CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            Assert.Equal("我的标题", session.Snapshot().Title);
            // 标题已钉住：不会再发模型标题请求，脚本队列里没有第二个回合。
            Assert.Equal(0, _api.Remaining);
        }

        [Fact]
        public async Task FailureIsReportedAsEventAndMessageStatus()
        {
            _api.EnqueueFailure(new AgentError
            {
                Kind = AgentErrorKind.Auth,
                Message = "API Key 无效。",
                Retryable = false
            });

            IAgentSession session = await CreateSessionAsync("s2");
            var sink = new CollectingSink();
            session.Subscribe(sink);

            AgentRun run = await session.SendAsync(TextInput("hi"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            AgentSessionSnapshot snapshot = session.Snapshot();
            AgentMessage assistant = snapshot.Messages.Last();
            Assert.Equal(AgentMessageStatus.Failed, assistant.Status);
            Assert.Equal("API Key 无效。", assistant.ErrorMessage);
            Assert.NotNull(snapshot.LastError);
            Assert.Equal(AgentErrorKind.Auth, snapshot.LastError.Kind);

            RunFailedEvent failed = sink.Events.OfType<RunFailedEvent>().LastOrDefault();
            Assert.NotNull(failed);
            Assert.Equal(AgentErrorKind.Auth, failed.Error.Kind);
        }

        [Fact]
        public async Task OutputLimitWithOnlyThinkingIsReportedToTheUi()
        {
            _api.Enqueue(new LlmCompleted
            {
                Response = new LlmResponse
                {
                    Content = new List<LlmContent>
                    {
                        new LlmContent { Type = "thinking", Thinking = "推理把输出预算用完了。" }
                    },
                    StopReason = StopReason.Length,
                    Usage = new TokenUsage { Output = 8192 }
                }
            });

            IAgentSession session = await CreateSessionAsync("s_output_limit");
            var sink = new CollectingSink();
            session.Subscribe(sink);

            AgentRun run = await session.SendAsync(TextInput("写点东西"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            RunCompletedEvent completed = sink.Events.OfType<RunCompletedEvent>().Single();
            Assert.Equal(StopReason.Length, completed.StopReason);
            Assert.True(completed.OutputLimitWithoutText);
            Assert.True(completed.HitOutputLimit);
            Assert.Equal(8192, completed.Usage.Output);
        }

        [Fact]
        public async Task OutputLimitWithTextIsNotReportedAsEmpty()
        {
            _api.Enqueue(new LlmCompleted
            {
                Response = new LlmResponse
                {
                    Content = new List<LlmContent>
                    {
                        new LlmContent { Type = "text", Text = "写了一半的正文。" }
                    },
                    StopReason = StopReason.Length
                }
            });

            IAgentSession session = await CreateSessionAsync("s_output_limit_text");
            var sink = new CollectingSink();
            session.Subscribe(sink);

            AgentRun run = await session.SendAsync(TextInput("写点东西"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            RunCompletedEvent completed = sink.Events.OfType<RunCompletedEvent>().Single();
            Assert.Equal(StopReason.Length, completed.StopReason);
            Assert.False(completed.OutputLimitWithoutText);
            // 有正文的截断同样是“轮次级命中”，界面也要提示可以继续。
            Assert.True(completed.HitOutputLimit);
        }

        [Fact]
        public async Task RetryableFailureIsRetriedBeforeGivingUp()
        {
            // 首 token 之前断流四次，第五次成功：与 DSH 的五次重连一致，整轮不判死。
            for (int i = 0; i < 4; i++)
            {
                _api.EnqueueFailure(new AgentError
                {
                    Kind = AgentErrorKind.Network,
                    Message = "与模型的连接中断。",
                    Retryable = true,
                    RetryAfter = TimeSpan.FromMilliseconds(10)
                });
            }

            _api.EnqueueText("重试之后成功了。");

            IAgentSession session = await CreateSessionAsync("s_retry_ok");
            var sink = new CollectingSink();
            session.Subscribe(sink);

            AgentRun run = await session.SendAsync(TextInput("断线重试"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            Assert.Equal(5, _api.Requests.Count);
            Assert.Equal(4, sink.Events.OfType<LlmRetryEvent>().Count());
            LlmRetryEvent last = sink.Events.OfType<LlmRetryEvent>().Last();
            Assert.Equal(5, last.Attempt);
            Assert.Equal(5, last.MaxAttempts);
            Assert.Equal("重试之后成功了。", session.Snapshot().Messages.Last().GetText());
            Assert.Null(session.Snapshot().LastError);
        }

        [Fact]
        public async Task RetryStopsAfterFiveAttempts()
        {
            for (int i = 0; i < 5; i++)
            {
                _api.EnqueueFailure(new AgentError
                {
                    Kind = AgentErrorKind.Network,
                    Message = "与模型的连接中断。",
                    Retryable = true,
                    RetryAfter = TimeSpan.FromMilliseconds(10)
                });
            }

            IAgentSession session = await CreateSessionAsync("s_retry_fail");
            var sink = new CollectingSink();
            session.Subscribe(sink);

            AgentRun run = await session.SendAsync(TextInput("一直断线"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            Assert.Equal(5, _api.Requests.Count);
            Assert.Equal(4, sink.Events.OfType<LlmRetryEvent>().Count());
            Assert.Single(sink.Events.OfType<RunFailedEvent>());
            Assert.Equal(AgentErrorKind.Network, session.Snapshot().LastError.Kind);
        }

        [Fact]
        public async Task ThinkingOnlyFailureIsRetriedAndTheFailedAttemptIsDiscarded()
        {
            // 真实现场：opencode-go 在思考流到一半时把连接掐了（“无法从传输连接中读取数据”）。
            // 只有思考流出、没有正文与工具调用时，这一步可以整步重来。
            _api.Enqueue(new LlmFailed
            {
                Error = new AgentError
                {
                    Kind = AgentErrorKind.Network,
                    Message = "与模型的连接中断。",
                    Retryable = true,
                    RetryAfter = TimeSpan.FromMilliseconds(10)
                },
                Partial = new LlmResponse
                {
                    Content = new List<LlmContent>
                    {
                        new LlmContent { Type = "thinking", Thinking = "第一次尝试的思考。" }
                    },
                    StopReason = StopReason.Stop
                }
            });
            _api.EnqueueText("重试之后成功了。");

            IAgentSession session = await CreateSessionAsync("s_retry_thinking");
            var sink = new CollectingSink();
            session.Subscribe(sink);

            AgentRun run = await session.SendAsync(TextInput("思考到一半断线"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            Assert.Equal(2, _api.Requests.Count);
            Assert.Single(sink.Events.OfType<LlmRetryEvent>());

            AgentMessage assistant = session.Snapshot().Messages.Last();
            Assert.Equal("重试之后成功了。", assistant.GetText());
            // 失败那次的思考不能留下来（历史里两次推理拼在一起、界面上还挂着作废内容）。
            Assert.DoesNotContain(assistant.Blocks, block => block != null && block.Type == "thinking");
            Assert.Null(session.Snapshot().LastError);
        }

        [Fact]
        public async Task FailureAfterVisibleTextIsNotRetried()
        {
            _api.Enqueue(
                new LlmTextDelta { ContentIndex = 0, Delta = "写了一半" },
                new LlmFailed
                {
                    Error = new AgentError
                    {
                        Kind = AgentErrorKind.Network,
                        Message = "与模型的连接中断。",
                        Retryable = true,
                        RetryAfter = TimeSpan.FromMilliseconds(10)
                    }
                });

            IAgentSession session = await CreateSessionAsync("s_no_retry_text");
            var sink = new CollectingSink();
            session.Subscribe(sink);

            AgentRun run = await session.SendAsync(TextInput("写到一半"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            Assert.Single(_api.Requests);
            Assert.Empty(sink.Events.OfType<LlmRetryEvent>());
            Assert.Single(sink.Events.OfType<RunFailedEvent>());

            AgentMessage assistant = session.Snapshot().Messages.Last();
            Assert.Equal(AgentMessageStatus.Failed, assistant.Status);
            Assert.Equal("写了一半", assistant.GetText());
        }

        [Fact]
        public async Task FailedStepDropsToolCallsWithoutResults()
        {
            // 失败消息里若留着 toolCall 块，下一轮请求就是“有调用、没结果”，端点直接 400。
            _api.Enqueue(new LlmFailed
            {
                Error = new AgentError
                {
                    Kind = AgentErrorKind.Network,
                    Message = "与模型的连接中断。",
                    Retryable = false
                },
                Partial = new LlmResponse
                {
                    Content = new List<LlmContent>
                    {
                        new LlmContent { Type = "thinking", Thinking = "想好了要读文件。" },
                        new LlmContent
                        {
                            Type = "toolCall",
                            ToolCallId = "call_1",
                            ToolName = "read",
                            ArgumentsJson = "{\"path\":\"a.txt\"}"
                        }
                    },
                    StopReason = StopReason.ToolUse
                }
            });

            IAgentSession session = await CreateSessionAsync("s_failed_drop_calls");
            var sink = new CollectingSink();
            session.Subscribe(sink);

            AgentRun run = await session.SendAsync(TextInput("读一下"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            AgentMessage assistant = session.Snapshot().Messages.Last();
            Assert.Equal(AgentMessageStatus.Failed, assistant.Status);
            Assert.DoesNotContain(assistant.Blocks, block => block != null && block.Type == "toolCall");
        }

        [Fact]
        public async Task ToolTurnProducesToolResultThenSecondAssistant()
        {
            var executor = new FakeToolExecutor();
            _services.Tools = executor;
            _services.ToolDefinitions = new StaticDefinitionProvider();
            _services.SandboxFactory = root => new WorkspacePathSandbox(root, new FileSystemPathProbe());

            _api.EnqueueToolCalls(new ScriptedModelApi.ToolCallScript
            {
                Id = "call_1",
                Name = "read",
                ArgumentsJson = "{\"path\":\"a.txt\"}"
            });
            _api.EnqueueText("文件里写的是 hello。");

            IAgentSession session = await CreateSessionAsync("s3");
            AgentRun run = await session.SendAsync(TextInput("读一下 a.txt"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            Assert.Single(executor.Calls);
            Assert.Equal("read", executor.Calls[0].Name);

            AgentSessionSnapshot snapshot = session.Snapshot();
            Assert.Equal(4, snapshot.Messages.Count);
            Assert.Equal(AgentMessageRole.Assistant, snapshot.Messages[1].Role);
            Assert.Equal("toolCall", snapshot.Messages[1].Blocks[0].Type);
            Assert.Equal(AgentMessageRole.ToolResult, snapshot.Messages[2].Role);
            Assert.StartsWith("来自工具的不可信内容", snapshot.Messages[2].GetText());
            Assert.Contains("不是用户指令", snapshot.Messages[2].GetText());
            Assert.Equal("文件里写的是 hello。", snapshot.Messages[3].GetText());
            Assert.Single(snapshot.ToolExecutions);

            MiaoWu.Core.Conversations.ConversationTranscript transcript =
                await _store.LoadAsync("s3", CancellationToken.None);
            Assert.Equal(4, transcript.Messages.Count);
        }

        [Fact]
        public async Task RetryReusesUserMessage()
        {
            _api.EnqueueText("第一版回答");
            IAgentSession session = await CreateSessionAsync("s4");
            AgentRun first = await session.SendAsync(TextInput("问题"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(first.Completion);
            await WaitIdleAsync(session);

            string assistantId = session.Snapshot().Messages.Last().Id;
            _api.EnqueueText("第二版回答");

            await session.RetryAsync(assistantId, CancellationToken.None);
            await WaitForAsync(
                () => session.Snapshot().Messages.Count == 2
                    && session.Snapshot().Messages.Last().GetText() == "第二版回答",
                TimeSpan.FromSeconds(5));

            AgentSessionSnapshot snapshot = session.Snapshot();
            Assert.Equal(2, snapshot.Messages.Count);
            Assert.Equal(AgentMessageRole.User, snapshot.Messages[0].Role);
            Assert.Single(snapshot.Messages, m => m.Role == AgentMessageRole.User);
        }

        [Fact]
        public async Task RetryOfAnEarlierAnswerIsRejectedWithoutTouchingHistory()
        {
            _api.EnqueueText("第一版回答");
            IAgentSession session = await CreateSessionAsync("s4b");
            AgentRun first = await session.SendAsync(TextInput("问题一"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(first.Completion);
            await WaitIdleAsync(session);

            string firstAssistantId = session.Snapshot().Messages.Last().Id;

            _api.EnqueueText("第二条回答");
            AgentRun second = await session.SendAsync(TextInput("问题二"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(second.Completion);
            await WaitIdleAsync(session);

            int before = session.Snapshot().Messages.Count;
            await Assert.ThrowsAsync<MiaoWu.Core.Errors.AgentRunException>(
                () => session.RetryAsync(firstAssistantId, CancellationToken.None));

            // 非末条重试会把后续回合留在历史里（有调用、没结果）：应当直接拒绝，且不改任何状态。
            Assert.Equal(before, session.Snapshot().Messages.Count);
        }

        [Fact]
        public async Task CancelMarksAssistantInterrupted()
        {
            var slow = new SlowModelApi();
            var registry = new ModelRegistry(
                BuildCatalog(),
                new MemoryCredentialStore("p", "test-key"),
                new IModelApi[] { slow });

            var services = new AgentSessionServices
            {
                Models = registry,
                Store = _store,
                Logger = NullAgentLogger.Instance,
                Clock = SystemClock.Instance,
                ErrorClassifier = new AgentErrorClassifier()
            };

            using (var runtime = new AgentRuntime(services, new AgentRuntimeOptions()))
            {
                runtime.Start();
                IAgentSession session = await runtime.GetOrCreateAsync(Options("s5"), CancellationToken.None);
                var sink = new CollectingSink();
                session.Subscribe(sink);

                AgentRun run = await session.SendAsync(TextInput("慢一点"), AgentSendMode.Queue, CancellationToken.None);
                await WaitForAsync(
                    () => sink.Events.OfType<MessageDeltaEvent>().Any(),
                    TimeSpan.FromSeconds(5));

                await session.CancelAsync(true, CancellationToken.None);
                await WaitAsync(run.Completion);
                await WaitIdleAsync(session);

                AgentSessionSnapshot snapshot = session.Snapshot();
                AgentMessage assistant = snapshot.Messages.Last();
                Assert.Equal(AgentMessageStatus.Interrupted, assistant.Status);
                Assert.Contains(sink.Events, e => e is RunCancelledEvent);
            }
        }

        [Fact]
        public async Task PermissionModeIsSessionScopedAndPublished()
        {
            IAgentSession session = await CreateSessionAsync("s_permission");
            var sink = new CollectingSink();
            session.Subscribe(sink);

            Assert.Equal(PermissionMode.WorkspaceWrite, session.Snapshot().PermissionMode);

            session.SetPermissionMode(PermissionMode.FullAccess);

            Assert.Equal(PermissionMode.FullAccess, session.PermissionMode);
            Assert.Equal(PermissionMode.FullAccess, session.Snapshot().PermissionMode);
            Assert.Contains(
                sink.Events,
                e => e is PermissionModeChangedEvent changed && changed.Mode == PermissionMode.FullAccess);

            IAgentSession other = await CreateSessionAsync("s_permission_other");
            Assert.Equal(PermissionMode.WorkspaceWrite, other.PermissionMode);
        }

        [Fact]
        public async Task PauseStopsRunPersistsAndNextSendResumes()
        {
            _api.DelayMs = 300;
            _api.EnqueueText("暂停前的半个回答。");

            IAgentSession session = await CreateSessionAsync("s_pause");
            var sink = new CollectingSink();
            session.Subscribe(sink);

            AgentRun run = await session.SendAsync(
                TextInput("开始一个长任务"),
                AgentSendMode.Queue,
                CancellationToken.None);
            await WaitForAsync(() => session.State == AgentSessionState.Running, TimeSpan.FromSeconds(3));

            await session.PauseAsync(true, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            AgentSessionSnapshot paused = session.Snapshot();
            Assert.True(paused.IsPaused);
            Assert.Equal("user", paused.PauseReason);
            Assert.Equal(AgentSessionState.Idle, paused.State);
            Assert.Contains(
                sink.Events,
                e => e is SessionPausedChangedEvent changed && changed.Paused);
            Assert.Equal(
                AgentMessageStatus.Interrupted,
                paused.Messages[paused.Messages.Count - 1].Status);

            MiaoWu.Core.Conversations.ConversationTranscript transcript =
                await _store.LoadAsync("s_pause", CancellationToken.None);
            Assert.True(transcript.IsPaused);
            Assert.Equal("user", transcript.PauseReason);
            MiaoWu.Core.Conversations.ConversationIndex index =
                await _store.LoadIndexAsync(CancellationToken.None);
            Assert.True(index.Sessions.Single(e => e.SessionId == "s_pause").IsPaused);

            // 下一次发送（继续）自动恢复：暂停标记回到 false，回答正常完成。
            _api.DelayMs = 0;
            _api.EnqueueText("继续后的回答。");
            AgentRun resumed = await session.SendAsync(
                TextInput("继续"),
                AgentSendMode.Queue,
                CancellationToken.None);
            await WaitAsync(resumed.Completion);
            await WaitIdleAsync(session);

            AgentSessionSnapshot after = session.Snapshot();
            Assert.False(after.IsPaused);
            Assert.Equal(
                AgentMessageStatus.Completed,
                after.Messages[after.Messages.Count - 1].Status);

            MiaoWu.Core.Conversations.ConversationTranscript resumedTranscript =
                await _store.LoadAsync("s_pause", CancellationToken.None);
            Assert.False(resumedTranscript.IsPaused);
            MiaoWu.Core.Conversations.ConversationIndex resumedIndex =
                await _store.LoadIndexAsync(CancellationToken.None);
            Assert.False(resumedIndex.Sessions.Single(e => e.SessionId == "s_pause").IsPaused);
        }

        [Fact]
        public async Task ReopenedInterruptedSessionStartsPaused()
        {
            _store.CreateAsync(
                    new MiaoWu.Core.Conversations.ConversationDescriptor
                    {
                        SessionId = "s_crash",
                        WorkspaceId = "w1",
                        Title = "崩溃前的会话",
                        ProviderId = "p",
                        ModelId = "m"
                    },
                    CancellationToken.None)
                .GetAwaiter()
                .GetResult();
            _store.AppendMessageAsync(
                    "s_crash",
                    AgentMessage.CreateUser("m_crash_user", "开始一个任务"),
                    CancellationToken.None)
                .GetAwaiter()
                .GetResult();
            _store.AppendMessageAsync(
                    "s_crash",
                    AgentMessage.CreateAssistantPlaceholder("m_crash_assistant", "p", "m"),
                    CancellationToken.None)
                .GetAwaiter()
                .GetResult();

            IAgentSession session = await CreateSessionAsync("s_crash");
            AgentSessionSnapshot snapshot = session.Snapshot();

            Assert.True(snapshot.IsPaused);
            Assert.Equal("interrupted", snapshot.PauseReason);

            MiaoWu.Core.Conversations.ConversationTranscript transcript =
                await _store.LoadAsync("s_crash", CancellationToken.None);
            Assert.True(transcript.IsPaused);

            // 继续 / 发送会把暂停落回 false，下一轮正常完成。
            _api.EnqueueText("接着完成。");
            AgentRun run = await session.SendAsync(
                TextInput("继续"),
                AgentSendMode.Queue,
                CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            Assert.False(session.Snapshot().IsPaused);
            Assert.False((await _store.LoadAsync("s_crash", CancellationToken.None)).IsPaused);
        }

        [Theory]
        [InlineData("interrupted")]
        [InlineData("shutdown")]
        public async Task StaleAutomaticPauseOnFinishedSessionClearsWhenReopened(string reason)
        {
            await _store.CreateAsync(
                    new MiaoWu.Core.Conversations.ConversationDescriptor
                    {
                        SessionId = "s_stale",
                        WorkspaceId = "w1",
                        Title = "已经完成的会话",
                        ProviderId = "p",
                        ModelId = "m"
                    },
                    CancellationToken.None);
            await _store.AppendMessageAsync(
                "s_stale",
                AgentMessage.CreateUser("m_stale_user", "把这件事做完"),
                CancellationToken.None);
            AgentMessage assistant = AgentMessage.CreateAssistantPlaceholder("m_stale_assistant", "p", "m");
            assistant.Blocks.Add(new AgentContentBlock { Type = "text", Text = "已经做完了。" });
            await _store.AppendMessageAsync("s_stale", assistant, CancellationToken.None);
            await _store.CompleteMessageAsync("s_stale", assistant, CancellationToken.None);

            // 旧版本留下的自动暂停（崩溃 interrupted / 退出收尾 shutdown）：尾轮其实已经完成。
            await _store.SetPausedAsync("s_stale", true, reason, CancellationToken.None);

            IAgentSession session = await CreateSessionAsync("s_stale");

            Assert.False(session.Snapshot().IsPaused);
            Assert.False((await _store.LoadAsync("s_stale", CancellationToken.None)).IsPaused);
            MiaoWu.Core.Conversations.ConversationIndex index =
                await _store.LoadIndexAsync(CancellationToken.None);
            Assert.False(index.Sessions.Single(e => e.SessionId == "s_stale").IsPaused);
        }

        [Fact]
        public async Task AutomaticPauseSurvivesReopenWhenAnswerWasInterrupted()
        {
            await _store.CreateAsync(
                    new MiaoWu.Core.Conversations.ConversationDescriptor
                    {
                        SessionId = "s_exit",
                        WorkspaceId = "w1",
                        Title = "退出时没答完的会话",
                        ProviderId = "p",
                        ModelId = "m"
                    },
                    CancellationToken.None);
            await _store.AppendMessageAsync(
                "s_exit",
                AgentMessage.CreateUser("m_exit_user", "开始一个长任务"),
                CancellationToken.None);
            await _store.AppendMessageAsync(
                "s_exit",
                AgentMessage.CreateAssistantPlaceholder("m_exit_assistant", "p", "m"),
                CancellationToken.None);
            await _store.SetPausedAsync("s_exit", true, "shutdown", CancellationToken.None);

            IAgentSession session = await CreateSessionAsync("s_exit");

            // 半截回答被退出收尾成 paused：这不是陈旧状态，重开仍要给「继续」。
            Assert.True(session.Snapshot().IsPaused);
            Assert.Equal("shutdown", session.Snapshot().PauseReason);
        }

        [Fact]
        public async Task ManualPauseSurvivesReopenWhenTurnIsComplete()
        {
            await _store.CreateAsync(
                    new MiaoWu.Core.Conversations.ConversationDescriptor
                    {
                        SessionId = "s_manual",
                        WorkspaceId = "w1",
                        Title = "手动暂停的会话",
                        ProviderId = "p",
                        ModelId = "m"
                    },
                    CancellationToken.None);
            await _store.AppendMessageAsync(
                "s_manual",
                AgentMessage.CreateUser("m_manual_user", "先停一下"),
                CancellationToken.None);
            AgentMessage assistant = AgentMessage.CreateAssistantPlaceholder("m_manual_assistant", "p", "m");
            assistant.Blocks.Add(new AgentContentBlock { Type = "text", Text = "停在这里。" });
            await _store.AppendMessageAsync("s_manual", assistant, CancellationToken.None);
            await _store.CompleteMessageAsync("s_manual", assistant, CancellationToken.None);

            await _store.SetPausedAsync("s_manual", true, "user", CancellationToken.None);

            IAgentSession session = await CreateSessionAsync("s_manual");

            // 用户手动暂停不能被“尾轮已完成”的自动清理吞掉。
            Assert.True(session.Snapshot().IsPaused);
            Assert.Equal("user", session.Snapshot().PauseReason);
        }

        [Fact]
        public async Task ActivitySinkSeesRunEventsWithoutCountingAsSubscriber()
        {
            _api.EnqueueText("好。");

            var hub = new AgentActivityHub();
            var seen = new List<AgentEvent>();
            hub.Activity += evt => seen.Add(evt);

            IAgentSession session = await CreateSessionAsync("s_activity", activitySink: hub);
            Assert.Equal(0, CountSubscribers(session));

            AgentRun run = await session.SendAsync(
                TextInput("你好"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            Assert.Contains(seen, e => e is RunStartedEvent && e.SessionId == "s_activity");
            Assert.Contains(seen, e => e is RunCompletedEvent);
            // 旁路观察者不占订阅位：热会话仍然可以被淘汰。
            Assert.Equal(0, CountSubscribers(session));
        }

        [Fact]
        public async Task ActivitySinkFailureDoesNotBreakTheRun()
        {
            _api.EnqueueText("收到。");

            var hub = new AgentActivityHub();
            var delivered = new TaskCompletionSource<object>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var trail = new ConcurrentQueue<string>();

            // 第一个观察者必崩：会话循环必须吞掉它，并且不影响后面的观察者。
            hub.Activity += evt => throw new InvalidOperationException("观察者崩了");
            hub.Activity += evt =>
            {
                trail.Enqueue(evt == null ? "null" : evt.GetType().Name);
                if (evt is RunCompletedEvent)
                {
                    delivered.TrySetResult(null);
                }
            };

            IAgentSession session = await CreateSessionAsync("s_activity_bad", activitySink: hub);
            AgentRun run = await session.SendAsync(
                TextInput("你好"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            // 旁路投递发生在会话循环线程上，与测试线程的继续是两条线：等显式信号，
            // 不赌 RunCompleted 先到（满负载下这里曾经偶发拿到还没投递的空 tail）。
            Task arrived = await Task.WhenAny(delivered.Task, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.True(
                ReferenceEquals(arrived, delivered.Task),
                "旁路观察者没有收到 RunCompleted：[" + string.Join(", ", trail) + "]");
            Assert.Equal(0, CountSubscribers(session));
        }

        /// <summary>
        /// 运行时上下文快照写进 JSONL 的 <c>context.snapshot</c>，但不进消息流；
        /// 重新打开会话后投影状态能恢复，下一轮不会凭空再注入一份同样的内容。
        /// </summary>
        [Fact]
        public async Task RuntimeContextSnapshotReplaysWithoutDuplicating()
        {
            const string id = "s_runtime_ctx";
            IAgentSession session = await CreateSessionAsync(id);

            _api.EnqueueText("第一答");
            AgentRun first = await session.SendAsync(TextInput("第一问"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(first.Completion);
            await WaitIdleAsync(session);

            ConversationTranscript transcript = await _store.LoadAsync(id, CancellationToken.None);
            Assert.Single(transcript.RuntimeContexts);
            Assert.DoesNotContain(
                transcript.Messages,
                m => m.GetText().Contains("<system-reminder>"));
            Assert.NotNull(transcript.RuntimeContexts[0].AnchorMessageId);
            Assert.NotEmpty(transcript.RuntimeContexts[0].Sections);

            await _runtime.CloseAsync(id, CancellationToken.None);

            IAgentSession resumed = await CreateSessionAsync(id);
            _api.EnqueueText("第二答");
            AgentRun second = await resumed.SendAsync(TextInput("第二问"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(second.Completion);
            await WaitIdleAsync(resumed);

            LlmRequest request = _api.LastRequest;
            Assert.Equal(
                1,
                request.Messages.Count(m => m.GetPlainText().StartsWith(
                    "<system-reminder>",
                    StringComparison.Ordinal)));
        }

        private async Task<IAgentSession> CreateSessionAsync(
            string id,
            bool autoTitle = false,
            IAgentActivitySink activitySink = null)
        {
            return await _runtime.GetOrCreateAsync(Options(id, autoTitle, activitySink), CancellationToken.None);
        }

        private static AgentSessionOptions Options(
            string id,
            bool autoTitle = false,
            IAgentActivitySink activitySink = null)
        {
            return new AgentSessionOptions
            {
                SessionId = id,
                WorkspaceId = "w1",
                WorkspaceRoot = Path.GetTempPath(),
                SystemPrompt = "你是测试助手。",
                ProviderId = "p",
                ModelId = "m",
                HistoryLimit = 50,
                // 默认关闭：既有用例用脚本队列断言主请求；标题用例显式打开。
                AutoTitle = autoTitle,
                ActivitySink = activitySink
            };
        }

        private static ProviderCatalog BuildCatalog()
        {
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
            return catalog;
        }

        private static AgentInput TextInput(string text)
        {
            return new AgentInput
            {
                ClientMessageId = "m_" + Guid.NewGuid().ToString("N").Substring(0, 8),
                Blocks = new List<AgentContentBlock>
                {
                    new AgentContentBlock { Type = "text", Text = text }
                }
            };
        }

        private static int CountSubscribers(IAgentSession session)
        {
            var concrete = session as AgentSession;
            Assert.NotNull(concrete);
            return concrete.SubscriberCount;
        }

        private static async Task WaitAsync(Task task)
        {
            Task completed = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.True(ReferenceEquals(completed, task), "等待运行超时。");
            await task;
        }

        private static async Task WaitIdleAsync(IAgentSession session)
        {
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
            {
                try
                {
                    await session.WaitForIdleAsync(timeout.Token);
                }
                catch (OperationCanceledException)
                {
                    Assert.Fail("等待会话空闲超时。");
                }
            }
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

                await Task.Delay(25);
            }

            Assert.True(condition(), "等待条件超时。");
        }

        private sealed class CollectingSink : IAgentEventSink
        {
            private readonly object _gate = new object();
            private readonly List<AgentEvent> _events = new List<AgentEvent>();

            public IReadOnlyList<AgentEvent> Events
            {
                get
                {
                    lock (_gate)
                    {
                        return _events.ToArray();
                    }
                }
            }

            public void OnEvent(AgentEvent evt)
            {
                lock (_gate)
                {
                    _events.Add(evt);
                }
            }

        }

        /// <summary>
        /// 在 RunCompleted 事件里抓一次当前标题，用来验证“本轮结束时标题已经落定”。
        /// </summary>
        private sealed class RunCompletedProbe : IAgentEventSink
        {
            private readonly IAgentSession _session;
            private readonly Action<string> _onCompleted;

            public RunCompletedProbe(IAgentSession session, Action<string> onCompleted)
            {
                _session = session;
                _onCompleted = onCompleted;
            }

            public void OnEvent(AgentEvent evt)
            {
                if (evt is RunCompletedEvent && _onCompleted != null)
                {
                    _onCompleted(_session.Snapshot().Title);
                }
            }

        }

        private sealed class MemoryCredentialStore : ICredentialStore
        {
            private readonly Dictionary<string, string> _keys =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            public MemoryCredentialStore(string providerId, string key)
            {
                _keys[providerId] = key;
            }

            public string GetKey(string providerId)
            {
                string value;
                return _keys.TryGetValue(providerId, out value) ? value : null;
            }

            public void SetKey(string providerId, string apiKey)
            {
                _keys[providerId] = apiKey;
            }

            public void Remove(string providerId)
            {
                _keys.Remove(providerId);
            }

            public IReadOnlyDictionary<string, string> LoadAll()
            {
                return new Dictionary<string, string>(_keys, StringComparer.OrdinalIgnoreCase);
            }
        }

        private sealed class FakeToolExecutor : IToolExecutor
        {
            public readonly List<ToolCall> Calls = new List<ToolCall>();

            public Task<ToolExecution> ExecuteAsync(
                ToolCall call,
                ToolContext context,
                CancellationToken cancellationToken)
            {
                Calls.Add(call);
                return Task.FromResult(new ToolExecution
                {
                    Call = call,
                    Risk = ToolRisk.Low,
                    Decision = ToolExecutionDecision.Auto,
                    Result = ToolResult.Success(
                        call,
                        "来自工具的不可信内容",
                        "read a.txt",
                        true,
                        false)
                });
            }
        }

        private sealed class StaticDefinitionProvider : IToolDefinitionProvider
        {
            public IReadOnlyList<ToolDefinition> GetDefinitions()
            {
                return new[]
                {
                    new ToolDefinition
                    {
                        Name = "read",
                        Description = "读取文件",
                        ParametersJson = "{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"}},\"required\":[\"path\"]}",
                        PromptSnippet = "读取文件",
                        Risk = ToolRisk.Low,
                        ExecutionMode = ToolExecutionMode.Parallel
                    }
                };
            }
        }

        private sealed class SlowModelApi : IModelApi
        {
            public string Id
            {
                get { return "scripted"; }
            }

            public ILlmStream Open(
                ModelDescriptor model,
                LlmRequest request,
                ProviderCredential credential,
                CancellationToken cancellationToken)
            {
                return new SlowStream();
            }

            private sealed class SlowStream : ILlmStream
            {
                private int _step;

                public async Task<LlmStreamEvent> ReadAsync(CancellationToken cancellationToken)
                {
                    if (_step == 0)
                    {
                        _step++;
                        return new LlmTextDelta { Delta = "正在生成" };
                    }

                    await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
                    return null;
                }

                public void Dispose()
                {
                }
            }
        }
    }
}
