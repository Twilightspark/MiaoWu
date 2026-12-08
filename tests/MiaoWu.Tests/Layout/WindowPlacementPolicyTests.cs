using MiaoWu.Core.Layout;
using Xunit;

namespace MiaoWu.Tests.Layout
{
    public sealed class WindowPlacementPolicyTests
    {
        [Fact]
        public void DefaultSizeCentersAndZeroWorkAreaFallsBack()
        {
            WindowPlacement placement = WindowPlacementPolicy.Compute(0, 0, 2560, 1392);

            Assert.Equal(1440, placement.Width, 3);
            Assert.Equal(900, placement.Height, 3);
            Assert.Equal(560, placement.Left, 3);
            Assert.Equal(246, placement.Top, 3);
            Assert.Equal(1152, placement.MinimumWidth, 3);
            Assert.Equal(760, placement.MinimumHeight, 3);

            WindowPlacement zero = WindowPlacementPolicy.Compute(0, 0, 0, 0);
            Assert.Equal(1440, zero.Width, 3);
            Assert.Equal(900, zero.Height, 3);
            Assert.Equal(1152, zero.MinimumWidth, 3);
            Assert.Equal(760, zero.MinimumHeight, 3);
        }

        [Fact]
        public void SmallLaptopWorkAreaShrinksToNinetyPercent()
        {
            WindowPlacement placement = WindowPlacementPolicy.Compute(0, 0, 1366, 728);

            Assert.Equal(1229.4, placement.Width, 3);
            Assert.Equal(728, placement.Height, 3);
            Assert.Equal(68.3, placement.Left, 3);
            Assert.Equal(1152, placement.MinimumWidth, 3);
            Assert.Equal(728, placement.MinimumHeight, 3);
        }

        [Fact]
        public void ScaledWorkAreaUsesContentMinimum()
        {
            WindowPlacement placement = WindowPlacementPolicy.Compute(0, 0, 1092, 582);

            Assert.Equal(1092, placement.Width, 3);
            Assert.Equal(582, placement.Height, 3);
            Assert.Equal(1092, placement.MinimumWidth, 3);
            Assert.Equal(582, placement.MinimumHeight, 3);
        }

        [Fact]
        public void SavedSizeIsRestoredThenClampedAndMinimumIsHonored()
        {
            var exact = new WindowPlacementMetrics
            {
                DefaultWidth = 1800,
                DefaultHeight = 1000,
                RestoreSavedSize = true
            };

            WindowPlacement restored = WindowPlacementPolicy.Compute(0, 0, 1920, 1080, exact);
            Assert.Equal(1800, restored.Width, 3);
            Assert.Equal(1000, restored.Height, 3);
            Assert.Equal(60, restored.Left, 3);
            Assert.Equal(40, restored.Top, 3);

            var huge = new WindowPlacementMetrics
            {
                DefaultWidth = 2600,
                DefaultHeight = 1600,
                RestoreSavedSize = true
            };
            WindowPlacement clamped = WindowPlacementPolicy.Compute(0, 0, 1920, 1040, huge);
            Assert.Equal(1920, clamped.Width, 3);
            Assert.Equal(1040, clamped.Height, 3);
            Assert.Equal(0, clamped.Left, 3);
            Assert.Equal(0, clamped.Top, 3);

            var tiny = new WindowPlacementMetrics
            {
                DefaultWidth = 900,
                DefaultHeight = 600,
                RestoreSavedSize = true
            };
            WindowPlacement minimum = WindowPlacementPolicy.Compute(0, 0, 1920, 1080, tiny);
            Assert.Equal(1152, minimum.Width, 3);
            Assert.Equal(760, minimum.Height, 3);
            Assert.Equal(384, minimum.Left, 3);
            Assert.Equal(160, minimum.Top, 3);

            WindowPlacement small = WindowPlacementPolicy.Compute(0, 0, 1200, 700, exact);
            Assert.Equal(1200, small.Width, 3);
            Assert.Equal(700, small.Height, 3);
            Assert.Equal(0, small.Left, 3);
            Assert.Equal(0, small.Top, 3);
        }

    }
}
