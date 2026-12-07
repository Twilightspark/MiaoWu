using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Abstractions;
using MiaoWu.Core.Agents;
using MiaoWu.Core.Context;
using MiaoWu.Core.Conversations;
using MiaoWu.Core.Errors;
using MiaoWu.Core.Models;
using MiaoWu.Infrastructure.Json;
using MiaoWu.Infrastructure.Storage;

namespace MiaoWu.Infrastructure.Conversations
{
    /// <summary>
    /// 工作区级会话存储：<c>&lt;workspace&gt;\.miaowu\sessions\index.json</c> +
    /// 每会话一个 <c>{sessionId}.jsonl</c> 追加日志。
    /// </summary>
    /// <remarks>
    /// <para>一个工作区一个实例；会话之间并行，但同一会话的写入通过会话锁串行化。
    /// 追加事件后立即 <c>Flush(true)</c>，助手 delta 不落盘，崩溃最多丢当前正在生成的一条。</para>
    /// <para>接口是异步形状，但 net48 下的追加顺序比吞吐更重要，内部使用同步 IO
    /// 并返回已完成任务；调用方仍在后台 loop 中执行，不占用 UI 线程。</para>
    /// <para>索引是派生数据：损坏/缺失/与目录不一致时从 JSONL 重建，因此索引写失败
    /// 不会丢消息。</para>
    /// </remarks>
    public sealed class WorkspaceConversationStore : IConversationStore
    {
        public const string DefaultSessionTitle = "新会话";

        private const int MaxMessagesInMemory = 5000;

        /// <summary>快照总量上限：只需要保留最近若干份，旧快照早已被压缩覆盖。</summary>
        private const int MaxRuntimeContextsInMemory = 500;
        private const int MaxTitleLength = 200;
        private const int MaxPreviewLength = 80;
        private const int TailReadBytes = 8192;

        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        private readonly string _workspaceId;
        private readonly string _workspacePath;
        private readonly IClock _clock;
        private readonly object _indexGate = new object();
        private readonly ConcurrentDictionary<string, object> _sessionGates =
            new ConcurrentDictionary<string, object>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, long> _lastSequences =
            new ConcurrentDictionary<string, long>(StringComparer.Ordinal);

        private ConversationIndex _index;
        private bool _indexLoaded;
        private bool _indexDirty;

        public WorkspaceConversationStore(string workspaceId, string workspacePath, IClock clock)
        {
            if (string.IsNullOrWhiteSpace(workspaceId))
            {
                throw new ArgumentException("工作区 ID 不能为空。", nameof(workspaceId));
            }

            if (string.IsNullOrWhiteSpace(workspacePath))
            {
                throw new ArgumentException("工作区路径不能为空。", nameof(workspacePath));
            }

            _workspaceId = workspaceId;
            _workspacePath = Path.GetFullPath(workspacePath);
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        }

        public string WorkspaceId
        {
            get { return _workspaceId; }
        }

        public string WorkspacePath
        {
            get { return _workspacePath; }
        }

        public string SessionsDirectory
        {
            get { return AgentWorkspaceLayout.GetSessionsDirectory(_workspacePath); }
        }

        public string IndexFilePath
        {
            get { return AgentWorkspaceLayout.GetIndexFilePath(_workspacePath); }
        }

        /// <summary>
        /// 创建 <c>.miaowu</c> 下的全部保留目录，并确认当前账户可写。重复调用幂等；
        /// 目录不存在时直接初始化新建，并给目录补上 Hidden 属性。
        /// 权限不足时抛出，由调用方（会话目录/左栏）转成内联错误。
        /// </summary>
        public void EnsureCreated()
        {
            // 工作区被删除/拔盘时不要“顺手”把目录建回来。
            if (!Directory.Exists(_workspacePath))
            {
                throw new DirectoryNotFoundException("工作区目录不存在：" + _workspacePath);
            }

            foreach (string directory in AgentWorkspaceLayout.GetManagedDirectories(_workspacePath))
            {
                // 工作区可能落在只读共享、或由提权进程创建：先补权限再报错。
                FolderAccess.EnsureWritable(directory);
            }

            FolderAccess.EnsureHidden(AgentWorkspaceLayout.GetAgentDirectory(_workspacePath));
        }

        public Task<ConversationIndex> LoadIndexAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(GetIndexSnapshot());
        }

        public Task CreateAsync(ConversationDescriptor descriptor, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (descriptor == null)
            {
                throw new ArgumentNullException(nameof(descriptor));
            }

            string sessionId = RequireSessionId(descriptor.SessionId);
            EnsureCreated();

            string path = AgentWorkspaceLayout.GetSessionFilePath(_workspacePath, sessionId);
            lock (GetSessionGate(sessionId))
            {
                if (File.Exists(path))
                {
                    // 幂等：文件已存在时只补齐索引，不重复写 session.created。
                    ReconcileIndex(Replay(sessionId, path));
                    return Task.CompletedTask;
                }

                DateTimeOffset createdAt = descriptor.CreatedAt ?? _clock.UtcNow;
                string title = NormalizeTitle(descriptor.Title);

                JsonValue body = JsonValue.NewObject();
                body["title"] = JsonValue.From(title);
                body["workspaceId"] = JsonValue.From(_workspaceId);
                if (descriptor.Kind != ConversationKind.Root)
                {
                    body["kind"] = JsonValue.From(ConversationKindText.ToJson(descriptor.Kind));
                }

                if (descriptor.Kind == ConversationKind.Subagent)
                {
                    AddIfNotEmpty(body, "subagentParentSessionId", descriptor.SubagentParentSessionId);
                    AddIfNotEmpty(body, "subagentName", descriptor.SubagentName);
                    if (descriptor.SubagentDepth > 0)
                    {
                        body["subagentDepth"] = JsonValue.From(descriptor.SubagentDepth);
                    }

                    AddIfNotEmpty(body, "subagentMode", descriptor.SubagentMode);
                    if (descriptor.IsSeeded)
                    {
                        body["seeded"] = JsonValue.From(true);
                    }

                    AddIfNotEmpty(body, "subagentLabel", descriptor.SubagentLabel);
                }

                if (!string.IsNullOrEmpty(descriptor.ProviderId)
                    || !string.IsNullOrEmpty(descriptor.ModelId))
                {
                    JsonValue model = JsonValue.NewObject();
                    AddIfNotEmpty(model, "providerId", descriptor.ProviderId);
                    AddIfNotEmpty(model, "modelId", descriptor.ModelId);
                    body["model"] = model;
                }

                AppendEvent(sessionId, path, createdAt, "session.created", body);

                var entry = new ConversationIndexEntry
                {
                    SessionId = sessionId,
                    WorkspaceId = _workspaceId,
                    Title = title,
                    CreatedAt = createdAt,
                    UpdatedAt = createdAt,
                    IsPinned = false,
                    IsArchived = false,
                    MessageCount = 0,
                    LastModel = BuildModelRef(descriptor.ProviderId, descriptor.ModelId),
                    Preview = string.Empty,
                    Kind = descriptor.Kind,
                    SubagentParentSessionId = descriptor.SubagentParentSessionId,
                    SubagentName = descriptor.SubagentName,
                    SubagentDepth = descriptor.SubagentDepth,
                    SubagentLabel = descriptor.SubagentLabel
                };

                UpsertEntry(entry, true);
            }

            return Task.CompletedTask;
        }

        public Task<ConversationTranscript> LoadAsync(
            string sessionId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireSessionId(sessionId);

            string path = AgentWorkspaceLayout.GetSessionFilePath(_workspacePath, sessionId);
            lock (GetSessionGate(sessionId))
            {
                if (!File.Exists(path))
                {
                    return Task.FromResult<ConversationTranscript>(null);
                }

                ConversationTranscript transcript = Replay(sessionId, path);
                ReconcileIndex(transcript);
                return Task.FromResult(transcript);
            }
        }

        public Task AppendMessageAsync(
            string sessionId,
            AgentMessage message,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireSessionId(sessionId);
            if (message == null)
            {
                throw new ArgumentNullException(nameof(message));
            }

            if (string.IsNullOrEmpty(message.Id))
            {
                throw new ArgumentException("消息 ID 不能为空。", nameof(message));
            }

            string path = RequireSessionFile(sessionId);
            DateTimeOffset now = _clock.UtcNow;

            lock (GetSessionGate(sessionId))
            {
                AgentMessage stored = message.Clone();
                stored.CreatedAt = message.CreatedAt == default(DateTimeOffset)
                    ? now
                    : message.CreatedAt;

                JsonValue body = JsonValue.NewObject();
                body["message"] = ConversationJson.WriteMessage(stored);
                AppendEvent(sessionId, path, now, "message.added", body);

                UpdateEntryAfterAppend(sessionId, stored, now, persist: stored.Role == AgentMessageRole.User);
            }

            return Task.CompletedTask;
        }

        public Task AppendRuntimeContextAsync(
            string sessionId,
            RuntimeContextSnapshot snapshot,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireSessionId(sessionId);
            if (snapshot == null)
            {
                throw new ArgumentNullException(nameof(snapshot));
            }

            if (string.IsNullOrEmpty(snapshot.Id))
            {
                throw new ArgumentException("运行时上下文快照 ID 不能为空。", nameof(snapshot));
            }

            string path = RequireSessionFile(sessionId);
            DateTimeOffset now = _clock.UtcNow;

            lock (GetSessionGate(sessionId))
            {
                JsonValue body = JsonValue.NewObject();
                body["snapshot"] = ConversationJson.WriteRuntimeContext(snapshot);
                AppendEvent(sessionId, path, now, "context.snapshot", body);

                // 快照不是消息：不增加消息计数，也不改预览，只把会话的更新时间往前推。
                lock (_indexGate)
                {
                    ConversationIndex index = GetIndexUnsafe();
                    ConversationIndexEntry entry = FindEntry(index, sessionId);
                    if (entry != null)
                    {
                        entry.UpdatedAt = now;
                        MarkIndexDirty(index, persist: true);
                    }
                }
            }

            return Task.CompletedTask;
        }

