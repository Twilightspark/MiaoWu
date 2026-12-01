using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using MiaoWu.Core.Versions;
using MiaoWu.Infrastructure.Json;

namespace MiaoWu.Infrastructure.Versions
{
    /// <summary>
    /// 快照清单的读写：<c>snapshots\&lt;id&gt;.mwv</c> = 魔数 <c>MWV1</c> + Deflate(UTF-8 JSONL)。
    /// </summary>
    /// <remarks>
    /// <para>第 1 行是头（id / parent / branch / 来源 / 统计 / 跳过原因），之后每行一个文件。
    /// 流式读取，不把两万条文件变成一棵 JSON DOM。</para>
    /// <para>清单是不可信输入：路径非法、重复、哈希格式错误、截断或解压超限都判损坏，
    /// 由上层跳过这个版本，不影响其他版本。</para>
    /// </remarks>
    public sealed class VersionManifestStore
    {
        public const string Magic = "MWV1";
        public const int SchemaVersion = 1;

        /// <summary>清单解压后的硬上限，防止压缩炸弹。</summary>
        private const long MaxManifestBytes = 64L * 1024 * 1024;

        private const int MaxHeaderLineLength = 64 * 1024;
        private const int MaxEntryLineLength = 8 * 1024;
        private const int MaxEntries = 200000;

        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        private readonly string _versionsRoot;
        private readonly string _snapshotsDirectory;

        public VersionManifestStore(string versionsRoot)
        {
            if (string.IsNullOrWhiteSpace(versionsRoot))
            {
                throw new ArgumentException("版本库根目录不能为空。", nameof(versionsRoot));
            }

            _versionsRoot = Path.GetFullPath(versionsRoot);
            _snapshotsDirectory = Path.Combine(_versionsRoot, VersionStoreLayout.SnapshotsDirectoryName);
        }

        public string SnapshotsDirectory
        {
            get { return _snapshotsDirectory; }
        }

        /// <summary>写出清单，返回落盘字节数（用于配额统计）。</summary>
        public long Write(VersionSnapshot snapshot)
        {
            if (snapshot == null || !VersionIds.IsValid(snapshot.Id))
            {
                throw new VersionStoreException(
                    VersionErrorKind.InvalidId,
                    "版本 id 格式不合法，无法写清单。",
                    "重试保存；连续失败请检查版本库目录。");
            }

            Directory.CreateDirectory(_snapshotsDirectory);
            byte[] payload = BuildPayload(snapshot);
            string target = GetManifestPath(snapshot.Id);
            string tempPath = Path.Combine(
                _versionsRoot,
                VersionStoreLayout.TempDirectoryName,
                snapshot.Id + "." + Guid.NewGuid().ToString("N") + ".tmp");

            Directory.CreateDirectory(Path.GetDirectoryName(tempPath));
            try
            {
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    byte[] magic = Encoding.ASCII.GetBytes(Magic);
                    stream.Write(magic, 0, magic.Length);
                    stream.Write(payload, 0, payload.Length);
                    stream.Flush(true);
                }

                if (File.Exists(target))
                {
                    // 同一 id 重写（回退后的 S1 补统计）：优先原子替换，FAT32 上退化为改名。
                    try
                    {
                        File.Replace(tempPath, target, null, true);
                    }
                    catch (Exception exception) when (
                        exception is IOException
                        || exception is PlatformNotSupportedException
                        || exception is UnauthorizedAccessException)
                    {
                        File.Delete(target);
                        File.Move(tempPath, target);
                    }
                }
                else
                {
                    File.Move(tempPath, target);
                }

                return payload.Length + Magic.Length;
            }
            catch (Exception exception) when (
                exception is IOException
                || exception is UnauthorizedAccessException)
            {
                throw new VersionStoreException(
                    VersionErrorKind.Io,
                    "写入版本清单失败：" + exception.Message,
                    "检查磁盘空间与目录权限后重试。",
                    exception);
            }
            finally
            {
                TryDelete(tempPath);
            }
        }

        /// <summary>读取完整清单（含文件）。损坏时抛 <see cref="VersionStoreException"/>。</summary>
        public VersionSnapshot Read(string snapshotId)
        {
            VersionSnapshot snapshot = ReadCore(snapshotId, true);
            return snapshot;
        }

