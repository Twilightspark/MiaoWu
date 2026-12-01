using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using MiaoWu.Core.Versions;
using MiaoWu.Infrastructure.Json;
using MiaoWu.Infrastructure.Storage;

namespace MiaoWu.Infrastructure.Versions
{
    /// <summary>
    /// <c>index.json</c> 的读写。索引是派生数据：缺失 / 损坏 / 与 snapshots 目录不一致时
    /// 从各清单的头行重建，不影响已有版本。
    /// </summary>
    public sealed class VersionIndexStore
    {
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        private readonly string _versionsRoot;
        private readonly VersionManifestStore _manifests;

        public VersionIndexStore(string versionsRoot)
        {
            if (string.IsNullOrWhiteSpace(versionsRoot))
            {
                throw new ArgumentException("版本库根目录不能为空。", nameof(versionsRoot));
            }

            _versionsRoot = Path.GetFullPath(versionsRoot);
            _manifests = new VersionManifestStore(_versionsRoot);
        }

        public string IndexFilePath
        {
            get { return Path.Combine(_versionsRoot, VersionStoreLayout.IndexFileName); }
        }

        /// <summary>读取索引；不可用或不一致时重建。</summary>
        public VersionLibraryIndex LoadOrRebuild(string workspacePath)
        {
            IReadOnlyList<string> manifestIds = _manifests.ListSnapshotIds();
            VersionLibraryIndex index = TryLoad(workspacePath);
            if (index == null || !IsConsistent(index, manifestIds))
            {
                index = Rebuild(workspacePath);
            }

            return index;
        }

        /// <summary>原子写索引。FAT32 上 <see cref="AtomicFile"/> 会退化为改名 + 删除。</summary>
        public void Save(VersionLibraryIndex index)
        {
            if (index == null)
            {
                throw new ArgumentNullException(nameof(index));
            }

            Directory.CreateDirectory(_versionsRoot);
            index.SchemaVersion = VersionLibraryIndex.CurrentSchemaVersion;
            index.UpdatedAt = index.UpdatedAt == default(DateTimeOffset)
                ? DateTimeOffset.UtcNow
                : index.UpdatedAt;

            AtomicFile.WriteAllText(IndexFilePath, JsonWriter.WriteIndented(ToJson(index)));
        }

        /// <summary>扫描 snapshots 目录，只读每个清单的头行重建索引。</summary>
        public VersionLibraryIndex Rebuild(string workspacePath)
        {
            var index = new VersionLibraryIndex
            {
                WorkspacePath = NormalizeWorkspacePath(workspacePath),
                UpdatedAt = DateTimeOffset.UtcNow
            };

            IReadOnlyList<string> ids = _manifests.ListSnapshotIds();
            foreach (string id in ids)
            {
                try
                {
                    VersionSnapshot snapshot = _manifests.ReadHeader(id);
                    snapshot.Entries = null;
                    index.Snapshots.Add(snapshot);
                }
                catch (VersionStoreException exception) when (exception.Kind == VersionErrorKind.Corrupt)
                {
                    index.CorruptCount++;
                    index.Snapshots.Add(new VersionSnapshot
                    {
                        Id = id,
                        Branch = VersionBranchNames.Main,
                        CreatedAt = BestEffortTimestamp(id),
                        Trigger = VersionTrigger.Auto,
                        Stats = new VersionStats(),
                        IsCorrupt = true
                    });
                }
                catch (VersionStoreException exception) when (exception.Kind == VersionErrorKind.NotFound)
                {
                    // 重建期间被清理：忽略。
                }
            }

            index.Snapshots.Sort((a, b) => a.CreatedAt.CompareTo(b.CreatedAt));

            // 每个分支的 head 取该分支最新的可读版本；损坏的清单只出现在列表里。
            foreach (VersionSnapshot snapshot in index.Snapshots)
            {
                if (snapshot.IsCorrupt)
                {
                    continue;
                }

                string branch = string.IsNullOrEmpty(snapshot.Branch)
                    ? VersionBranchNames.Main
                    : snapshot.Branch;

                string current;
                if (!index.Refs.TryGetValue(branch, out current)
                    || string.CompareOrdinal(current, snapshot.Id) < 0)
                {
                    index.Refs[branch] = snapshot.Id;
                }
            }

            VersionSnapshot newest = null;
            for (int i = index.Snapshots.Count - 1; i >= 0; i--)
            {
                if (!index.Snapshots[i].IsCorrupt)
                {
                    newest = index.Snapshots[i];
                    break;
                }
            }

            if (newest != null)
            {
                index.HeadBranch = string.IsNullOrEmpty(newest.Branch)
                    ? VersionBranchNames.Main
                    : newest.Branch;
                index.HeadSnapshotId = newest.Id;
            }
            else if (index.Snapshots.Count > 0)
            {
                index.HeadBranch = VersionBranchNames.Main;
                index.HeadSnapshotId = null;
            }

            if (index.Refs.Count == 0)
            {
                index.Refs[VersionBranchNames.Main] = null;
            }

            return index;
        }

