using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Abstractions;
using MiaoWu.Core.Settings;
using MiaoWu.Core.Text;
using MiaoWu.Core.Versions;
using MiaoWu.Infrastructure.Versions;
using Xunit;

namespace MiaoWu.Tests.Versions
{
    /// <summary>只算行数的 diff：与统一 diff 同一套语义，但不拼字符串。</summary>
    public sealed class UnifiedDiffCountTests
    {
        [Theory]
        [InlineData("", "a\nb\n", 2, 0)]
        [InlineData("a\nb\n", "", 0, 2)]
        [InlineData("a\nb\nc\n", "a\nB\nc\n", 1, 1)]
        [InlineData("a\n", "a", 0, 0)]
        [InlineData("", "", 0, 0)]
        [InlineData("one", "one", 0, 0)]
        public void CountsInsertDeleteAndIgnoresTrailingNewline(
            string oldText,
            string newText,
            int added,
            int removed)
        {
            DiffCounts counts = UnifiedDiffBuilder.CountChanges(oldText, newText);

            Assert.Equal(added, counts.Added);
            Assert.Equal(removed, counts.Removed);
            Assert.False(counts.Truncated);
        }

        [Fact]
        public void LineLimitFallsBackToWholeFile()
        {
            DiffCounts counts = UnifiedDiffBuilder.CountChanges(
                "a\nb\nc\n",
                "a\nb\nc\nd\n",
                new UnifiedDiffOptions { MaxInputLines = 2 });

            Assert.True(counts.Truncated);
            Assert.Equal(4, counts.Added);
            Assert.Equal(3, counts.Removed);
        }

        [Fact]
        public void EditDistanceLimitFallsBackToWholeFile()
        {
            DiffCounts counts = UnifiedDiffBuilder.CountChanges(
                "a\nb\nc\nd\n",
                "w\nx\ny\nz\n",
                new UnifiedDiffOptions { MaxEditDistance = 1 });

            Assert.True(counts.Truncated);
            Assert.Equal(4, counts.Added);
            Assert.Equal(4, counts.Removed);
        }
    }

    /// <summary>单文件计行：先判二进制 / 过大，再算行数。</summary>
    public sealed class TurnChangeCounterTests
    {
        private static readonly Encoding Utf8 = new UTF8Encoding(false);

        [Fact]
        public void BinaryAndOversizedAreFlaggedWithoutCounts()
        {
            TurnFileCounts nul = TurnChangeCounter.Count(
                new byte[] { 0x61, 0x00, 0x62 },
                Utf8.GetBytes("x\n"),
                1024);
            Assert.True(nul.Binary);
            Assert.False(nul.HasCounts);

            TurnFileCounts invalid = TurnChangeCounter.Count(
                null,
                new byte[] { 0x61, 0xFF, 0x62 },
                1024);
            Assert.True(invalid.Binary);

            TurnFileCounts oversized = TurnChangeCounter.Count(
                null,
                Utf8.GetBytes("abcdefgh"),
                4);
            Assert.True(oversized.Oversized);
        }

        [Fact]
        public void TextCountsUseTheSameDiffSemantics()
        {
            TurnFileCounts counts = TurnChangeCounter.Count(
                Utf8.GetBytes("a\nb\n"),
                Utf8.GetBytes("a\nB\nc\n"),
                1024);

            Assert.True(counts.HasCounts);
            Assert.Equal(2, counts.Added);
            Assert.Equal(1, counts.Deleted);
        }

        [Fact]
        public void MissingSideMeansAddedOrDeleted()
        {
            Assert.Equal(2, TurnChangeCounter.Count(null, Utf8.GetBytes("a\nb\n"), 1024).Added);
            Assert.Equal(2, TurnChangeCounter.Count(Utf8.GetBytes("a\nb\n"), null, 1024).Deleted);
        }
    }

    /// <summary>写工具捕获：同一路径同轮只留首尾，取走即清空。</summary>
    public sealed class TurnChangeCaptureTests
    {
        [Fact]
        public void SamePathKeepsFirstBeforeAndLastAfter()
        {
            var capture = new TurnChangeCapture();
            capture.RecordWrite("s1", 1, @"C:\ws\a.txt", true, Bytes("one"), Bytes("two"));
            capture.RecordWrite("s1", 1, @"C:\ws\a.txt", true, Bytes("ignored"), Bytes("three"));

            var taken = capture.Take("s1", 1);

            Assert.Single(taken);
            Assert.Equal("one", Encoding.UTF8.GetString(taken[0].Before));
            Assert.Equal("three", Encoding.UTF8.GetString(taken[0].After));
            Assert.True(taken[0].Existed);
            Assert.Empty(capture.Take("s1", 1));
        }