        public Task CompleteMessageAsync(
            string sessionId,
            AgentMessage message,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireSessionId(sessionId);
            if (message == null)
            {
                throw new ArgumentNullException(nameof(message));
            }

            if (string.IsNullOrEmpty(message.Id))
            {
                throw new ArgumentException("消息 ID 不能为空。", nameof(message));
            }

            string path = RequireSessionFile(sessionId);
            DateTimeOffset now = _clock.UtcNow;

            lock (GetSessionGate(sessionId))
            {
                AgentMessage stored = message.Clone();
                stored.Status = AgentMessageStatus.Completed;
                if (!stored.StopReason.HasValue)
                {
                    stored.StopReason = StopReason.Stop;
                }

                JsonValue body = JsonValue.NewObject();
                body["messageId"] = JsonValue.From(stored.Id);
                body["blocks"] = WriteBlocks(stored.Blocks);
                if (stored.Usage != null)
                {
                    body["usage"] = ConversationJson.WriteUsage(stored.Usage);
                }

                body["stopReason"] = JsonValue.From(
                    ConversationJson.StopReasonToText(stored.StopReason.Value));
                AddIfNotEmpty(body, "modelId", stored.ModelId);
                AddIfNotEmpty(body, "providerId", stored.ProviderId);

                AppendEvent(sessionId, path, now, "message.completed", body);

                UpdateEntryAfterCompletion(sessionId, stored, now, error: null);
            }

            return Task.CompletedTask;
        }

        public Task FailMessageAsync(
            string sessionId,
            AgentMessage message,
            AgentError error,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireSessionId(sessionId);
            if (message == null)
            {
                throw new ArgumentNullException(nameof(message));
            }

            if (string.IsNullOrEmpty(message.Id))
            {
                throw new ArgumentException("消息 ID 不能为空。", nameof(message));
            }

            string path = RequireSessionFile(sessionId);
            DateTimeOffset now = _clock.UtcNow;

            lock (GetSessionGate(sessionId))
            {
                AgentMessage stored = message.Clone();
                stored.Status = AgentMessageStatus.Failed;
                stored.StopReason = StopReason.Error;

                AgentError safeError = error ?? AgentError.Create(
                    AgentErrorKind.Unknown,
                    "未知错误");

                stored.ErrorMessage = safeError.Message;

                JsonValue body = JsonValue.NewObject();
                body["messageId"] = JsonValue.From(stored.Id);
                body["blocks"] = WriteBlocks(stored.Blocks);
                if (stored.Usage != null)
                {
                    body["usage"] = ConversationJson.WriteUsage(stored.Usage);
                }

                body["error"] = ConversationJson.WriteError(safeError);
                AddIfNotEmpty(body, "modelId", stored.ModelId);
                AddIfNotEmpty(body, "providerId", stored.ProviderId);

                AppendEvent(sessionId, path, now, "message.failed", body);

                UpdateEntryAfterCompletion(sessionId, stored, now, safeError);
            }

            return Task.CompletedTask;
        }

        public Task RemoveMessageAsync(
            string sessionId,
            string messageId,
            string reason,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireSessionId(sessionId);
            if (string.IsNullOrEmpty(messageId))
            {
                throw new ArgumentException("消息 ID 不能为空。", nameof(messageId));
            }

            string path = RequireSessionFile(sessionId);
            DateTimeOffset now = _clock.UtcNow;

            lock (GetSessionGate(sessionId))
            {
                JsonValue body = JsonValue.NewObject();
                body["messageId"] = JsonValue.From(messageId);
                body["reason"] = JsonValue.From(string.IsNullOrEmpty(reason) ? "retry" : reason);
                AppendEvent(sessionId, path, now, "message.removed", body);

                lock (_indexGate)
                {
                    ConversationIndex index = GetIndexUnsafe();
                    ConversationIndexEntry entry = FindEntry(index, sessionId);
                    if (entry != null)
                    {
                        if (entry.MessageCount > 0)
                        {
                            entry.MessageCount--;
                        }

                        entry.UpdatedAt = now;
                    }

                    MarkIndexDirty(index, persist: true);
                }
            }

            return Task.CompletedTask;
        }

        public Task RenameAsync(
            string sessionId,
            string title,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireSessionId(sessionId);
            string path = RequireSessionFile(sessionId);
            DateTimeOffset now = _clock.UtcNow;
            string normalized = NormalizeTitle(title);

            lock (GetSessionGate(sessionId))
            {
                JsonValue body = JsonValue.NewObject();
                body["title"] = JsonValue.From(normalized);
                AppendEvent(sessionId, path, now, "session.renamed", body);

                lock (_indexGate)
                {
                    ConversationIndex index = GetIndexUnsafe();
                    ConversationIndexEntry entry = FindEntry(index, sessionId);
                    if (entry == null)
                    {
                        entry = new ConversationIndexEntry
                        {
                            SessionId = sessionId,
                            WorkspaceId = _workspaceId,
                            CreatedAt = now,
                            MessageCount = 0
                        };
                        index.Sessions.Add(entry);
                    }

                    entry.Title = normalized;
                    entry.UpdatedAt = now;
                    MarkIndexDirty(index, persist: true);
                }
            }

            return Task.CompletedTask;
        }

        /// <summary>追加一条压缩记录；消息不删除，重放时只恢复最近一次压缩。</summary>
        public Task CompactAsync(
            string sessionId,
            AgentCompaction compaction,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (compaction == null)
            {
                throw new ArgumentNullException(nameof(compaction));
            }

            RequireSessionId(sessionId);
            string path = RequireSessionFile(sessionId);
            DateTimeOffset now = _clock.UtcNow;

            lock (GetSessionGate(sessionId))
            {
                JsonValue body = JsonValue.NewObject();
                body["summary"] = JsonValue.From(compaction.Summary ?? string.Empty);
                body["coveredMessages"] = JsonValue.From(compaction.CoveredMessages);
                if (!string.IsNullOrEmpty(compaction.LastCoveredMessageId))
                {
                    body["lastCoveredMessageId"] = JsonValue.From(compaction.LastCoveredMessageId);
                }

                if (compaction.Epoch > 0)
                {
                    body["epoch"] = JsonValue.From(compaction.Epoch);
                }

                if (compaction.BeforeTokens > 0)
                {
                    body["beforeTokens"] = JsonValue.From(compaction.BeforeTokens);
                }

                if (compaction.AfterTokens > 0)
                {
                    body["afterTokens"] = JsonValue.From(compaction.AfterTokens);
                }

                if (!string.IsNullOrWhiteSpace(compaction.Reason))
                {
                    body["reason"] = JsonValue.From(compaction.Reason);
                }

                body["compactedAt"] = JsonValue.From(ConversationJson.FormatTimestamp(
                    compaction.CompactedAt == default(DateTimeOffset) ? now : compaction.CompactedAt));
                AppendEvent(sessionId, path, now, "session.compacted", body);

                lock (_indexGate)
                {
                    ConversationIndex index = GetIndexUnsafe();
                    ConversationIndexEntry entry = FindEntry(index, sessionId);
                    if (entry != null)
                    {
                        entry.UpdatedAt = now;
                        MarkIndexDirty(index, persist: true);
                    }
                }
            }

            return Task.CompletedTask;
        }

        /// <summary>追加一条会话读数快照；只保留最后一次，重放时覆盖。</summary>
        public Task SaveMeterAsync(
            string sessionId,
            SessionStats stats,
            SessionTokenUsage usage,
            CancellationToken cancellationToken)
        {            cancellationToken.ThrowIfCancellationRequested();
            RequireSessionId(sessionId);
            string path = RequireSessionFile(sessionId);
            DateTimeOffset now = _clock.UtcNow;

            lock (GetSessionGate(sessionId))
            {
                JsonValue body = JsonValue.NewObject();
                JsonValue statsNode = JsonValue.NewObject();
                SessionStats safeStats = stats ?? new SessionStats();
                statsNode["turns"] = JsonValue.From(safeStats.Turns);
                statsNode["steps"] = JsonValue.From(safeStats.Steps);
                statsNode["llmMs"] = JsonValue.From(safeStats.LlmMs);
                statsNode["toolMs"] = JsonValue.From(safeStats.ToolMs);
                statsNode["ttftMs"] = JsonValue.From(safeStats.TtftMs);
                statsNode["ttftSteps"] = JsonValue.From(safeStats.TtftSteps);
                statsNode["decodeMs"] = JsonValue.From(safeStats.DecodeMs);
                statsNode["decodeTokens"] = JsonValue.From(safeStats.DecodeTokens);
                body["stats"] = statsNode;

                SessionTokenUsage safeUsage = usage ?? new SessionTokenUsage();
                JsonValue usageNode = JsonValue.NewObject();
                usageNode["uncachedInput"] = JsonValue.From(safeUsage.UncachedInput);
                usageNode["cacheRead"] = JsonValue.From(safeUsage.CacheRead);
                usageNode["cacheWrite"] = JsonValue.From(safeUsage.CacheWrite);
                usageNode["output"] = JsonValue.From(safeUsage.Output);
                usageNode["total"] = JsonValue.From(safeUsage.Total);
                body["usage"] = usageNode;

                AppendEvent(sessionId, path, now, "session.meter", body);
            }

            return Task.CompletedTask;
        }

        /// <summary>
        /// 暂停 / 恢复会话：追加 <c>session.paused</c> 并同步索引。
        /// 暂停的会话打开后输入框显示「继续」；恢复或发送新消息时写回 false。
        /// </summary>
        public Task SetPausedAsync(
            string sessionId,
            bool paused,
            string reason,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireSessionId(sessionId);
            string path = RequireSessionFile(sessionId);
            DateTimeOffset now = _clock.UtcNow;

            lock (GetSessionGate(sessionId))
            {
                JsonValue body = JsonValue.NewObject();
                body["paused"] = JsonValue.From(paused);
                if (!string.IsNullOrWhiteSpace(reason))
                {
                    body["reason"] = JsonValue.From(reason);
                }

                AppendEvent(sessionId, path, now, "session.paused", body);

                lock (_indexGate)
                {
                    ConversationIndex index = GetIndexUnsafe();
                    ConversationIndexEntry entry = RequireEntry(index, sessionId, now);
                    entry.IsPaused = paused;
                    MarkIndexDirty(index, persist: true);
                }
            }

            return Task.CompletedTask;
        }

        /// <summary>置顶 / 取消置顶，并追加 <c>session.pinned</c> 事件保证索引重建后仍保留。</summary>
        public Task SetPinnedAsync(
            string sessionId,
            bool pinned,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireSessionId(sessionId);
            string path = RequireSessionFile(sessionId);
            DateTimeOffset now = _clock.UtcNow;

            lock (GetSessionGate(sessionId))
            {
                JsonValue body = JsonValue.NewObject();
                body["pinned"] = JsonValue.From(pinned);
                AppendEvent(sessionId, path, now, "session.pinned", body);

                lock (_indexGate)
                {
                    ConversationIndex index = GetIndexUnsafe();
                    ConversationIndexEntry entry = RequireEntry(index, sessionId, now);
                    entry.IsPinned = pinned;
                    MarkIndexDirty(index, persist: true);
                }
            }

            return Task.CompletedTask;
        }