        private VersionLibraryIndex TryLoad(string workspacePath)
        {
            string path = IndexFilePath;
            if (!File.Exists(path))
            {
                return null;
            }

            try
            {
                string text = File.ReadAllText(path, Utf8NoBom);
                JsonValue root = JsonParser.Parse(text);
                if (root == null || root.Kind != JsonKind.Object)
                {
                    return null;
                }

                int schema = GetInt(root, "schema", 0);
                if (schema <= 0 || schema > VersionLibraryIndex.CurrentSchemaVersion)
                {
                    return null;
                }

                var index = new VersionLibraryIndex
                {
                    SchemaVersion = schema,
                    WorkspacePath = GetString(root, "workspace") ?? NormalizeWorkspacePath(workspacePath),
                    UpdatedAt = ParseTimestamp(root.Get("updatedAt"), DateTimeOffset.UtcNow),
                    CorruptCount = GetInt(root, "corrupt", 0)
                };

                ReadHead(root.Get("head"), index);

                JsonValue refs = root.Get("refs");
                if (refs != null && refs.Kind == JsonKind.Object)
                {
                    foreach (KeyValuePair<string, JsonValue> pair in refs.Members)
                    {
                        if (!VersionBranchNames.IsValid(pair.Key)
                            || pair.Value == null
                            || pair.Value.Kind != JsonKind.String)
                        {
                            continue;
                        }

                        string head = pair.Value.AsString();
                        if (VersionIds.IsValid(head))
                        {
                            index.Refs[pair.Key] = head;
                        }
                    }
                }

                JsonValue snapshots = root.Get("snapshots");
                if (snapshots != null && snapshots.Kind == JsonKind.Array)
                {
                    foreach (JsonValue node in snapshots.Items)
                    {
                        VersionSnapshot snapshot = ReadSnapshot(node);
                        if (snapshot != null)
                        {
                            index.Snapshots.Add(snapshot);
                        }
                    }
                }

                index.Snapshots.Sort((a, b) => a.CreatedAt.CompareTo(b.CreatedAt));
                return index;
            }
            catch (Exception)
            {
                // 损坏的索引直接丢弃，由重建兜底。
                return null;
            }
        }

        private bool IsConsistent(VersionLibraryIndex index, IReadOnlyList<string> manifestIds)
        {
            var known = new HashSet<string>(StringComparer.Ordinal);
            foreach (VersionSnapshot snapshot in index.Snapshots)
            {
                if (snapshot != null && !known.Add(snapshot.Id))
                {
                    return false;
                }
            }

            var onDisk = new HashSet<string>(StringComparer.Ordinal);
            foreach (string id in manifestIds)
            {
                onDisk.Add(id);
            }

            if (known.Count != onDisk.Count)
            {
                return false;
            }

            foreach (string id in known)
            {
                if (!onDisk.Contains(id))
                {
                    return false;
                }
            }

            foreach (KeyValuePair<string, string> pair in index.Refs)
            {
                if (!string.IsNullOrEmpty(pair.Value) && !known.Contains(pair.Value))
                {
                    return false;
                }
            }

            if (!string.IsNullOrEmpty(index.HeadSnapshotId) && !known.Contains(index.HeadSnapshotId))
            {
                return false;
            }

            return true;
        }

        private static void ReadHead(JsonValue node, VersionLibraryIndex index)
        {
            index.HeadBranch = VersionBranchNames.Main;
            if (node == null)
            {
                return;
            }

            // 旧索引里 head 是字符串；新索引是 { branch, snapshot }。
            if (node.Kind == JsonKind.String)
            {
                string legacy = node.AsString();
                if (VersionIds.IsValid(legacy))
                {
                    index.HeadSnapshotId = legacy;
                }

                return;
            }

            if (node.Kind != JsonKind.Object)
            {
                return;
            }

            string branch = GetString(node, "branch");
            if (!string.IsNullOrEmpty(branch) && VersionBranchNames.IsValid(branch))
            {
                index.HeadBranch = branch;
            }

            string snapshotId = GetString(node, "snapshot");
            if (VersionIds.IsValid(snapshotId))
            {
                index.HeadSnapshotId = snapshotId;
            }
        }

