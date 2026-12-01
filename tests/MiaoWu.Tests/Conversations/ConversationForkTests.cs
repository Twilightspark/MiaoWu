using System;
using System.IO;
using System.Threading;
using MiaoWu.Core.Agents;
using MiaoWu.Core.Conversations;
using MiaoWu.Core.Versions;
using MiaoWu.Infrastructure.Conversations;
using MiaoWu.Tests.TestSupport;
using MiaoWu.Tests.Versions;
using Xunit;

namespace MiaoWu.Tests.Conversations
{
    public sealed class ConversationForkTests : IDisposable
    {
        private const string WorkspaceId = "w_fork";

        private readonly string _workspace;
        private readonly TestClock _clock;
        private readonly WorkspaceConversationStore _store;

        public ConversationForkTests()
        {
            _workspace = Path.Combine(
                Path.GetTempPath(),
                "miaowu-fork-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_workspace);
            _clock = new TestClock(new DateTimeOffset(2026, 12, 1, 5, 0, 0, TimeSpan.Zero));
            _store = new WorkspaceConversationStore(WorkspaceId, _workspace, _clock);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(_workspace, true);
            }
            catch (Exception)
            {
            }
        }

        [Fact]
        public void TurnCheckpointBindsToFollowingUserMessage()
        {
            CreateSession("s_01");
            AppendCheckpoint("s_01", VersionTestWorkspace.FixedId(1), 1);
            AppendUser("s_01", "m_u1", "第一问");
            AppendAssistant("s_01", "m_a1", "第一答");
            AppendCheckpoint("s_01", VersionTestWorkspace.FixedId(2), 2);
            AppendUser("s_01", "m_u2", "第二问");
            AppendAssistant("s_01", "m_a2", "第二答");

            ConversationTranscript transcript = Load("s_01");

            Assert.Equal(2, transcript.TurnSnapshots.Count);
            Assert.Equal(VersionTestWorkspace.FixedId(1), transcript.TurnSnapshots["m_u1"]);
            Assert.Equal(VersionTestWorkspace.FixedId(2), transcript.TurnSnapshots["m_u2"]);
            Assert.Equal(4, transcript.MessageCount);
        }

        [Fact]
        public void ForkCopiesOnlyPrefixAndKeepsOriginal()
        {
            CreateSession("s_01");
            AppendUser("s_01", "m_u1", "第一问");
            AppendAssistant("s_01", "m_a1", "第一答");
            AppendUser("s_01", "m_u2", "第二问");
            AppendAssistant("s_01", "m_a2", "第二答");

            string forked = Fork("s_01", "m_u2", null);

            Assert.NotNull(forked);
            Assert.NotEqual("s_01", forked);

            ConversationTranscript branch = Load(forked);
            Assert.Equal(2, branch.Messages.Count);
            Assert.Equal("第一问", branch.Messages[0].GetText());
            Assert.Equal("第一答", branch.Messages[1].GetText());
            Assert.Equal("s_01", branch.ParentSessionId);
            Assert.Equal("m_u2", branch.ForkedFromMessageId);
            Assert.Equal("新会话 · 分支 1", branch.Title);
            Assert.Equal(4, Load("s_01").Messages.Count);

            ConversationIndexEntry entry = FindEntry(forked);
            Assert.Equal("s_01", entry.ParentSessionId);
            Assert.Equal("m_u2", entry.ForkedFromMessageId);
        }

        [Fact]
        public void ForkAtFirstQuestionProducesEmptyBranch()
        {
            CreateSession("s_01");
            AppendUser("s_01", "m_u1", "第一问");
            AppendAssistant("s_01", "m_a1", "第一答");

            string forked = Fork("s_01", "m_u1", "改个问法");

            ConversationTranscript branch = Load(forked);
            Assert.Empty(branch.Messages);
            Assert.Equal(0, branch.MessageCount);
            Assert.Equal("改个问法", branch.Title);
        }

        [Fact]
        public void ForkAtUnknownMessageReturnsNull()
        {
            CreateSession("s_01");
            AppendUser("s_01", "m_u1", "第一问");

            Assert.Null(Fork("s_01", "m_missing", null));
        }

        [Fact]
        public void ForkDropsCompactionThatCrossesTheBranchPoint()
        {
            CreateSession("s_01");
            AppendUser("s_01", "m_u1", "第一问");
            AppendAssistant("s_01", "m_a1", "第一答");
            AppendUser("s_01", "m_u2", "第二问");
            AppendAssistant("s_01", "m_a2", "第二答");
            _store.CompactAsync(
                "s_01",
                new AgentCompaction
                {
                    Summary = "旧摘要",
                    CoveredMessages = 4,
                    LastCoveredMessageId = "m_a2",
                    CompactedAt = _clock.UtcNow
                },
                None).GetAwaiter().GetResult();

            ConversationTranscript branch = Load(Fork("s_01", "m_u2", null));

            Assert.Null(branch.Compaction);
        }

