using System;
using System.IO;
using MiaoWu.Core.Versions;
using MiaoWu.Infrastructure.Versions;
using Xunit;

namespace MiaoWu.Tests.Versions
{
    public sealed class VersionIndexStoreTests : IDisposable
    {
        private readonly VersionTestWorkspace _workspace = new VersionTestWorkspace();
        private readonly VersionManifestStore _manifests;
        private readonly VersionIndexStore _indexes;

        public VersionIndexStoreTests()
        {
            _manifests = new VersionManifestStore(_workspace.LibraryPath);
            _indexes = new VersionIndexStore(_workspace.LibraryPath);
        }

        public void Dispose()
        {
            _workspace.Dispose();
        }

        [Fact]
        public void MissingIndexIsRebuiltFromManifests()
        {
            string one = VersionTestWorkspace.FixedId(1);
            string two = VersionTestWorkspace.FixedId(2);
            Write(one, null, "main", VersionTestWorkspace.DefaultClock);
            Write(two, one, "main", VersionTestWorkspace.DefaultClock.AddMinutes(10));

            VersionLibraryIndex index = _indexes.LoadOrRebuild(_workspace.Root);

            Assert.Equal(2, index.Snapshots.Count);
            Assert.Equal(two, index.HeadSnapshotId);
            Assert.Equal("main", index.HeadBranch);
            Assert.Equal(two, index.Refs["main"]);
        }

        [Fact]
        public void IndexIsSavedAndReloaded()
        {
            string one = VersionTestWorkspace.FixedId(3);
            Write(one, null, "main", VersionTestWorkspace.DefaultClock);
            VersionLibraryIndex index = _indexes.LoadOrRebuild(_workspace.Root);
            index.Refs["experiment"] = one;
            _indexes.Save(index);

            VersionLibraryIndex loaded = _indexes.LoadOrRebuild(_workspace.Root);

            Assert.Equal(one, loaded.HeadSnapshotId);
            Assert.Equal(one, loaded.Refs["experiment"]);
            Assert.Single(loaded.Snapshots);
            Assert.Equal(VersionTestWorkspace.DefaultClock, loaded.Snapshots[0].CreatedAt);
        }

        [Fact]
        public void IndexReferencingMissingSnapshotIsRebuilt()
        {
            string one = VersionTestWorkspace.FixedId(4);
            Write(one, null, "main", VersionTestWorkspace.DefaultClock);
            VersionLibraryIndex index = _indexes.LoadOrRebuild(_workspace.Root);
            _indexes.Save(index);

            // 索引说有两个版本，但磁盘上只有一份清单。
            index.Snapshots.Add(new VersionSnapshot
            {
                Id = VersionTestWorkspace.FixedId(5),
                Branch = "main",
                CreatedAt = VersionTestWorkspace.DefaultClock,
                Stats = new VersionStats()
            });
            _indexes.Save(index);

            VersionLibraryIndex loaded = _indexes.LoadOrRebuild(_workspace.Root);
            Assert.Single(loaded.Snapshots);
            Assert.Equal(one, loaded.HeadSnapshotId);
        }

        [Fact]
        public void CorruptIndexFallsBackToRebuild()
        {
            string one = VersionTestWorkspace.FixedId(6);
            Write(one, null, "main", VersionTestWorkspace.DefaultClock);
            Directory.CreateDirectory(_workspace.LibraryPath);
            File.WriteAllText(_indexes.IndexFilePath, "{ not json");

            VersionLibraryIndex index = _indexes.LoadOrRebuild(_workspace.Root);

            Assert.Single(index.Snapshots);
            Assert.Equal(one, index.HeadSnapshotId);
        }

        [Fact]
        public void LegacyHeadStringIsAccepted()
        {
            string one = VersionTestWorkspace.FixedId(7);
            Write(one, null, "main", VersionTestWorkspace.DefaultClock);
            Directory.CreateDirectory(_workspace.LibraryPath);
            File.WriteAllText(
                _indexes.IndexFilePath,
                "{\"schema\":1,\"head\":\"" + one + "\",\"refs\":{\"main\":\"" + one
                + "\"},\"snapshots\":[{\"id\":\"" + one
                + "\",\"branch\":\"main\",\"createdAt\":\"2026-12-01T05:00:00.000Z\"}]}");

            VersionLibraryIndex index = _indexes.LoadOrRebuild(_workspace.Root);

            Assert.Equal(one, index.HeadSnapshotId);
            Assert.Equal("main", index.HeadBranch);
        }

        [Fact]
        public void CorruptManifestIsListedAsCorrupt()
        {
            string good = VersionTestWorkspace.FixedId(8);
            string bad = VersionTestWorkspace.FixedId(9);
            Write(good, null, "main", VersionTestWorkspace.DefaultClock);
            Directory.CreateDirectory(_manifests.SnapshotsDirectory);
            File.WriteAllText(_manifests.GetManifestPath(bad), "garbage");

            VersionLibraryIndex index = _indexes.LoadOrRebuild(_workspace.Root);

            Assert.Equal(2, index.Snapshots.Count);
            Assert.Equal(1, index.CorruptCount);
            Assert.Equal(good, index.HeadSnapshotId);
            Assert.True(index.FindSnapshot(bad).IsCorrupt);
        }

        private void Write(string id, string parent, string branch, DateTimeOffset createdAt)
        {
            VersionSnapshot snapshot = VersionTestWorkspace.Snapshot(id, parent, branch, createdAt);
            _manifests.Write(snapshot);
        }
    }
}
