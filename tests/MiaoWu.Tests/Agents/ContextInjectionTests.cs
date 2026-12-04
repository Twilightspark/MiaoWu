using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Abstractions;
using MiaoWu.Core.Agents;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.Context;
using MiaoWu.Core.Conversations;
using MiaoWu.Core.Errors;
using MiaoWu.Core.Models;
using MiaoWu.Core.Settings;
using MiaoWu.Infrastructure;
using MiaoWu.Infrastructure.Conversations;
using MiaoWu.Infrastructure.Providers;
using MiaoWu.Tests.TestSupport;
using Xunit;

namespace MiaoWu.Tests.Agents
{
    /// <summary>time-context 的定时与格式：第一次必注入，之后按间隔刷新。</summary>
    public sealed class TimeContextInjectorTests
    {
        private static TimeZoneInfo FixedZone()
        {
            return TimeZoneInfo.CreateCustomTimeZone("Test/Zone", TimeSpan.FromHours(8), "Test", "Test");
        }

        [Fact]
        public void InjectsOnFirstStepAndThenOnlyAfterInterval()
        {
            var settings = new ContextSettings
            {
                TimeContextEnabled = true,
                TimeContextIntervalMinutes = 10
            };
            var injector = new TimeContextInjector(() => settings, FixedZone);
            var memory = new ContextInjectionMemory();
            DateTimeOffset now = new DateTimeOffset(2026, 12, 2, 11, 0, 0, TimeSpan.Zero);
            var request = new ContextInjectionRequest
            {
                SessionId = "s1",
                Now = now,
                LastModelVisibleAt = now.AddMinutes(-5)
            };

            Assert.True(injector.IsDue(request, memory));
            ContextInjection injection = injector.Build(request, memory);
            Assert.NotNull(injection);
            Assert.Contains("<time-context>", injection.Text);
            Assert.Contains("2026-12-02T19:00:00+08:00", injection.Text);
            Assert.Contains("Test/Zone", injection.Text);
            Assert.Contains("5 分", injection.Text);

            injector.Record(request, memory);
            Assert.False(injector.IsDue(new ContextInjectionRequest
            {
                SessionId = "s1",
                Now = now.AddMinutes(9),
                LastModelVisibleAt = now
            }, memory));

            Assert.True(injector.IsDue(new ContextInjectionRequest
            {
                SessionId = "s1",
                Now = now.AddMinutes(11),
                LastModelVisibleAt = now
            }, memory));
        }

        [Fact]
        public void IntervalZeroInjectsEveryEligibleStep()
        {
            var settings = new ContextSettings
            {
                TimeContextEnabled = true,
                TimeContextIntervalMinutes = 0
            };
            var injector = new TimeContextInjector(() => settings, FixedZone);
            var memory = new ContextInjectionMemory();
            var request = new ContextInjectionRequest
            {
                SessionId = "s1",
                Now = DateTimeOffset.UtcNow
            };

            Assert.True(injector.IsDue(request, memory));
            injector.Record(request, memory);
            Assert.True(injector.IsDue(request, memory));
        }

        [Fact]
        public void DisabledSettingSuppressesTheReading()
        {
            var settings = new ContextSettings { TimeContextEnabled = false };
            var injector = new TimeContextInjector(() => settings, FixedZone);

            Assert.False(injector.IsDue(
                new ContextInjectionRequest { SessionId = "s1", Now = DateTimeOffset.UtcNow },
                new ContextInjectionMemory()));
        }

        [Theory]
        [InlineData(0, "0 秒")]
        [InlineData(45, "45 秒")]
        [InlineData(200, "3 分 20 秒")]
        [InlineData(600, "10 分")]
        [InlineData(3720, "1 小时 2 分")]
        public void FormatElapsedUsesCompactChineseUnits(int seconds, string expected)
        {
            Assert.Equal(expected, TimeContextInjector.FormatElapsed(TimeSpan.FromSeconds(seconds)));
        }