        [Fact]
        public void TurnZeroAndDroppedSessionsAreIgnored()
        {
            var capture = new TurnChangeCapture();
            capture.RecordWrite("s1", 0, @"C:\ws\a.txt", false, Bytes("a"), Bytes("b"));
            capture.RecordWrite("s1", 1, @"C:\ws\a.txt", false, Bytes("a"), Bytes("b"));
            capture.Drop("s1");

            Assert.Empty(capture.Take("s1", 0));
            Assert.Empty(capture.Take("s1", 1));
            Assert.Equal(0, capture.SessionCount);
        }

        private static byte[] Bytes(string text)
        {
            return Encoding.UTF8.GetBytes(text);
        }
    }

    /// <summary>轮末统计：快照对为主、写捕获补位、护栏降级。</summary>
    public sealed class TurnChangesRecorderTests : IDisposable
    {
        private readonly VersionTestWorkspace _workspace;
        private readonly WorkspaceVersionService _service;

        public TurnChangesRecorderTests()
        {
            _workspace = new VersionTestWorkspace();
            _service = new WorkspaceVersionService(
                _workspace.Root,
                _workspace.Clock,
                NullAgentLogger.Instance,
                () => _workspace.Settings);
        }

        public void Dispose()
        {
            _workspace.Dispose();
        }

        [Fact]
        public void SnapshotPairProducesAddedModifiedAndDeleted()
        {
            _workspace.WriteFile("a.txt", "one\n");
            _workspace.WriteFile("b.txt", "two\n");
            VersionSnapshot baseline = ManualSnapshot();

            _workspace.Clock.Advance(TimeSpan.FromMinutes(1));
            _workspace.WriteFile("a.txt", "one\ntwo\nthree\n");
            _workspace.WriteFile("c.txt", "bee\n");
            File.Delete(_workspace.FullPath("b.txt"));

            TurnChanges changes = Record(baseline.Id);

            Assert.NotNull(changes);
            Assert.Equal(3, changes.Total);
            Assert.Equal(VersionTrigger.TurnEnd, _service.ListAsync(1, None).Result[0].Trigger);
            Assert.Equal(3, changes.Files.Count);

            TurnChangedFile a = Find(changes, "a.txt");
            Assert.Equal(VersionChangeKind.Modified, a.Kind);
            Assert.Equal(2, a.Added);
            Assert.Equal(0, a.Deleted);

            TurnChangedFile c = Find(changes, "c.txt");
            Assert.Equal(VersionChangeKind.Added, c.Kind);
            Assert.Equal(1, c.Added);

            TurnChangedFile b = Find(changes, "b.txt");
            Assert.Equal(VersionChangeKind.Deleted, b.Kind);
            Assert.Equal(1, b.Deleted);
            Assert.Equal(4, changes.Added + changes.Deleted);
            Assert.NotNull(changes.AfterSnapshotId);
        }

