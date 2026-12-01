using System;
using System.Collections.Generic;
using MiaoWu.Core.Versions;
using Xunit;

namespace MiaoWu.Tests.Versions
{
    public sealed class VersionRetentionPolicyTests
    {
        private static readonly DateTimeOffset Now =
            new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

        [Fact]
        public void EmptyHistoryIsUnchanged()
        {
            VersionRetentionResult result = VersionRetentionPolicy.SelectPrunable(
                new List<VersionSnapshot>(), null, null, Now, 400, 0);

            Assert.Empty(result.RemovedIds);
            Assert.Empty(result.Remaining);
        }

        [Fact]
        public void KeepsEverythingFromLastDay()
        {
            var snapshots = new List<VersionSnapshot>();
            for (int i = 0; i < 6; i++)
            {
                snapshots.Add(NewSnapshot(i, Now.AddHours(-i), VersionTrigger.Auto));
            }

            VersionRetentionResult result = VersionRetentionPolicy.SelectPrunable(
                snapshots, Branches(snapshots[0]), snapshots[0].Id, Now, 400, 0);

            Assert.Empty(result.RemovedIds);
            Assert.Equal(6, result.Remaining.Count);
        }

        [Fact]
        public void OldAutomaticSnapshotsArePrunedButManualSurvives()
        {
            VersionSnapshot root = NewSnapshot(0, Now.AddDays(-400), VersionTrigger.Auto);
            VersionSnapshot manual = NewSnapshot(1, Now.AddDays(-390), VersionTrigger.Manual);
            manual.ParentId = root.Id;
            VersionSnapshot recent = NewSnapshot(2, Now.AddMinutes(-5), VersionTrigger.Auto);
            recent.ParentId = manual.Id;
            var snapshots = new List<VersionSnapshot> { root, manual, recent };

            VersionRetentionResult result = VersionRetentionPolicy.SelectPrunable(
                snapshots, Branches(recent), recent.Id, Now, 400, 0);

            Assert.Contains(root.Id, result.RemovedIds);
            Assert.DoesNotContain(manual.Id, result.RemovedIds);
            Assert.DoesNotContain(recent.Id, result.RemovedIds);
        }

        [Fact]
        public void HeadAndPinnedAreProtectedEvenOverQuota()
        {
            VersionSnapshot head = NewSnapshot(0, Now.AddMinutes(-1), VersionTrigger.Auto);
            VersionSnapshot pinned = NewSnapshot(1, Now.AddMinutes(-2), VersionTrigger.Auto);
            pinned.IsPinned = true;
            VersionSnapshot newest = NewSnapshot(2, Now, VersionTrigger.Auto);
            head.ParentId = pinned.Id;
            pinned.ParentId = newest.Id;
            var snapshots = new List<VersionSnapshot> { head, pinned, newest };

            VersionRetentionResult result = VersionRetentionPolicy.SelectPrunable(
                snapshots, Branches(head), head.Id, Now, 1, 0);

            Assert.DoesNotContain(head.Id, result.RemovedIds);
            Assert.DoesNotContain(pinned.Id, result.RemovedIds);
        }

        [Fact]
        public void CountQuotaTrimsOldestRootsAndClearsParent()
        {
            var snapshots = new List<VersionSnapshot>();
            for (int i = 0; i < 5; i++)
            {
                snapshots.Add(NewSnapshot(i, Now.AddMinutes(-i), VersionTrigger.Auto));
                if (i > 0)
                {
                    snapshots[i].ParentId = snapshots[i - 1].Id;
                }
            }

            VersionRetentionResult result = VersionRetentionPolicy.SelectPrunable(
                snapshots,
                Branches(snapshots[0]),
                snapshots[0].Id,
                Now,
                3,
                0);

            Assert.Equal(2, result.RemovedIds.Count);
            Assert.Equal(3, result.Remaining.Count);
            Assert.DoesNotContain(snapshots[0].Id, result.RemovedIds);
        }

        [Fact]
        public void ByteQuotaTrimsUntilUnderLimit()
        {
            var snapshots = new List<VersionSnapshot>();
            for (int i = 0; i < 4; i++)
            {
                VersionSnapshot snapshot = NewSnapshot(i, Now.AddMinutes(-i), VersionTrigger.Auto);
                snapshot.LibraryBytes = 100;
                snapshots.Add(snapshot);
                if (i > 0)
                {
                    snapshots[i].ParentId = snapshots[i - 1].Id;
                }
            }

            VersionRetentionResult result = VersionRetentionPolicy.SelectPrunable(
                snapshots,
                Branches(snapshots[0]),
                snapshots[0].Id,
                Now,
                400,
                150);

            Assert.True(result.RemainingBytes <= 150);
            Assert.Equal(3, result.RemovedIds.Count);
            Assert.Single(result.Remaining);
        }

        [Fact]
        public void HourlyTierKeepsNewestPerHour()
        {
            // 两天前的同一小时里有两个版本：只保留较新的那个；更早的是根，可以删。
            VersionSnapshot olderSameHour = NewSnapshot(1, Now.AddDays(-2).AddMinutes(10), VersionTrigger.Auto);
            VersionSnapshot newest = NewSnapshot(0, Now.AddDays(-2).AddMinutes(40), VersionTrigger.Auto);
            newest.ParentId = olderSameHour.Id;
            var snapshots = new List<VersionSnapshot> { olderSameHour, newest };

            VersionRetentionResult result = VersionRetentionPolicy.SelectPrunable(
                snapshots,
                Branches(newest),
                newest.Id,
                Now,
                400,
                0);

            Assert.Equal(new[] { olderSameHour.Id }, result.RemovedIds);
            Assert.Contains(newest.Id, result.Remaining.ConvertAll(s => s.Id));
        }

        private static VersionSnapshot NewSnapshot(int index, DateTimeOffset createdAt, VersionTrigger trigger)
        {
            return new VersionSnapshot
            {
                Id = VersionTestWorkspace.FixedId(index + 1),
                Branch = VersionBranchNames.Main,
                CreatedAt = createdAt,
                Trigger = trigger,
                Stats = new VersionStats()
            };
        }

        private static List<VersionBranch> Branches(VersionSnapshot head)
        {
            return new List<VersionBranch>
            {
                new VersionBranch
                {
                    Name = VersionBranchNames.Main,
                    HeadSnapshotId = head.Id,
                    IsCurrent = true
                }
            };
        }
    }
}
