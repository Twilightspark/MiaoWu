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
        public void PlainSnapshotIsDeletableButHeadIsNot()
        {
            Assert.Equal(VersionDeleteBlock.None, VersionActionPolicy.EvaluateDelete(false, false));
            Assert.True(VersionActionPolicy.CanDelete(false, false));

            Assert.Equal(VersionDeleteBlock.Current, VersionActionPolicy.EvaluateDelete(false, true));
            Assert.False(VersionActionPolicy.CanDelete(false, true));
        }

        [Fact]
        public void PinnedSnapshotIsBlockedAndHeadWinsWhenBothApply()
        {
            Assert.Equal(VersionDeleteBlock.Pinned, VersionActionPolicy.EvaluateDelete(true, false));
            Assert.False(VersionActionPolicy.CanDelete(true, false));

            Assert.Equal(VersionDeleteBlock.Current, VersionActionPolicy.EvaluateDelete(true, true));
        }

        // ---- 新分支名校验 ----

        [Fact]
        public void EmptyAndTooLongBranchNamesAreRejected()
        {
            Assert.Equal(
                VersionBranchNameProblem.Empty,
                VersionActionPolicy.EvaluateBranchName(null, null));
            Assert.Equal(
                VersionBranchNameProblem.Empty,
                VersionActionPolicy.EvaluateBranchName(string.Empty, null));
            Assert.Equal(
                VersionBranchNameProblem.Empty,
                VersionActionPolicy.EvaluateBranchName("   ", null));

            string tooLong = new string('a', VersionBranchNames.MaxLength + 1);
            Assert.Equal(
                VersionBranchNameProblem.TooLong,
                VersionActionPolicy.EvaluateBranchName(tooLong, null));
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
    }
}
