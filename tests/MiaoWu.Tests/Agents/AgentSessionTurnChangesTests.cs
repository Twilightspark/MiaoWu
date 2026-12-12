using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Abstractions;
using MiaoWu.Core.Agents;
using MiaoWu.Core.Conversations;
using MiaoWu.Core.Models;
using MiaoWu.Core.Versions;
using MiaoWu.Infrastructure;
using MiaoWu.Infrastructure.Conversations;
using MiaoWu.Infrastructure.Providers;
using MiaoWu.Infrastructure.Tools;
using Xunit;

namespace MiaoWu.Tests.Agents
{
    /// <summary>
    /// 轮末改动统计的接线：轮号在没有版本历史时也要往前数，统计结果要发布事件、
    /// 进快照并落盘成 <c>turn.changes</c>。
    /// </summary>
    public sealed class AgentSessionTurnChangesTests : IDisposable
    {
        private readonly string _workspace;
        private readonly WorkspaceConversationStore _store;
        private readonly ScriptedModelApi _api;
        private readonly AgentRuntime _runtime;
        private readonly List<TurnChangesRequest> _requests = new List<TurnChangesRequest>();
        private TurnChanges _next;

        public AgentSessionTurnChangesTests()
        {
            _workspace = Path.Combine(Path.GetTempPath(), "miaowu-turn-" + Guid.NewGuid().ToString("N"));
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

            var services = new AgentSessionServices
            {
                Models = registry,
                Store = _store,
                Logger = NullAgentLogger.Instance,
                Clock = SystemClock.Instance,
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
        public async Task TurnNumberAdvancesWithoutVersionHistory()
        {
            _api.EnqueueText("第一轮。");
            _api.EnqueueText("第二轮。");

            IAgentSession session = await CreateSessionAsync("s_turn");
            await SendAsync(session, "第一问");
            await SendAsync(session, "第二问");
            await WaitUntilAsync(() => _requests.Count >= 2, "两轮统计没有都触发。");

            Assert.Equal(2, _requests.Count);
            Assert.Equal(1, _requests[0].Turn);
            Assert.Equal(2, _requests[1].Turn);
            Assert.Null(_requests[0].BaselineSnapshotId);
            Assert.Equal("s_turn", _requests[0].SessionId);
        }

        [Fact]
        public async Task RecordedChangesArePublishedSnapshottedAndPersisted()
        {
            _api.EnqueueText("改完了。");
            _next = Changes(1);

            IAgentSession session = await CreateSessionAsync("s_changes");
            var sink = new CollectingSink();
            session.Subscribe(sink);

            await SendAsync(session, "改一下");
            await WaitUntilAsync(
                () => sink.Snapshot().OfType<TurnChangesReadyEvent>().Any(),
                "没有发布改动事件。");

            TurnChangesReadyEvent ready = sink.Snapshot().OfType<TurnChangesReadyEvent>().LastOrDefault();
            Assert.NotNull(ready);
            Assert.Equal(1, ready.Changes.Turn);

            AgentSessionSnapshot snapshot = session.Snapshot();
            Assert.Single(snapshot.TurnChanges);
            Assert.Equal(3, snapshot.TurnChanges[0].Total);

            ConversationTranscript transcript = await WaitForTranscriptAsync("s_changes");
            Assert.True(transcript.TurnChanges.ContainsKey(1));
            Assert.Equal(3, transcript.TurnChanges[1].Total);
            Assert.Equal(2, transcript.Messages.Count);
        }

        [Fact]
        public async Task NoChangesMeansNoCard()
        {
            _api.EnqueueText("什么都没改。");
            _next = null;

            IAgentSession session = await CreateSessionAsync("s_none");
            var sink = new CollectingSink();
            session.Subscribe(sink);

            await SendAsync(session, "看一下");

            Assert.DoesNotContain(sink.Snapshot(), e => e is TurnChangesReadyEvent);
            Assert.Empty(session.Snapshot().TurnChanges);
        }

        private async Task<IAgentSession> CreateSessionAsync(string id)
        {
            AgentSessionOptions options = Options(id);
            return await _runtime.GetOrCreateAsync(options, CancellationToken.None);
        }

        private AgentSessionOptions Options(string id)
        {
            return new AgentSessionOptions
            {
                SessionId = id,
                WorkspaceId = "w1",
                WorkspaceRoot = _workspace,
                SystemPrompt = "你是测试助手。",
                ProviderId = "p",
                ModelId = "m",
                HistoryLimit = 50,
                AutoTitle = false,
                // 关键：没有 TurnCheckpointProvider，轮号也必须自增。
                TurnCheckpointProvider = null,
                TurnChangesRecorder = (request, token) =>
                {
                    _requests.Add(request);
                    return Task.FromResult(_next);
                }
            };
        }

        /// <summary>统计在 finally 里落盘，可能晚于会话空闲：轮询到条件成立为止。</summary>
        private async Task<ConversationTranscript> WaitForTranscriptAsync(string sessionId)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                ConversationTranscript transcript = await _store.LoadAsync(sessionId, CancellationToken.None);
                if (transcript.TurnChanges.ContainsKey(1))
                {
                    return transcript;
                }

                await Task.Delay(20);
            }

            return await _store.LoadAsync(sessionId, CancellationToken.None);
        }

        private static async Task WaitUntilAsync(Func<bool> condition, string message)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline && !condition())
            {
                await Task.Delay(20);
            }

            Assert.True(condition(), message);
        }

        private static async Task SendAsync(IAgentSession session, string text)        {
            AgentRun run = await session.SendAsync(
                new AgentInput
                {
                    ClientMessageId = "m_" + Guid.NewGuid().ToString("N").Substring(0, 8),
                    Blocks = new List<AgentContentBlock>
                    {
                        new AgentContentBlock { Type = "text", Text = text }
                    }
                },
                AgentSendMode.Queue,
                CancellationToken.None);

            Task completed = await Task.WhenAny(run.Completion, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.True(ReferenceEquals(completed, run.Completion), "等待运行超时。");
            await run.Completion;

            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
            {
                await session.WaitForIdleAsync(timeout.Token);
            }
        }

        private static TurnChanges Changes(int turn)
        {
            var changes = new TurnChanges
            {
                SessionId = "s_changes",
                Turn = turn,
                Status = TurnChangeStatus.Completed,
                Total = 3,
                Added = 12,
                Deleted = 4,
                At = DateTimeOffset.UtcNow
            };
            changes.Files.Add(new TurnChangedFile
            {
                Path = "a.txt",
                Display = "a.txt",
                Kind = VersionChangeKind.Modified,
                Added = 12,
                Deleted = 4
            });
            return changes;
        }

        private sealed class CollectingSink : IAgentEventSink
        {
            public List<AgentEvent> Events { get; } = new List<AgentEvent>();

            public void OnEvent(AgentEvent evt)
            {
                lock (Events)
                {
                    Events.Add(evt);
                }
            }

            /// <summary>
            /// 事件由会话线程追加；测试线程要枚举时先拿一份副本，否则会撞上
            /// “集合已修改”的竞态（全量测试并行时更容易触发）。
            /// </summary>
            public IReadOnlyList<AgentEvent> Snapshot()
            {
                lock (Events)
                {
                    return Events.ToArray();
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
    }
}
