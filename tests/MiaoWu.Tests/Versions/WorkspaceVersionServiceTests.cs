using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using MiaoWu.Core.Settings;
using MiaoWu.Core.Versions;
using MiaoWu.Infrastructure.Versions;
using Xunit;

namespace MiaoWu.Tests.Versions
{
    public sealed class WorkspaceVersionServiceTests : IDisposable
    {
        private readonly VersionTestWorkspace _workspace = new VersionTestWorkspace();
        private readonly WorkspaceVersionService _service;

        public WorkspaceVersionServiceTests()
        {
            _service = new WorkspaceVersionService(
                _workspace.Root,
                _workspace.Clock,
                null,
                () => _workspace.Settings);
        }

        public void Dispose()
        {
            _workspace.Dispose();
        }

        [Fact]
        public void ManualSnapshotRecordsFilesAndEmptyAutoIsSkipped()
        {
            _workspace.WriteFile("a.txt", "one");
            _workspace.WriteFile("sub/b.txt", "two");

            VersionSnapshot first = Snapshot(VersionTrigger.Manual);

            Assert.NotNull(first);
            Assert.Equal(2, first.Stats.Files);
            Assert.Equal(2, first.Stats.Added);
            Assert.Null(first.ParentId);
            Assert.Equal("main", first.Branch);

            VersionSnapshot second = Snapshot(VersionTrigger.Auto);
            Assert.Null(second);

            _workspace.Clock.Advance(TimeSpan.FromMinutes(1));
            VersionSnapshot manualAgain = Snapshot(VersionTrigger.Manual);
            Assert.NotNull(manualAgain);
            Assert.Equal(first.Id, manualAgain.ParentId);
            Assert.Equal(0, manualAgain.Stats.Added);
        }

        [Fact]
        public void AutoSnapshotCountsAddedModifiedAndDeleted()
        {
            _workspace.WriteFile("a.txt", "one");
            _workspace.WriteFile("b.txt", "two");
            Snapshot(VersionTrigger.Manual);
            _workspace.Clock.Advance(TimeSpan.FromMinutes(1));

            _workspace.WriteFile("a.txt", "one changed");
            File.Delete(_workspace.FullPath("b.txt"));
            _workspace.WriteFile("c.txt", "three");

            VersionSnapshot second = Snapshot(VersionTrigger.Auto);

            Assert.NotNull(second);
            Assert.Equal(1, second.Stats.Added);
            Assert.Equal(1, second.Stats.Modified);
            Assert.Equal(1, second.Stats.Deleted);
            Assert.Equal(2, second.Stats.Files);
        }

        [Fact]
        public void KeepNewFilesRestoreIsUndoable()
        {
            _workspace.WriteFile("a.txt", "one");
            VersionSnapshot first = Snapshot(VersionTrigger.Manual);
            _workspace.Clock.Advance(TimeSpan.FromMinutes(1));
            _workspace.WriteFile("a.txt", "two");
            _workspace.WriteFile("b.txt", "bee");
            VersionSnapshot second = Snapshot(VersionTrigger.Auto);

            RestoreResult result = Restore(first.Id, RestoreMode.KeepNewFiles);

            Assert.Equal(0, result.Restored);
            Assert.Equal(1, result.Modified);
            Assert.Equal(0, result.Moved);
            Assert.Equal(0, result.Failed);
            Assert.Equal("one", File.ReadAllText(_workspace.FullPath("a.txt")));
            Assert.True(File.Exists(_workspace.FullPath("b.txt")));
            Assert.Equal(second.Id, result.PreSnapshotId);

            VersionSnapshot restored = _service.GetAsync(result.SnapshotId, None).Result;
            Assert.Equal(first.Id, restored.RestoredFrom);
            Assert.Equal(second.Id, restored.ParentId);

            RestoreResult undo = Restore(second.Id, RestoreMode.KeepNewFiles);
            Assert.Equal("two", File.ReadAllText(_workspace.FullPath("a.txt")));
            Assert.NotNull(undo.SnapshotId);
        }

        [Fact]
        public void ExactRestoreMovesNewFilesToTrash()
        {
            _workspace.WriteFile("a.txt", "one");
            VersionSnapshot first = Snapshot(VersionTrigger.Manual);
            _workspace.Clock.Advance(TimeSpan.FromMinutes(1));
            _workspace.WriteFile("new.txt", "fresh");

            RestoreResult result = Restore(first.Id, RestoreMode.Exact);

            Assert.Equal(1, result.Moved);
            Assert.False(File.Exists(_workspace.FullPath("new.txt")));

            string trash = VersionStoreLayout.GetTrashDirectory(_workspace.Root);
            Assert.True(Directory.Exists(trash));
            Assert.Single(Directory.GetFiles(trash, "new.txt", SearchOption.AllDirectories));
        }

