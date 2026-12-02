using MiaoWu.Core.Layout;
using Xunit;

namespace MiaoWu.Tests.Layout
{
    public sealed class PaneLayoutPolicyTests
    {
        private readonly PaneLayoutPolicy _policy = new PaneLayoutPolicy(new PaneMetrics());

        [Fact]
        public void DefaultLayoutMatchesDesignAt1440()
        {
            PaneLayout layout = _policy.Compute(1440, false);

            Assert.Equal(280, layout.Left, 3);
            Assert.Equal(572, layout.Middle, 3);
            Assert.Equal(580, layout.Right, 3);
            Assert.False(layout.Degraded);
        }

        [Fact]
        public void MinimumWindowCompressesRightOnly()
        {
            PaneLayout layout = _policy.Compute(1152, false);

            Assert.Equal(280, layout.Left, 3);
            Assert.Equal(480, layout.Middle, 3);
            Assert.Equal(384, layout.Right, 3);
            Assert.False(layout.Degraded);
        }

        [Fact]
        public void NarrowWindowKeepsLeftFixedAndShrinksMiddle()
        {
            PaneLayout layout = _policy.Compute(1386, false);

            Assert.Equal(280, layout.Left, 3);
            Assert.Equal(518, layout.Middle, 3);
            Assert.Equal(580, layout.Right, 3);
        }

        [Fact]
        public void MiddleHitsMinimumAt1152()
        {
            PaneLayout layout = _policy.Compute(1152, false);

            Assert.Equal(280, layout.Left, 3);
            Assert.Equal(480, layout.Middle, 3);
            Assert.Equal(384, layout.Right, 3);
            Assert.False(layout.Degraded);
        }

        [Fact]
        public void MinimumWindowSizeComesFromPaneContent()
        {
            Assert.Equal(1152, _policy.MinimumWindowWidth, 3);
            Assert.Equal(760, _policy.MinimumWindowHeight, 3);
        }

        [Fact]
        public void CollapsedLayoutGivesWidthToMiddle()
        {
            PaneLayout layout = _policy.Compute(1440, true);

            Assert.Equal(280, layout.Left, 3);
            Assert.Equal(1152, layout.Middle, 3);
            Assert.Equal(0, layout.Right, 3);
        }

        [Fact]
        public void CollapsedLayoutAtMinimumWindowKeepsLeftFixed()
        {
            PaneLayout layout = _policy.Compute(1152, true);

            Assert.Equal(280, layout.Left, 3);
            Assert.Equal(864, layout.Middle, 3);
            Assert.Equal(0, layout.Right, 3);
        }

        [Fact]
        public void RightPreferredWinsWhenSpaceAllows()
        {
            _policy.SetPreferred(480);

            PaneLayout layout = _policy.Compute(1440, false);

            Assert.Equal(280, layout.Left, 3);
            Assert.Equal(672, layout.Middle, 3);
            Assert.Equal(480, layout.Right, 3);
        }

        [Fact]
        public void SplitterMaximumKeepsMiddleAtLeastMinimum()
        {
            Assert.Equal(524, _policy.GetRightMaximum(1292), 3);
            Assert.Equal(640, _policy.GetRightMaximum(1600), 3);
        }
    }
}
