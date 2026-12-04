using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using MiaoWu.Core.Versions;
using MiaoWu.Infrastructure.Versions;
using MiaoWu.Tests.TestSupport;
using Xunit;

namespace MiaoWu.Tests.Versions
{
    public sealed class WorkspaceVersionScannerTests : IDisposable
    {
        private readonly VersionTestWorkspace _workspace = new VersionTestWorkspace();
        private readonly VersionObjectStore _objects;

        public WorkspaceVersionScannerTests()
        {
            _objects = new VersionObjectStore(_workspace.LibraryPath);
        }

        public void Dispose()
        {
            _workspace.Dispose();
        }

        [Fact]
        public void ExcludesHiddenEntriesDependencyDirectoriesAndSensitiveFiles()
        {
            _workspace.WriteFile("visible.txt", "v");
            _workspace.WriteFile("sub/deep.txt", "d");
            _workspace.WriteFile(".hidden.txt", "h");
            _workspace.WriteFile(".git/config", "g");
            _workspace.WriteFile(".miaowu/versions/index.json", "m");
            _workspace.WriteFile("node_modules/pkg.js", "n");
            _workspace.WriteFile("bin/app.exe", "b");
            _workspace.WriteFile("package.pem", "p");
            _workspace.WriteFile("secrets.json", "s");

            VersionScanResult result = Scan(new WorkspaceScanPolicy(true, null));

            Assert.Equal(
                new[] { "sub/deep.txt", "visible.txt" },
                result.Entries.ConvertAll(e => e.Path).ToArray());
        }

        [Fact]
        public void SensitiveExcludesCanBeDisabled()
        {
            _workspace.WriteFile("visible.txt", "v");
            _workspace.WriteFile("package.pem", "p");
            _workspace.WriteFile("secrets.json", "s");

            VersionScanResult result = Scan(new WorkspaceScanPolicy(false, null));

            Assert.Equal(3, result.Entries.Count);
        }

        [Fact]
        public void UserGlobsExcludeMatchingPaths()
        {
            _workspace.WriteFile("keep.txt", "k");
            _workspace.WriteFile("skip.log", "l");
            _workspace.WriteFile("build/out.txt", "o");

            VersionScanResult result = Scan(new WorkspaceScanPolicy(
                true,
                new[] { "*.log", "build/**" }));

            Assert.Equal(new[] { "keep.txt" }, result.Entries.ConvertAll(e => e.Path).ToArray());
        }

        [Fact]
        public void DoubleStarGlobAlsoMatchesRootLevelEntries()
        {
            _workspace.WriteFile("root.log", "l");
            _workspace.WriteFile("nested/deep.log", "l");
            _workspace.WriteFile("keep.txt", "k");

            // `**/x` 的跨目录通配符可以吃掉零层目录：根级的 x 也必须命中。
            VersionScanResult result = Scan(new WorkspaceScanPolicy(true, new[] { "**/*.log" }));

            Assert.Equal(new[] { "keep.txt" }, result.Entries.ConvertAll(e => e.Path).ToArray());
        }

        [Fact]
        public void OversizedFileIsSkipped()
        {
            _workspace.WriteFile("big.txt", new string('x', 20));
            var policy = new WorkspaceScanPolicy(true, null);
            var scanner = new WorkspaceVersionScanner(_workspace.Root, policy, 10, _workspace.Clock);

            VersionScanResult result = scanner.Scan(null, _objects, false, true);

            Assert.Empty(result.Entries);
            Assert.Single(result.Skipped);
            Assert.Equal(VersionSkip.TooLarge, result.Skipped[0].Reason);
            Assert.Equal(20, result.SkippedBytes);
        }

        [Fact]
        public void UnchangedSizeAndTimeReusesPreviousHash()
        {
            string path = _workspace.WriteFile("a.txt", "first");
            var policy = new WorkspaceScanPolicy(true, null);
            var scanner = new WorkspaceVersionScanner(_workspace.Root, policy, 1024, _workspace.Clock);
            VersionScanResult first = scanner.Scan(null, _objects, false, true);
            VersionEntry previous = first.Entries[0];

            File.WriteAllText(path, "other", new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(path, previous.ModifiedAt.UtcDateTime);

            VersionScanResult fast = scanner.Scan(
                new Dictionary<string, VersionEntry>(StringComparer.OrdinalIgnoreCase)
                {
                    { previous.Path, previous }
                },
                _objects,
                false,
                true);
            VersionScanResult deep = scanner.Scan(
                new Dictionary<string, VersionEntry>(StringComparer.OrdinalIgnoreCase)
                {
                    { previous.Path, previous }
                },
                _objects,
                true,
                true);

            Assert.Equal(previous.Hash, fast.Entries[0].Hash);
            Assert.NotEqual(previous.Hash, deep.Entries[0].Hash);
        }

        [Fact]
        public void LockedFileCarriesPreviousEntryAsUnstable()
        {
            string path = _workspace.WriteFile("locked.txt", "content");
            var policy = new WorkspaceScanPolicy(true, null);
            var scanner = new WorkspaceVersionScanner(_workspace.Root, policy, 1024, _workspace.Clock);
            VersionScanResult first = scanner.Scan(null, _objects, false, true);
            VersionEntry previous = first.Entries[0];

            var carried = new VersionEntry
            {
                Path = previous.Path,
                Hash = previous.Hash,
                Size = previous.Size + 1,
                ModifiedAt = previous.ModifiedAt
            };

            VersionScanResult result;
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                result = scanner.Scan(
                    new Dictionary<string, VersionEntry>(StringComparer.OrdinalIgnoreCase)
                    {
                        { previous.Path, carried }
                    },
                    _objects,
                    false,
                    true);
            }

            Assert.Single(result.Entries);
            Assert.Equal(previous.Hash, result.Entries[0].Hash);
            Assert.Equal(1, result.Unstable);
        }

        [Fact]
        public void LockedFileWithoutHistoryIsSkipped()
        {
            string path = _workspace.WriteFile("locked.txt", "content");
            var policy = new WorkspaceScanPolicy(true, null);
            var scanner = new WorkspaceVersionScanner(_workspace.Root, policy, 1024, _workspace.Clock);

            VersionScanResult result;
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                result = scanner.Scan(null, _objects, false, true);
            }

            Assert.Empty(result.Entries);
            Assert.Contains(result.Skipped, skip => skip.Reason == VersionSkip.Locked);
        }

        [Fact]
        public void SystemAttributeFilesAreSkipped()
        {
            string path = _workspace.WriteFile("system.bin", "s");
            File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.System);

            VersionScanResult result = Scan(new WorkspaceScanPolicy(true, null));

            Assert.Empty(result.Entries);
            Assert.Contains(result.Skipped, skip => skip.Reason == VersionSkip.SystemFile);
        }

        [Fact]
        public void EntriesAreSortedDeterministically()
        {
            _workspace.WriteFile("b.txt", "b");
            _workspace.WriteFile("A.txt", "a");
            _workspace.WriteFile("sub/c.txt", "c");

            VersionScanResult result = Scan(new WorkspaceScanPolicy(true, null));

            Assert.Equal(
                new[] { "A.txt", "b.txt", "sub/c.txt" },
                result.Entries.ConvertAll(e => e.Path).ToArray());
        }

        private VersionScanResult Scan(WorkspaceScanPolicy policy)
        {
            var scanner = new WorkspaceVersionScanner(
                _workspace.Root,
                policy,
                WorkspaceScanPolicy.DefaultMaxFileBytes,
                _workspace.Clock);
            return scanner.Scan(null, _objects, false, true);
        }
    }
}