        [Fact]
        public void ForkKeepsCompactionInsidePrefix()
        {
            CreateSession("s_01");
            AppendUser("s_01", "m_u1", "第一问");
            AppendAssistant("s_01", "m_a1", "第一答");
            AppendUser("s_01", "m_u2", "第二问");
            _store.CompactAsync(
                "s_01",
                new AgentCompaction
                {
                    Summary = "前缀摘要",
                    CoveredMessages = 1,
                    LastCoveredMessageId = "m_u1",
                    CompactedAt = _clock.UtcNow
                },
                None).GetAwaiter().GetResult();

            ConversationTranscript branch = Load(Fork("s_01", "m_u2", null));

            Assert.NotNull(branch.Compaction);
            Assert.Equal("前缀摘要", branch.Compaction.Summary);
        }

        [Fact]
        public void DeletingParentCascadesWholeSubtree()
        {
            CreateSession("s_01");
            AppendUser("s_01", "m_u1", "第一问");
            AppendAssistant("s_01", "m_a1", "第一答");
            AppendUser("s_01", "m_u2", "第二问");

            string child = Fork("s_01", "m_u2", null);
            AppendUser(child, "m_b1", "分支里的问");
            string grandchild = Fork(child, "m_b1", null);

            _store.DeleteAsync("s_01", None).GetAwaiter().GetResult();

            Assert.Null(Load("s_01"));
            Assert.Null(Load(child));
            Assert.Null(Load(grandchild));
            Assert.Empty(_store.LoadIndexAsync(None).GetAwaiter().GetResult().Sessions);
            Assert.False(File.Exists(SessionFile("s_01")));
            Assert.False(File.Exists(SessionFile(child)));
            Assert.False(File.Exists(SessionFile(grandchild)));
        }

        [Fact]
        public void DeletingOrphanBranchKeepsOthers()
        {
            CreateSession("s_01");
            AppendUser("s_01", "m_u1", "第一问");
            AppendUser("s_01", "m_u2", "第二问");
            string child = Fork("s_01", "m_u2", null);

            _store.DeleteAsync(child, None).GetAwaiter().GetResult();

            Assert.NotNull(Load("s_01"));
            Assert.Null(Load(child));
            Assert.Single(_store.LoadIndexAsync(None).GetAwaiter().GetResult().Sessions);
        }

        [Fact]
        public void ForkCanBeLoadedAfterIndexRebuild()
        {
            CreateSession("s_01");
            AppendUser("s_01", "m_u1", "第一问");
            AppendUser("s_01", "m_u2", "第二问");
            string child = Fork("s_01", "m_u2", null);

            string indexPath = Path.Combine(
                _workspace,
                ".miaowu",
                "sessions",
                "index.json");
            File.Delete(indexPath);

            ConversationIndex rebuilt = _store.LoadIndexAsync(None).GetAwaiter().GetResult();
            ConversationIndexEntry entry = null;
            foreach (ConversationIndexEntry candidate in rebuilt.Sessions)
            {
                if (candidate.SessionId == child)
                {
                    entry = candidate;
                }
            }

            Assert.NotNull(entry);
            Assert.Equal("s_01", entry.ParentSessionId);
            Assert.Equal(2, rebuilt.Sessions.Count);
        }

        private static readonly CancellationToken None = CancellationToken.None;

        private void CreateSession(string sessionId)
        {
            _store.CreateAsync(
                new ConversationDescriptor
                {
                    SessionId = sessionId,
                    WorkspaceId = WorkspaceId,
                    Title = "新会话"
                },
                None).GetAwaiter().GetResult();
        }

        private void AppendCheckpoint(string sessionId, string snapshotId, int turn)
        {
            _store.AppendTurnCheckpointAsync(
                sessionId,
                new TurnCheckpoint { SnapshotId = snapshotId, Turn = turn, At = _clock.UtcNow },
                None).GetAwaiter().GetResult();
        }

        private void AppendUser(string sessionId, string messageId, string text)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            _store.AppendMessageAsync(
                sessionId,
                AgentMessage.CreateUser(messageId, text),
                None).GetAwaiter().GetResult();
        }

        private void AppendAssistant(string sessionId, string messageId, string text)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            AgentMessage message = AgentMessage.CreateAssistantPlaceholder(
                messageId,
                "openai",
                "gpt-4o-mini");
            _store.AppendMessageAsync(sessionId, message, None).GetAwaiter().GetResult();
            message.Blocks.Add(new AgentContentBlock { Type = "text", Text = text });
            _store.CompleteMessageAsync(sessionId, message, None).GetAwaiter().GetResult();
        }

        private string Fork(string sessionId, string messageId, string title)
        {
            return _store.ForkAsync(sessionId, messageId, title, None).GetAwaiter().GetResult();
        }

        private ConversationTranscript Load(string sessionId)
        {
            return _store.LoadAsync(sessionId, None).GetAwaiter().GetResult();
        }

        private ConversationIndexEntry FindEntry(string sessionId)
        {
            foreach (ConversationIndexEntry entry in _store.LoadIndexAsync(None).GetAwaiter().GetResult().Sessions)
            {
                if (entry.SessionId == sessionId)
                {
                    return entry;
                }
            }

            return null;
        }

        private string SessionFile(string sessionId)
        {
            return Path.Combine(
                _workspace,
                ".miaowu",
                "sessions",
                sessionId + ".jsonl");
        }
    }
}