        /// <summary>归档 / 取消归档，并追加 <c>session.archived</c> 事件。</summary>
        public Task SetArchivedAsync(
            string sessionId,
            bool archived,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireSessionId(sessionId);
            string path = RequireSessionFile(sessionId);
            DateTimeOffset now = _clock.UtcNow;

            lock (GetSessionGate(sessionId))
            {
                JsonValue body = JsonValue.NewObject();
                body["archived"] = JsonValue.From(archived);
                AppendEvent(sessionId, path, now, "session.archived", body);

                lock (_indexGate)
                {
                    ConversationIndex index = GetIndexUnsafe();
                    ConversationIndexEntry entry = RequireEntry(index, sessionId, now);
                    entry.IsArchived = archived;
                    MarkIndexDirty(index, persist: true);
                }
            }

            return Task.CompletedTask;
        }

        /// <summary>
        /// 清空工作区的全部会话：删除 <c>sessions</c> 下合法的 JSONL 文件并重置索引。
        /// 其它目录（attachments / cache / skills）与工作区文件不受影响。
        /// </summary>
        public Task ClearAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            lock (_indexGate)
            {
                string directory = SessionsDirectory;
                if (Directory.Exists(directory))
                {
                    foreach (string file in Directory.GetFiles(
                        directory,
                        "*" + AgentWorkspaceLayout.SessionFileExtension))
                    {
                        string id = Path.GetFileNameWithoutExtension(file);
                        if (!AgentWorkspaceLayout.IsValidSessionId(id))
                        {
                            continue;
                        }

                        try
                        {
                            File.Delete(file);
                        }
                        catch (IOException)
                        {
                            // 被占用时保留该会话，清空其余会话；索引重建会补齐。
                        }
                        catch (UnauthorizedAccessException)
                        {
                        }
                    }
                }

                _lastSequences.Clear();
                _index = RebuildIndex();
                _indexLoaded = true;
                MarkIndexDirty(_index, persist: true);
            }

