using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using MiaoWu.Core.Agents;
using MiaoWu.Core.Agents.Subagents;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.Conversations;
using MiaoWu.Infrastructure.Conversations;
using MiaoWu.Tests.TestSupport;
using Xunit;

namespace MiaoWu.Tests.Conversations
{
    /// <summary>
    /// 子智能体的存储契约（docs/01 §16、§12.2）：<c>kind=subagent</c> 往返、
    /// <c>subagent.catalog</c> / <c>subagent.descriptor</c> / <c>subagent.policy</c> 三条记录的重放、
    /// 索引派生与重建，以及分叉不复制子树记录。
    /// </summary>
    public sealed class SubagentStoreTests : IDisposable
    {
        private const string WorkspaceId = "w_subagent";

        private readonly string _workspace;
        private readonly TestClock _clock;
        private readonly WorkspaceConversationStore _store;

        public SubagentStoreTests()
        {
            _workspace = Path.Combine(
                Path.GetTempPath(),
                "miaowu-subagent-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_workspace);
            _clock = new TestClock(new DateTimeOffset(2026, 12, 6, 4, 0, 0, TimeSpan.Zero));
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
        public void SubagentSessionDescriptorRoundTripsThroughJsonl()
        {
            CreateSession(
                "s_child",
                ConversationKind.Subagent,
                parent: "s_parent",
                name: "reviewer",
                depth: 1,
                mode: "fork",
                label: "审查 diff",
                seeded: true);

            ConversationTranscript transcript = Load("s_child");

            Assert.Equal(ConversationKind.Subagent, transcript.Kind);
            Assert.Equal("s_parent", transcript.SubagentParentSessionId);
            Assert.Equal("reviewer", transcript.SubagentName);
            Assert.Equal(1, transcript.SubagentDepth);
            Assert.Equal("fork", transcript.SubagentMode);
            Assert.True(transcript.IsSeeded, "fork 子级应带回 seeded=true。");
            Assert.Equal("审查 diff", transcript.SubagentLabel);
            // 子智能体的 parent 与分叉的 parent 是两件事，这里不能混进 ParentSessionId。
            Assert.Null(transcript.ParentSessionId);
            Assert.Null(transcript.ForkedFromMessageId);
        }

        [Fact]
        public void OldSessionWithoutKindReplaysAsRoot()
        {
            _store.EnsureCreated();
            string path = SessionFile("s_legacy");
            File.WriteAllText(
                path,
                "{\"v\":1,\"seq\":1,\"ts\":\"2026-12-06T04:00:00.000Z\",\"type\":\"session.created\","
                    + "\"title\":\"旧会话\",\"workspaceId\":\"w_subagent\"}\n",
                new UTF8Encoding(false));

            ConversationTranscript transcript = Load("s_legacy");

            Assert.NotNull(transcript);
            Assert.Equal(ConversationKind.Root, transcript.Kind);
            Assert.Null(transcript.SubagentParentSessionId);
            Assert.Null(transcript.SubagentName);
            Assert.Equal(0, transcript.SubagentDepth);
            Assert.Equal("旧会话", transcript.Title);
        }

        [Fact]
        public void CatalogReplayKeepsOrderAndDoesNotCountAsMessage()
        {
            CreateSession("s_parent");
            AppendUser("s_parent", "m_u1", "第一问");

            AppendCatalog("s_parent", Child("s_c3", "三号"));
            AppendCatalog("s_parent", Child("s_c1", "一号"));
            AppendCatalog("s_parent", Child("s_c2", "二号"));

            ConversationTranscript transcript = Load("s_parent");

            Assert.Equal(3, transcript.SubagentChildren.Count);
            Assert.Equal("s_c3", transcript.SubagentChildren[0].ChildSessionId);
            Assert.Equal("s_c1", transcript.SubagentChildren[1].ChildSessionId);
            Assert.Equal("s_c2", transcript.SubagentChildren[2].ChildSessionId);
            // catalog 只记成员关系，不占消息计数。
            Assert.Equal(1, transcript.MessageCount);
            Assert.Single(transcript.Messages);
        }

        [Fact]
        public void DuplicateCatalogEntryDoesNotCreateSecondMember()
        {
            CreateSession("s_parent");
            AppendCatalog("s_parent", Child("s_dup", "第一次"));
            AppendCatalog("s_parent", Child("s_dup", "第二次"));

            ConversationTranscript transcript = Load("s_parent");

            SubagentCatalogEntry entry = Assert.Single(transcript.SubagentChildren);
            Assert.Equal("s_dup", entry.ChildSessionId);
            Assert.Equal("第一次", entry.Label);
            Assert.Equal(0, transcript.MessageCount);
        }

        [Fact]
        public void DuplicateCatalogEntryCounterIsCorrectedOnReplay()
        {
            CreateSession("s_parent");
            AppendCatalog("s_parent", Child("s_dup", "第一次"));
            AppendCatalog("s_parent", Child("s_dup", "第二次"));

            // 追加时索引把每条 catalog 都算一次（同一 childId 也会 +1），
            // 重放会把派生计数按去重后的成员数纠正回来。
            Load("s_parent");
            ConversationIndexEntry entry = FindEntry("s_parent");

            Assert.NotNull(entry);
            Assert.Equal(1, entry.SubagentCount);
        }

        [Fact]
        public void ParentIndexSubagentCountGrowsWithCatalog()
        {
            CreateSession("s_parent");
            Assert.Equal(0, FindEntry("s_parent").SubagentCount);

            AppendCatalog("s_parent", Child("s_c1", "一号"));
            Assert.Equal(1, FindEntry("s_parent").SubagentCount);

            AppendCatalog("s_parent", Child("s_c2", "二号"));
            Assert.Equal(2, FindEntry("s_parent").SubagentCount);
        }

        [Fact]
        public void IndexExposesChildIdentity()
        {
            CreateSession("s_child");
            AppendDescriptor(
                "s_child",
                new SubagentDescriptor
                {
                    Mode = SubagentMode.Spawn,
                    Label = "审查 diff",
                    Name = "reviewer",
                    ParentSessionId = "s_parent",
                    Depth = 1
                });

            ConversationIndexEntry entry = FindEntry("s_child");

            Assert.NotNull(entry);
            Assert.Equal(ConversationKind.Subagent, entry.Kind);
            Assert.Equal("s_parent", entry.SubagentParentSessionId);
            Assert.Equal("reviewer", entry.SubagentName);
            Assert.Equal(1, entry.SubagentDepth);
            Assert.Equal("审查 diff", entry.SubagentLabel);
            // 子智能体不是分叉：分叉字段必须留空。
            Assert.Null(entry.ParentSessionId);
        }

        [Fact]
        public void DescriptorFirstRecordWins()
        {
            CreateSession("s_child");
            AppendDescriptor(
                "s_child",
                new SubagentDescriptor
                {
                    Mode = SubagentMode.Spawn,
                    Label = "第一条",
                    Name = "reviewer",
                    ParentSessionId = "s_parent",
                    Depth = 1,
                    AgentProvider = "openai",
                    AgentModel = "gpt-4o-mini",
                    AgentReasoningEffort = "high"
                });
            AppendDescriptor(
                "s_child",
                new SubagentDescriptor
                {
                    Mode = SubagentMode.Fork,
                    Label = "第二条",
                    Name = "checker",
                    ParentSessionId = "s_other",
                    Depth = 2
                });

            ConversationTranscript transcript = Load("s_child");

            Assert.NotNull(transcript.SubagentDescriptor);
            Assert.Equal("reviewer", transcript.SubagentDescriptor.Name);
            Assert.Equal("第一条", transcript.SubagentDescriptor.Label);
            Assert.Equal("s_parent", transcript.SubagentDescriptor.ParentSessionId);
            Assert.Equal(1, transcript.SubagentDescriptor.Depth);
            Assert.Equal(SubagentMode.Spawn, transcript.SubagentDescriptor.Mode);
            Assert.Equal("openai", transcript.SubagentDescriptor.AgentProvider);
            Assert.Equal("gpt-4o-mini", transcript.SubagentDescriptor.AgentModel);
            Assert.Equal("high", transcript.SubagentDescriptor.AgentReasoningEffort);
        }

        [Theory]
        [InlineData(PermissionMode.WorkspaceWrite, SubagentDelegatedScope.SandboxWorkspaceWrite)]
        [InlineData(PermissionMode.FullAccess, SubagentDelegatedScope.SandboxDangerFullAccess)]
        public void PolicyReplayKeepsModeAndForcesDeny(
            PermissionMode mode,
            string expectedSandbox)
        {
            CreateSession("s_child");
            AppendPolicy(
                "s_child",
                new SubagentDelegatedScope
                {
                    PermissionMode = mode,
                    // 写进去的 approval 不是 deny 也必须被强制成 deny：子级没有人能审批。
                    Approval = "ask",
                    Sandbox = null
                });

            ConversationTranscript transcript = Load("s_child");

            Assert.NotNull(transcript.DelegatedScope);
            Assert.Equal(mode, transcript.DelegatedScope.PermissionMode);
            Assert.Equal(SubagentDelegatedScope.ApprovalDeny, transcript.DelegatedScope.Approval);
            Assert.Equal(expectedSandbox, transcript.DelegatedScope.Sandbox);
        }

        [Fact]
        public void PolicyIsFirstWinsToo()
        {
            CreateSession("s_child");
            AppendPolicy(
                "s_child",
                new SubagentDelegatedScope { PermissionMode = PermissionMode.WorkspaceWrite });
            AppendPolicy(
                "s_child",
                new SubagentDelegatedScope { PermissionMode = PermissionMode.FullAccess });

            ConversationTranscript transcript = Load("s_child");

            Assert.Equal(PermissionMode.WorkspaceWrite, transcript.DelegatedScope.PermissionMode);
        }

        [Fact]
        public void UnknownRecordTypeIsSkippedWithoutBreakingReplay()
        {
            CreateSession("s_parent");
            AppendUser("s_parent", "m_u1", "第一问");
            AppendRaw(
                "s_parent",
                "{\"v\":1,\"seq\":999,\"ts\":\"2026-12-06T04:00:09.000Z\",\"type\":\"subagent.foo\","
                    + "\"childId\":\"s_future\",\"payload\":{\"nested\":true}}");

            ConversationTranscript transcript = Load("s_parent");

            Assert.Equal(1, transcript.MessageCount);
            Assert.Equal("第一问", Assert.Single(transcript.Messages).GetText());
            Assert.Empty(transcript.SubagentChildren);

            // 未知记录之后照常追加 / 重放，说明它没有把日志写坏。
            AppendUser("s_parent", "m_u2", "第二问");
            Assert.Equal(2, Load("s_parent").MessageCount);
        }

        [Fact]
        public void NotificationMessageKeepsSourceMetadata()
        {
            CreateSession("s_parent");

            AgentMessage notice = AgentMessage.CreateSourcedUser(
                "m_notice",
                "后台子智能体 reviewer 已完成，除非你再给它发消息，它不会继续做事。",
                AgentMessageSources.SubagentSettled,
                "后台子智能体 reviewer 已完成，用时 1分5秒。",
                null);
            _store.AppendMessageAsync("s_parent", notice, None).GetAwaiter().GetResult();

            AgentMessage relay = AgentMessage.CreateSourcedUser(
                "m_relay",
                "我把 §5 看完了",
                AgentMessageSources.AgentMessage,
                "  ",
                "s_child");
            _store.AppendMessageAsync("s_parent", relay, None).GetAwaiter().GetResult();

            _store.AppendMessageAsync(
                "s_parent",
                AgentMessage.CreateUser("m_user", "用户自己说的话"),
                None).GetAwaiter().GetResult();

            ConversationTranscript transcript = Load("s_parent");

            Assert.Equal(3, transcript.MessageCount);
            AgentMessage loadedNotice = transcript.Messages[0];
            Assert.Equal(AgentMessageRole.User, loadedNotice.Role);
            Assert.Equal(AgentMessageSources.SubagentSettled, loadedNotice.Source);
            Assert.Equal("后台子智能体 reviewer 已完成，用时 1分5秒。", loadedNotice.SourceSummary);
            Assert.Null(loadedNotice.SenderSessionId);

            AgentMessage loadedRelay = transcript.Messages[1];
            Assert.Equal(AgentMessageSources.AgentMessage, loadedRelay.Source);
            Assert.Null(loadedRelay.SourceSummary);
            Assert.Equal("s_child", loadedRelay.SenderSessionId);

            // 普通用户消息不带来源标记（界面据此区分气泡与通知行）。
            Assert.Null(transcript.Messages[2].Source);
            Assert.Null(transcript.Messages[2].SourceSummary);
        }

        [Fact]
        public void ForkDoesNotCopyCatalogOrDescriptor()
        {
            CreateSession("s_parent");
            AppendCatalog("s_parent", Child("s_child", "审查 diff"));
            AppendDescriptor(
                "s_parent",
                new SubagentDescriptor
                {
                    Mode = SubagentMode.Spawn,
                    Name = "self",
                    ParentSessionId = "s_root",
                    Depth = 1
                });
            AppendUser("s_parent", "m_u1", "第一问");
            AppendAssistant("s_parent", "m_a1", "第一答");
            AppendUser("s_parent", "m_u2", "第二问");
            AppendAssistant("s_parent", "m_a2", "第二答");

            string forked = _store
                .ForkAsync("s_parent", "m_u2", "改个问法", None)
                .GetAwaiter()
                .GetResult();

            Assert.NotNull(forked);
            ConversationTranscript branch = Load(forked);
            Assert.Equal(ConversationKind.Fork, branch.Kind);
            Assert.Empty(branch.SubagentChildren);
            Assert.Null(branch.SubagentDescriptor);
            Assert.Null(branch.DelegatedScope);
            Assert.Equal("s_parent", branch.ParentSessionId);
            Assert.Equal("m_u2", branch.ForkedFromMessageId);
            Assert.Equal(2, branch.Messages.Count);

            // 父会话自己的成员关系不受分叉影响。
            ConversationTranscript parent = Load("s_parent");
            Assert.Single(parent.SubagentChildren);
            Assert.NotNull(parent.SubagentDescriptor);
        }

        [Fact]
        public void IndexRebuildRestoresChildIdentityFromJsonl()
        {
            CreateSession("s_parent");
            CreateSession(
                "s_child",
                ConversationKind.Subagent,
                parent: "s_parent",
                name: "reviewer",
                depth: 1,
                mode: "spawn",
                label: "审查 diff");
            AppendCatalog("s_parent", Child("s_child", "审查 diff"));
            AppendUser("s_child", "m_u1", "子任务");

            File.Delete(IndexFilePath);

            // 索引是派生数据：新实例（没有内存缓存）必须从 JSONL 重建出同一份事实。
            var rebuilt = new WorkspaceConversationStore(WorkspaceId, _workspace, _clock);
            ConversationIndex index = rebuilt.LoadIndexAsync(None).GetAwaiter().GetResult();

            ConversationIndexEntry parent = FindEntry(index, "s_parent");
            ConversationIndexEntry child = FindEntry(index, "s_child");
            Assert.NotNull(parent);
            Assert.NotNull(child);
            Assert.Equal(1, parent.SubagentCount);
            Assert.Equal(ConversationKind.Subagent, child.Kind);
            Assert.Equal("s_parent", child.SubagentParentSessionId);
            Assert.Equal("reviewer", child.SubagentName);
            Assert.Equal(1, child.SubagentDepth);
            Assert.NotNull(rebuilt.LoadAsync("s_child", None).GetAwaiter().GetResult());
        }

        private static readonly CancellationToken None = CancellationToken.None;

        private string IndexFilePath
        {
            get { return Path.Combine(_workspace, ".miaowu", "sessions", "index.json"); }
        }

        private string SessionFile(string sessionId)
        {
            return Path.Combine(_workspace, ".miaowu", "sessions", sessionId + ".jsonl");
        }

        private void CreateSession(
            string sessionId,
            ConversationKind kind = ConversationKind.Root,
            string parent = null,
            string name = null,
            int depth = 0,
            string mode = null,
            string label = null,
            bool seeded = false)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            _store.CreateAsync(
                new ConversationDescriptor
                {
                    SessionId = sessionId,
                    WorkspaceId = WorkspaceId,
                    Title = "会话 " + sessionId,
                    Kind = kind,
                    SubagentParentSessionId = parent,
                    SubagentName = name,
                    SubagentDepth = depth,
                    SubagentMode = mode,
                    SubagentLabel = label,
                    IsSeeded = seeded
                },
                None).GetAwaiter().GetResult();
        }

        private void AppendUser(string sessionId, string messageId, string text)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            _store.AppendMessageAsync(sessionId, AgentMessage.CreateUser(messageId, text), None)
                .GetAwaiter()
                .GetResult();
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

        private void AppendCatalog(string parentSessionId, SubagentCatalogEntry entry)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            _store.AppendSubagentCatalogAsync(parentSessionId, entry, None).GetAwaiter().GetResult();
        }