        [Fact]
        public void BackwardClockMovementClampsElapsedToZero()
        {
            var settings = new ContextSettings { TimeContextEnabled = true };
            var injector = new TimeContextInjector(() => settings, FixedZone);
            var memory = new ContextInjectionMemory();
            DateTimeOffset now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
            memory.SetLastInjectedAt("time-context", now.AddMinutes(5));

            ContextInjection injection = injector.Build(new ContextInjectionRequest
            {
                SessionId = "s1",
                Now = now
            }, memory);

            Assert.Contains("0 秒", injection.Text);
        }
    }

    /// <summary>40% 提醒每个 Epoch 只出现一次，压缩后可以重新出现。</summary>
    public sealed class ContextMonitorInjectorTests
    {
        [Fact]
        public void ReminderFiresOncePerEpoch()
        {
            var settings = new ContextSettings
            {
                ReminderEnabled = true,
                ReminderPercent = 40,
                AutoCompactPercent = 55
            };
            var injector = new ContextMonitorInjector(() => settings);
            var memory = new ContextInjectionMemory();
            var request = new ContextInjectionRequest
            {
                SessionId = "s1",
                Now = DateTimeOffset.UtcNow,
                UsedTokens = 410,
                WindowTokens = 1000,
                Epoch = 2
            };

            Assert.True(injector.IsDue(request, memory));
            ContextInjection injection = injector.Build(request, memory);
            Assert.Contains("used=41%", injection.Text);
            Assert.Contains("auto-compact=55%", injection.Text);
            Assert.Contains("epoch=2", injection.Text);
            Assert.Contains("不是用户消息", injection.Text);

            injector.Record(request, memory);
            Assert.False(injector.IsDue(request, memory));

            // 压缩后 Epoch 前进：新 Epoch 里 40% 提醒可以再出现一次。
            request.Epoch = 3;
            Assert.True(injector.IsDue(request, memory));
        }

        [Fact]
        public void BelowThresholdDoesNotFire()
        {
            var settings = new ContextSettings { ReminderEnabled = true, ReminderPercent = 40 };
            var injector = new ContextMonitorInjector(() => settings);
            var request = new ContextInjectionRequest
            {
                SessionId = "s1",
                UsedTokens = 399,
                WindowTokens = 1000,
                Epoch = 1
            };

            Assert.False(injector.IsDue(request, new ContextInjectionMemory()));
        }

        [Fact]
        public void PipelineWrapsInjectedBlocksAsSystemReminder()
        {
            var settings = new ContextSettings
            {
                TimeContextEnabled = true,
                TimeContextIntervalMinutes = 10,
                ReminderEnabled = true,
                ReminderPercent = 40
            };
            ContextInjectionPipeline pipeline = ContextInjectionPipeline.CreateDefault(
                () => settings,
                () => TimeZoneInfo.Utc);
            var request = new ContextInjectionRequest
            {
                SessionId = "s1",
                Now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero),
                LastModelVisibleAt = new DateTimeOffset(2026, 12, 2, 11, 58, 0, TimeSpan.Zero),
                UsedTokens = 450,
                WindowTokens = 1000,
                Epoch = 1
            };

            IReadOnlyList<ContextInjection> injections =
                pipeline.Collect(request, new ContextInjectionMemory());
            Assert.Equal(2, injections.Count);