        [Fact]
        public void PlanRestoreReportsRealNumbersWithoutWriting()
        {
            _workspace.WriteFile("a.txt", "one");
            _workspace.WriteFile("b.txt", "two");
            VersionSnapshot first = Snapshot(VersionTrigger.Manual);
            _workspace.Clock.Advance(TimeSpan.FromMinutes(1));
            _workspace.WriteFile("a.txt", "changed");
            _workspace.WriteFile("c.txt", "new");

            RestorePlan plan = _service
                .PlanRestoreAsync(first.Id, RestoreMode.Exact, null, None)
                .Result;

            Assert.Equal(1, plan.Modifies);
            Assert.Equal(0, plan.Adds);
            Assert.Equal(1, plan.ExtraFiles);
            Assert.Equal(1, plan.Moves);
            Assert.Equal("changed", File.ReadAllText(_workspace.FullPath("a.txt")));
            Assert.True(File.Exists(_workspace.FullPath("c.txt")));
        }

        [Fact]
        public void BranchesCanBeCreatedSwitchedAndDeleted()
        {
            _workspace.WriteFile("a.txt", "one");
            VersionSnapshot first = Snapshot(VersionTrigger.Manual);
            VersionBranch branch = _service
                .CreateBranchAsync("experiment", first.Id, None)
                .Result;
            Assert.Equal(first.Id, branch.HeadSnapshotId);
            Assert.False(branch.IsCurrent);

            _workspace.Clock.Advance(TimeSpan.FromMinutes(1));
            _workspace.WriteFile("a.txt", "two");
            Snapshot(VersionTrigger.Auto);

            _service.SwitchBranchAsync("experiment", None).GetAwaiter().GetResult();

            VersionsStatus status = _service.GetStatusAsync(None).Result;
            Assert.Equal("experiment", status.HeadBranch);
            Assert.Equal(first.Id, status.HeadSnapshotId);
            Assert.Equal("one", File.ReadAllText(_workspace.FullPath("a.txt")));

            _service.SwitchBranchAsync("main", None).GetAwaiter().GetResult();
            Assert.Equal("two", File.ReadAllText(_workspace.FullPath("a.txt")));

            Assert.Throws<VersionStoreException>(() => _service.DeleteBranchAsync("main", None).GetAwaiter().GetResult());
            _service.DeleteBranchAsync("experiment", None).GetAwaiter().GetResult();
            Assert.DoesNotContain(
                _service.ListBranchesAsync(None).Result,
                b => string.Equals(b.Name, "experiment", StringComparison.Ordinal));
        }

        [Fact]
        public void InvalidAndDuplicateBranchNamesAreRejected()
        {
            _workspace.WriteFile("a.txt", "one");
            VersionSnapshot first = Snapshot(VersionTrigger.Manual);
            _service.CreateBranchAsync("side", first.Id, None).GetAwaiter().GetResult();

            VersionStoreException duplicate = Assert.Throws<VersionStoreException>(
                () => _service.CreateBranchAsync("side", first.Id, None).GetAwaiter().GetResult());
            Assert.Equal(VersionErrorKind.DuplicateBranch, duplicate.Kind);

            VersionStoreException invalid = Assert.Throws<VersionStoreException>(
                () => _service.CreateBranchAsync("bad name", first.Id, None).GetAwaiter().GetResult());
            Assert.Equal(VersionErrorKind.InvalidId, invalid.Kind);
        }

        [Fact]
        public void DeletingVersionWithChildrenIsBlocked()
        {
            _workspace.WriteFile("a.txt", "one");
            VersionSnapshot first = Snapshot(VersionTrigger.Manual);
            _workspace.Clock.Advance(TimeSpan.FromMinutes(1));
            _workspace.WriteFile("a.txt", "two");
            VersionSnapshot second = Snapshot(VersionTrigger.Auto);

            VersionStoreException blocked = Assert.Throws<VersionStoreException>(
                () => _service.DeleteAsync(first.Id, None).GetAwaiter().GetResult());
            Assert.Equal(VersionErrorKind.DeleteBlocked, blocked.Kind);

            _service.SetPinnedAsync(second.Id, true, None).GetAwaiter().GetResult();
            _service.DeleteAsync(second.Id, None).GetAwaiter().GetResult();
            _service.DeleteAsync(first.Id, None).GetAwaiter().GetResult();
            Assert.Empty(_service.ListAsync(10, None).Result);
        }

