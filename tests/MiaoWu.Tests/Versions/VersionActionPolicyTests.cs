using MiaoWu.Core.Settings;
using MiaoWu.Core.Versions;
using Xunit;

namespace MiaoWu.Tests.Versions
{
    /// <summary>右栏版本页的纯规则：删除条件、新分支名校验、设置页数字输入与磁盘档位。</summary>
    public sealed class VersionActionPolicyTests
    {
        // ---- 删除条件 ----

        [Fact]
        public void DeleteIsAllowedForPlainSnapshot()
        {
            Assert.Equal(VersionDeleteBlock.None, VersionActionPolicy.EvaluateDelete(false, false));
            Assert.True(VersionActionPolicy.CanDelete(false, false));
        }

        [Fact]
        public void DeleteIsBlockedForCurrentHead()
        {
            Assert.Equal(VersionDeleteBlock.Current, VersionActionPolicy.EvaluateDelete(false, true));
            Assert.False(VersionActionPolicy.CanDelete(false, true));
        }

        [Fact]
        public void DeleteIsBlockedForPinnedSnapshot()
        {
            Assert.Equal(VersionDeleteBlock.Pinned, VersionActionPolicy.EvaluateDelete(true, false));
            Assert.False(VersionActionPolicy.CanDelete(true, false));
        }

        [Fact]
        public void CurrentWinsOverPinnedWhenBothApply()
        {
            Assert.Equal(VersionDeleteBlock.Current, VersionActionPolicy.EvaluateDelete(true, true));
        }

        // ---- 新分支名校验 ----

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void EmptyBranchNameIsRejected(string name)
        {
            Assert.Equal(
                VersionBranchNameProblem.Empty,
                VersionActionPolicy.EvaluateBranchName(name, null));
        }

        [Fact]
        public void TooLongBranchNameIsRejected()
        {
            string name = new string('a', VersionBranchNames.MaxLength + 1);

            Assert.Equal(
                VersionBranchNameProblem.TooLong,
                VersionActionPolicy.EvaluateBranchName(name, null));
        }

        [Theory]
        [InlineData(" feature")]
        [InlineData("feature ")]
        [InlineData("feature branch")]
        [InlineData("feature..x")]
        [InlineData("refs/heads/x")]
        [InlineData(".")]
        [InlineData("..")]
        public void InvalidBranchNameIsRejected(string name)
        {
            Assert.Equal(
                VersionBranchNameProblem.Invalid,
                VersionActionPolicy.EvaluateBranchName(name, null));
        }

        [Fact]
        public void DuplicateBranchNameIsRejectedIgnoringCase()
        {
            Assert.Equal(
                VersionBranchNameProblem.Duplicate,
                VersionActionPolicy.EvaluateBranchName("Feature/x", new[] { "main", "feature/X" }));
        }

        [Theory]
        [InlineData("dev")]
        [InlineData("feature/versions-ui")]
        [InlineData("fix_1")]
        [InlineData("main-2")]
        public void ValidBranchNameIsAccepted(string name)
        {
            Assert.Equal(
                VersionBranchNameProblem.None,
                VersionActionPolicy.EvaluateBranchName(name, new[] { "main" }));
        }

        // ---- 设置页数字输入 ----

        [Theory]
        [InlineData("5", 5)]
        [InlineData(" 120 ", 120)]
        [InlineData("50", 50)]
        [InlineData("120", 120)]
        public void IntegerInputInsideRangeIsAccepted(string text, int expected)
        {
            int value;
            Assert.True(VersionSettingsInput.TryParse(text, 5, 120, out value));
            Assert.Equal(expected, value);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("4")]
        [InlineData("121")]
        [InlineData("10.5")]
        [InlineData("10 分钟")]
        [InlineData("1e3")]
        public void IntegerInputOutsideRangeIsRejected(string text)
        {
            int value;
            Assert.False(VersionSettingsInput.TryParse(text, 5, 120, out value));
            Assert.Equal(0, value);
        }

        [Fact]
        public void SnapshotsAndIntervalShareTheParserButNotTheRange()
        {
            int value;
            Assert.False(VersionSettingsInput.TryParse(
                "30",
                VersionSettingsInput.MinMaxSnapshots,
                VersionSettingsInput.MaxMaxSnapshots,
                out value));
            Assert.True(VersionSettingsInput.TryParse(
                "300",
                VersionSettingsInput.MinMaxSnapshots,
                VersionSettingsInput.MaxMaxSnapshots,
                out value));
            Assert.Equal(300, value);
        }

        // ---- 磁盘上限档位 ----

        [Fact]
        public void GigabyteOptionsConvertToBytes()
        {
            Assert.Equal(new[] { 1, 2, 5, 10 }, VersionStorageSizes.Gigabytes);
            Assert.Equal(2L * 1024 * 1024 * 1024, VersionStorageSizes.ToBytes(2));
            Assert.Equal(0, VersionStorageSizes.ToBytes(0));
        }

        [Theory]
        [InlineData(256, 1)]        // 256 MB → 1 GB
        [InlineData(1024, 1)]
        [InlineData(2048, 2)]
        [InlineData(3072, 2)]       // 3 GB 取更近的 2 GB
        [InlineData(4096, 5)]       // 4 GB 取更近的 5 GB
        [InlineData(5120, 5)]
        [InlineData(10240, 10)]
        [InlineData(20480, 10)]     // 配置允许到 20 GB，下拉最大 10 GB
        public void NearestOptionIsPickedForArbitraryMegabytes(int megabytes, int expected)
        {
            long bytes = megabytes * 1024L * 1024L;

            Assert.Equal(expected, VersionStorageSizes.NearestGigabytes(bytes));
        }

        [Fact]
        public void TiesPreferTheSmallerOption()
        {
            long halfWay = (VersionStorageSizes.ToBytes(2) + VersionStorageSizes.ToBytes(5)) / 2;

            Assert.Equal(2, VersionStorageSizes.NearestGigabytes(halfWay));
        }
    }
}
