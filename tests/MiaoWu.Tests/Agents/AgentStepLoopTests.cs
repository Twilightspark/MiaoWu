using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Abstractions;
using MiaoWu.Core.Agents;
using MiaoWu.Core.Agents.Goals;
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
    /// <summary>
    /// 对齐 DSH 之后的新循环语义：step 边界事件、next-step 插话、并行调度与取消补结果。
    /// </summary>
    public sealed class AgentStepLoopTests : IDisposable
    {
        private readonly string _workspace;
        private readonly WorkspaceConversationStore _store;
        private readonly ScriptedModelApi _api;
        private readonly AgentSessionServices _services;
        private readonly AgentRuntime _runtime;

        public AgentStepLoopTests()
        {
            _workspace = Path.Combine(Path.GetTempPath(), "miaowu-step-" + Guid.NewGuid().ToString("N"));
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

            var registry = new ModelRegistry(
                catalog,
                new MemoryCredentialStore("p", "test-key"),
                new IModelApi[] { _api });

            _services = new AgentSessionServices
            {
                Models = registry,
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
        public async Task StepEventsTrackEveryModelRequest()
        {
            var executor = new ImmediateExecutor();
            IAgentSession session = await CreateSessionAsync(executor, ReadDefinitions());

            _api.EnqueueToolCalls(new ScriptedModelApi.ToolCallScript
            {
                Id = "call_1",
                Name = "read",
                ArgumentsJson = "{\"path\":\"a.txt\"}"
            });
            _api.EnqueueText("做完了。");

            var sink = new CollectingSink();
            session.Subscribe(sink);

            AgentRun run = await session.SendAsync(TextInput("开始"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            StepStartedEvent[] started = sink.Events.OfType<StepStartedEvent>().ToArray();
            StepCompletedEvent[] completed = sink.Events.OfType<StepCompletedEvent>().ToArray();

            string diag = "started=" + started.Length
                + ";completed=" + completed.Length
                + ";error=" + (session.Snapshot().LastError == null
                    ? "-"
                    : session.Snapshot().LastError.Kind + "/" + session.Snapshot().LastError.Message);

            Assert.True(started.Length == 2, diag);
            Assert.Equal(new[] { 1, 2 }, started.Select(e => e.StepIndex).ToArray());
            Assert.True(started[0].IsFirstStep);
            Assert.False(started[1].IsFirstStep);

            Assert.Equal(2, completed.Length);
            Assert.Equal(StepEndReason.ToolCalls, completed[0].Reason);
            Assert.True(completed[0].WillContinue);
            Assert.Equal(1, completed[0].ToolCallCount);
            Assert.Equal(StepEndReason.Completed, completed[1].Reason);
            Assert.False(completed[1].WillContinue);

            Assert.Equal(2, session.Snapshot().StepIndex);
        }

        [Fact]
        public async Task ParallelToolCallsRunTogetherAndKeepModelOrder()
        {
            var executor = new ConcurrentExecutor();
            IAgentSession session = await CreateSessionAsync(executor, ReadDefinitions());

            _api.EnqueueToolCalls(
                new ScriptedModelApi.ToolCallScript
                {
                    Id = "call_a",
                    Name = "read",
                    ArgumentsJson = "{\"path\":\"a.txt\"}"
                },
                new ScriptedModelApi.ToolCallScript
                {
                    Id = "call_b",
                    Name = "read",
                    ArgumentsJson = "{\"path\":\"b.txt\"}"
                });
            _api.EnqueueText("两个都读完了。");

            AgentRun run = await session.SendAsync(TextInput("并行读"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            Assert.Equal(2, executor.MaxConcurrency);

            AgentMessage[] toolResults = session.Snapshot().Messages
                .Where(m => m.Role == AgentMessageRole.ToolResult)
                .ToArray();

            Assert.Equal(2, toolResults.Length);
            Assert.Equal("call_a", toolResults[0].ToolCallId);
            Assert.Equal("call_b", toolResults[1].ToolCallId);
        }

        [Fact]
        public async Task AutoApprovedApprovalToolsRunTogether()
        {
            // write 声明为 Auto：默认权限下要审批，沙箱 / 完全权限自动放行时进并行池。
            var executor = new ConcurrentExecutor { Concurrency = ToolConcurrency.Parallel };
            IAgentSession session = await CreateSessionAsync(executor, new ReadWriteDefinitions());

            _api.EnqueueToolCalls(
                new ScriptedModelApi.ToolCallScript
                {
                    Id = "call_a",
                    Name = "write",
                    ArgumentsJson = "{\"path\":\"a.txt\",\"content\":\"a\"}"
                },
                new ScriptedModelApi.ToolCallScript
                {
                    Id = "call_b",
                    Name = "write",
                    ArgumentsJson = "{\"path\":\"b.txt\",\"content\":\"b\"}"
                });
            _api.EnqueueText("两个文件都写好了。");

            AgentRun run = await session.SendAsync(TextInput("并行写"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            Assert.Equal(2, executor.MaxConcurrency);
        }

        [Fact]
        public async Task CallsThatStillNeedApprovalStaySequential()
        {
            var executor = new ConcurrentExecutor { Concurrency = ToolConcurrency.Exclusive };
            IAgentSession session = await CreateSessionAsync(executor, new ReadWriteDefinitions());

            _api.EnqueueToolCalls(
                new ScriptedModelApi.ToolCallScript
                {
                    Id = "call_a",
                    Name = "write",
                    ArgumentsJson = "{\"path\":\"a.txt\",\"content\":\"a\"}"
                },
                new ScriptedModelApi.ToolCallScript
                {
                    Id = "call_b",
                    Name = "write",
                    ArgumentsJson = "{\"path\":\"b.txt\",\"content\":\"b\"}"
                });
            _api.EnqueueText("逐个确认后写完。");

            AgentRun run = await session.SendAsync(TextInput("逐个审批"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            Assert.Equal(1, executor.MaxConcurrency);
        }

        [Fact]
        public async Task RunHasNoStepBudget()
        {
            var executor = new ImmediateExecutor();
            IAgentSession session = await CreateSessionAsync(executor, ReadDefinitions());

            // 30 个工具步骤（远超旧版本写死的 24）：一轮不该再有任何步数预算把它截断。
            for (int i = 0; i < 30; i++)
            {
                _api.EnqueueToolCalls(new ScriptedModelApi.ToolCallScript
                {
                    Id = "call_" + i,
                    Name = "read",
                    ArgumentsJson = "{\"path\":\"a" + i + ".txt\"}"
                });
            }

            _api.EnqueueText("三十步之后才收尾。");

            var sink = new CollectingSink();
            session.Subscribe(sink);

            AgentRun run = await session.SendAsync(TextInput("长任务"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            RunCompletedEvent completed = sink.Events.OfType<RunCompletedEvent>().Single();
            Assert.Equal(31, completed.StepCount);
            Assert.Equal(31, sink.Events.OfType<StepStartedEvent>().Count());
            Assert.Equal("三十步之后才收尾。", session.Snapshot().Messages.Last().GetText());
        }
        [Fact]
        public async Task TruncatedStepDropsUnfinishedToolCalls()
        {
            var executor = new CountingExecutor();
            IAgentSession session = await CreateSessionAsync(executor, ReadDefinitions());

            // 参数只写了一半就被 max_tokens 截断：既不能执行（参数不是合法 JSON），
            // 也不能留进历史（下一条请求会变成“有调用、没结果”）。
            _api.Enqueue(new LlmCompleted
            {
                Response = new LlmResponse
                {
                    Content = new List<LlmContent>
                    {
                        new LlmContent { Type = "text", Text = "我先读一下" },
                        new LlmContent
                        {
                            Type = "toolCall",
                            ToolCallId = "call_1",
                            ToolName = "read",
                            ArgumentsJson = "{\"path\":\"a"
                        }
                    },
                    StopReason = StopReason.Length,
                    Usage = new TokenUsage { Input = 10, Output = 4096, Total = 4106 }
                }
            });

            var sink = new CollectingSink();
            session.Subscribe(sink);

            AgentRun run = await session.SendAsync(TextInput("读一下"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            Assert.Equal(0, executor.Executed);
            Assert.Single(sink.Events.OfType<StepStartedEvent>());
            Assert.Single(_api.Requests);

            RunCompletedEvent completed = sink.Events.OfType<RunCompletedEvent>().Single();
            Assert.Equal(StopReason.Length, completed.StopReason);
            Assert.True(completed.HitOutputLimit);
            // 有正文，所以不是“只有思考”的那种截断。
            Assert.False(completed.OutputLimitWithoutText);

            AgentMessage assistant = session.Snapshot().Messages.Last();
            Assert.Equal(StopReason.Length, assistant.StopReason);
            Assert.DoesNotContain(assistant.Blocks, block => block != null && block.Type == "toolCall");
        }

        [Fact]
        public async Task SteerIsInjectedAtNextStepBoundary()
        {
            var executor = new GatedExecutor();
            IAgentSession session = await CreateSessionAsync(executor, ReadDefinitions());

            _api.EnqueueToolCalls(new ScriptedModelApi.ToolCallScript
            {
                Id = "call_1",
                Name = "read",
                ArgumentsJson = "{\"path\":\"a.txt\"}"
            });
            _api.EnqueueText("收到插话后的回答。");

            AgentRun run = await session.SendAsync(TextInput("原始问题"), AgentSendMode.Queue, CancellationToken.None);

            await WaitForAsync(() => executor.Entered == 1, TimeSpan.FromSeconds(5));
            await session.SendAsync(TextInput("补充一句"), AgentSendMode.Steer, CancellationToken.None);
            executor.Release();

            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            List<AgentMessage> messages = session.Snapshot().Messages;
            int steerIndex = messages.FindIndex(
                m => m.Role == AgentMessageRole.User && m.GetText() == "补充一句");
            int answerIndex = messages.FindIndex(
                m => m.Role == AgentMessageRole.Assistant && m.GetText() == "收到插话后的回答。");

            Assert.True(steerIndex > 0, "插话没有进入消息历史。");
            Assert.True(answerIndex > steerIndex, "插话应排在下一步的请求之前。");
            Assert.Single(messages, m => m.Role == AgentMessageRole.User && m.GetText() == "补充一句");
        }

        [Fact]
        public async Task QueuedInputWaitsOutsideHistoryUntilItsRunStarts()
        {
            var executor = new GatedExecutor();
            IAgentSession session = await CreateSessionAsync(executor, ReadDefinitions());

            _api.EnqueueToolCalls(new ScriptedModelApi.ToolCallScript
            {
                Id = "call_1",
                Name = "read",
                ArgumentsJson = "{\"path\":\"a.txt\"}"
            });
            _api.EnqueueText("第一轮结束。");
            _api.EnqueueText("第二轮回答。");

            AgentRun first = await session.SendAsync(TextInput("第一问"), AgentSendMode.Queue, CancellationToken.None);
            await WaitForAsync(() => executor.Entered == 1, TimeSpan.FromSeconds(5));
            AgentRun second = await session.SendAsync(TextInput("第二问"), AgentSendMode.Queue, CancellationToken.None);

            // 排队输入在当前轮次的历史里不可见：既不会进消息流，也不会被下一次请求提前带上。
            Assert.DoesNotContain(
                session.Snapshot().Messages,
                m => m.Role == AgentMessageRole.User && m.GetText() == "第二问");
            AgentQueuedInput queued = Assert.Single(session.GetQueuedInputs());
            Assert.Equal("第二问", queued.Text);
            Assert.False(queued.IsSteering);
            Assert.Equal(1, session.Snapshot().PendingCount);

            executor.Release();
            await WaitAsync(first.Completion);
            await WaitAsync(second.Completion);
            await WaitIdleAsync(session);

            List<AgentMessage> messages = session.Snapshot().Messages;
            int firstIndex = messages.FindIndex(m => m.GetText() == "第一问");
            int secondIndex = messages.FindIndex(m => m.GetText() == "第二问");
            Assert.True(firstIndex >= 0, "第一问没有进入历史。");
            Assert.True(secondIndex > firstIndex, "排队消息应在第一轮之后才进入历史。");
            Assert.Equal("第二轮回答。", messages.Last().GetText());
            Assert.Empty(session.GetQueuedInputs());
        }

        [Fact]
        public async Task UpdateQueuedInputReplacesTextBeforeRunStarts()
        {
            var executor = new GatedExecutor();
            IAgentSession session = await CreateSessionAsync(executor, ReadDefinitions());

            _api.EnqueueToolCalls(new ScriptedModelApi.ToolCallScript
            {
                Id = "call_1",
                Name = "read",
                ArgumentsJson = "{\"path\":\"a.txt\"}"
            });
            _api.EnqueueText("第一轮结束。");
            _api.EnqueueText("修改后的回答。");

            AgentRun first = await session.SendAsync(TextInput("第一问"), AgentSendMode.Queue, CancellationToken.None);
            await WaitForAsync(() => executor.Entered == 1, TimeSpan.FromSeconds(5));
            AgentRun second = await session.SendAsync(TextInput("旧文字"), AgentSendMode.Queue, CancellationToken.None);

            AgentQueuedInput queued = Assert.Single(session.GetQueuedInputs());
            Assert.True(session.UpdateQueuedInput(queued.MessageId, "新文字"));
            Assert.Equal("新文字", Assert.Single(session.GetQueuedInputs()).Text);

            // 空文字与已领走的消息都不允许改。
            Assert.False(session.UpdateQueuedInput(queued.MessageId, "  "));
            Assert.False(session.UpdateQueuedInput("m_missing", "随便"));

            executor.Release();
            await WaitAsync(first.Completion);
            await WaitAsync(second.Completion);
            await WaitIdleAsync(session);

            List<AgentMessage> messages = session.Snapshot().Messages;
            Assert.Contains(messages, m => m.Role == AgentMessageRole.User && m.GetText() == "新文字");
            Assert.DoesNotContain(messages, m => m.Role == AgentMessageRole.User && m.GetText() == "旧文字");
            Assert.Equal("修改后的回答。", messages.Last().GetText());
            Assert.False(session.UpdateQueuedInput(queued.MessageId, "再来一次"));
        }

        [Fact]
        public async Task RemoveQueuedInputDropsMessageAndReleasesPendingSlot()
        {
            var executor = new GatedExecutor();
            IAgentSession session = await CreateSessionAsync(executor, ReadDefinitions());

            _api.EnqueueToolCalls(new ScriptedModelApi.ToolCallScript
            {
                Id = "call_1",
                Name = "read",
                ArgumentsJson = "{\"path\":\"a.txt\"}"
            });
            _api.EnqueueText("第一轮结束。");
            _api.EnqueueText("不该被消费的回答。");

            AgentRun first = await session.SendAsync(TextInput("第一问"), AgentSendMode.Queue, CancellationToken.None);
            await WaitForAsync(() => executor.Entered == 1, TimeSpan.FromSeconds(5));
            AgentRun second = await session.SendAsync(TextInput("要撤回的一问"), AgentSendMode.Queue, CancellationToken.None);

            AgentQueuedInput queued = Assert.Single(session.GetQueuedInputs());
            Assert.True(session.RemoveQueuedInput(queued.MessageId));
            Assert.Empty(session.GetQueuedInputs());
            Assert.Equal(0, session.Snapshot().PendingCount);
            await WaitAsync(second.Completion);

            executor.Release();
            await WaitAsync(first.Completion);
            await WaitIdleAsync(session);

            Assert.DoesNotContain("要撤回的一问", session.Snapshot().Messages.Select(m => m.GetText()));
            Assert.Equal(1, _api.Remaining);
        }

        [Fact]
        public async Task SteerQueuedInputMovesMessageToNextStepBoundary()
        {
            var executor = new GatedExecutor();
            IAgentSession session = await CreateSessionAsync(executor, ReadDefinitions());
            var sink = new CollectingSink();
            session.Subscribe(sink);

            _api.EnqueueToolCalls(new ScriptedModelApi.ToolCallScript
            {
                Id = "call_1",
                Name = "read",
                ArgumentsJson = "{\"path\":\"a.txt\"}"
            });
            _api.EnqueueText("收到插话后的回答。");

            AgentRun first = await session.SendAsync(TextInput("原始问题"), AgentSendMode.Queue, CancellationToken.None);
            await WaitForAsync(() => executor.Entered == 1, TimeSpan.FromSeconds(5));
            AgentRun queuedRun = await session.SendAsync(
                TextInput("补充一句"),
                AgentSendMode.Queue,
                CancellationToken.None);

            AgentQueuedInput queued = Assert.Single(session.GetQueuedInputs());
            Assert.True(session.SteerQueuedInput(queued.MessageId));

            AgentQueuedInput steering = Assert.Single(session.GetQueuedInputs());
            Assert.True(steering.IsSteering);
            Assert.DoesNotContain(
                session.Snapshot().Messages,
                m => m.Role == AgentMessageRole.User && m.GetText() == "补充一句");

            executor.Release();
            await WaitAsync(first.Completion);
            await WaitIdleAsync(session);

            List<AgentMessage> messages = session.Snapshot().Messages;
            int assistantIndex = messages.FindIndex(
                m => m.Role == AgentMessageRole.Assistant && m.GetText().Length == 0);
            int steerIndex = messages.FindIndex(
                m => m.Role == AgentMessageRole.User && m.GetText() == "补充一句");
            int answerIndex = messages.FindIndex(
                m => m.GetText() == "收到插话后的回答。");

            Assert.True(steerIndex > assistantIndex, "插话应排在上一步的助手消息之后。");
            Assert.True(answerIndex > steerIndex, "插话应排在下一步的请求之前。");
            Assert.Empty(session.GetQueuedInputs());

            IReadOnlyList<AgentEvent> events = sink.Events;
            int toolDone = IndexOf(events, e => e is ToolExecutionCompletedEvent);
            int steerStarted = IndexOf(events, e =>
                e is MessageStartedEvent
                && ((MessageStartedEvent)e).Message != null
                && ((MessageStartedEvent)e).Message.GetText() == "补充一句");
            Assert.True(toolDone >= 0 && steerStarted > toolDone,
                "插话应在当前步骤的工具执行完成之后才发布。");
            Assert.True(IndexOf(events, e => e is SessionQueueChangedEvent) >= 0);
            Assert.NotNull(queuedRun);
        }

        /// <summary>
        /// 暂停后的「继续」对齐 DSH：发一条空的用户消息开新一轮，请求里不添加任何继续文本，
        /// 历史里只留一条没有内容块的锚点（轮次计时与执行过程组都挂在它下面）。
        /// </summary>
        [Fact]
        public async Task ContinuationResumesWithAnEmptyUserMessageAndNoContinueText()
        {
            IAgentSession session = await CreateSessionAsync(new ImmediateExecutor(), ReadDefinitions());

            _api.EnqueueText("第一轮回答。");
            AgentRun first = await session.SendAsync(TextInput("第一问"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(first.Completion);
            await WaitIdleAsync(session);

            await session.PauseAsync(true, CancellationToken.None);
            Assert.True(session.IsPaused);

            _api.EnqueueText("接着做完了。");
            AgentRun second = await session.SendAsync(
                new AgentInput
                {
                    ClientMessageId = "m_continue",
                    Blocks = new List<AgentContentBlock>(),
                    IsContinuation = true
                },
                AgentSendMode.Queue,
                CancellationToken.None);
            await WaitAsync(second.Completion);
            await WaitIdleAsync(session);

            Assert.False(session.IsPaused);

            // 历史里有一条空用户消息当锚点，没有文本块，也没被塞进「继续」两个字。
            AgentMessage anchor = Assert.Single(
                session.Snapshot().Messages,
                m => m.Role == AgentMessageRole.User && m.Source == AgentMessageSources.Continue);
            Assert.Empty(anchor.Blocks);
            Assert.Equal(string.Empty, anchor.GetText());

            // 这一轮的请求与暂停前等价：只有「第一问」一条用户文本。
            // runtime-context 快照也是 user 角色，但它不是用户说的话。
            LlmRequest request = _api.LastRequest;
            Assert.NotNull(request);
            Assert.Equal(
                1,
                request.Messages.Count(m => m.Role == "user"
                    && !m.GetPlainText().StartsWith("<system-reminder>", System.StringComparison.Ordinal)));
            Assert.DoesNotContain(
                request.Messages,
                m => m.Content.Any(c => c.Type == "text" && (c.Text ?? string.Empty).Contains("继续")));
            Assert.Equal("接着做完了。", session.Snapshot().Messages.Last().GetText());
        }

        /// <summary>继续请求的 source 要落盘：重新进入会话后那一行仍是轻量记录，不是空气泡。</summary>
        [Fact]
        public async Task ContinuationAnchorSurvivesTranscriptReplay()
        {
            IAgentSession session = await CreateSessionAsync(new ImmediateExecutor(), ReadDefinitions());

            _api.EnqueueText("第一轮回答。");
            AgentRun first = await session.SendAsync(TextInput("第一问"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(first.Completion);
            await WaitIdleAsync(session);

            await session.PauseAsync(true, CancellationToken.None);
            _api.EnqueueText("接着做完了。");
            AgentRun second = await session.SendAsync(
                new AgentInput
                {
                    ClientMessageId = "m_continue",
                    Blocks = new List<AgentContentBlock>(),
                    IsContinuation = true
                },
                AgentSendMode.Queue,
                CancellationToken.None);
            await WaitAsync(second.Completion);
            await WaitIdleAsync(session);

            ConversationTranscript transcript = await _store.LoadAsync(
                session.Snapshot().SessionId,
                CancellationToken.None);
            AgentMessage anchor = Assert.Single(
                transcript.Messages,
                m => m.Role == AgentMessageRole.User && m.Source == AgentMessageSources.Continue);
            Assert.Empty(anchor.Blocks);
        }

        private static int IndexOf(IReadOnlyList<AgentEvent> events, Func<AgentEvent, bool> predicate)
        {
            for (int i = 0; i < events.Count; i++)
            {
                if (predicate(events[i]))
                {
                    return i;
                }
            }

            return -1;
        }

        [Fact]
        public async Task CancelFillsToolResultsForEveryCall()
        {
            var executor = new BlockingExecutor();
            IAgentSession session = await CreateSessionAsync(executor, ReadDefinitions());

            _api.EnqueueToolCalls(
                new ScriptedModelApi.ToolCallScript
                {
                    Id = "call_a",
                    Name = "read",
                    ArgumentsJson = "{\"path\":\"a.txt\"}"
                },
                new ScriptedModelApi.ToolCallScript
                {
                    Id = "call_b",
                    Name = "read",
                    ArgumentsJson = "{\"path\":\"b.txt\"}"
                });

            AgentRun run = await session.SendAsync(TextInput("慢慢来"), AgentSendMode.Queue, CancellationToken.None);
            await WaitForAsync(
                () => executor.Entered >= 1,
                TimeSpan.FromSeconds(5),
                () => "state=" + session.State
                    + ";entered=" + executor.Entered
                    + ";msgs=" + session.Snapshot().Messages.Count
                    + ";error=" + (session.Snapshot().LastError == null
                        ? "-"
                        : session.Snapshot().LastError.Message));

            await session.CancelAsync(true, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            AgentMessage[] toolResults = session.Snapshot().Messages
                .Where(m => m.Role == AgentMessageRole.ToolResult)
                .ToArray();

            Assert.Equal(2, toolResults.Length);
            Assert.Equal(new[] { "call_a", "call_b" }, toolResults.Select(m => m.ToolCallId).ToArray());
            Assert.All(toolResults, m => Assert.True(m.IsError));
        }

        [Fact]
        public async Task ToolTimeoutBecomesResultAndRunContinues()
        {
            var executor = new SlowHonoringExecutor();
            IAgentSession session = await CreateSessionAsync(executor, new TimeoutDefinitions(50));

            _api.EnqueueToolCalls(new ScriptedModelApi.ToolCallScript
            {
                Id = "call_slow",
                Name = "read",
                ArgumentsJson = "{\"path\":\"a.txt\"}"
            });
            _api.EnqueueText("工具超时了，我换一种办法。");

            AgentRun run = await session.SendAsync(TextInput("读一下"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            ToolExecution execution = Assert.Single(session.Snapshot().ToolExecutions);
            Assert.Equal(ToolResultStatus.Failed, execution.Result.Status);
            Assert.Equal("tool_timeout", execution.Result.ErrorCode);
            Assert.Contains("超过 50 ms", execution.Result.Content);

            // 超时是工具结果，不是会话取消：下一轮照样跑完。
            Assert.Equal("工具超时了，我换一种办法。", session.Snapshot().Messages.Last().GetText());
        }

        [Fact]
        public async Task ActiveGoalCountsOneRoundPerUserTurn()
        {
            var goals = new SessionGoalState();
            Assert.True(goals.Create("完成对齐", null).IsSuccess);

            var executor = new ImmediateExecutor();
            IAgentSession session = await CreateSessionAsync(executor, ReadDefinitions(), goals);

            _api.EnqueueText("第一版回答");
            AgentRun run = await session.SendAsync(TextInput("开始"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            Assert.Equal(1, goals.Current.RoundsStarted);

            // retry 重跑同一条用户消息，不应当再累加目标轮次。
            string assistantId = session.Snapshot().Messages.Last().Id;
            _api.EnqueueText("第二版回答");
            await session.RetryAsync(assistantId, CancellationToken.None);
            await WaitIdleAsync(session);

            Assert.Equal(1, goals.Current.RoundsStarted);
        }

        [Fact]
        public async Task ActiveGoalAutoContinuesUntilConsecutiveCap()
        {
            var goals = new SessionGoalState();
            Assert.True(goals.Create("完成对齐", 50).IsSuccess);

            var executor = new ImmediateExecutor();
            IAgentSession session = await CreateSessionAsync(
                executor,
                ReadDefinitions(),
                goals,
                true,
                2);

            _api.EnqueueText("第一轮回答");
            _api.EnqueueText("自动续跑一");
            _api.EnqueueText("自动续跑二");
            _api.EnqueueText("多余的回答");

            AgentRun run = await session.SendAsync(TextInput("开始"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitForAsync(
                () => goals.Current.RoundsStarted >= 3,
                TimeSpan.FromSeconds(10),
                () => "rounds=" + goals.Current.RoundsStarted);
            await WaitIdleAsync(session);

            Assert.Equal(3, goals.Current.RoundsStarted);
            List<AgentMessage> messages = session.Snapshot().Messages;
            Assert.Equal(3, messages.Count(m => m.Role == AgentMessageRole.User));
            Assert.Equal(3, messages.Count(m => m.Role == AgentMessageRole.Assistant));
            Assert.Contains(messages, m => m.GetText().Contains("继续推进目标"));
            Assert.Equal(1, _api.Remaining);
        }

        [Fact]
        public async Task GoalContinuationStopsWhenGoalIsNotActive()
        {
            var goals = new SessionGoalState();
            GoalMutationResult created = goals.Create("目标", 50);
            Assert.True(goals.Update(created.Goal.Id, 1, "pause", null, null, null).IsSuccess);

            var executor = new ImmediateExecutor();
            IAgentSession session = await CreateSessionAsync(
                executor,
                ReadDefinitions(),
                goals,
                true,
                8);

            _api.EnqueueText("暂停后的回答");
            _api.EnqueueText("不该被消费的回答");

            AgentRun run = await session.SendAsync(TextInput("开始"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            Assert.Equal(0, goals.Current.RoundsStarted);
            Assert.Equal(1, _api.Remaining);
        }

        [Fact]
        public async Task GoalContinuationRespectsGoalRoundBudget()
        {
            var goals = new SessionGoalState();
            Assert.True(goals.Create("只允许一轮", 1).IsSuccess);

            var executor = new ImmediateExecutor();
            IAgentSession session = await CreateSessionAsync(
                executor,
                ReadDefinitions(),
                goals,
                true,
                8);

            _api.EnqueueText("唯一一轮");
            _api.EnqueueText("不该被消费的回答");

            AgentRun run = await session.SendAsync(TextInput("开始"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            Assert.Equal(1, goals.Current.RoundsStarted);
            Assert.Equal(1, _api.Remaining);
        }

        [Fact]
        public async Task GoalContinuationIsOffByDefault()
        {
            var goals = new SessionGoalState();
            Assert.True(goals.Create("目标", 50).IsSuccess);

            var executor = new ImmediateExecutor();
            IAgentSession session = await CreateSessionAsync(executor, ReadDefinitions(), goals);

            _api.EnqueueText("只有这一轮");
            _api.EnqueueText("不该被消费的回答");

            AgentRun run = await session.SendAsync(TextInput("开始"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            Assert.Equal(1, goals.Current.RoundsStarted);
            Assert.Equal(1, _api.Remaining);
        }

        [Fact]
        public async Task ToolContextReadsApprovalPolicyPerCall()
        {
            ToolApprovalPolicy current = ToolApprovalPolicy.Ask;
            var executor = new PolicyRecordingExecutor();
            IAgentSession session = await CreateSessionAsync(
                executor,
                ReadDefinitions(),
                approvalPolicyProvider: () => current);

            _api.EnqueueToolCalls(new ScriptedModelApi.ToolCallScript
            {
                Id = "call_a",
                Name = "read",
                ArgumentsJson = "{\"path\":\"a.txt\"}"
            });
            _api.EnqueueText("第一轮完成。");
            AgentRun run = await session.SendAsync(TextInput("读 a"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            // 设置页把“每次询问”改成“从不询问”后，下一次工具调用立刻用新策略。
            current = ToolApprovalPolicy.Never;
            _api.EnqueueToolCalls(new ScriptedModelApi.ToolCallScript
            {
                Id = "call_b",
                Name = "read",
                ArgumentsJson = "{\"path\":\"b.txt\"}"
            });
            _api.EnqueueText("第二轮完成。");
            run = await session.SendAsync(TextInput("读 b"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            Assert.Equal(
                new[] { ToolApprovalPolicy.Ask, ToolApprovalPolicy.Never },
                executor.Policies);
        }

        [Fact]
        public async Task GoalContinuationProviderOverridesSnapshot()
        {
            var goals = new SessionGoalState();
            Assert.True(goals.Create("目标", 50).IsSuccess);

            var executor = new ImmediateExecutor();
            // 快照是关闭的，provider 打开：每次判断续跑都读 provider。
            IAgentSession session = await CreateSessionAsync(
                executor,
                ReadDefinitions(),
                goals,
                false,
                1,
                null,
                () => true);

            _api.EnqueueText("第一轮回答");
            _api.EnqueueText("自动续跑一");
            _api.EnqueueText("多余的回答");

            AgentRun run = await session.SendAsync(TextInput("开始"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitForAsync(
                () => goals.Current.RoundsStarted == 2,
                TimeSpan.FromSeconds(5),
                () => "目标续跑没有发生。");
            await WaitIdleAsync(session);

            Assert.Equal(2, session.Snapshot().Messages.Count(m => m.Role == AgentMessageRole.User));
            Assert.Equal(1, _api.Remaining);
        }

        [Fact]
        public async Task PlanModeTogglesAndPublishesEvent()
        {
            IAgentSession session = await CreateSessionAsync(new ImmediateExecutor(), ReadDefinitions());
            var sink = new CollectingSink();
            session.Subscribe(sink);

            Assert.False(session.PlanMode);

            session.SetPlanMode(true);
            Assert.True(session.PlanMode);
            Assert.True(session.Snapshot().PlanMode);

            // 重复设置不发事件。
            session.SetPlanMode(true);
            session.SetPlanMode(false);
            Assert.False(session.PlanMode);

            PlanModeChangedEvent[] events = sink.Events.OfType<PlanModeChangedEvent>().ToArray();
            Assert.Equal(2, events.Length);
            Assert.True(events[0].Active);
            Assert.False(events[1].Active);
        }

        [Fact]
        public async Task RuntimeContextCarriesPlanModeState()
        {
            IAgentSession session = await CreateSessionAsync(new ImmediateExecutor(), new ReadWriteDefinitions());
            session.SetPlanMode(true);

            _api.EnqueueText("计划模式回答。");
            AgentRun run = await session.SendAsync(TextInput("先调研"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            // 模式与计划说明现在走 runtime-context 快照，不再改写系统提示。
            string prompt = _api.LastRequest.SystemPrompt;
            Assert.DoesNotContain("<plan-mode>", prompt);
            string context = JoinRequestText(_api.LastRequest);
            Assert.Contains("计划模式：你现在只能读、不能写", context);
            Assert.Contains("这是计划模式的限制，不是工具缺失", context);
            Assert.Contains("exit_plan_mode", context);
            Assert.Contains("不要声称已经写入", context);
            Assert.Contains("- read:", prompt);
            Assert.DoesNotContain("- write:", prompt);
        }

        [Fact]
        public async Task RuntimeContextReportsPolicySectionsWithoutToolInventory()
        {
            IAgentSession session = await CreateSessionAsync(new ImmediateExecutor(), new ReadWriteDefinitions());

            _api.EnqueueText("普通模式回答。");
            AgentRun run = await session.SendAsync(TextInput("开始"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            string prompt = _api.LastRequest.SystemPrompt;
            Assert.DoesNotContain("<state>", prompt);
            Assert.DoesNotContain("<plan-mode>", prompt);
            Assert.Contains("- write:", prompt);

            // 快照描述“在哪执行 / 能改哪里 / 会不会停下来等人”，不再盘点工具数量。
            string context = JoinRequestText(_api.LastRequest);
            Assert.Contains("当前工作目录：", context);
            Assert.Contains("文件策略：workspace-write", context);
            Assert.Contains("审批策略：", context);
            Assert.DoesNotContain("可用工具", context);
            Assert.DoesNotContain("计划模式：", context);
        }

        /// <summary>把请求里所有消息正文拼起来，便于断言“模型实际看到了什么”。</summary>
        private static string JoinRequestText(LlmRequest request)
        {
            var builder = new System.Text.StringBuilder();
            foreach (LlmMessage message in request.Messages)
            {
                builder.AppendLine(message.GetPlainText());
            }

            return builder.ToString();
        }

        [Fact]
        public async Task ToolFailureAppendsNextStepGuidance()
        {
            IAgentSession session = await CreateSessionAsync(
                new FailingExecutor("timeout", "抓取超时（20 秒）。"),
                ReadDefinitions());

            _api.EnqueueToolCalls(new ScriptedModelApi.ToolCallScript
            {
                Id = "call_web",
                Name = "web_search",
                ArgumentsJson = "{\"query\":\"powershell\"}"
            });
            _api.EnqueueText("换个办法继续。");

            AgentRun run = await session.SendAsync(TextInput("搜一下"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            AgentMessage tool = session.Snapshot().Messages.First(m => m.Role == AgentMessageRole.ToolResult);
            string content = tool.GetText();
            Assert.Contains("[下一步建议]", content);
            Assert.Contains("web_fetch", content);
        }

        [Fact]
        public async Task RepeatedIdenticalFailureIsEscalated()
        {
            IAgentSession session = await CreateSessionAsync(
                new FailingExecutor("timeout", "抓取超时（20 秒）。"),
                ReadDefinitions());

            // 同一步里原样重试一次：第二次要明确提示“已连续失败 2 次”。
            _api.EnqueueToolCalls(
                new ScriptedModelApi.ToolCallScript
                {
                    Id = "call_1",
                    Name = "web_search",
                    ArgumentsJson = "{\"query\":\"powershell\"}"
                },
                new ScriptedModelApi.ToolCallScript
                {
                    Id = "call_2",
                    Name = "web_search",
                    ArgumentsJson = "{\"query\":\"powershell\"}"
                });
            _api.EnqueueText("停止重试。");

            AgentRun run = await session.SendAsync(TextInput("搜两次"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            AgentMessage[] tools = session.Snapshot().Messages
                .Where(m => m.Role == AgentMessageRole.ToolResult)
                .ToArray();
            Assert.Equal(2, tools.Length);
            Assert.DoesNotContain("连续失败 2 次", tools[0].GetText());
            Assert.Contains("连续失败 2 次", tools[1].GetText());
        }

        [Fact]
        public async Task ToolCatalogRefreshesAfterLeavingPlanMode()
        {
            var executor = new PlanExitingExecutor();
            IAgentSession session = await CreateSessionAsync(executor, new ReadWriteDefinitions());
            executor.Session = session;

            session.SetPlanMode(true);
            _api.EnqueueToolCalls(new ScriptedModelApi.ToolCallScript
            {
                Id = "call_1",
                Name = "read",
                ArgumentsJson = "{\"path\":\"a.txt\"}"
            });
            _api.EnqueueText("已退出计划模式，继续执行。");

            AgentRun run = await session.SendAsync(TextInput("先调研"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            LlmRequest[] requests = _api.Requests.ToArray();
            Assert.Equal(2, requests.Length);
            Assert.DoesNotContain(
                requests[0].Tools ?? new List<ToolDeclaration>(),
                t => t.Name == "write");
            Assert.Contains(
                requests[1].Tools ?? new List<ToolDeclaration>(),
                t => t.Name == "write");

            // 计划模式在同一轮里被退出：第二步的请求要追加一份“取代”快照，
            // 而不是改写系统提示，也不是重复一份旧状态。
            Assert.Equal(1, CountRuntimeContextMessages(requests[0]));
            Assert.Contains("计划模式：你现在只能读、不能写", JoinRequestText(requests[0]));
            Assert.Equal(2, CountRuntimeContextMessages(requests[1]));
            string superseding = LastRuntimeContextMessage(requests[1]);
            Assert.Contains("取代先前的快照", superseding);
            Assert.Contains("文件策略：workspace-write", superseding);
            Assert.DoesNotContain("计划模式：", superseding);
        }

        [Fact]
        public async Task RuntimeContextIsNotRepeatedWhenNothingChanges()
        {
            IAgentSession session = await CreateSessionAsync(new ImmediateExecutor(), ReadDefinitions());

            _api.EnqueueToolCalls(new ScriptedModelApi.ToolCallScript
            {
                Id = "call_1",
                Name = "read",
                ArgumentsJson = "{\"path\":\"a.txt\"}"
            });
            _api.EnqueueText("读完了。");

            AgentRun run = await session.SendAsync(TextInput("读文件"), AgentSendMode.Queue, CancellationToken.None);
            await WaitAsync(run.Completion);
            await WaitIdleAsync(session);

            LlmRequest[] requests = _api.Requests.ToArray();
            Assert.Equal(2, requests.Length);
            Assert.Equal(1, CountRuntimeContextMessages(requests[0]));
            Assert.Equal(1, CountRuntimeContextMessages(requests[1]));

            // 快照不是普通消息：消息流 / 快照里只有真正的对话。
            Assert.DoesNotContain(
                session.Snapshot().Messages,
                m => m.GetText().Contains("<system-reminder>"));
        }

        /// <summary>请求里运行时上下文消息的条数（按固定包装识别）。</summary>
        private static int CountRuntimeContextMessages(LlmRequest request)
        {
            return request.Messages.Count(
                m => m.Role == "user"
                    && m.GetPlainText().StartsWith("<system-reminder>", System.StringComparison.Ordinal));
        }

        private static string LastRuntimeContextMessage(LlmRequest request)
        {
            for (int i = request.Messages.Count - 1; i >= 0; i--)
            {
                LlmMessage message = request.Messages[i];
                if (message.Role == "user"
                    && message.GetPlainText().StartsWith("<system-reminder>", System.StringComparison.Ordinal))
                {
                    return message.GetPlainText();
                }
            }

            return string.Empty;
        }

        private async Task<IAgentSession> CreateSessionAsync(
            IToolExecutor executor,
            IToolDefinitionProvider definitions,
            ISessionGoalState goals = null,
            bool goalContinuation = false,
            int maxGoalContinuationRounds = 0,
            Func<ToolApprovalPolicy> approvalPolicyProvider = null,
            Func<bool> goalContinuationProvider = null)
        {
            _services.Tools = executor;
            _services.ToolDefinitions = definitions;
            _services.SandboxFactory = root => new WorkspacePathSandbox(root, new FileSystemPathProbe());

            return await _runtime.GetOrCreateAsync(
                new AgentSessionOptions
                {
                    SessionId = "s_" + Guid.NewGuid().ToString("N").Substring(0, 8),
                    WorkspaceId = "w1",
                    WorkspaceRoot = _workspace,
                    SystemPrompt = "你是测试助手。",
                    ProviderId = "p",
                    ModelId = "m",
                    HistoryLimit = 50,
                    AutoTitle = false,
                    MaxParallelToolCalls = 4,
                    Goals = goals,
                    GoalContinuation = goalContinuation,
                    MaxGoalContinuationRounds = maxGoalContinuationRounds,
                    ApprovalPolicyProvider = approvalPolicyProvider,
                    GoalContinuationProvider = goalContinuationProvider
                },
                CancellationToken.None);
        }

        private static IToolDefinitionProvider ReadDefinitions()
        {
            return new StaticDefinitions();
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

        private static async Task WaitForAsync(
            Func<bool> condition,
            TimeSpan timeout,
            Func<string> diagnostics = null)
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

            Assert.True(condition(), "等待条件超时。" + (diagnostics == null ? string.Empty : diagnostics()));
        }

        private sealed class StaticDefinitions : IToolDefinitionProvider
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

        private sealed class ReadWriteDefinitions : IToolDefinitionProvider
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
                    },
                    new ToolDefinition
                    {
                        Name = "write",
                        Description = "写入文件",
                        ParametersJson = "{\"type\":\"object\",\"properties\":{\"path\":{\"type\":\"string\"},\"content\":{\"type\":\"string\"}},\"required\":[\"path\",\"content\"]}",
                        PromptSnippet = "写入文件",
                        Risk = ToolRisk.High
                    }
                };
            }
        }

        private sealed class PlanExitingExecutor : IToolExecutor
        {
            public IAgentSession Session { get; set; }

            public Task<ToolExecution> ExecuteAsync(
                ToolCall call,
                ToolContext context,
                CancellationToken cancellationToken)
            {
                // 模拟 exit_plan_mode 获批：上一步的工具执行后退出计划模式。
                if (Session != null)
                {
                    Session.SetPlanMode(false);
                }

                return Task.FromResult(new ToolExecution
                {
                    Call = call,
                    Risk = ToolRisk.Low,
                    Decision = ToolExecutionDecision.Auto,
                    Result = ToolResult.Success(call, "读到了", call.Name, true, false)
                });
            }
        }

        private sealed class FailingExecutor : IToolExecutor
        {
            private readonly string _code;
            private readonly string _message;

            public FailingExecutor(string code, string message)
            {
                _code = code;
                _message = message;
            }

            public Task<ToolExecution> ExecuteAsync(
                ToolCall call,
                ToolContext context,
                CancellationToken cancellationToken)
            {
                return Task.FromResult(new ToolExecution
                {
                    Call = call,
                    Risk = ToolRisk.Low,
                    Decision = ToolExecutionDecision.Auto,
                    Result = ToolResult.Failure(call, ToolResultStatus.Failed, _code, _message)
                });
            }
        }

        private sealed class TimeoutDefinitions : IToolDefinitionProvider
        {
            private readonly int _timeoutMs;

            public TimeoutDefinitions(int timeoutMs)
            {
                _timeoutMs = timeoutMs;
            }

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
                        ExecutionMode = ToolExecutionMode.Parallel,
                        TimeoutMs = _timeoutMs
                    }
                };
            }
        }

        private sealed class SlowHonoringExecutor : IToolExecutor
        {
            public async Task<ToolExecution> ExecuteAsync(
                ToolCall call,
                ToolContext context,
                CancellationToken cancellationToken)
            {
                await Task.Delay(5000, cancellationToken);
                return new ToolExecution
                {
                    Call = call,
                    Risk = ToolRisk.Low,
                    Decision = ToolExecutionDecision.Auto,
                    Result = ToolResult.Success(call, "太慢了", call.Name, true, false)
                };
            }
        }

        private sealed class PolicyRecordingExecutor : IToolExecutor
        {
            private readonly object _gate = new object();
            private readonly List<ToolApprovalPolicy> _policies = new List<ToolApprovalPolicy>();

            public ToolApprovalPolicy[] Policies
            {
                get
                {
                    lock (_gate)
                    {
                        return _policies.ToArray();
                    }
                }
            }

            public Task<ToolExecution> ExecuteAsync(
                ToolCall call,
                ToolContext context,
                CancellationToken cancellationToken)
            {
                lock (_gate)
                {
                    _policies.Add(context.ApprovalPolicy);
                }

                return Task.FromResult(new ToolExecution
                {
                    Call = call,
                    Risk = ToolRisk.Low,
                    Decision = ToolExecutionDecision.Auto,
                    Result = ToolResult.Success(call, "读到了", call.Name, true, false)
                });
            }
        }

        private sealed class ImmediateExecutor : IToolExecutor
        {
            public Task<ToolExecution> ExecuteAsync(
                ToolCall call,
                ToolContext context,
                CancellationToken cancellationToken)
            {
                return Task.FromResult(new ToolExecution
                {
                    Call = call,
                    Risk = ToolRisk.Low,
                    Decision = ToolExecutionDecision.Auto,
                    Result = ToolResult.Success(call, "读到了", call.Name, true, false)
                });
            }
        }

        /// <summary>只数执行了几次：用来证明被截断的工具调用没有真的跑。</summary>
        private sealed class CountingExecutor : IToolExecutor
        {
            private int _executed;

            public int Executed
            {
                get { return Volatile.Read(ref _executed); }
            }

            public Task<ToolExecution> ExecuteAsync(
                ToolCall call,
                ToolContext context,
                CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _executed);
                return Task.FromResult(new ToolExecution
                {
                    Call = call,
                    Risk = ToolRisk.Low,
                    Decision = ToolExecutionDecision.Auto,
                    Result = ToolResult.Success(call, "读到了", call.Name, true, false)
                });
            }
        }

        private sealed class ConcurrentExecutor : IToolExecutor, IToolConcurrencyPolicy
        {
            private int _inFlight;

            public int MaxConcurrency { get; private set; }

            /// <summary>运行时并发裁决的返回值；默认独占，测试按需覆盖。</summary>
            public ToolConcurrency Concurrency { get; set; } = ToolConcurrency.Exclusive;

            public ToolConcurrency Resolve(ToolCall call, ToolContext context)
            {
                return Concurrency;
            }

            public async Task<ToolExecution> ExecuteAsync(
                ToolCall call,
                ToolContext context,
                CancellationToken cancellationToken)
            {
                int current = Interlocked.Increment(ref _inFlight);
                if (current > MaxConcurrency)
                {
                    MaxConcurrency = current;
                }

                try
                {
                    // 第一个调用故意慢，第二个快：完成顺序与模型顺序相反。
                    await Task.Delay(call.Id == "call_a" ? 120 : 10, cancellationToken);
                }
                finally
                {
                    Interlocked.Decrement(ref _inFlight);
                }

                return new ToolExecution
                {
                    Call = call,
                    Risk = ToolRisk.Low,
                    Decision = ToolExecutionDecision.Auto,
                    Result = ToolResult.Success(call, "内容 " + call.Id, call.Name, true, false)
                };
            }
        }

        private sealed class GatedExecutor : IToolExecutor
        {
            private readonly TaskCompletionSource<object> _gate = new TaskCompletionSource<object>();
            private int _entered;

            public int Entered
            {
                get { return Volatile.Read(ref _entered); }
            }

            public void Release()
            {
                _gate.TrySetResult(null);
            }

            public async Task<ToolExecution> ExecuteAsync(
                ToolCall call,
                ToolContext context,
                CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _entered);
                await _gate.Task;
                cancellationToken.ThrowIfCancellationRequested();

                return new ToolExecution
                {
                    Call = call,
                    Risk = ToolRisk.Low,
                    Decision = ToolExecutionDecision.Auto,
                    Result = ToolResult.Success(call, "读到了", call.Name, true, false)
                };
            }
        }

        private sealed class BlockingExecutor : IToolExecutor
        {
            private int _entered;

            public int Entered
            {
                get { return Volatile.Read(ref _entered); }
            }

            public async Task<ToolExecution> ExecuteAsync(
                ToolCall call,
                ToolContext context,
                CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _entered);
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return null;
            }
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

            public void OnOverflow()
            {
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
    }
}
