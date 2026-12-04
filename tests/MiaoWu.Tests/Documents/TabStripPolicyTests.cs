using System;
using MiaoWu.Core.Documents;
using Xunit;

namespace MiaoWu.Tests.Documents
{
    public sealed class TabStripPolicyTests
    {
        [Theory]
        [InlineData(0, 3, 0)]
        [InlineData(2, 2, 1)]
        [InlineData(2, 0, -1)]
        [InlineData(-1, 3, 0)]
        public void NextSelectionAfterCloseStaysAdjacent(int closed, int remaining, int expected)
        {
            Assert.Equal(expected, TabStripPolicy.GetNextSelectionAfterClose(closed, remaining));
        }

        [Fact]
        public void DocumentTabKeepsItsIdentityAndScrollOffset()
        {
            DocumentTab file = DocumentTab.CreateFile(@"C:\a.md", "a.md");
            DocumentTab staticTab = DocumentTab.CreateStatic(DocumentTabKind.Diff, "diff");
            Assert.True(file.IsFileTab);
            Assert.False(staticTab.IsFileTab);
            Assert.Null(staticTab.FilePath);

            file.ScrollOffset = 120;
            DocumentTab copy = file.Clone();
            Assert.Equal(file.Id, copy.Id);
            Assert.Equal(120, copy.ScrollOffset);
            Assert.NotSame(file, copy);

            DocumentTab second = DocumentTab.CreateFile(@"C:\a.md", "a.md");
            Assert.NotEqual(file.Id, second.Id);
            Assert.False(string.IsNullOrEmpty(file.Id));
            Assert.True(Enum.IsDefined(typeof(DocumentTabKind), file.Kind));
        }
    }
}