        private static VersionSnapshot ReadSnapshot(JsonValue node)
        {
            if (node == null || node.Kind != JsonKind.Object)
            {
                return null;
            }

            string id = GetString(node, "id");
            if (!VersionIds.IsValid(id))
            {
                return null;
            }

            var snapshot = new VersionSnapshot
            {
                Id = id,
                ParentId = GetString(node, "parent"),
                Branch = GetString(node, "branch") ?? VersionBranchNames.Main,
                RestoredFrom = GetString(node, "restoredFrom"),
                CreatedAt = ParseTimestamp(node.Get("createdAt"), DateTimeOffset.MinValue),
                Trigger = VersionTriggerText.Parse(GetString(node, "trigger")),
                Label = GetString(node, "label"),
                SessionId = GetString(node, "sessionId"),
                Turn = GetInt(node, "turn", 0),
                IsPinned = GetBoolean(node, "pinned", false),
                LibraryBytes = GetLong(node, "libraryBytes", 0),
                IsCorrupt = GetBoolean(node, "corrupt", false),
                Entries = null,
                Stats = new VersionStats()
            };

            if (snapshot.CreatedAt == DateTimeOffset.MinValue)
            {
                snapshot.CreatedAt = BestEffortTimestamp(id);
            }

            if (!string.IsNullOrEmpty(snapshot.ParentId) && !VersionIds.IsValid(snapshot.ParentId))
            {
                snapshot.ParentId = null;
            }

            if (!VersionBranchNames.IsValid(snapshot.Branch))
            {
                snapshot.Branch = VersionBranchNames.Main;
            }

            JsonValue stats = node.Get("stats");
            if (stats != null && stats.Kind == JsonKind.Object)
            {
                snapshot.Stats.Files = GetInt(stats, "files", 0);
                snapshot.Stats.Bytes = GetLong(stats, "bytes", 0);
                snapshot.Stats.Added = GetInt(stats, "added", 0);
                snapshot.Stats.Modified = GetInt(stats, "modified", 0);
                snapshot.Stats.Deleted = GetInt(stats, "deleted", 0);
                snapshot.Stats.Skipped = GetInt(stats, "skipped", 0);
                snapshot.Stats.Unstable = GetInt(stats, "unstable", 0);
                snapshot.Stats.Restored = GetInt(stats, "restored", 0);
                snapshot.Stats.Moved = GetInt(stats, "moved", 0);
                snapshot.Stats.Failed = GetInt(stats, "failed", 0);
            }

            return snapshot;
        }

