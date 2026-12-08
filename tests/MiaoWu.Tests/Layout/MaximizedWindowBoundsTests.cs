using MiaoWu.Core.Layout;
using Xunit;

namespace MiaoWu.Tests.Layout
{
    public sealed class MaximizedWindowBoundsTests
    {
        [Fact]
        public void TaskbarEdgesReduceTheWorkArea()
        {
            MaximizedWindowBounds bottom = WindowPlacementPolicy.ComputeMaximizedBounds(
                0, 0, 1920, 1080,
                0, 0, 1920, 1040);
            Assert.Equal(0, bottom.X);
            Assert.Equal(0, bottom.Y);
            Assert.Equal(1920, bottom.Width);
            Assert.Equal(1040, bottom.Height);

            MaximizedWindowBounds top = WindowPlacementPolicy.ComputeMaximizedBounds(
                0, 0, 1920, 1080,
                0, 40, 1920, 1080);
            Assert.Equal(0, top.X);
            Assert.Equal(40, top.Y);
            Assert.Equal(1920, top.Width);
            Assert.Equal(1040, top.Height);

            MaximizedWindowBounds left = WindowPlacementPolicy.ComputeMaximizedBounds(
                0, 0, 1920, 1080,
                62, 0, 1920, 1080);
            Assert.Equal(62, left.X);
            Assert.Equal(0, left.Y);
            Assert.Equal(1858, left.Width);
            Assert.Equal(1080, left.Height);
        }

        [Fact]
        public void NegativeSecondaryMonitorUsesRelativePosition()
        {
            MaximizedWindowBounds bounds = WindowPlacementPolicy.ComputeMaximizedBounds(
                -1920, 0, 0, 1080,
                -1920, 0, 0, 1040);

            Assert.Equal(0, bounds.X);
            Assert.Equal(0, bounds.Y);
            Assert.Equal(1920, bounds.Width);
            Assert.Equal(1040, bounds.Height);
        }
    }
}
