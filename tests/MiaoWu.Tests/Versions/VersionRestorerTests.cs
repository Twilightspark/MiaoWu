using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.Versions;
using MiaoWu.Infrastructure.Tools;
using MiaoWu.Infrastructure.Versions;
using Xunit;

namespace MiaoWu.Tests.Versions
{
    public sealed class VersionRestorerTests : IDisposable
    {
        private readonly VersionTestWorkspace _workspace = new VersionTestWorkspace();
        private readonly VersionObjectStore _objects;
        private readonly VersionRestorer _restorer;
        private readonly string _trash;

        public VersionRestorerTests()
        {
            _objects = new VersionObjectStore(_workspace.LibraryPath);
            _restorer = new VersionRestorer(
                _workspace.Root,
                new WorkspacePathSandbox(_workspace.Root, FileSystemPathProbe.Instance),
                _objects);
            _trash = VersionStoreLayout.GetTrashPath(
                _workspace.Root,
                VersionTestWorkspace.FixedId(9),
                null);
        }

        public void Dispose()
        {
            _workspace.Dispose();
        }

        [Fact]
        public void KeepNewFilesRestoresTrackedAndLeavesExtraFiles()
        {
            string a = Put("new a");
            string b = Put("new b");
            _workspace.WriteFile("b.txt", "old b");
            _workspace.WriteFile("c.txt", "c");
            VersionSnapshot target = Target(
                new[] { Entry("a.txt", a, 5), Entry("b.txt", b, 5) },
                Array.Empty<VersionEntry>());

            var current = new Dictionary<string, VersionEntry>(StringComparer.OrdinalIgnoreCase)
            {
                { "b.txt", Entry("b.txt", Put("old b"), 5) },
                { "c.txt", Entry("c.txt", Put("c"), 1) }
            };

            RestorePlan plan = _restorer.BuildPlan(target, current, RestoreMode.KeepNewFiles, null);
            RestoreResult result = _restorer.Apply(plan, target, _trash, System.Threading.CancellationToken.None);

            Assert.Equal(1, plan.Adds);
            Assert.Equal(1, plan.Modifies);
            Assert.Equal(1, plan.KeptNewFiles);
            Assert.Equal(0, plan.Moves);
            Assert.Equal("new a", File.ReadAllText(_workspace.FullPath("a.txt")));
            Assert.Equal("new b", File.ReadAllText(_workspace.FullPath("b.txt")));
            Assert.Equal("c", File.ReadAllText(_workspace.FullPath("c.txt")));
            Assert.Equal(1, result.Restored);
            Assert.Equal(1, result.Modified);
            Assert.Equal(0, result.Moved);
            Assert.Equal(0, result.Failed);
        }

        [Fact]
        public void ExactModeMovesExtraFilesIntoTrash()
        {
            string a = Put("new a");
            _workspace.WriteFile("c.txt", "c");
            VersionSnapshot target = Target(new[] { Entry("a.txt", a, 5) }, Array.Empty<VersionEntry>());

            var current = new Dictionary<string, VersionEntry>(StringComparer.OrdinalIgnoreCase)
            {
                { "c.txt", Entry("c.txt", Put("c"), 1) }
            };

            RestorePlan plan = _restorer.BuildPlan(target, current, RestoreMode.Exact, null);
            RestoreResult result = _restorer.Apply(plan, target, _trash, System.Threading.CancellationToken.None);

            Assert.Equal(1, plan.Moves);
            Assert.Equal(0, plan.KeptNewFiles);
            Assert.False(File.Exists(_workspace.FullPath("c.txt")));
            Assert.True(File.Exists(Path.Combine(_trash, "c.txt")));
            Assert.Equal("c", File.ReadAllText(Path.Combine(_trash, "c.txt")));
            Assert.Equal(1, result.Moved);
        }

