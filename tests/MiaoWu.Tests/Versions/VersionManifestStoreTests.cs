using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using MiaoWu.Core.Versions;
using MiaoWu.Infrastructure.Versions;
using Xunit;

namespace MiaoWu.Tests.Versions
{
    public sealed class VersionManifestStoreTests : IDisposable
    {
        private readonly VersionTestWorkspace _workspace = new VersionTestWorkspace();
        private readonly VersionManifestStore _store;

        public VersionManifestStoreTests()
        {
            _store = new VersionManifestStore(_workspace.LibraryPath);
        }

        public void Dispose()
        {
            _workspace.Dispose();
        }

        [Fact]
        public void RoundTripsHeaderAndEntries()
        {
            string id = VersionTestWorkspace.FixedId(1);
            VersionSnapshot snapshot = VersionTestWorkspace.Snapshot(
                id,
                null,
                "main",
                VersionTestWorkspace.DefaultClock,
                VersionTestWorkspace.Entry("src/中文 名称.cs", new string('a', 64), 1234),
                VersionTestWorkspace.Entry("b.txt", new string('b', 64), 5));
            snapshot.Label = "手动保存";
            snapshot.Trigger = VersionTrigger.Manual;
            snapshot.Stats.Added = 2;
            snapshot.Stats.Skipped = 1;
            snapshot.Skipped.Add(new VersionSkip { Reason = VersionSkip.TooLarge, Size = 999, Count = 1 });

            long bytes = _store.Write(snapshot);
            VersionSnapshot loaded = _store.Read(id);

            Assert.True(bytes > 4);
            Assert.Equal(id, loaded.Id);
            Assert.Equal(VersionTrigger.Manual, loaded.Trigger);
            Assert.Equal("手动保存", loaded.Label);
            Assert.Equal(2, loaded.Stats.Added);
            Assert.Equal(1, loaded.Stats.Skipped);
            Assert.Single(loaded.Skipped);
            Assert.Equal(VersionSkip.TooLarge, loaded.Skipped[0].Reason);
            Assert.Equal(2, loaded.Entries.Count);
            Assert.Equal("b.txt", loaded.Entries[0].Path);
            Assert.Equal(1234, loaded.Entries.Find(e => e.Path.StartsWith("src/", StringComparison.Ordinal)).Size);
            Assert.Equal(2, loaded.Stats.Files);
        }

        [Fact]
        public void EntryTimestampsRoundTripWithFullTickPrecision()
        {
            string id = VersionTestWorkspace.FixedId(9);
            // 文件时间戳是 100ns tick（≈6.4e17），超过 double 能精确表示的 2^53；
            // 清单一旦把它写成 JSON 数字，回读就会差几十个 tick，快路径永不命中。
            var modified = new DateTimeOffset(638000000001234567, TimeSpan.Zero);
            VersionSnapshot snapshot = VersionTestWorkspace.Snapshot(
                id,
                null,
                "main",
                VersionTestWorkspace.DefaultClock,
                VersionTestWorkspace.Entry("a.txt", new string('a', 64), 1, modified));

            _store.Write(snapshot);
            VersionSnapshot loaded = _store.Read(id);

            Assert.Equal(modified, loaded.Entries[0].ModifiedAt);
            Assert.Equal(modified.Ticks, loaded.Entries[0].ModifiedAt.UtcTicks);
        }

        [Fact]
        public void HeaderOnlyReadSkipsEntries()
        {
            string id = VersionTestWorkspace.FixedId(2);
            _store.Write(VersionTestWorkspace.Snapshot(
                id,
                null,
                "main",
                VersionTestWorkspace.DefaultClock,
                VersionTestWorkspace.Entry("a.txt", new string('c', 64), 1)));

            VersionSnapshot header = _store.ReadHeader(id);

            Assert.Null(header.Entries);
            Assert.Equal(1, header.Stats.Files);
        }

        [Fact]
        public void WrongMagicIsCorrupt()
        {
            string id = VersionTestWorkspace.FixedId(3);
            string path = VersionStoreLayout.GetManifestPath(_workspace.Root, id);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, Encoding.ASCII.GetBytes("NOPE1234"));

            VersionStoreException exception = Assert.Throws<VersionStoreException>(() => _store.Read(id));
            Assert.Equal(VersionErrorKind.Corrupt, exception.Kind);
        }