        [Fact]
        public void CaptureCoversPathsTheSnapshotExcludes()
        {
            _workspace.WriteFile("a.txt", "one\n");
            VersionSnapshot baseline = ManualSnapshot();
            _workspace.Clock.Advance(TimeSpan.FromMinutes(1));

            string secret = Path.Combine(_workspace.Root, ".hidden", "secret.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(secret));
            File.WriteAllText(secret, "s\n", new UTF8Encoding(false));

            var capture = new TurnChangeCapture();
            capture.RecordWrite("s1", 1, secret, false, new byte[0], Encoding.UTF8.GetBytes("s\n"));

            TurnChanges changes = Record(baseline.Id, capture);

            TurnChangedFile file = Assert.Single(changes.Files);
            Assert.Equal(".hidden/secret.txt", file.Path);
            Assert.Equal(VersionChangeKind.Added, file.Kind);
            Assert.Equal(1, file.Added);
        }

        [Fact]
        public void SnapshotWinsOverCaptureForTheSamePath()
        {
            _workspace.WriteFile("a.txt", "one\n");
            VersionSnapshot baseline = ManualSnapshot();
            _workspace.Clock.Advance(TimeSpan.FromMinutes(1));
            _workspace.WriteFile("a.txt", "one\ntwo\n");

            var capture = new TurnChangeCapture();
            capture.RecordWrite(
                "s1",
                1,
                _workspace.FullPath("a.txt"),
                true,
                Encoding.UTF8.GetBytes("x\n"),
                Encoding.UTF8.GetBytes("y\nz\n"));

            TurnChanges changes = Record(baseline.Id, capture);

            TurnChangedFile file = Assert.Single(changes.Files);
            Assert.Equal(1, file.Added);
            Assert.Equal(0, file.Deleted);
        }

        [Fact]
        public void UnchangedCaptureIsDropped()
        {
            _workspace.WriteFile("a.txt", "one\n");
            VersionSnapshot baseline = ManualSnapshot();
            _workspace.Clock.Advance(TimeSpan.FromMinutes(1));

            var capture = new TurnChangeCapture();
            capture.RecordWrite(
                "s1",
                1,
                _workspace.FullPath("a.txt"),
                true,
                Encoding.UTF8.GetBytes("same\n"),
                Encoding.UTF8.GetBytes("same\n"));

            Assert.Null(Record(baseline.Id, capture));
        }

        [Fact]
        public void MaxFilesTruncatesListButKeepsTotals()
        {
            for (int i = 0; i < 22; i++)
            {
                _workspace.WriteFile("f" + i.ToString("D2") + ".txt", "old\n");
            }

            VersionSnapshot baseline = ManualSnapshot();
            _workspace.Clock.Advance(TimeSpan.FromMinutes(1));
            for (int i = 0; i < 22; i++)
            {
                _workspace.WriteFile("f" + i.ToString("D2") + ".txt", "old\nnew\n");
            }

            var settings = new TurnChangesSettings { MaxFiles = 20 };
            TurnChanges changes = Record(baseline.Id, null, settings);

            Assert.Equal(22, changes.Total);
            Assert.Equal(20, changes.Files.Count);
            Assert.Equal(22, changes.Added);
        }

        [Fact]
        public void NoChangesReturnsNull()
        {
            _workspace.WriteFile("a.txt", "one\n");
            VersionSnapshot baseline = ManualSnapshot();
            _workspace.Clock.Advance(TimeSpan.FromMinutes(1));

            Assert.Null(Record(baseline.Id));
        }

        [Fact]
        public void DisabledVersionHistoryFallsBackToWritesOnly()
        {
            _workspace.Settings.Enabled = false;
            var capture = new TurnChangeCapture();
            capture.RecordWrite(
                "s1",
                1,
                _workspace.FullPath("a.txt"),
                false,
                new byte[0],
                Encoding.UTF8.GetBytes("hello\n"));

            TurnChanges changes = Record("v20261201T050000000Z-abcdef01", capture);

            Assert.NotNull(changes);
            Assert.Null(changes.AfterSnapshotId);
            TurnChangedFile file = Assert.Single(changes.Files);
            Assert.Equal("a.txt", file.Path);
            Assert.Equal(1, file.Added);
        }

        [Fact]
        public void BrokenVersionServiceIsSwallowed()
        {
            var recorder = new TurnChangesRecorder(
                _workspace.Root,
                new BrokenVersionService(),
                new TurnChangeCapture(),
                () => _workspace.Settings,
                () => new TurnChangesSettings(),
                NullAgentLogger.Instance,
                _workspace.Clock);

            TurnChanges changes = recorder.RecordAsync(
                new TurnChangesRequest
                {
                    SessionId = "s1",
                    Turn = 1,
                    BaselineSnapshotId = "v20261201T050000000Z-abcdef01",
                    Status = TurnChangeStatus.Completed
                },
                None).GetAwaiter().GetResult();

            Assert.Null(changes);
        }

        [Fact]
        public void FileDiffIsBuiltOnDemandAndCached()
        {
            _workspace.WriteFile("a.txt", "one\n");
            VersionSnapshot baseline = ManualSnapshot();
            _workspace.Clock.Advance(TimeSpan.FromMinutes(1));
            _workspace.WriteFile("a.txt", "one\ntwo\n");

            TurnChanges changes = Record(baseline.Id);
            int index = IndexOf(changes, "a.txt");
            TurnChangesRecorder recorder = Recorder();

            TurnFileDiff diff = recorder.GetFileDiffAsync(changes, index, None)
                .GetAwaiter().GetResult();
            TurnFileDiff again = recorder.GetFileDiffAsync(changes, index, None)
                .GetAwaiter().GetResult();

            Assert.Equal(TurnFileDiffKind.Text, diff.Kind);
            Assert.Contains("+two", diff.Text);
            Assert.Equal(diff.Text, again.Text);
        }

        [Fact]
        public void CaptureOnlyTurnStillPreviewsExactDiff()
        {
            _workspace.WriteFile("a.txt", "one\n");
            VersionSnapshot baseline = ManualSnapshot();
            _workspace.Clock.Advance(TimeSpan.FromMinutes(1));

            // 轮内已经落盘，中途的自动保存把它拍进了 HEAD；轮末扫描「没有变化」，
            // 服务不产新版本。以前 after 因此为空，卡片预览一律「内容已不可用」。
            _workspace.WriteFile("a.txt", "one\ntwo\n");
            VersionSnapshot head = ManualSnapshot();

            var capture = new TurnChangeCapture();
            capture.RecordWrite(
                "s1",
                1,
                _workspace.FullPath("a.txt"),
                true,
                Encoding.UTF8.GetBytes("one\n"),
                Encoding.UTF8.GetBytes("one\ntwo\n"));

            TurnChangesRecorder recorder = Recorder(capture);
            TurnChanges changes = recorder.RecordAsync(
                new TurnChangesRequest
                {
                    SessionId = "s1",
                    Turn = 1,
                    BaselineSnapshotId = baseline.Id,
                    Status = TurnChangeStatus.Completed
                },
                None).GetAwaiter().GetResult();

            Assert.NotNull(changes);
            Assert.Equal(head.Id, changes.AfterSnapshotId);
            TurnChangedFile file = Assert.Single(changes.Files);
            Assert.Equal(1, file.Added);

            TurnFileDiff diff = recorder.GetFileDiffAsync(changes, 0, None)
                .GetAwaiter().GetResult();

            Assert.Equal(TurnFileDiffKind.Text, diff.Kind);
            Assert.Contains("+two", diff.Text);
        }

        [Fact]
        public void ReplayedCardWithoutAfterSnapshotFallsBackToHead()
        {
            _workspace.WriteFile("a.txt", "one\n");
            VersionSnapshot baseline = ManualSnapshot();
            _workspace.Clock.Advance(TimeSpan.FromMinutes(1));
            _workspace.WriteFile("a.txt", "one\ntwo\n");
            ManualSnapshot();

            // 旧版本落盘的卡片没有 after（那时服务认为「没有变化」）；重放后仍要能看内容。
            var changes = new TurnChanges
            {
                SessionId = "s1",
                Turn = 9,
                BaselineSnapshotId = baseline.Id,
                AfterSnapshotId = null,
                Total = 1,
                Files = new List<TurnChangedFile>
                {
                    new TurnChangedFile
                    {
                        Path = "a.txt",
                        Kind = VersionChangeKind.Modified,
                        Added = 1
                    }
                }
            };

            TurnFileDiff diff = Recorder().GetFileDiffAsync(changes, 0, None)
                .GetAwaiter().GetResult();

            Assert.Equal(TurnFileDiffKind.Text, diff.Kind);
            Assert.Contains("+two", diff.Text);
        }

        [Fact]
        public void ReadBlobReturnsNullForUnknownHash()
        {
            Assert.Null(_service.ReadBlobAsync(
                "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
                1024,
                None).GetAwaiter().GetResult());
        }

        private static readonly CancellationToken None = CancellationToken.None;

        private VersionSnapshot ManualSnapshot()
        {
            return _service.CreateSnapshotAsync(
                new VersionSnapshotRequest { Trigger = VersionTrigger.Manual },
                None).GetAwaiter().GetResult();
        }

        private TurnChangesRecorder Recorder(
            ITurnChangeCapture capture = null,
            TurnChangesSettings settings = null)
        {
            return new TurnChangesRecorder(
                _workspace.Root,
                _service,
                capture ?? new TurnChangeCapture(),
                () => _workspace.Settings,
                () => settings ?? new TurnChangesSettings(),
                NullAgentLogger.Instance,
                _workspace.Clock);
        }

        private TurnChanges Record(
            string baseline,
            ITurnChangeCapture capture = null,
            TurnChangesSettings settings = null)
        {
            return Recorder(capture, settings).RecordAsync(
                new TurnChangesRequest
                {
                    SessionId = "s1",
                    Turn = 1,
                    BaselineSnapshotId = baseline,
                    Status = TurnChangeStatus.Completed
                },
                None).GetAwaiter().GetResult();
        }

        private static TurnChangedFile Find(TurnChanges changes, string path)
        {
            return changes.Files.First(f => string.Equals(f.Path, path, StringComparison.Ordinal));
        }

        private static int IndexOf(TurnChanges changes, string path)
        {
            for (int i = 0; i < changes.Files.Count; i++)
            {
                if (string.Equals(changes.Files[i].Path, path, StringComparison.Ordinal))
                {
                    return i;
                }
            }

            return -1;
        }

        /// <summary>所有方法都按「版本库不可用」失败，用来验证统计会吞掉异常。</summary>
        private sealed class BrokenVersionService : IWorkspaceVersionService
        {
            public string LibraryPath
            {
                get { return @"C:\missing\versions"; }
            }

            public Task<VersionSnapshot> CreateSnapshotAsync(
                VersionSnapshotRequest request,
                CancellationToken cancellationToken)
            {
                return Task.FromException<VersionSnapshot>(
                    new VersionStoreException(VersionErrorKind.Io, "boom"));
            }

            public Task<IReadOnlyList<VersionSnapshot>> ListAsync(int limit, CancellationToken ct)
            {
                return Task.FromResult<IReadOnlyList<VersionSnapshot>>(new List<VersionSnapshot>());
            }

            public Task<VersionSnapshot> GetAsync(string snapshotId, CancellationToken ct)
            {
                return Task.FromException<VersionSnapshot>(
                    new VersionStoreException(VersionErrorKind.NotFound, "missing"));
            }

            public Task<byte[]> ReadBlobAsync(string hash, long maxBytes, CancellationToken ct)
            {
                return Task.FromResult<byte[]>(null);
            }

            public Task<VersionDiff> DiffAsync(string snapshotId, string parentId, CancellationToken ct)
            {
                return Task.FromException<VersionDiff>(
                    new VersionStoreException(VersionErrorKind.NotFound, "missing"));
            }

            public Task<RestorePlan> PlanRestoreAsync(
                string snapshotId,
                RestoreMode mode,
                string relativePath,
                CancellationToken ct)
            {
                return Task.FromException<RestorePlan>(new NotSupportedException());
            }

            public Task<RestoreResult> RestoreAsync(VersionRestoreRequest request, CancellationToken ct)
            {
                return Task.FromException<RestoreResult>(new NotSupportedException());
            }

            public Task DeleteAsync(string snapshotId, CancellationToken ct)
            {
                return Task.FromException(new NotSupportedException());
            }

            public Task SetPinnedAsync(string snapshotId, bool pinned, CancellationToken ct)
            {
                return Task.FromException(new NotSupportedException());
            }

            public Task<IReadOnlyList<VersionBranch>> ListBranchesAsync(CancellationToken ct)
            {
                return Task.FromResult<IReadOnlyList<VersionBranch>>(new List<VersionBranch>());
            }

            public Task<VersionBranch> CreateBranchAsync(
                string name,
                string fromSnapshotId,
                CancellationToken ct)
            {
                return Task.FromException<VersionBranch>(new NotSupportedException());
            }

            public Task SwitchBranchAsync(string name, CancellationToken ct)
            {
                return Task.FromException(new NotSupportedException());
            }

            public Task DeleteBranchAsync(string name, CancellationToken ct)
            {
                return Task.FromException(new NotSupportedException());
            }

            public Task<VersionsStatus> GetStatusAsync(CancellationToken ct)
            {
                return Task.FromResult(new VersionsStatus());
            }

            public Task<int> GcAsync(CancellationToken ct)
            {
                return Task.FromResult(0);
            }

            public Task<TurnCheckpoint> CaptureTurnCheckpointAsync(
                string sessionId,
                int turn,
                CancellationToken ct)
            {
                return Task.FromResult<TurnCheckpoint>(null);
            }
        }
    }
}