            return Task.CompletedTask;
        }

        public Task FlushAsync(string sessionId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_indexGate)
            {
                if (_indexDirty && _index != null)
                {
                    TryPersistIndex(_index);
                }
            }

            return Task.CompletedTask;
        }

        public Task AppendTurnCheckpointAsync(
            string sessionId,
            MiaoWu.Core.Versions.TurnCheckpoint checkpoint,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireSessionId(sessionId);
            if (checkpoint == null
                || !MiaoWu.Core.Versions.VersionIds.IsValid(checkpoint.SnapshotId))
            {
                throw new ArgumentException("检查点缺少合法的快照 id。", nameof(checkpoint));
            }

            string path = RequireSessionFile(sessionId);
            DateTimeOffset now = _clock.UtcNow;

            lock (GetSessionGate(sessionId))
            {
                JsonValue body = JsonValue.NewObject();
                body["snapshot"] = JsonValue.From(checkpoint.SnapshotId);
                body["turn"] = JsonValue.From(checkpoint.Turn);
                AppendEvent(sessionId, path, now, "turn.checkpoint", body);

                // 检查点不影响消息计数，只顺带把会话的更新时间往前推。
                lock (_indexGate)
                {
                    ConversationIndex index = GetIndexUnsafe();
                    ConversationIndexEntry entry = FindEntry(index, sessionId);
                    if (entry != null)
                    {
                        entry.UpdatedAt = now;
                        MarkIndexDirty(index, persist: true);
                    }
                }
            }

            return Task.CompletedTask;
        }

        /// <summary>
        /// 追加一条轮次改动摘要（<c>turn.changes</c>）。与检查点一样不影响消息计数，
        /// 只顺带把会话更新时间往前推；同一轮重复统计时重放以最后一条为准。
        /// </summary>
        public Task AppendTurnChangesAsync(
            string sessionId,
            MiaoWu.Core.Versions.TurnChanges changes,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireSessionId(sessionId);
            if (changes == null)
            {
                throw new ArgumentNullException(nameof(changes));
            }

            string path = RequireSessionFile(sessionId);
            DateTimeOffset now = _clock.UtcNow;

            lock (GetSessionGate(sessionId))
            {
                JsonValue body = ConversationJson.WriteTurnChanges(changes);
                AppendEvent(sessionId, path, now, "turn.changes", body);

                lock (_indexGate)
                {
                    ConversationIndex index = GetIndexUnsafe();
                    ConversationIndexEntry entry = FindEntry(index, sessionId);
                    if (entry != null)
                    {
                        entry.UpdatedAt = now;
                        MarkIndexDirty(index, persist: true);
                    }
                }
            }

            return Task.CompletedTask;
        }

        /// <summary>
        /// 从一条用户提问处把会话分叉成新文件：只复制这条提问之前的消息前缀，
        /// 新会话首行带 <c>fork</c> 元数据；原会话完全不受影响。
        /// </summary>
        public Task<string> ForkAsync(
            string sessionId,
            string atMessageId,
            string title,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireSessionId(sessionId);
            if (string.IsNullOrWhiteSpace(atMessageId))
            {
                throw new ArgumentException("分叉点的消息 ID 不能为空。", nameof(atMessageId));
            }

            EnsureCreated();
            string sourcePath = AgentWorkspaceLayout.GetSessionFilePath(_workspacePath, sessionId);

            lock (GetSessionGate(sessionId))
            {
                if (!File.Exists(sourcePath))
                {
                    return Task.FromResult<string>(null);
                }

                ConversationTranscript source = Replay(sessionId, sourcePath);
                int split = -1;
                for (int i = 0; i < source.Messages.Count; i++)
                {
                    AgentMessage candidate = source.Messages[i];
                    if (candidate != null
                        && candidate.Role == AgentMessageRole.User
                        && string.Equals(candidate.Id, atMessageId, StringComparison.Ordinal))
                    {
                        split = i;
                        break;
                    }
                }

                if (split < 0)
                {
                    return Task.FromResult<string>(null);
                }

                var prefix = source.Messages.GetRange(0, split);
                DateTimeOffset now = _clock.UtcNow;
                string newId = CreateUniqueSessionId();
                string newTitle = string.IsNullOrWhiteSpace(title)
                    ? BuildBranchTitle(source, sessionId)
                    : NormalizeTitle(title);

                string path = AgentWorkspaceLayout.GetSessionFilePath(_workspacePath, newId);
                long sequence = 0;
                var builder = new StringBuilder();

                JsonValue created = JsonValue.NewObject();
                created["title"] = JsonValue.From(newTitle);
                created["workspaceId"] = JsonValue.From(_workspaceId);
                created["kind"] = JsonValue.From(ConversationKindText.Fork);

                if (!string.IsNullOrEmpty(source.ProviderId) || !string.IsNullOrEmpty(source.ModelId))
                {
                    JsonValue model = JsonValue.NewObject();
                    AddIfNotEmpty(model, "providerId", source.ProviderId);
                    AddIfNotEmpty(model, "modelId", source.ModelId);
                    created["model"] = model;
                }

                JsonValue fork = JsonValue.NewObject();
                fork["from"] = JsonValue.From(sessionId);
                fork["at"] = JsonValue.From(atMessageId);
                fork["atSeq"] = JsonValue.From(split);
                created["fork"] = fork;
                AppendLine(builder, ref sequence, now, "session.created", created);

                foreach (AgentMessage message in prefix)
                {
                    if (message == null)
                    {
                        continue;
                    }

                    JsonValue added = JsonValue.NewObject();
                    added["message"] = ConversationJson.WriteMessage(message);
                    AppendLine(builder, ref sequence, now, "message.added", added);

                    if (message.Role == AgentMessageRole.Assistant
                        && (message.Status == AgentMessageStatus.Completed
                            || message.Status == AgentMessageStatus.Failed))
                    {
                        JsonValue completed = JsonValue.NewObject();
                        completed["messageId"] = JsonValue.From(message.Id);
                        completed["blocks"] = WriteBlocks(message.Blocks);
                        if (message.Usage != null)
                        {
                            completed["usage"] = ConversationJson.WriteUsage(message.Usage);
                        }

                        if (message.Status == AgentMessageStatus.Failed)
                        {
                            completed["error"] = ConversationJson.WriteError(AgentError.Create(
                                AgentErrorKind.Unknown,
                                message.ErrorMessage ?? "分支前缀里的失败消息"));
                        }
                        else
                        {
                            completed["stopReason"] = JsonValue.From(
                                ConversationJson.StopReasonToText(message.StopReason ?? StopReason.Stop));
                        }

                        AddIfNotEmpty(completed, "modelId", message.ModelId);
                        AddIfNotEmpty(completed, "providerId", message.ProviderId);
                        AppendLine(
                            builder,
                            ref sequence,
                            now,
                            message.Status == AgentMessageStatus.Failed ? "message.failed" : "message.completed",
                            completed);
                    }
                }

                // 运行时上下文快照跟着锚点消息一起进分支；锚点不在前缀里的快照丢弃。
                foreach (RuntimeContextSnapshot snapshot in source.RuntimeContexts)
                {
                    if (snapshot == null
                        || string.IsNullOrEmpty(snapshot.AnchorMessageId)
                        || !PrefixContains(prefix, snapshot.AnchorMessageId))
                    {
                        continue;
                    }

                    JsonValue contextBody = JsonValue.NewObject();
                    contextBody["snapshot"] = ConversationJson.WriteRuntimeContext(snapshot);
                    AppendLine(
                        builder,
                        ref sequence,
                        snapshot.CreatedAt == default(DateTimeOffset) ? now : snapshot.CreatedAt,
                        "context.snapshot",
                        contextBody);
                }

                // 压缩记录越界就丢弃：新分支按完整前缀重算上下文。
                AgentCompaction compaction = source.Compaction;
                if (compaction != null
                    && !string.IsNullOrEmpty(compaction.LastCoveredMessageId)
                    && PrefixContains(prefix, compaction.LastCoveredMessageId)
                    && compaction.CoveredMessages <= prefix.Count)
                {
                    JsonValue compacted = JsonValue.NewObject();
                    compacted["summary"] = JsonValue.From(compaction.Summary);
                    compacted["coveredMessages"] = JsonValue.From(compaction.CoveredMessages);
                    compacted["lastCoveredMessageId"] = JsonValue.From(compaction.LastCoveredMessageId);
                    if (compaction.Epoch > 0)
                    {
                        compacted["epoch"] = JsonValue.From(compaction.Epoch);
                    }

                    if (compaction.BeforeTokens > 0)
                    {
                        compacted["beforeTokens"] = JsonValue.From(compaction.BeforeTokens);
                    }

                    if (compaction.AfterTokens > 0)
                    {
                        compacted["afterTokens"] = JsonValue.From(compaction.AfterTokens);
                    }

                    if (!string.IsNullOrWhiteSpace(compaction.Reason))
                    {
                        compacted["reason"] = JsonValue.From(compaction.Reason);
                    }

                    compacted["compactedAt"] = JsonValue.From(
                        ConversationJson.FormatTimestamp(compaction.CompactedAt));
                    AppendLine(builder, ref sequence, now, "session.compacted", compacted);
                }

                WriteNewSessionFile(path, builder.ToString());

                var entry = new ConversationIndexEntry
                {
                    SessionId = newId,
                    WorkspaceId = _workspaceId,
                    Title = newTitle,
                    CreatedAt = now,
                    UpdatedAt = now,
                    IsPinned = false,
                    IsArchived = false,
                    MessageCount = prefix.Count,
                    LastModel = BuildModelRef(source.ProviderId, source.ModelId),
                    Preview = BuildPrefixPreview(prefix),
                    ParentSessionId = sessionId,
                    ForkedFromMessageId = atMessageId,
                    Kind = ConversationKind.Fork
                };

                UpsertEntry(entry, true);
                return Task.FromResult(newId);
            }
        }

        /// <summary>
        /// 追加一条 <c>subagent.catalog</c>（父日志，成员关系）。与 <c>turn.changes</c> 一样
        /// 不占消息计数，只顺带刷新父会话的更新时间与子级计数；同一 childId 重复追加不会
        /// 产生第二个成员（重放按 childId 去重）。
        /// </summary>
        public Task AppendSubagentCatalogAsync(
            string parentSessionId,
            MiaoWu.Core.Agents.Subagents.SubagentCatalogEntry entry,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireSessionId(parentSessionId);
            MiaoWu.Core.Agents.Subagents.SubagentCatalogEntry normalized =
                MiaoWu.Core.Agents.Subagents.SubagentCatalogEntry.Normalize(entry);
            if (normalized == null)
            {
                throw new ArgumentException("成员记录缺少合法的子会话 id。", nameof(entry));
            }

            string path = RequireSessionFile(parentSessionId);
            DateTimeOffset now = _clock.UtcNow;

            lock (GetSessionGate(parentSessionId))
            {
                // 先判断这条成员记录是不是新的：重放按 childId 去重，索引计数必须同口径，
                // 重复追加同一条不能把父行数字越加越大（否则左栏在下次加载前会多算）。
                bool isNewMember = !HasCatalogChild(path, normalized.ChildSessionId);

                JsonValue body = ConversationJson.WriteSubagentCatalog(normalized);
                AppendEvent(parentSessionId, path, now, "subagent.catalog", body);

                lock (_indexGate)
                {
                    ConversationIndex index = GetIndexUnsafe();
                    ConversationIndexEntry indexEntry = FindEntry(index, parentSessionId);
                    if (indexEntry != null)
                    {
                        indexEntry.UpdatedAt = now;
                        if (isNewMember)
                        {
                            indexEntry.SubagentCount = indexEntry.SubagentCount + 1;
                        }

                        MarkIndexDirty(index, persist: true);
                    }
                }
            }

            return Task.CompletedTask;
        }

        /// <summary>
        /// 追加一条 <c>subagent.descriptor</c>（子日志，log-only）。首条权威：
        /// 日志里已经有同类型记录时不再写第二条，避免后写的内容改写组装。
        /// </summary>
        public Task AppendSubagentDescriptorAsync(
            string childSessionId,
            MiaoWu.Core.Agents.Subagents.SubagentDescriptor descriptor,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireSessionId(childSessionId);
            MiaoWu.Core.Agents.Subagents.SubagentDescriptor normalized =
                MiaoWu.Core.Agents.Subagents.SubagentDescriptor.Normalize(descriptor);
            if (normalized == null)
            {
                throw new ArgumentException("身份记录缺少父会话 id。", nameof(descriptor));
            }

            string path = RequireSessionFile(childSessionId);
            DateTimeOffset now = _clock.UtcNow;

            lock (GetSessionGate(childSessionId))
            {
                if (HasEvent(path, "subagent.descriptor"))
                {
                    return Task.CompletedTask;
                }

                JsonValue body = ConversationJson.WriteSubagentDescriptor(normalized);
                AppendEvent(childSessionId, path, now, "subagent.descriptor", body);

                lock (_indexGate)
                {
                    ConversationIndex index = GetIndexUnsafe();
                    ConversationIndexEntry indexEntry = FindEntry(index, childSessionId);
                    if (indexEntry != null)
                    {
                        indexEntry.Kind = ConversationKind.Subagent;
                        indexEntry.SubagentParentSessionId = normalized.ParentSessionId;
                        indexEntry.SubagentName = normalized.Name;
                        indexEntry.SubagentDepth = normalized.Depth;
                        indexEntry.SubagentLabel = normalized.Label;
                        indexEntry.UpdatedAt = now;
                        MarkIndexDirty(index, persist: true);
                    }
                }
            }

            return Task.CompletedTask;
        }

        /// <summary>
        /// 追加一条 <c>subagent.policy</c>（子日志，委派边界上冻结的权限范围）。
        /// 与 descriptor 一样首条权威：重复调用不会改写已经落盘的边界。
        /// </summary>
        public Task AppendSubagentPolicyAsync(
            string childSessionId,
            MiaoWu.Core.Agents.Subagents.SubagentDelegatedScope scope,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireSessionId(childSessionId);
            MiaoWu.Core.Agents.Subagents.SubagentDelegatedScope normalized =
                MiaoWu.Core.Agents.Subagents.SubagentDelegatedScope.Normalize(scope);
            if (normalized == null)
            {
                throw new ArgumentNullException(nameof(scope));
            }

            string path = RequireSessionFile(childSessionId);
            DateTimeOffset now = _clock.UtcNow;

            lock (GetSessionGate(childSessionId))
            {
                if (HasEvent(path, "subagent.policy"))
                {
                    return Task.CompletedTask;
                }

                JsonValue body = ConversationJson.WriteSubagentPolicy(normalized);
                AppendEvent(childSessionId, path, now, "subagent.policy", body);
            }

            return Task.CompletedTask;
        }

        /// <summary>
        /// 删除会话；如果它是某个分支或子智能体树的父会话，会连同整棵子树一起删除
        /// （docs/04 §11.3 / docs/01 §16）。
        /// 运行中的分支与子级由调用方（运行时 / 协调器）先取消，存储层不做静默取消。
        /// </summary>
        public Task DeleteAsync(string sessionId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireSessionId(sessionId);

            var doomed = new List<string>();
            lock (_indexGate)
            {
                ConversationIndex index = GetIndexUnsafe();
                CollectSubtree(index, sessionId, doomed);
            }

            foreach (string id in doomed)
            {
                string path = AgentWorkspaceLayout.GetSessionFilePath(_workspacePath, id);
                lock (GetSessionGate(id))
                {
                    try
                    {
                        if (File.Exists(path))
                        {
                            File.Delete(path);
                        }
                    }
                    catch (IOException)
                    {
                        // 被占用时保留文件；索引重建会把它补回来。
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }

                    long ignored;
                    _lastSequences.TryRemove(id, out ignored);
                }
            }

            lock (_indexGate)
            {
                ConversationIndex index = GetIndexUnsafe();
                index.Sessions.RemoveAll(e => e != null && doomed.Contains(e.SessionId));
                MarkIndexDirty(index, persist: true);
            }

            return Task.CompletedTask;
        }


        private ConversationIndex GetIndexSnapshot()
        {
            lock (_indexGate)
            {
                ConversationIndex index = GetIndexUnsafe();
                if (_indexDirty)
                {
                    TryPersistIndex(index);
                }

                return index.Clone();
            }
        }

        /// <summary>必须在 <see cref="_indexGate"/> 内调用。</summary>
        private ConversationIndex GetIndexUnsafe()
        {
            if (_indexLoaded)
            {
                return _index;
            }

            _index = LoadOrRebuildIndex();
            _indexLoaded = true;
            return _index;
        }

        private ConversationIndex LoadOrRebuildIndex()
        {
            EnsureCreated();
            string indexPath = IndexFilePath;

            if (File.Exists(indexPath))
            {
                try
                {
                    ConversationIndex parsed = ConversationJson.ReadIndex(File.ReadAllText(indexPath));
                    if (parsed != null && IsIndexConsistent(parsed))
                    {
                        return parsed;
                    }
                }
                catch (IOException)
                {
                    // 落到重建。
                }
                catch (UnauthorizedAccessException)
                {
                    // 落到重建（重建通常只读，失败会得到空索引）。
                }

                AtomicFile.BackupCorrupt(indexPath, "corrupt");
            }

            ConversationIndex rebuilt = RebuildIndex();
            TryPersistIndex(rebuilt);
            return rebuilt;
        }

        /// <summary>索引与目录必须一一对应；缺文件或多文件都触发重建。</summary>
        private bool IsIndexConsistent(ConversationIndex index)
        {
            if (index.Sessions == null)
            {
                return false;
            }

            string directory = SessionsDirectory;
            if (!Directory.Exists(directory))
            {
                return index.Sessions.Count == 0;
            }

            var expected = new HashSet<string>(StringComparer.Ordinal);
            foreach (ConversationIndexEntry entry in index.Sessions)
            {
                if (entry == null
                    || !AgentWorkspaceLayout.IsValidSessionId(entry.SessionId)
                    || !expected.Add(entry.SessionId))
                {
                    return false;
                }

                string path = AgentWorkspaceLayout.GetSessionFilePath(
                    _workspacePath,
                    entry.SessionId);
                if (!File.Exists(path))
                {
                    return false;
                }
            }

            foreach (string file in Directory.GetFiles(
                directory,
                "*" + AgentWorkspaceLayout.SessionFileExtension))
            {
                string id = Path.GetFileNameWithoutExtension(file);
                if (AgentWorkspaceLayout.IsValidSessionId(id) && !expected.Contains(id))
                {
                    return false;
                }
            }

            return true;
        }

        private ConversationIndex RebuildIndex()
        {
            var index = new ConversationIndex();
            string directory = SessionsDirectory;
            if (!Directory.Exists(directory))
            {
                return index;
            }

            foreach (string file in Directory.GetFiles(
                directory,
                "*" + AgentWorkspaceLayout.SessionFileExtension))
            {
                string id = Path.GetFileNameWithoutExtension(file);
                if (!AgentWorkspaceLayout.IsValidSessionId(id))
                {
                    continue;
                }

                try
                {
                    index.Sessions.Add(ToEntry(Replay(id, file)));
                }
                catch (IOException)
                {
                    // 单个会话损坏不影响其它会话。
                }
                catch (UnauthorizedAccessException)
                {
                    // 同上。
                }
            }

            SortEntries(index.Sessions);
            return index;
        }

        private ConversationTranscript Replay(string sessionId, string path)
        {
            DateTimeOffset now = _clock.UtcNow;
            var transcript = new ConversationTranscript
            {
                SessionId = sessionId,
                WorkspaceId = _workspaceId,
                Title = DefaultSessionTitle,
                CreatedAt = now,
                UpdatedAt = now,
                MessageCount = 0
            };

            var byId = new Dictionary<string, AgentMessage>(StringComparer.Ordinal);
            var ordered = new List<AgentMessage>();
            var pendingCheckpoints = new Queue<string>();
            DateTimeOffset lastTimestamp = now;
            int total = 0;
            bool sawSessionCreated = false;

            using (var reader = new StreamReader(path, Utf8NoBom, true))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (line.Length == 0 || line.Trim().Length == 0)
                    {
                        continue;
                    }

                    JsonValue evt;
                    try
                    {
                        evt = JsonParser.Parse(line);
                    }
                    catch (Exception)
                    {
                        // 半行 / 断电截断：丢弃该行，继续加载。
                        continue;
                    }

                    if (evt == null || evt.Kind != JsonKind.Object)
                    {
                        continue;
                    }

                    string type = ConversationJson.GetString(evt, "type");
                    DateTimeOffset timestamp = ConversationJson.ParseTimestamp(
                        evt.Get("ts"),
                        lastTimestamp);
                    lastTimestamp = timestamp;

                    switch (type)
                    {
                        case "session.created":
                            ApplySessionCreated(transcript, evt, timestamp, ref sawSessionCreated);
                            break;

                        case "session.renamed":
                            ApplyRenamed(transcript, evt);
                            break;

                        case "session.pinned":
                            transcript.IsPinned = ConversationJson.GetBoolean(evt, "pinned");
                            break;

                        case "session.archived":
                            transcript.IsArchived = ConversationJson.GetBoolean(evt, "archived");
                            break;

                        case "session.paused":
                            transcript.IsPaused = ConversationJson.GetBoolean(evt, "paused");
                            transcript.PauseReason = ConversationJson.GetString(evt, "reason");
                            break;

                        case "session.model":
                            ApplyModel(transcript, evt);
                            break;

                        case "session.compacted":
                            ApplyCompacted(transcript, evt, timestamp);
                            break;

                        case "session.meter":
                            ApplyMeter(transcript, evt);
                            break;

                        case "turn.checkpoint":
                            {
                                string checkpointSnapshot = ConversationJson.GetString(evt, "snapshot");
                                if (MiaoWu.Core.Versions.VersionIds.IsValid(checkpointSnapshot))
                                {
                                    pendingCheckpoints.Enqueue(checkpointSnapshot);
                                }

                                break;
                            }

                        case "turn.changes":
                            {
                                MiaoWu.Core.Versions.TurnChanges recorded =
                                    ConversationJson.ReadTurnChanges(evt);
                                if (recorded != null)
                                {
                                    if (recorded.At == default(DateTimeOffset))
                                    {
                                        recorded.At = timestamp;
                                    }

                                    // 同一轮重试后会再记一条：后写的覆盖先写的。
                                    transcript.TurnChanges[recorded.Turn] = recorded;
                                }

                                break;
                            }

                        case "context.snapshot":
                            ApplyRuntimeContext(transcript, evt, timestamp);
                            break;

                        case "message.added":
                            AgentMessage added = ApplyMessageAdded(evt, timestamp, byId, ordered, ref total);
                            if (added != null
                                && added.Role == AgentMessageRole.User
                                && pendingCheckpoints.Count > 0
                                && !transcript.TurnSnapshots.ContainsKey(added.Id))
                            {
                                // 检查点按顺序绑定到它之后的第一条用户消息。
                                transcript.TurnSnapshots[added.Id] = pendingCheckpoints.Dequeue();
                            }

                            break;

                        case "message.completed":
                            ApplyMessageCompleted(evt, timestamp, byId, ordered);
                            break;

                        case "message.failed":
                            ApplyMessageFailed(evt, timestamp, byId, ordered);
                            break;

                        case "message.removed":
                            ApplyMessageRemoved(evt, byId, ordered, ref total);
                            break;

                        // ---- 子智能体记录（docs/01 §16）----
                        case "subagent.catalog":
                            {
                                MiaoWu.Core.Agents.Subagents.SubagentCatalogEntry child =
                                    ConversationJson.ReadSubagentCatalog(evt);
                                if (child != null)
                                {
                                    var existing = new MiaoWu.Core.Agents.Subagents.SubagentChildList();
                                    existing.Children.AddRange(transcript.SubagentChildren);
                                    existing.Add(child);
                                    transcript.SubagentChildren = existing.Children;
                                }

                                break;
                            }

                        case "subagent.descriptor":
                            {
                                // 首条权威：后写的同类型记录不能改写组装。
                                if (transcript.SubagentDescriptor == null)
                                {
                                    transcript.SubagentDescriptor = ConversationJson
                                        .ReadSubagentDescriptor(evt);
                                    if (transcript.SubagentDescriptor != null)
                                    {
                                        if (transcript.Kind == ConversationKind.Root)
                                        {
                                            transcript.Kind = ConversationKind.Subagent;
                                        }

                                        // descriptor 是身份与可恢复组装的权威：session.created 漏写的
                                        // 字段（外部调用方直接用公共 API 时可能发生）在这里补齐，
                                        // 否则索引重建会把父链接丢掉。
                                        if (string.IsNullOrEmpty(transcript.SubagentParentSessionId))
                                        {
                                            transcript.SubagentParentSessionId =
                                                transcript.SubagentDescriptor.ParentSessionId;
                                        }

                                        if (string.IsNullOrEmpty(transcript.SubagentName))
                                        {
                                            transcript.SubagentName = transcript.SubagentDescriptor.Name;
                                        }

                                        if (transcript.SubagentDepth <= 0)
                                        {
                                            transcript.SubagentDepth =
                                                transcript.SubagentDescriptor.Depth;
                                        }

                                        if (string.IsNullOrEmpty(transcript.SubagentLabel))
                                        {
                                            transcript.SubagentLabel = transcript.SubagentDescriptor.Label;
                                        }

                                        transcript.IsSeeded = transcript.IsSeeded
                                            || transcript.SubagentDescriptor.Seeded;
                                    }
                                }

                                break;
                            }

                        case "subagent.policy":
                            {
                                if (transcript.DelegatedScope == null)
                                {
                                    transcript.DelegatedScope = ConversationJson.ReadSubagentPolicy(evt);
                                }

                                break;
                            }

                        // 未知类型按向前兼容规则跳过。
                    }
                }
            }

            AgentMessage last = ordered.Count == 0 ? null : ordered[ordered.Count - 1];

            // 只有“尾巴上的助手消息还没收尾”才说明这一轮被打断。历史里更早的 streaming
            // 消息是之前几轮崩溃留下的：它们在内存里补成 interrupted 供展示，但后面的轮次
            // 已经完成，不能因此把整个会话一直判成未完成——否则每次打开都会重新落一条
            // interrupted 暂停，回答早就结束了还显示“已暂停”。
            bool unfinishedLastAssistant = last != null
                && last.Role == AgentMessageRole.Assistant
                && (last.Status == AgentMessageStatus.Streaming
                    || last.Status == AgentMessageStatus.Pending);

            foreach (AgentMessage message in ordered)
            {
                if (message.Role == AgentMessageRole.Assistant
                    && (message.Status == AgentMessageStatus.Streaming
                        || message.Status == AgentMessageStatus.Pending))
                {
                    message.Status = AgentMessageStatus.Interrupted;
                    message.StopReason = StopReason.Aborted;
                }
            }

            // 进程崩溃 / 被错误退出打断的轮次留作加载期信号（HasUnfinishedTurn）：
            // 由运行时在真正创建会话时转成“已暂停”并落盘，避免导出等只读重放误标。
            bool danglingTurn = false;
            if (last != null)
            {
                if (last.Role == AgentMessageRole.User)
                {
                    danglingTurn = true;
                }
                else if (last.Role == AgentMessageRole.Assistant)
                {
                    // 工具调用已经落盘、工具结果还没写：崩溃发生在执行工具的过程中。
                    danglingTurn = last.StopReason == StopReason.ToolUse
                        && last.Status == AgentMessageStatus.Completed;
                }
                else if (last.Role == AgentMessageRole.ToolResult)
                {
                    // 用户停止 / 失败时，取消路径也会补齐工具结果；那种情况前一条助手
                    // 已经是 Interrupted / Failed，不能再判成“崩溃未完成”。
                    AgentMessage previousAssistant = null;
                    for (int i = ordered.Count - 2; i >= 0; i--)
                    {
                        if (ordered[i].Role == AgentMessageRole.Assistant)
                        {
                            previousAssistant = ordered[i];
                            break;
                        }
                    }

                    danglingTurn = previousAssistant == null
                        || (previousAssistant.Status != AgentMessageStatus.Interrupted
                            && previousAssistant.Status != AgentMessageStatus.Failed);
                }
            }

            transcript.HasUnfinishedTurn = unfinishedLastAssistant || danglingTurn;

            if (!sawSessionCreated && ordered.Count > 0)
            {
                transcript.CreatedAt = ordered[0].CreatedAt;
            }

            if (ordered.Count > MaxMessagesInMemory)
            {
                ordered.RemoveRange(0, ordered.Count - MaxMessagesInMemory);
            }

            transcript.Messages = ordered;
            transcript.MessageCount = total;
            if (transcript.RuntimeContexts.Count > MaxRuntimeContextsInMemory)
            {
                transcript.RuntimeContexts.RemoveRange(
                    0,
                    transcript.RuntimeContexts.Count - MaxRuntimeContextsInMemory);
            }

            transcript.UpdatedAt = lastTimestamp;
            if (string.IsNullOrWhiteSpace(transcript.Title))
            {
                transcript.Title = DefaultSessionTitle;
            }

            return transcript;
        }

        private static void ApplySessionCreated(
            ConversationTranscript transcript,
            JsonValue evt,
            DateTimeOffset timestamp,
            ref bool sawSessionCreated)
        {
            sawSessionCreated = true;
            transcript.CreatedAt = timestamp;
            transcript.UpdatedAt = timestamp;

            string title = ConversationJson.GetString(evt, "title");
            if (!string.IsNullOrWhiteSpace(title))
            {
                transcript.Title = Truncate(title.Trim(), MaxTitleLength);
            }

            string workspaceId = ConversationJson.GetString(evt, "workspaceId");
            if (!string.IsNullOrEmpty(workspaceId))
            {
                transcript.WorkspaceId = workspaceId;
            }

            JsonValue fork = evt.Get("fork");
            if (fork != null && fork.Kind == JsonKind.Object)
            {
                transcript.ParentSessionId = ConversationJson.GetString(fork, "from");
                transcript.ForkedFromMessageId = ConversationJson.GetString(fork, "at");
                transcript.Kind = ConversationKind.Fork;
            }

            // 子智能体会话：kind + 直接在父级下面干活的事实（与分叉的前缀来源分开）。
            string kind = ConversationJson.GetString(evt, "kind");
            if (!string.IsNullOrEmpty(kind))
            {
                ConversationKind parsed = ConversationKindText.Parse(kind);
                if (parsed != ConversationKind.Root)
                {
                    transcript.Kind = parsed;
                }
            }
            else if (string.Equals(
                ConversationJson.GetString(evt, "subagentMode"),
                MiaoWu.Core.Agents.Subagents.SubagentModeText.Fork,
                StringComparison.OrdinalIgnoreCase))
            {
                // 旧数据可能只有 subagentMode 而没有 kind。
                transcript.IsSeeded = true;
            }

            transcript.SubagentParentSessionId =
                ConversationJson.GetString(evt, "subagentParentSessionId");
            transcript.SubagentName = ConversationJson.GetString(evt, "subagentName");
            transcript.SubagentDepth = ConversationJson.GetInt(evt, "subagentDepth");
            transcript.SubagentMode = ConversationJson.GetString(evt, "subagentMode");
            transcript.IsSeeded = transcript.IsSeeded || ConversationJson.GetBoolean(evt, "seeded");
            transcript.SubagentLabel = ConversationJson.GetString(evt, "subagentLabel");
            if (transcript.SubagentParentSessionId != null
                && transcript.Kind == ConversationKind.Root)
            {
                transcript.Kind = ConversationKind.Subagent;
            }

            ApplyModel(transcript, evt.Get("model"));
        }

        private static void ApplyRenamed(ConversationTranscript transcript, JsonValue evt)
        {
            string title = ConversationJson.GetString(evt, "title");
            if (!string.IsNullOrWhiteSpace(title))
            {
                transcript.Title = Truncate(title.Trim(), MaxTitleLength);
            }
        }

        private static void ApplyModel(ConversationTranscript transcript, JsonValue model)
        {
            if (model == null || model.Kind != JsonKind.Object)
            {
                return;
            }

            string providerId = ConversationJson.GetString(model, "providerId");
            string modelId = ConversationJson.GetString(model, "modelId");
            if (!string.IsNullOrEmpty(providerId))
            {
                transcript.ProviderId = providerId;
            }

            if (!string.IsNullOrEmpty(modelId))
            {
                transcript.ModelId = modelId;
            }
        }

        private static void ApplyCompacted(
            ConversationTranscript transcript,
            JsonValue evt,
            DateTimeOffset timestamp)
        {
            string summary = ConversationJson.GetString(evt, "summary");
            if (string.IsNullOrWhiteSpace(summary))
            {
                return;
            }

            transcript.Compaction = new AgentCompaction
            {
                Summary = summary,
                CoveredMessages = ConversationJson.GetInt(evt, "coveredMessages"),
                LastCoveredMessageId = ConversationJson.GetString(evt, "lastCoveredMessageId"),
                Epoch = ConversationJson.GetInt(evt, "epoch"),
                BeforeTokens = ConversationJson.GetInt(evt, "beforeTokens"),
                AfterTokens = ConversationJson.GetInt(evt, "afterTokens"),
                Reason = ConversationJson.GetString(evt, "reason"),
                CompactedAt = ConversationJson.ParseTimestamp(evt.Get("compactedAt"), timestamp)
            };
        }

        /// <summary>最近一条 <c>session.meter</c> 覆盖之前的读数；只保留最后一次。</summary>
        private static void ApplyMeter(ConversationTranscript transcript, JsonValue evt)
        {
            JsonValue statsNode = evt == null ? null : evt.Get("stats");
            if (statsNode != null && statsNode.Kind == JsonKind.Object)
            {
                transcript.Stats = new SessionStats
                {
                    Turns = ConversationJson.GetInt(statsNode, "turns"),
                    Steps = ConversationJson.GetInt(statsNode, "steps"),
                    LlmMs = ReadLong(statsNode, "llmMs"),
                    ToolMs = ReadLong(statsNode, "toolMs"),
                    TtftMs = ReadLong(statsNode, "ttftMs"),
                    TtftSteps = ConversationJson.GetInt(statsNode, "ttftSteps"),
                    DecodeMs = ReadLong(statsNode, "decodeMs"),
                    DecodeTokens = ConversationJson.GetInt(statsNode, "decodeTokens")
                };
            }

            JsonValue usageNode = evt == null ? null : evt.Get("usage");
            if (usageNode != null && usageNode.Kind == JsonKind.Object)
            {
                transcript.Usage = new SessionTokenUsage
                {
                    UncachedInput = ConversationJson.GetInt(usageNode, "uncachedInput"),
                    CacheRead = ConversationJson.GetInt(usageNode, "cacheRead"),
                    CacheWrite = ConversationJson.GetInt(usageNode, "cacheWrite"),
                    Output = ConversationJson.GetInt(usageNode, "output"),
                    Total = ConversationJson.GetInt(usageNode, "total")
                };
            }
        }

        private static long ReadLong(JsonValue node, string name)
        {
            JsonValue value = node == null ? null : node.Get(name);
            return value == null || value.Kind != JsonKind.Number ? 0 : value.AsLong(0);
        }

        /// <summary>运行时上下文快照：不参与消息计数，只按出现顺序收集。</summary>
        private static void ApplyRuntimeContext(
            ConversationTranscript transcript,
            JsonValue evt,
            DateTimeOffset timestamp)
        {
            RuntimeContextSnapshot snapshot = ConversationJson.ReadRuntimeContext(
                evt == null ? null : evt.Get("snapshot"),
                timestamp);
            if (snapshot == null)
            {
                return;
            }

            if (snapshot.CreatedAt == default(DateTimeOffset))
            {
                snapshot.CreatedAt = timestamp;
            }

            transcript.RuntimeContexts.Add(snapshot);
        }

        private static AgentMessage ApplyMessageAdded(
            JsonValue evt,
            DateTimeOffset timestamp,
            Dictionary<string, AgentMessage> byId,
            List<AgentMessage> ordered,
            ref int total)
        {
            AgentMessage message = ConversationJson.ReadMessage(evt.Get("message"));
            if (message == null)
            {
                return null;
            }

            if (message.CreatedAt == default(DateTimeOffset))
            {
                message.CreatedAt = timestamp;
            }

            AgentMessage existing;
            if (byId.TryGetValue(message.Id, out existing))
            {
                // 同一 ID 重复加入（乐观回显/重发）：原位替换，不增加计数。
                int index = ordered.IndexOf(existing);
                if (index >= 0)
                {
                    ordered[index] = message;
                }

                byId[message.Id] = message;
                return message;
            }

            byId.Add(message.Id, message);
            ordered.Add(message);
            total++;
            return message;
        }

        private static void ApplyMessageCompleted(
            JsonValue evt,
            DateTimeOffset timestamp,
            Dictionary<string, AgentMessage> byId,
            List<AgentMessage> ordered)
        {
            string messageId = ConversationJson.GetString(evt, "messageId");
            if (string.IsNullOrEmpty(messageId))
            {
                return;
            }

            AgentMessage message;
            if (!byId.TryGetValue(messageId, out message))
            {
                message = new AgentMessage
                {
                    Id = messageId,
                    Role = AgentMessageRole.Assistant,
                    CreatedAt = timestamp
                };
                byId.Add(messageId, message);
                ordered.Add(message);
            }

            message.Status = AgentMessageStatus.Completed;
            message.CompletedAt = timestamp;
            message.StopReason = ConversationJson.ParseStopReason(
                ConversationJson.GetString(evt, "stopReason"));

            JsonValue blocks = evt.Get("blocks");
            if (blocks != null && blocks.Kind == JsonKind.Array)
            {
                message.Blocks = ConversationJson.ReadBlocks(blocks);
            }

            TokenUsage usage = ConversationJson.ReadUsage(evt.Get("usage"));
            if (usage != null)
            {
                message.Usage = usage;
            }

            string modelId = ConversationJson.GetString(evt, "modelId");
            if (!string.IsNullOrEmpty(modelId))
            {
                message.ModelId = modelId;
            }

            string providerId = ConversationJson.GetString(evt, "providerId");
            if (!string.IsNullOrEmpty(providerId))
            {
                message.ProviderId = providerId;
            }
        }

        private static void ApplyMessageFailed(
            JsonValue evt,
            DateTimeOffset timestamp,
            Dictionary<string, AgentMessage> byId,
            List<AgentMessage> ordered)
        {
            string messageId = ConversationJson.GetString(evt, "messageId");
            if (string.IsNullOrEmpty(messageId))
            {
                return;
            }

            AgentMessage message;
            if (!byId.TryGetValue(messageId, out message))
            {
                message = new AgentMessage
                {
                    Id = messageId,
                    Role = AgentMessageRole.Assistant,
                    CreatedAt = timestamp
                };
                byId.Add(messageId, message);
                ordered.Add(message);
            }

            message.Status = AgentMessageStatus.Failed;
            message.StopReason = StopReason.Error;

            JsonValue blocks = evt.Get("blocks");
            if (blocks != null && blocks.Kind == JsonKind.Array)
            {
                message.Blocks = ConversationJson.ReadBlocks(blocks);
            }

            TokenUsage usage = ConversationJson.ReadUsage(evt.Get("usage"));
            if (usage != null)
            {
                message.Usage = usage;
            }

            AgentError error = ConversationJson.ReadError(evt.Get("error"));
            if (error != null)
            {
                message.ErrorMessage = error.Message;
            }
        }

        private static void ApplyMessageRemoved(
            JsonValue evt,
            Dictionary<string, AgentMessage> byId,
            List<AgentMessage> ordered,
            ref int total)
        {
            string messageId = ConversationJson.GetString(evt, "messageId");
            if (string.IsNullOrEmpty(messageId))
            {
                return;
            }

            AgentMessage existing;
            if (!byId.TryGetValue(messageId, out existing))
            {
                return;
            }

            byId.Remove(messageId);
            ordered.Remove(existing);
            if (total > 0)
            {
                total--;
            }
        }

        private void UpdateEntryAfterAppend(
            string sessionId,
            AgentMessage message,
            DateTimeOffset timestamp,
            bool persist)
        {
            lock (_indexGate)
            {
                ConversationIndex index = GetIndexUnsafe();
                ConversationIndexEntry entry = FindEntry(index, sessionId);
                if (entry == null)
                {
                    entry = new ConversationIndexEntry
                    {
                        SessionId = sessionId,
                        WorkspaceId = _workspaceId,
                        Title = DefaultSessionTitle,
                        CreatedAt = timestamp,
                        Preview = string.Empty
                    };
                    index.Sessions.Add(entry);
                }

                entry.MessageCount++;
                entry.UpdatedAt = timestamp;
                if (message.Role == AgentMessageRole.User)
                {
                    entry.Preview = ConversationJson.BuildPreview(
                        message.GetText(),
                        MaxPreviewLength);
                }

                if (!string.IsNullOrEmpty(message.ProviderId)
                    || !string.IsNullOrEmpty(message.ModelId))
                {
                    entry.LastModel = BuildModelRef(message.ProviderId, message.ModelId);
                }

                MarkIndexDirty(index, persist);
            }
        }

        private void UpdateEntryAfterCompletion(
            string sessionId,
            AgentMessage message,
            DateTimeOffset timestamp,
            AgentError error)
        {
            lock (_indexGate)
            {
                ConversationIndex index = GetIndexUnsafe();
                ConversationIndexEntry entry = FindEntry(index, sessionId);
                if (entry == null)
                {
                    entry = new ConversationIndexEntry
                    {
                        SessionId = sessionId,
                        WorkspaceId = _workspaceId,
                        Title = DefaultSessionTitle,
                        CreatedAt = timestamp,
                        MessageCount = 1
                    };
                    index.Sessions.Add(entry);
                }

                entry.UpdatedAt = timestamp;
                if (!string.IsNullOrEmpty(message.ProviderId)
                    || !string.IsNullOrEmpty(message.ModelId))
                {
                    entry.LastModel = BuildModelRef(message.ProviderId, message.ModelId);
                }

                string text = message.GetText();
                if (!string.IsNullOrEmpty(text))
                {
                    entry.Preview = ConversationJson.BuildPreview(text, MaxPreviewLength);
                }
                else if (error != null && !string.IsNullOrEmpty(error.Message))
                {
                    entry.Preview = ConversationJson.BuildPreview(
                        error.Message,
                        MaxPreviewLength);
                }

                MarkIndexDirty(index, persist: true);
            }
        }

        private void ReconcileIndex(ConversationTranscript transcript)
        {
            lock (_indexGate)
            {
                ConversationIndex index = GetIndexUnsafe();
                ConversationIndexEntry entry = FindEntry(index, transcript.SessionId);
                ConversationIndexEntry fresh = ToEntry(transcript);

                if (entry == null)
                {
                    index.Sessions.Add(fresh);
                    MarkIndexDirty(index, persist: true);
                    return;
                }

                bool changed = entry.MessageCount != fresh.MessageCount
                    || entry.IsPinned != fresh.IsPinned
                    || entry.IsArchived != fresh.IsArchived
                    || entry.IsPaused != fresh.IsPaused
                    || entry.Kind != fresh.Kind
                    || entry.SubagentCount != fresh.SubagentCount
                    || entry.SubagentDepth != fresh.SubagentDepth
                    || !string.Equals(entry.Title, fresh.Title, StringComparison.Ordinal)
                    || !string.Equals(entry.Preview, fresh.Preview, StringComparison.Ordinal)
                    || !string.Equals(entry.LastModel, fresh.LastModel, StringComparison.Ordinal)
                    || !string.Equals(
                        entry.SubagentParentSessionId,
                        fresh.SubagentParentSessionId,
                        StringComparison.Ordinal)
                    || !string.Equals(entry.SubagentName, fresh.SubagentName, StringComparison.Ordinal)
                    || !string.Equals(entry.SubagentLabel, fresh.SubagentLabel, StringComparison.Ordinal)
                    || entry.UpdatedAt != fresh.UpdatedAt;

                if (!changed)
                {
                    return;
                }

                entry.Title = fresh.Title;
                entry.Preview = fresh.Preview;
                entry.LastModel = fresh.LastModel;
                entry.MessageCount = fresh.MessageCount;
                entry.UpdatedAt = fresh.UpdatedAt;
                entry.CreatedAt = fresh.CreatedAt;
                entry.IsPinned = fresh.IsPinned;
                entry.IsArchived = fresh.IsArchived;
                entry.IsPaused = fresh.IsPaused;
                entry.Kind = fresh.Kind;
                entry.SubagentParentSessionId = fresh.SubagentParentSessionId;
                entry.SubagentName = fresh.SubagentName;
                entry.SubagentDepth = fresh.SubagentDepth;
                entry.SubagentLabel = fresh.SubagentLabel;
                entry.SubagentCount = fresh.SubagentCount;
                MarkIndexDirty(index, persist: true);
            }
        }

        private void UpsertEntry(ConversationIndexEntry entry, bool persist)
        {
            lock (_indexGate)
            {
                ConversationIndex index = GetIndexUnsafe();
                int existing = index.Sessions.FindIndex(e => string.Equals(
                    e.SessionId,
                    entry.SessionId,
                    StringComparison.Ordinal));

                if (existing >= 0)
                {
                    index.Sessions[existing] = entry;
                }
                else
                {
                    index.Sessions.Add(entry);
                }

                MarkIndexDirty(index, persist);
            }
        }

        private ConversationIndexEntry RequireEntry(
            ConversationIndex index,
            string sessionId,
            DateTimeOffset now)
        {
            ConversationIndexEntry entry = FindEntry(index, sessionId);
            if (entry != null)
            {
                return entry;
            }

            entry = new ConversationIndexEntry
            {
                SessionId = sessionId,
                WorkspaceId = _workspaceId,
                Title = DefaultSessionTitle,
                CreatedAt = now,
                UpdatedAt = now,
                MessageCount = 0
            };
            index.Sessions.Add(entry);
            return entry;
        }

        private void MarkIndexDirty(ConversationIndex index, bool persist)
        {
            SortEntries(index.Sessions);
            _indexDirty = true;
            if (persist)
            {
                TryPersistIndex(index);
            }
        }

        private void TryPersistIndex(ConversationIndex index)
        {
            try
            {
                AtomicFile.WriteAllText(IndexFilePath, JsonWriter.WriteIndented(
                    ConversationJson.WriteIndex(index)));
                _indexDirty = false;
            }
            catch (IOException)
            {
                _indexDirty = true;
            }
            catch (UnauthorizedAccessException)
            {
                _indexDirty = true;
            }
        }

        private static ConversationIndexEntry FindEntry(
            ConversationIndex index,
            string sessionId)
        {
            foreach (ConversationIndexEntry entry in index.Sessions)
            {
                if (entry != null && string.Equals(
                    entry.SessionId,
                    sessionId,
                    StringComparison.Ordinal))
                {
                    return entry;
                }
            }

            return null;
        }

        private static ConversationIndexEntry ToEntry(ConversationTranscript transcript)
        {
            var entry = new ConversationIndexEntry
            {
                SessionId = transcript.SessionId,
                WorkspaceId = transcript.WorkspaceId,
                Title = string.IsNullOrWhiteSpace(transcript.Title)
                    ? DefaultSessionTitle
                    : transcript.Title,
                CreatedAt = transcript.CreatedAt,
                UpdatedAt = transcript.UpdatedAt,
                IsPinned = transcript.IsPinned,
                IsArchived = transcript.IsArchived,
                IsPaused = transcript.IsPaused,
                MessageCount = transcript.MessageCount,
                LastModel = BuildModelRef(transcript.ProviderId, transcript.ModelId),
                Preview = string.Empty,
                ParentSessionId = transcript.ParentSessionId,
                ForkedFromMessageId = transcript.ForkedFromMessageId,
                Kind = transcript.Kind,
                SubagentParentSessionId = transcript.SubagentParentSessionId,
                SubagentName = transcript.SubagentName,
                SubagentDepth = transcript.SubagentDepth,
                SubagentLabel = transcript.SubagentLabel,
                SubagentCount = transcript.SubagentChildren == null
                    ? 0
                    : transcript.SubagentChildren.Count
            };

            for (int i = transcript.Messages.Count - 1; i >= 0; i--)
            {
                AgentMessage message = transcript.Messages[i];
                if (message == null
                    || message.Role != AgentMessageRole.Assistant
                    || message.Status == AgentMessageStatus.Streaming)
                {
                    continue;
                }

                string text = message.GetText();
                if (!string.IsNullOrEmpty(text))
                {
                    entry.Preview = ConversationJson.BuildPreview(text, MaxPreviewLength);
                    break;
                }
            }

            return entry;
        }

        private static void SortEntries(List<ConversationIndexEntry> entries)
        {
            entries.Sort(CompareEntries);
        }

        private static int CompareEntries(ConversationIndexEntry left, ConversationIndexEntry right)
        {
            if (left == null || right == null)
            {
                return left == null ? (right == null ? 0 : 1) : -1;
            }

            if (left.IsArchived != right.IsArchived)
            {
                return left.IsArchived ? 1 : -1;
            }

            if (left.IsPinned != right.IsPinned)
            {
                return left.IsPinned ? -1 : 1;
            }

            int byTime = right.UpdatedAt.CompareTo(left.UpdatedAt);
            if (byTime != 0)
            {
                return byTime;
            }

            return string.Compare(left.SessionId, right.SessionId, StringComparison.Ordinal);
        }

        private string RequireSessionFile(string sessionId)
        {
            string path = AgentWorkspaceLayout.GetSessionFilePath(_workspacePath, sessionId);
            if (!File.Exists(path))
            {
                throw new InvalidOperationException("会话不存在：" + sessionId);
            }

            return path;
        }

        private object GetSessionGate(string sessionId)
        {
            return _sessionGates.GetOrAdd(sessionId, _ => new object());
        }

        private long AppendEvent(
            string sessionId,
            string path,
            DateTimeOffset timestamp,
            string type,
            JsonValue body)
        {
            long last;
            if (!_lastSequences.TryGetValue(sessionId, out last))
            {
                last = ReadLastSequence(path);
            }

            long sequence = last + 1;
            string line = ConversationJson.BuildEventLine(sequence, timestamp, type, body);

            EnsureTrailingNewline(path);

            byte[] bytes = Utf8NoBom.GetBytes(line + "\n");
            using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }

            _lastSequences[sessionId] = sequence;
            return sequence;
        }

        /// <summary>
        /// 崩溃可能在文件中间留下一行未写完的 JSON。追加前先补一个换行，
        /// 让半行独立成行，重放时被丢弃，而不是和新事件粘在一起。
        /// </summary>
        /// <summary>分叉时按原事件形状写一行；序列号从 1 开始。</summary>
        private static void AppendLine(
            StringBuilder builder,
            ref long sequence,
            DateTimeOffset timestamp,
            string type,
            JsonValue body)
        {
            sequence++;
            builder.Append(ConversationJson.BuildEventLine(sequence, timestamp, type, body));
            builder.Append('\n');
        }

        private static bool PrefixContains(List<AgentMessage> prefix, string messageId)
        {
            foreach (AgentMessage message in prefix)
            {
                if (message != null && string.Equals(message.Id, messageId, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>分叉写新文件：先写同目录临时文件并 flush，再改名，避免留下半份会话。</summary>
        private static void WriteNewSessionFile(string path, string content)
        {
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string tempPath = path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                byte[] bytes = Utf8NoBom.GetBytes(content ?? string.Empty);
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }

                File.Move(tempPath, path);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch (Exception)
                {
                }
            }
        }

        /// <summary>默认分支标题「&lt;原标题&gt; · 分支 N」，N 是同一父会话下已有分支数 + 1。</summary>
        private string BuildBranchTitle(ConversationTranscript source, string parentSessionId)
        {
            int count = 1;
            lock (_indexGate)
            {
                ConversationIndex index = GetIndexUnsafe();
                foreach (ConversationIndexEntry entry in index.Sessions)
                {
                    if (entry != null
                        && string.Equals(entry.ParentSessionId, parentSessionId, StringComparison.Ordinal))
                    {
                        count++;
                    }
                }
            }

            string baseTitle = string.IsNullOrWhiteSpace(source.Title)
                ? DefaultSessionTitle
                : source.Title;
            return NormalizeTitle(baseTitle + " · 分支 " + count);
        }

        private static string BuildPrefixPreview(List<AgentMessage> prefix)
        {
            for (int i = prefix.Count - 1; i >= 0; i--)
            {
                AgentMessage message = prefix[i];
                if (message == null
                    || message.Role != AgentMessageRole.Assistant
                    || message.Status == AgentMessageStatus.Streaming)
                {
                    continue;
                }

                string text = message.GetText();
                if (!string.IsNullOrEmpty(text))
                {
                    return ConversationJson.BuildPreview(text, MaxPreviewLength);
                }
            }

            return string.Empty;
        }

        private string CreateUniqueSessionId()
        {
            for (int attempt = 0; attempt < 8; attempt++)
            {
                string id = AgentWorkspaceLayout.CreateSessionId(_clock.UtcNow);
                if (!File.Exists(AgentWorkspaceLayout.GetSessionFilePath(_workspacePath, id)))
                {
                    return id;
                }
            }

            return AgentWorkspaceLayout.CreateSessionId(_clock.UtcNow.AddSeconds(1));
        }

        /// <summary>
        /// 收集父会话与它的全部后代（版本分叉与子智能体成员两类边都跟）；
        /// 用已收集集合防环。
        /// </summary>
        private static void CollectSubtree(
            ConversationIndex index,
            string rootSessionId,
            List<string> doomed)
        {
            if (index == null || index.Sessions == null)
            {
                doomed.Add(rootSessionId);
                return;
            }

            doomed.Add(rootSessionId);
            for (int scan = 0; scan < doomed.Count; scan++)
            {
                string parent = doomed[scan];
                foreach (ConversationIndexEntry entry in index.Sessions)
                {
                    if (entry == null || doomed.Contains(entry.SessionId))
                    {
                        continue;
                    }

                    bool isForkChild = !string.IsNullOrEmpty(entry.ParentSessionId)
                        && string.Equals(entry.ParentSessionId, parent, StringComparison.Ordinal);
                    bool isSubagentChild = !string.IsNullOrEmpty(entry.SubagentParentSessionId)
                        && string.Equals(
                            entry.SubagentParentSessionId,
                            parent,
                            StringComparison.Ordinal);
                    if (!isForkChild && !isSubagentChild)
                    {
                        continue;
                    }

                    doomed.Add(entry.SessionId);
                }
            }
        }

        private static void EnsureTrailingNewline(string path)
        {
            if (!File.Exists(path))
            {
                return;
            }

            using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            {
                if (stream.Length == 0)
                {
                    return;
                }

                stream.Seek(-1, SeekOrigin.End);
                int last = stream.ReadByte();
                if (last == '\n')
                {
                    return;
                }

                stream.Seek(0, SeekOrigin.End);
                stream.WriteByte((byte)'\n');
                stream.Flush(true);
            }
        }

        /// <summary>
        /// 文件里是否已经有这个 childId 的成员记录（重放按 childId 去重，索引计数必须同口径）。
        /// </summary>
        private static bool HasCatalogChild(string path, string childSessionId)
        {
            if (!File.Exists(path) || string.IsNullOrEmpty(childSessionId))
            {
                return false;
            }

            try
            {
                using (var reader = new StreamReader(path, Utf8NoBom, true))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (line.Length == 0 || line.IndexOf(childSessionId, StringComparison.Ordinal) < 0)
                        {
                            continue;
                        }

                        try
                        {
                            JsonValue evt = JsonParser.Parse(line);
                            if (evt == null || evt.Kind != JsonKind.Object)
                            {
                                continue;
                            }

                            if (!string.Equals(
                                ConversationJson.GetString(evt, "type"),
                                "subagent.catalog",
                                StringComparison.Ordinal))
                            {
                                continue;
                            }

                            if (string.Equals(
                                ConversationJson.GetString(evt, "childId"),
                                childSessionId,
                                StringComparison.Ordinal))
                            {
                                return true;
                            }
                        }
                        catch (Exception)
                        {
                            // 半行 / 坏行：继续看下一行。
                        }
                    }
                }
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }

            return false;
        }

        /// <summary>
        /// 文件里是否已经有指定类型的事件。descriptor / policy 的“首条权威”靠它：
        /// 只扫文件，不重放（重放要读全量消息，代价不值得）。
        /// </summary>
        private static bool HasEvent(string path, string type)
        {
            if (!File.Exists(path) || string.IsNullOrEmpty(type))
            {
                return false;
            }

            try
            {
                using (var reader = new StreamReader(path, Utf8NoBom, true))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (line.Length == 0 || line.IndexOf(type, StringComparison.Ordinal) < 0)
                        {
                            continue;
                        }

                        try
                        {
                            JsonValue evt = JsonParser.Parse(line);
                            if (evt != null
                                && evt.Kind == JsonKind.Object
                                && string.Equals(
                                    ConversationJson.GetString(evt, "type"),
                                    type,
                                    StringComparison.Ordinal))
                            {
                                return true;
                            }
                        }
                        catch (Exception)
                        {
                            // 半行 / 坏行：继续看下一行。
                        }
                    }
                }
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }

            return false;
        }

        /// <summary>读文件尾部最后一个可解析事件的 seq；文件不存在或损坏时返回 0。</summary>
        private static long ReadLastSequence(string path)
        {
            if (!File.Exists(path))
            {
                return 0;
            }

            try
            {
                using (var stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite))
                {
                    long length = stream.Length;
                    if (length == 0)
                    {
                        return 0;
                    }

                    int take = (int)Math.Min(length, TailReadBytes);
                    byte[] buffer = new byte[take];
                    stream.Seek(-take, SeekOrigin.End);
                    int read = 0;
                    while (read < take)
                    {
                        int chunk = stream.Read(buffer, read, take - read);
                        if (chunk <= 0)
                        {
                            break;
                        }

                        read += chunk;
                    }

                    string tail = Utf8NoBom.GetString(buffer, 0, read);
                    string[] lines = tail.Split('\n');
                    for (int i = lines.Length - 1; i >= 0; i--)
                    {
                        string line = lines[i].Trim('\r', ' ', '\t');
                        if (line.Length == 0)
                        {
                            continue;
                        }

                        try
                        {
                            JsonValue evt = JsonParser.Parse(line);
                            JsonValue seq = evt == null ? null : evt.Get("seq");
                            if (seq != null && seq.Kind == JsonKind.Number)
                            {
                                return seq.AsLong();
                            }
                        }
                        catch (Exception)
                        {
                            // 继续向前找上一行。
                        }
                    }
                }
            }
            catch (IOException)
            {
                return 0;
            }
            catch (UnauthorizedAccessException)
            {
                return 0;
            }

            return 0;
        }

        private static JsonValue WriteBlocks(List<AgentContentBlock> blocks)
        {
            JsonValue array = JsonValue.NewArray();
            if (blocks != null)
            {
                foreach (AgentContentBlock block in blocks)
                {
                    if (block != null)
                    {
                        array.Add(ConversationJson.WriteBlock(block));
                    }
                }
            }

            return array;
        }

        private static string RequireSessionId(string sessionId)
        {
            if (!AgentWorkspaceLayout.IsValidSessionId(sessionId))
            {
                throw new ArgumentException(
                    "会话 ID 只能包含字母、数字、下划线与连字符，且长度不超过 64。",
                    nameof(sessionId));
            }

            return sessionId;
        }

        private static string NormalizeTitle(string title)
        {
            if (string.IsNullOrWhiteSpace(title))
            {
                return DefaultSessionTitle;
            }

            return Truncate(title.Trim(), MaxTitleLength);
        }

        private static string Truncate(string value, int maxLength)
        {
            if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
            {
                return value;
            }

            int cut = maxLength;
            if (char.IsHighSurrogate(value[cut - 1]))
            {
                cut--;
            }

            return value.Substring(0, cut);
        }

        private static string BuildModelRef(string providerId, string modelId)
        {
            if (string.IsNullOrEmpty(providerId))
            {
                return modelId;
            }

            if (string.IsNullOrEmpty(modelId))
            {
                return providerId;
            }

            return providerId + "/" + modelId;
        }

        private static void AddIfNotEmpty(JsonValue node, string name, string value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                node[name] = JsonValue.From(value);
            }
        }
    }
}