        [Fact]
        public void RestoresReadOnlyAttributeAndTimestamp()
        {
            string a = Put("locked content");
            DateTimeOffset modified = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
            VersionEntry entry = Entry("a.txt", a, 14, modified);
            entry.Flags = VersionFileFlags.ReadOnly;
            VersionSnapshot target = Target(new[] { entry }, Array.Empty<VersionEntry>());

            RestorePlan plan = _restorer.BuildPlan(
                target,
                new Dictionary<string, VersionEntry>(StringComparer.OrdinalIgnoreCase),
                RestoreMode.KeepNewFiles,
                null);
            _restorer.Apply(plan, target, _trash, System.Threading.CancellationToken.None);

            string path = _workspace.FullPath("a.txt");
            Assert.True((File.GetAttributes(path) & FileAttributes.ReadOnly) != 0);
            Assert.True(Math.Abs((File.GetLastWriteTimeUtc(path) - modified.UtcDateTime).TotalSeconds) <= 2);
        }

        [Fact]
        public void SingleFilePlanTouchesOnlyThatFile()
        {
            string a = Put("a");
            string b = Put("b");
            VersionSnapshot target = Target(
                new[] { Entry("a.txt", a, 1), Entry("b.txt", b, 1) },
                Array.Empty<VersionEntry>());

            RestorePlan plan = _restorer.BuildPlan(
                target,
                new Dictionary<string, VersionEntry>(StringComparer.OrdinalIgnoreCase),
                RestoreMode.KeepNewFiles,
                "a.txt");

            Assert.Single(plan.Changes);
            Assert.Equal("a.txt", plan.Changes[0].Path);
        }

        [Theory]
        [InlineData("../evil.txt")]
        [InlineData(".miaowu/versions/index.json")]
        public void UnsafeManifestPathsRejectWholeRestore(string path)
        {
            VersionSnapshot target = Target(
                new[] { Entry(path, Put("x"), 1) },
                Array.Empty<VersionEntry>());

            VersionStoreException exception = Assert.Throws<VersionStoreException>(
                () => _restorer.BuildPlan(
                    target,
                    new Dictionary<string, VersionEntry>(StringComparer.OrdinalIgnoreCase),
                    RestoreMode.KeepNewFiles,
                    null));
            Assert.Equal(VersionErrorKind.InvalidPath, exception.Kind);
        }

        [Fact]
        public void FailedBlobDoesNotWriteTargetFile()
        {
            VersionSnapshot target = Target(
                new[] { Entry("a.txt", new string('f', 64), 3) },
                Array.Empty<VersionEntry>());

            RestorePlan plan = _restorer.BuildPlan(
                target,
                new Dictionary<string, VersionEntry>(StringComparer.OrdinalIgnoreCase),
                RestoreMode.KeepNewFiles,
                null);
            RestoreResult result = _restorer.Apply(
                plan,
                target,
                _trash,
                System.Threading.CancellationToken.None);

            Assert.Equal(1, result.Failed);
            Assert.False(File.Exists(_workspace.FullPath("a.txt")));
            Assert.True(result.Partial);
        }

        [Fact]
        public void KeepNewFilesDoesNotMoveFilesWhenTargetHasNoExtra()
        {
            VersionSnapshot target = Target(
                new[] { Entry("a.txt", Put("a"), 1) },
                Array.Empty<VersionEntry>());

            RestorePlan plan = _restorer.BuildPlan(
                target,
                new Dictionary<string, VersionEntry>(StringComparer.OrdinalIgnoreCase)
                {
                    { "a.txt", Entry("a.txt", Put("old"), 3) }
                },
                RestoreMode.KeepNewFiles,
                null);

            Assert.Equal(0, plan.ExtraFiles);
            Assert.Equal(0, plan.Moves);
        }

        private string Put(string text)
        {
            return _objects.Write(Encoding.UTF8.GetBytes(text));
        }

        private static VersionEntry Entry(
            string path,
            string hash,
            long size,
            DateTimeOffset? modified = null)
        {
            return VersionTestWorkspace.Entry(path, hash, size, modified);
        }

        private static VersionSnapshot Target(VersionEntry[] first, VersionEntry[] second)
        {
            var entries = new List<VersionEntry>(first);
            entries.AddRange(second);
            return VersionTestWorkspace.Snapshot(
                VersionTestWorkspace.FixedId(1),
                null,
                VersionBranchNames.Main,
                VersionTestWorkspace.DefaultClock,
                entries.ToArray());
        }
    }
}