        private static JsonValue ToJson(VersionLibraryIndex index)
        {
            JsonValue root = JsonValue.NewObject();
            root["schema"] = JsonValue.From(VersionLibraryIndex.CurrentSchemaVersion);
            root["workspace"] = StringValue(index.WorkspacePath);

            JsonValue head = JsonValue.NewObject();
            head["branch"] = StringValue(
                string.IsNullOrEmpty(index.HeadBranch) ? VersionBranchNames.Main : index.HeadBranch);
            head["snapshot"] = StringValue(index.HeadSnapshotId);
            root["head"] = head;

            JsonValue refs = JsonValue.NewObject();
            if (index.Refs != null)
            {
                foreach (KeyValuePair<string, string> pair in index.Refs)
                {
                    if (VersionBranchNames.IsValid(pair.Key))
                    {
                        refs[pair.Key] = StringValue(pair.Value);
                    }
                }
            }

            root["refs"] = refs;

            JsonValue snapshots = JsonValue.NewArray();
            foreach (VersionSnapshot snapshot in index.Snapshots ?? new List<VersionSnapshot>())
            {
                if (snapshot == null || !VersionIds.IsValid(snapshot.Id))
                {
                    continue;
                }

                JsonValue node = JsonValue.NewObject();
                node["id"] = JsonValue.From(snapshot.Id);
                node["parent"] = StringValue(snapshot.ParentId);
                node["branch"] = StringValue(
                    string.IsNullOrEmpty(snapshot.Branch) ? VersionBranchNames.Main : snapshot.Branch);
                node["restoredFrom"] = StringValue(snapshot.RestoredFrom);
                node["createdAt"] = JsonValue.From(FormatTimestamp(snapshot.CreatedAt));
                node["trigger"] = JsonValue.From(VersionTriggerText.ToJson(snapshot.Trigger));
                node["label"] = StringValue(snapshot.Label);
                node["sessionId"] = StringValue(snapshot.SessionId);
                node["turn"] = JsonValue.From(snapshot.Turn);
                node["pinned"] = JsonValue.From(snapshot.IsPinned);
                node["corrupt"] = JsonValue.From(snapshot.IsCorrupt);
                node["libraryBytes"] = JsonValue.From(snapshot.LibraryBytes);

                VersionStats stats = snapshot.Stats ?? new VersionStats();
                JsonValue statsNode = JsonValue.NewObject();
                statsNode["files"] = JsonValue.From(stats.Files);
                statsNode["bytes"] = JsonValue.From(stats.Bytes);
                statsNode["added"] = JsonValue.From(stats.Added);
                statsNode["modified"] = JsonValue.From(stats.Modified);
                statsNode["deleted"] = JsonValue.From(stats.Deleted);
                statsNode["skipped"] = JsonValue.From(stats.Skipped);
                statsNode["unstable"] = JsonValue.From(stats.Unstable);
                statsNode["restored"] = JsonValue.From(stats.Restored);
                statsNode["moved"] = JsonValue.From(stats.Moved);
                statsNode["failed"] = JsonValue.From(stats.Failed);
                node["stats"] = statsNode;

                snapshots.Add(node);
            }

            root["snapshots"] = snapshots;
            root["corrupt"] = JsonValue.From(index.CorruptCount);
            root["updatedAt"] = JsonValue.From(FormatTimestamp(index.UpdatedAt));
            return root;
        }

        /// <summary>从版本 id 的时间前缀反推创建时间；格式不对时用当前时间。</summary>
        private static DateTimeOffset BestEffortTimestamp(string snapshotId)
        {
            DateTimeOffset parsed;
            if (!string.IsNullOrEmpty(snapshotId)
                && snapshotId.Length >= 22
                && DateTimeOffset.TryParseExact(
                    snapshotId.Substring(1, 21),
                    "yyyyMMdd'T'HHmmssfff'Z'",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out parsed))
            {
                return parsed;
            }

            return DateTimeOffset.UtcNow;
        }

        private static string NormalizeWorkspacePath(string workspacePath)
        {
            if (string.IsNullOrWhiteSpace(workspacePath))
            {
                return null;
            }

            try
            {
                return Path.GetFullPath(workspacePath)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch (Exception)
            {
                return workspacePath;
            }
        }

        private static JsonValue StringValue(string value)
        {
            return value == null ? JsonValue.Null : JsonValue.From(value);
        }

        private static string GetString(JsonValue node, string name)
        {
            JsonValue value = node == null ? null : node.Get(name);
            return value == null || value.Kind != JsonKind.String ? null : value.AsString();
        }

        private static int GetInt(JsonValue node, string name, int fallback)
        {
            JsonValue value = node == null ? null : node.Get(name);
            return value == null || value.Kind != JsonKind.Number ? fallback : value.AsInt(fallback);
        }

        private static long GetLong(JsonValue node, string name, long fallback)
        {
            JsonValue value = node == null ? null : node.Get(name);
            return value == null || value.Kind != JsonKind.Number ? fallback : value.AsLong(fallback);
        }

        private static bool GetBoolean(JsonValue node, string name, bool fallback)
        {
            JsonValue value = node == null ? null : node.Get(name);
            return value == null || value.Kind != JsonKind.Boolean ? fallback : value.AsBoolean(fallback);
        }

        private static DateTimeOffset ParseTimestamp(JsonValue node, DateTimeOffset fallback)
        {
            if (node == null || node.Kind != JsonKind.String)
            {
                return fallback;
            }

            DateTimeOffset parsed;
            return DateTimeOffset.TryParse(
                node.AsString(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out parsed)
                ? parsed
                : fallback;
        }

        private static string FormatTimestamp(DateTimeOffset value)
        {
            return value.ToUniversalTime().ToString(
                "yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
                CultureInfo.InvariantCulture);
        }
    }
}