        [Fact]
        public void DeletingTheBranchHeadFallsBackToAnExistingBranch()
        {
            _workspace.WriteFile("a.txt", "one");
            VersionSnapshot first = Snapshot(VersionTrigger.Manual);
            _service.CreateBranchAsync("experiment", first.Id, None).GetAwaiter().GetResult();

            _workspace.Clock.Advance(TimeSpan.FromMinutes(1));
            _workspace.WriteFile("a.txt", "two");
            VersionSnapshot second = Snapshot(VersionTrigger.Auto);
            Assert.Equal("main", _service.GetStatusAsync(None).Result.HeadBranch);

            // 删掉 main 的最新版本（也是当前分支头）：main 的 ref 会被移除，
            // HeadBranch 必须回落到仍然存在的分支，而不是悬空。
            _service.SetPinnedAsync(second.Id, true, None).GetAwaiter().GetResult();
            _service.DeleteAsync(second.Id, None).GetAwaiter().GetResult();

            VersionsStatus status = _service.GetStatusAsync(None).Result;
            Assert.Equal("experiment", status.HeadBranch);
            Assert.Equal(first.Id, status.HeadSnapshotId);
            Assert.Contains(
                _service.ListBranchesAsync(None).Result,
                branch => branch.IsCurrent);
        }

        [Fact]
        public void IndexIsRebuiltWhenMissing()
        {
            _workspace.WriteFile("a.txt", "one");
            Snapshot(VersionTrigger.Manual);
            _workspace.Clock.Advance(TimeSpan.FromMinutes(1));
            _workspace.WriteFile("a.txt", "two");
            Snapshot(VersionTrigger.Auto);

            File.Delete(VersionStoreLayout.GetIndexFilePath(_workspace.Root));

            IReadOnlyList<VersionSnapshot> list = _service.ListAsync(10, None).Result;
            Assert.Equal(2, list.Count);
            VersionsStatus status = _service.GetStatusAsync(None).Result;
            Assert.Equal(2, status.SnapshotCount);
            Assert.Equal("main", status.HeadBranch);
        }

        [Fact]
        public void TurnCheckpointFollowsSettings()
        {
            _workspace.WriteFile("a.txt", "one");

            TurnCheckpoint checkpoint = _service
                .CaptureTurnCheckpointAsync("s_01", 1, None)
                .Result;
            Assert.NotNull(checkpoint);
            Assert.True(VersionIds.IsValid(checkpoint.SnapshotId));

            _workspace.Settings.CaptureOnTurnStart = false;
            Assert.Null(_service.CaptureTurnCheckpointAsync("s_01", 2, None).Result);

            _workspace.Settings.Enabled = false;
            Assert.Null(_service.CaptureTurnCheckpointAsync("s_01", 3, None).Result);
        }

        [Fact]
        public void IdenticalContentIsStoredOnce()
        {
            _workspace.WriteFile("a.txt", "same");
            Snapshot(VersionTrigger.Manual);
            _workspace.Clock.Advance(TimeSpan.FromMinutes(1));
            _workspace.WriteFile("b.txt", "same");
            Snapshot(VersionTrigger.Auto);

            var objects = new VersionObjectStore(_workspace.LibraryPath);
            Assert.Single(objects.Enumerate());
        }

        [Fact]
        public void GcRemovesOldUnreferencedObjects()
        {
            _workspace.WriteFile("a.txt", "one");
            Snapshot(VersionTrigger.Manual);

            var objects = new VersionObjectStore(_workspace.LibraryPath);
            string orphanHash = objects.Write(System.Text.Encoding.UTF8.GetBytes("orphan"));
            string orphanPath = VersionStoreLayout.GetObjectPath(_workspace.Root, orphanHash);
            File.SetLastWriteTimeUtc(
                orphanPath,
                VersionTestWorkspace.DefaultClock.UtcDateTime.AddDays(-3));

            int removed = _service.GcAsync(None).Result;

            Assert.True(removed >= 1);
            Assert.False(File.Exists(orphanPath));
            Assert.True(objects.Contains(VersionObjectStore.ComputeHash(
                System.Text.Encoding.UTF8.GetBytes("one"))));
        }

        private static readonly CancellationToken None = CancellationToken.None;

        private VersionSnapshot Snapshot(VersionTrigger trigger)
        {
            return _service
                .CreateSnapshotAsync(new VersionSnapshotRequest { Trigger = trigger }, None)
                .Result;
        }

        private RestoreResult Restore(string snapshotId, RestoreMode mode)
        {
            _workspace.Clock.Advance(TimeSpan.FromMinutes(1));
            return _service
                .RestoreAsync(
                    new VersionRestoreRequest { SnapshotId = snapshotId, Mode = mode },
                    None)
                .Result;
        }
    }
}