        private void AppendDescriptor(string childSessionId, SubagentDescriptor descriptor)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            _store.AppendSubagentDescriptorAsync(childSessionId, descriptor, None)
                .GetAwaiter()
                .GetResult();
        }

        private void AppendPolicy(string childSessionId, SubagentDelegatedScope scope)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            _store.AppendSubagentPolicyAsync(childSessionId, scope, None).GetAwaiter().GetResult();
        }

        private void AppendRaw(string sessionId, string line)
        {
            string path = SessionFile(sessionId);
            string existing = File.ReadAllText(path);
            var builder = new StringBuilder(existing);
            if (!existing.EndsWith("\n", StringComparison.Ordinal))
            {
                builder.Append('\n');
            }

            builder.Append(line).Append('\n');
            File.WriteAllText(path, builder.ToString(), new UTF8Encoding(false));
        }

        private ConversationTranscript Load(string sessionId)
        {
            return _store.LoadAsync(sessionId, None).GetAwaiter().GetResult();
        }

        private ConversationIndexEntry FindEntry(string sessionId)
        {
            return FindEntry(_store.LoadIndexAsync(None).GetAwaiter().GetResult(), sessionId);
        }

        private static ConversationIndexEntry FindEntry(ConversationIndex index, string sessionId)
        {
            foreach (ConversationIndexEntry entry in index.Sessions)
            {
                if (entry != null && string.Equals(entry.SessionId, sessionId, StringComparison.Ordinal))
                {
                    return entry;
                }
            }

            return null;
        }

        private static SubagentCatalogEntry Child(string childSessionId, string label)
        {
            return new SubagentCatalogEntry
            {
                ChildSessionId = childSessionId,
                ChildCreatedAt = new DateTimeOffset(2026, 12, 6, 4, 0, 0, TimeSpan.Zero),
                Mode = SubagentMode.Spawn,
                Name = childSessionId.Replace("s_", string.Empty),
                Label = label,
                Depth = 1
            };
        }
    }
}