            string text = ContextInjectionPipeline.RenderMessage(injections);
            Assert.Contains("<system-reminder>", text);
            Assert.Contains("<time-context>", text);
            Assert.Contains("<context-monitor>", text);
            Assert.Contains("不要直接回复它", text);
            Assert.EndsWith("</system-reminder>", text.TrimEnd());
        }
    }

    /// <summary>最近内容按完整轮次 / 工具对选择，不按字节硬切。</summary>
    public sealed class ContextBudgetTests
    {
        [Fact]
        public void SmallBudgetKeepsTheLatestUserTurnAndToolPair()
        {
            var history = new List<AgentMessage>
            {
                AgentMessage.CreateUser("u1", new string('a', 4000)),
                Assistant("a1", new string('b', 4000)),
                AgentMessage.CreateUser("u2", "当前问题"),
                AssistantWithToolCall("a2", "call_1"),
                AgentMessage.CreateToolResult("t1", "call_1", "read", new string('c', 4000), false, false, null)
            };

            int start = ContextBudget.SelectRecentStartIndex(history, 0, 1200);

            Assert.Equal(2, start);
            Assert.Equal("u2", history[start].Id);
        }

        [Fact]
        public void LatestUserIsKeptEvenWhenItAloneExceedsBudget()
        {
            var history = new List<AgentMessage>
            {
                AgentMessage.CreateUser("u1", "旧问题"),
                Assistant("a1", "旧回答"),
                AgentMessage.CreateUser("u2", new string('x', 8000))
            };

            int start = ContextBudget.SelectRecentStartIndex(history, 0, 100);

            Assert.Equal(2, start);
        }

        [Fact]
        public void CompactionStartIsRespectedAsTheLowerBound()
        {
            var history = new List<AgentMessage>
            {
                AgentMessage.CreateUser("u1", "旧问题"),
                Assistant("a1", "旧回答"),
                AgentMessage.CreateUser("u2", "新问题"),
                Assistant("a2", "新回答")
            };

            int start = ContextBudget.SelectRecentStartIndex(history, 2, 100000);

            Assert.Equal(2, start);
        }

        [Fact]
        public void ToolResultAndCallAreCountedNotJustPlainText()
        {
            AgentMessage message = AssistantWithToolCall("a1", "call_1");
            message.Blocks[0].ArgumentsJson = "{\"path\":\"README.md\"}";

            int tokens = ContextBudget.EstimateMessageTokens(message);

            Assert.True(tokens > 8);
        }

        private static AgentMessage Assistant(string id, string text)
        {
            AgentMessage message = AgentMessage.CreateAssistantPlaceholder(id, "p", "m");
            message.Status = AgentMessageStatus.Completed;
            message.Blocks.Add(new AgentContentBlock { Type = "text", Text = text });
            return message;
        }

        private static AgentMessage AssistantWithToolCall(string id, string callId)
        {
            AgentMessage message = AgentMessage.CreateAssistantPlaceholder(id, "p", "m");
            message.Status = AgentMessageStatus.Completed;
            message.Blocks.Add(new AgentContentBlock
            {
                Type = "toolCall",
                ToolCallId = callId,
                ToolName = "read",
                ArgumentsJson = "{}"
            });
            return message;
        }
    }

    /// <summary>七段摘要提示词、增量合并与硬约束提取。</summary>
    public sealed class ContextCompactionPromptTests
    {
        [Fact]
        public void PromptRequiresSevenSectionsAndMergesPreviousSummary()
        {
            var messages = new List<AgentMessage>
            {
                AgentMessage.CreateUser("u1", "把登录改完，不要动数据库。")
            };

            LlmRequest request = SessionCompactor.BuildRequest(
                messages,
                0,
                "s1",
                4096,
                "主系统提示",
                "## 目标\n旧目标");

            Assert.Equal("主系统提示", request.SystemPrompt);
            Assert.Single(request.Messages);
            string text = request.Messages[0].Content[0].Text;
            foreach (string section in new[]
            {
                "## 目标", "## 硬约束", "## 决策", "## 失败与坑",
                "## 产物", "## 未决问题", "## 下一步"
            })
            {
                Assert.Contains(section, text);
            }

            Assert.Contains("已有摘要", text);
            Assert.Contains("只做增 / 改", text);
            Assert.Contains("不要动数据库", text);
        }

        [Fact]
        public void MustKeepItemsArePassedToTheSummaryRequest()
        {
            LlmRequest request = SessionCompactor.BuildRequest(
                new List<AgentMessage> { AgentMessage.CreateUser("u1", "任务") },
                0,
                "s1",
                4096,
                "主系统提示",
                null,
                new[] { "不要动数据库。", "产物在 src/Auth。" });

            string text = request.Messages[0].Content[0].Text;
            Assert.Contains("必须逐字保留", text);
            Assert.Contains("- 不要动数据库。", text);
            Assert.Contains("- 产物在 src/Auth。", text);
        }

        [Fact]
        public void ExtractSectionKeepsHardConstraintsVerbatim()
        {
            string summary =
                "## 目标\n改登录。\n\n## 硬约束\n- 不要动数据库。\n- 只改 src/Auth。\n\n## 决策\n复用现有接口。";

            string constraints = SessionCompactor.ExtractSection(summary, "硬约束");

            Assert.Equal("- 不要动数据库。\n- 只改 src/Auth。", constraints);
            Assert.True(SessionCompactor.HasSection(summary, "决策"));
            Assert.Null(SessionCompactor.ExtractSection(summary, "产物"));
        }
    }

    /// <summary>request_compaction：只登记申请，返回受理 / 拒绝的结构化结果。</summary>
    public sealed class RequestCompactionToolTests
    {
        [Fact]
        public async Task AcceptedRequestReportsEpoch()
        {
            var tool = new MiaoWu.Infrastructure.Tools.RequestCompactionTool();
            var context = new MiaoWu.Core.Agents.Tools.ToolContext
            {
                Compaction = new FakeCompaction(CompactionRequestResult.Accept(3))
            };

            MiaoWu.Core.Agents.Tools.ToolResult result = await tool.ExecuteAsync(
                new MiaoWu.Core.Agents.Tools.ToolCall
                {
                    Id = "c1",
                    Name = MiaoWu.Core.Agents.Tools.ToolNames.RequestCompaction,
                    ArgumentsJson = "{\"reason\":\"phase_done\",\"keep_recent_tokens\":8000}"
                },
                context,
                CancellationToken.None);

            Assert.True(result.IsSuccess, result.Content);
            Assert.Contains("accepted=true", result.Content);
            Assert.Contains("epoch=3", result.Content);
            Assert.Equal("phase_done", ((FakeCompaction)context.Compaction).Reason);
            Assert.Equal(8000, ((FakeCompaction)context.Compaction).KeepRecentTokens);
        }

        [Fact]
        public async Task RejectedRequestExplainsWhy()
        {
            var tool = new MiaoWu.Infrastructure.Tools.RequestCompactionTool();
            var context = new MiaoWu.Core.Agents.Tools.ToolContext
            {
                Compaction = new FakeCompaction(
                    CompactionRequestResult.Reject("remaining work too small"))
            };

            MiaoWu.Core.Agents.Tools.ToolResult result = await tool.ExecuteAsync(
                new MiaoWu.Core.Agents.Tools.ToolCall
                {
                    Id = "c1",
                    Name = MiaoWu.Core.Agents.Tools.ToolNames.RequestCompaction,
                    ArgumentsJson = "{}"
                },
                context,
                CancellationToken.None);

            Assert.True(result.IsSuccess, result.Content);
            Assert.Contains("accepted=false", result.Content);
            Assert.Contains("remaining work too small", result.Content);
        }

        [Fact]
        public async Task UnknownReasonAndMissingHostAreRejected()
        {
            var tool = new MiaoWu.Infrastructure.Tools.RequestCompactionTool();

            MiaoWu.Core.Agents.Tools.ToolResult invalidReason = await tool.ExecuteAsync(
                new MiaoWu.Core.Agents.Tools.ToolCall
                {
                    Id = "c1",
                    Name = MiaoWu.Core.Agents.Tools.ToolNames.RequestCompaction,
                    ArgumentsJson = "{\"reason\":\"because\"}"
                },
                new MiaoWu.Core.Agents.Tools.ToolContext(),
                CancellationToken.None);
            Assert.Equal(
                MiaoWu.Core.Agents.Tools.ToolResultStatus.InvalidArguments,
                invalidReason.Status);

            MiaoWu.Core.Agents.Tools.ToolResult noHost = await tool.ExecuteAsync(
                new MiaoWu.Core.Agents.Tools.ToolCall
                {
                    Id = "c2",
                    Name = MiaoWu.Core.Agents.Tools.ToolNames.RequestCompaction,
                    ArgumentsJson = "{}"
                },
                new MiaoWu.Core.Agents.Tools.ToolContext(),
                CancellationToken.None);
            Assert.Equal(
                MiaoWu.Core.Agents.Tools.ToolResultStatus.Failed,
                noHost.Status);
            Assert.Equal("compaction_unavailable", noHost.ErrorCode);
        }

        private sealed class FakeCompaction : MiaoWu.Core.Agents.Tools.ISessionCompaction
        {
            private readonly CompactionRequestResult _result;

            public FakeCompaction(CompactionRequestResult result)
            {
                _result = result;
            }

            public string Reason { get; private set; }

            public int? KeepRecentTokens { get; private set; }

            public CompactionRequestResult RequestCompaction(
                string reason,
                int? keepRecentTokens,
                IReadOnlyList<string> mustKeep)
            {
                Reason = reason;
                KeepRecentTokens = keepRecentTokens;
                return _result;
            }
        }
    }

    /// <summary>
    /// 55% 自动深压：只在步骤边界执行，保留最近预算，压后请求只带最近内容 + 摘要。
    /// </summary>
    public sealed class AutoCompactionTests : IDisposable
    {
        private readonly string _workspace;
        private readonly WorkspaceConversationStore _store;
        private readonly ScriptedModelApi _api;
        private readonly TestClock _clock;
        private readonly AgentSessionServices _services;
        private readonly AgentRuntime _runtime;

        public AutoCompactionTests()
        {
            _workspace = Path.Combine(Path.GetTempPath(), "miaowu-auto-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_workspace);

            _clock = new TestClock(new DateTimeOffset(2026, 12, 2, 3, 0, 0, TimeSpan.Zero));
            _store = new WorkspaceConversationStore("w1", _workspace, _clock);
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
                ContextWindow = 32000,
                MaxOutputTokens = 8192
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
                Clock = _clock,
                ErrorClassifier = new AgentErrorClassifier(),
                Tools = new ImmediateExecutor(),
                ToolDefinitions = new ReadDefinitions(),
                SandboxFactory = root => new WorkspacePathSandbox(
                    root,
                    MiaoWu.Infrastructure.Tools.FileSystemPathProbe.Instance)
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
        public async Task CompactsAtStepBoundaryAndKeepsRecentTurns()
        {
            IAgentSession session = await _runtime.GetOrCreateAsync(
                new AgentSessionOptions
                {
                    SessionId = "s1",
                    WorkspaceId = "w1",
                    WorkspaceRoot = _workspace,
                    SystemPrompt = "你是测试助手。",
                    ProviderId = "p",
                    ModelId = "m",
                    HistoryLimit = 50,
                    AutoTitle = false,
                    Context = new ContextSettings
                    {
                        TimeContextEnabled = false,
                        ReminderEnabled = false,
                        AutoCompactEnabled = true,
                        AutoCompactPercent = 40,
                        RecentBudgetTokens = 1000
                    }
                },
                CancellationToken.None);

            string longQuestion = new string('a', 30000);
            _api.EnqueueText(new string('b', 30000));
            await SendAsync(session, longQuestion);

            // 第二轮第一步之前就会自动压缩：先给摘要响应，再给工具调用与最终答案。
            _api.EnqueueText(
                "## 目标\n验证自动压缩。\n## 硬约束\n- 保留最近内容。\n## 决策\n无。\n"
                + "## 失败与坑\n无。\n## 产物\n无。\n## 未决问题\n无。\n## 下一步\n继续。");
            _api.EnqueueToolCalls(new ScriptedModelApi.ToolCallScript
            {
                Id = "call_1",
                Name = "read",
                ArgumentsJson = "{\"path\":\"a.txt\"}"
            });
            _api.EnqueueText("继续完成了。");
            await SendAsync(session, "继续");

            AgentCompaction compaction = session.Snapshot().Compaction;
            Assert.NotNull(compaction);
            Assert.Equal(1, compaction.Epoch);
            Assert.Equal("auto", compaction.Reason);
            Assert.Equal(2, compaction.CoveredMessages);
            Assert.Contains("验证自动压缩", compaction.Summary);
            Assert.True(compaction.BeforeTokens > compaction.AfterTokens);

            // 请求顺序：自动压缩（本轮第一步之前）→ 工具调用 → 压缩后的下一步。
            LlmRequest[] requests = _api.Requests.ToArray();
            Assert.Equal(4, requests.Length);
            Assert.Contains("## 目标", requests[1].Messages[0].Content[0].Text);

            LlmRequest after = requests[3];
            Assert.Contains("会话摘要", after.SystemPrompt);
            Assert.Contains("验证自动压缩", after.SystemPrompt);
            Assert.DoesNotContain(
                after.Messages,
                message => (message.GetPlainText() ?? string.Empty).Contains(longQuestion));
            Assert.Equal("继续", after.Messages[0].GetPlainText());
        }

        private async Task SendAsync(IAgentSession session, string text)
        {
            AgentRun run = await session.SendAsync(
                new AgentInput
                {
                    ClientMessageId = "c_" + Guid.NewGuid().ToString("N"),
                    Blocks = new List<AgentContentBlock>
                    {
                        new AgentContentBlock { Type = "text", Text = text }
                    }
                },
                AgentSendMode.Queue,
                CancellationToken.None);
            await run.Completion;
            for (int i = 0; i < 300 && session.Snapshot().State != AgentSessionState.Idle; i++)
            {
                await Task.Delay(10);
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

        private sealed class ReadDefinitions : IToolDefinitionProvider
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

    /// <summary>
    /// 会话级注入：time-context 作为请求末尾的临时 user 消息出现，第二次同间隔不重复，
    /// 推进时钟后重新注入；它不写入会话历史。
    /// </summary>
    public sealed class ContextInjectionSessionTests : IDisposable
    {
        private readonly string _workspace;
        private readonly WorkspaceConversationStore _store;
        private readonly ScriptedModelApi _api;
        private readonly TestClock _clock;
        private readonly AgentRuntime _runtime;

        public ContextInjectionSessionTests()
        {
            _workspace = Path.Combine(Path.GetTempPath(), "miaowu-ctx-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_workspace);

            _clock = new TestClock(new DateTimeOffset(2026, 12, 2, 3, 0, 0, TimeSpan.Zero));
            _store = new WorkspaceConversationStore("w1", _workspace, _clock);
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
                ContextWindow = 200000,
                MaxOutputTokens = 1024
            });
            catalog.Providers.Add(provider);

            var registry = new ModelRegistry(
                catalog,
                new MemoryCredentialStore("p", "test-key"),
                new IModelApi[] { _api });

            var services = new AgentSessionServices
            {
                Models = registry,
                Store = _store,
                Logger = NullAgentLogger.Instance,
                Clock = _clock,
                ErrorClassifier = new AgentErrorClassifier()
            };

            _runtime = new AgentRuntime(services, new AgentRuntimeOptions());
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
        public async Task TimeContextIsInjectedAtTailAndNotPersisted()
        {
            IAgentSession session = await CreateSessionAsync("s1");

            await SendAsync(session, "第一个问题", "第一个回答");
            LlmRequest first = _api.LastRequest;
            Assert.NotNull(first);
            LlmMessage tail = first.Messages[first.Messages.Count - 1];
            Assert.Equal("user", tail.Role);
            Assert.Contains("<time-context>", tail.GetPlainText());
            Assert.Contains("时区策略", tail.GetPlainText());
            Assert.Equal(2, session.Snapshot().Messages.Count);

            // 10 分钟间隔内再发一轮：不重复注入。
            await SendAsync(session, "第二个问题", "第二个回答");
            LlmRequest second = _api.LastRequest;
            LlmMessage secondTail = second.Messages[second.Messages.Count - 1];
            Assert.Equal("第二个问题", secondTail.GetPlainText());

            // 推进时钟越过刷新间隔：下一次请求重新注入。
            _clock.Advance(TimeSpan.FromMinutes(11));
            await SendAsync(session, "第三个问题", "第三个回答");
            LlmRequest third = _api.LastRequest;
            Assert.Contains(
                "<time-context>",
                third.Messages[third.Messages.Count - 1].GetPlainText());

            Assert.Equal(6, session.Snapshot().Messages.Count);
            ConversationTranscript transcript = await _store.LoadAsync("s1", CancellationToken.None);
            Assert.Equal(6, transcript.Messages.Count);
            Assert.DoesNotContain(
                transcript.Messages,
                message => (message.GetText() ?? string.Empty).Contains("<time-context>"));
        }

        [Fact]
        public async Task InjectionSettingsRemainLiveAcrossRequests()
        {
            var settings = new ContextSettings
            {
                TimeContextEnabled = true,
                TimeContextIntervalMinutes = 10,
                ReminderEnabled = false,
                AutoCompactEnabled = false
            };
            IAgentSession session = await CreateSessionAsync("s1", () => settings);

            await SendAsync(session, "第一个问题", "第一个回答");
            Assert.Contains(
                "<time-context>",
                _api.LastRequest.Messages[_api.LastRequest.Messages.Count - 1].GetPlainText());

            settings.TimeContextEnabled = false;
            _clock.Advance(TimeSpan.FromMinutes(11));
            await SendAsync(session, "第二个问题", "第二个回答");
            Assert.Equal(
                "第二个问题",
                _api.LastRequest.Messages[_api.LastRequest.Messages.Count - 1].GetPlainText());
        }

        private async Task<IAgentSession> CreateSessionAsync(
            string id,
            Func<ContextSettings> provider = null)
        {
            var options = new AgentSessionOptions
            {
                SessionId = id,
                WorkspaceId = "w1",
                WorkspaceRoot = Path.GetTempPath(),
                SystemPrompt = "你是测试助手。",
                ProviderId = "p",
                ModelId = "m",
                HistoryLimit = 50,
                AutoTitle = false,
                Context = provider == null
                    ? new ContextSettings
                    {
                        TimeContextEnabled = true,
                        TimeContextIntervalMinutes = 10,
                        ReminderEnabled = false,
                        AutoCompactEnabled = false
                    }
                    : null,
                ContextProvider = provider
            };

            return await _runtime.GetOrCreateAsync(options, CancellationToken.None);
        }

        private async Task SendAsync(IAgentSession session, string question, string answer)
        {
            _api.EnqueueText(answer);
            AgentRun run = await session.SendAsync(
                new AgentInput
                {
                    ClientMessageId = "c_" + Guid.NewGuid().ToString("N"),
                    Blocks = new List<AgentContentBlock>
                    {
                        new AgentContentBlock { Type = "text", Text = question }
                    }
                },
                AgentSendMode.Queue,
                CancellationToken.None);
            await run.Completion;
            await WaitIdleAsync(session);
        }

        private static async Task WaitIdleAsync(IAgentSession session)
        {
            for (int i = 0; i < 200; i++)
            {
                if (session.Snapshot().State == AgentSessionState.Idle)
                {
                    return;
                }

                await Task.Delay(10);
            }

            // 轮询超时必须让用例失败：以前静默返回，会话卡住时后续断言会读到中间态。
            Assert.Fail("会话在 2 秒内没有回到 Idle。");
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
