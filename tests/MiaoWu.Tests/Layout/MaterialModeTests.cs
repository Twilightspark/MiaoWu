using MiaoWu.Core.Layout;
using Xunit;

namespace MiaoWu.Tests.Layout
{
    /// <summary>
    /// 界面材质档位的解析与降级（docs/01 §7）：
    /// 只有纸感 / 雾光两档，空 / 未知值落到纸感；高对比 / 远程 / Tier 0 一律纸感。
    /// </summary>
    public sealed class MaterialModeTests
    {
        [Theory]
        [InlineData("paper", MaterialMode.Paper)]
        [InlineData("mist", MaterialMode.Mist)]
        [InlineData(" MIST ", MaterialMode.Mist)]
        [InlineData("纸感", MaterialMode.Paper)]
        [InlineData("雾光", MaterialMode.Mist)]
        public void ParseRecognizesConfigValues(string value, MaterialMode expected)
        {
            Assert.Equal(expected, MaterialModes.Parse(value));
        }

        [Theory]
        [InlineData("")]
        [InlineData(null)]
        [InlineData("acrylic")]
        [InlineData("纸张")]
        public void ParseReturnsNullForDefaultOrUnknown(string value)
        {
            Assert.Null(MaterialModes.Parse(value));
        }

        [Theory]
        [InlineData("glass")]
        [InlineData("通透")]
        public void RemovedGlassValueFallsBackToPaper(string value)
        {
            Assert.Equal(MaterialMode.Paper, MaterialModes.Parse(value));
            Assert.Equal(MaterialMode.Paper, MaterialModes.Resolve(value, false, 2, false));
        }

        [Fact]
        public void ConfigRoundTripKeepsStableValues()
        {
            Assert.Equal("paper", MaterialModes.ToConfigValue(MaterialMode.Paper));
            Assert.Equal("mist", MaterialModes.ToConfigValue(MaterialMode.Mist));
            Assert.Equal("纸感", MaterialModes.ToDisplayName(MaterialMode.Paper));
            Assert.Equal("雾光", MaterialModes.ToDisplayName(MaterialMode.Mist));
        }

        [Theory]
        [InlineData(true, 2, false)]
        [InlineData(false, 0, false)]
        [InlineData(false, 2, true)]
        public void HighContrastTierZeroAndRemoteForcePaper(bool highContrast, int tier, bool remote)
        {
            Assert.Equal(MaterialMode.Paper, MaterialModes.Resolve("mist", highContrast, tier, remote));
        }

        [Fact]
        public void DefaultFallsBackToPaper()
        {
            Assert.Equal(MaterialMode.Paper, MaterialModes.Resolve(string.Empty, false, 2, false));
            Assert.Equal(MaterialMode.Paper, MaterialModes.Resolve(null, false, 2, false));
            Assert.Equal(MaterialMode.Paper, MaterialModes.Resolve("acrylic", false, 2, false));
        }

        [Fact]
        public void ExplicitPaperIsHonored()
        {
            Assert.Equal(MaterialMode.Paper, MaterialModes.Resolve("paper", false, 2, false));
        }

        [Fact]
        public void ExplicitMistIsHonoredWhenCapable()
        {
            Assert.Equal(MaterialMode.Mist, MaterialModes.Resolve("mist", false, 1, false));
            Assert.Equal(MaterialMode.Mist, MaterialModes.Resolve("mist", false, 2, false));
        }

        [Fact]
        public void TintOpacityGrowsWithLevel()
        {
            double veil = MaterialModes.TintOpacity(MaterialMode.Mist, 1);
            double glass = MaterialModes.TintOpacity(MaterialMode.Mist, 2);
            double frost = MaterialModes.TintOpacity(MaterialMode.Mist, 3);

            Assert.True(veil < glass);
            Assert.True(glass < frost);
            Assert.Equal(1.0, MaterialModes.TintOpacity(MaterialMode.Paper, 2));
        }
    }
}