        [Fact]
        public void TruncatedPayloadIsCorrupt()
        {
            string id = VersionTestWorkspace.FixedId(4);
            string path = VersionStoreLayout.GetManifestPath(_workspace.Root, id);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, Encoding.ASCII.GetBytes("MWV1"));
            using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write))
            {
                stream.Write(new byte[] { 0x01, 0x02, 0x03 }, 0, 3);
            }

            VersionStoreException exception = Assert.Throws<VersionStoreException>(() => _store.Read(id));
            Assert.Equal(VersionErrorKind.Corrupt, exception.Kind);
        }

        [Fact]
        public void DuplicatePathIsCorrupt()
        {
            string id = VersionTestWorkspace.FixedId(5);
            string entry = "{\"p\":\"dup.txt\",\"h\":\"" + new string('d', 64) + "\",\"s\":1,\"m\":0}";
            WriteRawManifest(id, Header(id) + "\n" + entry + "\n" + entry + "\n");

            VersionStoreException exception = Assert.Throws<VersionStoreException>(() => _store.Read(id));
            Assert.Equal(VersionErrorKind.Corrupt, exception.Kind);
        }

        [Theory]
        [InlineData("../evil.txt")]
        [InlineData("C:/Windows/system.ini")]
        [InlineData(".miaowu/versions/index.json")]
        public void UnsafePathsAreCorrupt(string path)
        {
            string id = VersionTestWorkspace.FixedId(6);
            string entry = "{\"p\":\"" + path + "\",\"h\":\"" + new string('e', 64) + "\",\"s\":1,\"m\":0}";
            WriteRawManifest(id, Header(id) + "\n" + entry + "\n");

            VersionStoreException exception = Assert.Throws<VersionStoreException>(() => _store.Read(id));
            Assert.Equal(VersionErrorKind.Corrupt, exception.Kind);
        }

        [Fact]
        public void UnknownSchemaIsRejected()
        {
            string id = VersionTestWorkspace.FixedId(7);
            WriteRawManifest(
                id,
                "{\"schema\":99,\"id\":\"" + id
                + "\",\"createdAt\":\"2026-12-01T05:00:00.000Z\"}\n");

            VersionStoreException exception = Assert.Throws<VersionStoreException>(() => _store.Read(id));
            Assert.Equal(VersionErrorKind.Corrupt, exception.Kind);
        }

        [Fact]
        public void MissingManifestIsNotFound()
        {
            VersionStoreException exception = Assert.Throws<VersionStoreException>(
                () => _store.Read(VersionTestWorkspace.FixedId(8)));
            Assert.Equal(VersionErrorKind.NotFound, exception.Kind);
        }

        [Fact]
        public void ListsAndDeletesManifests()
        {
            string one = VersionTestWorkspace.FixedId(9);
            string two = VersionTestWorkspace.FixedId(10);
            _store.Write(VersionTestWorkspace.Snapshot(one, null, "main", VersionTestWorkspace.DefaultClock));
            _store.Write(VersionTestWorkspace.Snapshot(two, one, "main", VersionTestWorkspace.DefaultClock));

            Assert.Equal(new[] { one, two }, _store.ListSnapshotIds());
            Assert.True(_store.Delete(one));
            Assert.False(_store.Delete(one));
            Assert.Equal(new[] { two }, _store.ListSnapshotIds());
        }

        private static string Header(string id)
        {
            return "{\"schema\":1,\"id\":\"" + id
                + "\",\"branch\":\"main\",\"createdAt\":\"2026-12-01T05:00:00.000Z\","
                + "\"trigger\":\"auto\",\"stats\":{\"files\":0}}";
        }

        private void WriteRawManifest(string id, string payload)
        {
            string path = VersionStoreLayout.GetManifestPath(_workspace.Root, id);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write))
            {
                byte[] magic = Encoding.ASCII.GetBytes(VersionManifestStore.Magic);
                stream.Write(magic, 0, magic.Length);
                using (var deflate = new DeflateStream(stream, CompressionLevel.Optimal, true))
                {
                    byte[] raw = new UTF8Encoding(false).GetBytes(payload);
                    deflate.Write(raw, 0, raw.Length);
                }
            }
        }
    }
}