        /// <summary>只读头行；索引重建时用，避免把每个版本的文件都读进内存。</summary>
        public VersionSnapshot ReadHeader(string snapshotId)
        {
            return ReadCore(snapshotId, false);
        }

        /// <summary>删除清单文件；不存在返回 false。</summary>
        public bool Delete(string snapshotId)
        {
            if (!VersionIds.IsValid(snapshotId))
            {
                return false;
            }

            try
            {
                string path = GetManifestPath(snapshotId);
                if (File.Exists(path))
                {
                    File.Delete(path);
                    return true;
                }
            }
            catch (Exception exception)
            {
                throw new VersionStoreException(
                    VersionErrorKind.Io,
                    "删除版本清单失败：" + exception.Message,
                    "关闭占用程序后重试。",
                    exception);
            }

            return false;
        }

        public long GetManifestBytes(string snapshotId)
        {
            if (!VersionIds.IsValid(snapshotId))
            {
                return 0;
            }

            try
            {
                var info = new FileInfo(GetManifestPath(snapshotId));
                return info.Exists ? info.Length : 0;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        /// <summary>列出目录里格式合法的清单 id。</summary>
        public IReadOnlyList<string> ListSnapshotIds()
        {
            var list = new List<string>();
            if (!Directory.Exists(_snapshotsDirectory))
            {
                return list;
            }

            string[] files;
            try
            {
                files = Directory.GetFiles(_snapshotsDirectory, "*" + VersionStoreLayout.ManifestExtension);
            }
            catch (Exception)
            {
                return list;
            }

            foreach (string file in files)
            {
                string id = Path.GetFileNameWithoutExtension(file);
                if (VersionIds.IsValid(id))
                {
                    list.Add(id);
                }
            }

            list.Sort(StringComparer.Ordinal);
            return list;
        }

        public string GetManifestPath(string snapshotId)
        {
            if (!VersionIds.IsValid(snapshotId))
            {
                throw new ArgumentException("版本 id 格式不合法。", nameof(snapshotId));
            }

            return Path.Combine(_snapshotsDirectory, snapshotId + VersionStoreLayout.ManifestExtension);
        }

        private VersionSnapshot ReadCore(string snapshotId, bool includeEntries)
        {
            if (!VersionIds.IsValid(snapshotId))
            {
                throw new VersionStoreException(
                    VersionErrorKind.InvalidId,
                    "版本 id 格式不合法。",
                    "从版本列表重新选择。");
            }

            string path = GetManifestPath(snapshotId);
            if (!File.Exists(path))
            {
                throw new VersionStoreException(
                    VersionErrorKind.NotFound,
                    "找不到版本 " + snapshotId + "。",
                    "刷新版本列表；如果刚清理过历史，这个版本已不可用。");
            }

            try
            {
                using (var stream = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                {
                    var magic = new byte[Magic.Length];
                    int read = stream.Read(magic, 0, magic.Length);
                    if (read != magic.Length
                        || !string.Equals(Encoding.ASCII.GetString(magic), Magic, StringComparison.Ordinal))
                    {
                        throw Corrupt("版本清单的魔数不正确。");
                    }

                    using (var limited = new LimitedReadStream(
                        new DeflateStream(stream, CompressionMode.Decompress),
                        MaxManifestBytes))
                    using (var reader = new StreamReader(limited, Utf8NoBom, true, 8192))
                    {
                        string headerLine = ReadBoundedLine(reader, MaxHeaderLineLength);
                        if (headerLine == null)
                        {
                            throw Corrupt("版本清单缺少头行。");
                        }

                        VersionSnapshot snapshot = ParseHeader(headerLine, snapshotId);
                        if (!includeEntries)
                        {
                            snapshot.Entries = null;
                            return snapshot;
                        }

                        var entries = new List<VersionEntry>();
                        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        string line;
                        while ((line = ReadBoundedLine(reader, MaxEntryLineLength)) != null)
                        {
                            if (line.Length == 0)
                            {
                                continue;
                            }

                            if (entries.Count >= MaxEntries)
                            {
                                throw Corrupt("版本清单的文件条目超过上限。");
                            }

                            VersionEntry entry = ParseEntry(line);
                            if (!seenPaths.Add(entry.Path))
                            {
                                // 大小写冲突 / 重复路径：清单不可信，整份判损坏。
                                throw Corrupt("版本清单包含重复路径：" + entry.Path);
                            }

                            entries.Add(entry);
                        }

                        entries.Sort((a, b) => WorkspaceScanPolicy.ComparePaths(a.Path, b.Path));
                        snapshot.Entries = entries;
                        snapshot.Stats = snapshot.Stats ?? new VersionStats();
                        snapshot.Stats.Files = entries.Count;
                        return snapshot;
                    }
                }
            }
            catch (VersionStoreException)
            {
                throw;
            }
            catch (InvalidDataException)
            {
                throw Corrupt("版本清单解压失败。");
            }
            catch (Exception exception) when (
                exception is IOException
                || exception is UnauthorizedAccessException)
            {
                throw new VersionStoreException(
                    VersionErrorKind.Io,
                    "读取版本清单失败：" + exception.Message,
                    "关闭占用程序后重试。",
                    exception);
            }
        }

        private byte[] BuildPayload(VersionSnapshot snapshot)
        {
            var builder = new StringBuilder();

            JsonValue header = JsonValue.NewObject();
            header["schema"] = JsonValue.From(SchemaVersion);
            header["id"] = JsonValue.From(snapshot.Id);
            header["parent"] = snapshot.ParentId == null ? JsonValue.Null : JsonValue.From(snapshot.ParentId);
            header["branch"] = JsonValue.From(
                string.IsNullOrEmpty(snapshot.Branch) ? VersionBranchNames.Main : snapshot.Branch);
            header["restoredFrom"] = snapshot.RestoredFrom == null
                ? JsonValue.Null
                : JsonValue.From(snapshot.RestoredFrom);
            header["createdAt"] = JsonValue.From(FormatTimestamp(snapshot.CreatedAt));
            header["trigger"] = JsonValue.From(VersionTriggerText.ToJson(snapshot.Trigger));
            header["label"] = snapshot.Label == null ? JsonValue.Null : JsonValue.From(snapshot.Label);
            header["sessionId"] = snapshot.SessionId == null
                ? JsonValue.Null
                : JsonValue.From(snapshot.SessionId);
            header["turn"] = JsonValue.From(snapshot.Turn);
            header["pinned"] = JsonValue.From(snapshot.IsPinned);
            header["libraryBytes"] = JsonValue.From(snapshot.LibraryBytes);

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
            header["stats"] = statsNode;

            JsonValue skips = JsonValue.NewArray();
            if (snapshot.Skipped != null)
            {
                foreach (VersionSkip skip in snapshot.Skipped)
                {
                    if (skip == null)
                    {
                        continue;
                    }

                    JsonValue node = JsonValue.NewObject();
                    node["r"] = JsonValue.From(skip.Reason);
                    node["s"] = JsonValue.From(skip.Size);
                    node["c"] = JsonValue.From(skip.Count);
                    skips.Add(node);
                }
            }

            header["skipped"] = skips;

            builder.Append(JsonWriter.Write(header));
            builder.Append('\n');

            if (snapshot.Entries != null)
            {
                foreach (VersionEntry entry in snapshot.Entries)
                {
                    if (entry == null)
                    {
                        continue;
                    }

                    JsonValue node = JsonValue.NewObject();
                    node["p"] = JsonValue.From(entry.Path);
                    node["h"] = JsonValue.From(entry.Hash);
                    node["s"] = JsonValue.From(entry.Size);
                    node["m"] = JsonValue.From(entry.ModifiedAt.ToUniversalTime().Ticks);
                    if (!string.IsNullOrEmpty(entry.Flags))
                    {
                        node["f"] = JsonValue.From(entry.Flags);
                    }

                    builder.Append(JsonWriter.Write(node));
                    builder.Append('\n');
                }
            }

            byte[] raw = Utf8NoBom.GetBytes(builder.ToString());
            using (var output = new MemoryStream())
            {
                using (var deflate = new DeflateStream(
                    output,
                    CompressionLevel.Optimal,
                    true))
                {
                    deflate.Write(raw, 0, raw.Length);
                }

                return output.ToArray();
            }
        }

        private static VersionSnapshot ParseHeader(string line, string expectedId)
        {
            JsonValue root;
            try
            {
                root = JsonParser.Parse(line);
            }
            catch (JsonParseException)
            {
                throw Corrupt("版本清单头行不是合法 JSON。");
            }

            if (root == null || root.Kind != JsonKind.Object)
            {
                throw Corrupt("版本清单头行不是对象。");
            }

            int schema = GetInt(root, "schema", 0);
            if (schema > SchemaVersion)
            {
                throw new VersionStoreException(
                    VersionErrorKind.Corrupt,
                    "版本清单来自更新的版本（schema " + schema + "），当前版本只读不支持。",
                    "请升级 MiaoWu 后再打开这个历史。");
            }

            string id = GetString(root, "id");
            if (!string.Equals(id, expectedId, StringComparison.Ordinal))
            {
                throw Corrupt("版本清单的 id 与文件名不一致。");
            }

            var snapshot = new VersionSnapshot
            {
                Id = id,
                ParentId = GetString(root, "parent"),
                Branch = GetString(root, "branch") ?? VersionBranchNames.Main,
                RestoredFrom = GetString(root, "restoredFrom"),
                CreatedAt = ParseTimestamp(root.Get("createdAt"), DateTimeOffset.MinValue),
                Trigger = VersionTriggerText.Parse(GetString(root, "trigger")),
                Label = GetString(root, "label"),
                SessionId = GetString(root, "sessionId"),
                Turn = GetInt(root, "turn", 0),
                IsPinned = GetBoolean(root, "pinned", false),
                LibraryBytes = GetLong(root, "libraryBytes", 0),
                Entries = null
            };

            if (snapshot.CreatedAt == DateTimeOffset.MinValue)
            {
                throw Corrupt("版本清单缺少创建时间。");
            }

            if (!string.IsNullOrEmpty(snapshot.ParentId) && !VersionIds.IsValid(snapshot.ParentId))
            {
                throw Corrupt("版本清单的 parent 格式不合法。");
            }

            if (!string.IsNullOrEmpty(snapshot.RestoredFrom) && !VersionIds.IsValid(snapshot.RestoredFrom))
            {
                snapshot.RestoredFrom = null;
            }

            if (!VersionBranchNames.IsValid(snapshot.Branch))
            {
                snapshot.Branch = VersionBranchNames.Main;
            }

            JsonValue statsNode = root.Get("stats");
            var stats = new VersionStats();
            if (statsNode != null && statsNode.Kind == JsonKind.Object)
            {
                stats.Files = GetInt(statsNode, "files", 0);
                stats.Bytes = GetLong(statsNode, "bytes", 0);
                stats.Added = GetInt(statsNode, "added", 0);
                stats.Modified = GetInt(statsNode, "modified", 0);
                stats.Deleted = GetInt(statsNode, "deleted", 0);
                stats.Skipped = GetInt(statsNode, "skipped", 0);
                stats.Unstable = GetInt(statsNode, "unstable", 0);
                stats.Restored = GetInt(statsNode, "restored", 0);
                stats.Moved = GetInt(statsNode, "moved", 0);
                stats.Failed = GetInt(statsNode, "failed", 0);
            }

            snapshot.Stats = stats;

            JsonValue skips = root.Get("skipped");
            if (skips != null && skips.Kind == JsonKind.Array)
            {
                foreach (JsonValue node in skips.Items)
                {
                    if (node == null || node.Kind != JsonKind.Object)
                    {
                        continue;
                    }

                    snapshot.Skipped.Add(new VersionSkip
                    {
                        Reason = GetString(node, "r") ?? VersionSkip.ReadError,
                        Size = GetLong(node, "s", 0),
                        Count = GetInt(node, "c", 1)
                    });
                }
            }

            return snapshot;
        }

        private static VersionEntry ParseEntry(string line)
        {
            JsonValue node;
            try
            {
                node = JsonParser.Parse(line);
            }
            catch (JsonParseException)
            {
                throw Corrupt("版本清单的文件行不是合法 JSON。");
            }

            if (node == null || node.Kind != JsonKind.Object)
            {
                throw Corrupt("版本清单的文件行不是对象。");
            }

            string path = GetString(node, "p");
            if (!IsSafeRelativePath(path))
            {
                throw Corrupt("版本清单包含非法路径。");
            }

            string hash = GetString(node, "h");
            if (!VersionStoreLayout.IsValidHash(hash))
            {
                throw Corrupt("版本清单包含非法哈希：" + (path ?? string.Empty));
            }

            long size = GetLong(node, "s", 0);
            if (size < 0)
            {
                throw Corrupt("版本清单包含负数大小：" + path);
            }

            long ticks = GetLong(node, "m", 0);
            DateTimeOffset modified;
            try
            {
                modified = ticks > 0
                    ? new DateTimeOffset(ticks, TimeSpan.Zero)
                    : DateTimeOffset.MinValue;
            }
            catch (ArgumentOutOfRangeException)
            {
                modified = DateTimeOffset.MinValue;
            }

            return new VersionEntry
            {
                Path = WorkspaceScanPolicy.NormalizeRelative(path),
                Hash = hash,
                Size = size,
                ModifiedAt = modified,
                Flags = GetString(node, "f")
            };
        }

        private static bool IsSafeRelativePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Length > WorkspaceScanPolicy.MaxRelativePathLength)
            {
                return false;
            }

            string normalized = WorkspaceScanPolicy.NormalizeRelative(path);
            if (normalized.Length == 0 || normalized != path.Replace('\\', '/'))
            {
                return false;
            }

            if (normalized[0] == '/' || normalized.IndexOf(':') >= 0)
            {
                return false;
            }

            string[] segments = normalized.Split('/');
            for (int i = 0; i < segments.Length; i++)
            {
                string segment = segments[i];
                if (segment.Length == 0
                    || segment == "."
                    || segment == ".."
                    || segment.IndexOfAny(new[] { '<', '>', '"', '|', '?', '*' }) >= 0)
                {
                    return false;
                }
            }

            // 版本库自身永远不进清单。
            if (WorkspaceScanPolicy.IsVersionStorePath(normalized))
            {
                return false;
            }

            return true;
        }

        private static string ReadBoundedLine(StreamReader reader, int maxLength)
        {
            var builder = new StringBuilder();
            while (true)
            {
                int value = reader.Read();
                if (value < 0)
                {
                    return builder.Length == 0 ? null : builder.ToString();
                }

                char c = (char)value;
                if (c == '\n')
                {
                    return builder.ToString();
                }

                if (c == '\r')
                {
                    continue;
                }

                if (builder.Length >= maxLength)
                {
                    throw Corrupt("版本清单的行超过长度上限。");
                }

                builder.Append(c);
            }
        }

        private static VersionStoreException Corrupt(string message)
        {
            return new VersionStoreException(
                VersionErrorKind.Corrupt,
                message,
                "这个版本已损坏，可以删除；其他版本不受影响。");
        }

        private static string FormatTimestamp(DateTimeOffset value)
        {
            return value.ToUniversalTime().ToString(
                "yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
                CultureInfo.InvariantCulture);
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

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception)
            {
            }
        }

        /// <summary>限制解压后总字节数，超限按损坏处理。</summary>
        private sealed class LimitedReadStream : Stream
        {
            private readonly Stream _inner;
            private readonly long _limit;
            private long _read;

            public LimitedReadStream(Stream inner, long limit)
            {
                _inner = inner;
                _limit = limit;
            }

            public override bool CanRead
            {
                get { return true; }
            }

            public override bool CanSeek
            {
                get { return false; }
            }

            public override bool CanWrite
            {
                get { return false; }
            }

            public override long Length
            {
                get { throw new NotSupportedException(); }
            }

            public override long Position
            {
                get { return _read; }
                set { throw new NotSupportedException(); }
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                int read = _inner.Read(buffer, offset, count);
                _read += read;
                if (_read > _limit)
                {
                    throw Corrupt("版本清单解压后超过大小上限。");
                }

                return read;
            }

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                throw new NotSupportedException();
            }

            public override void SetLength(long value)
            {
                throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException();
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _inner.Dispose();
                }

                base.Dispose(disposing);
            }
        }
    }
}
