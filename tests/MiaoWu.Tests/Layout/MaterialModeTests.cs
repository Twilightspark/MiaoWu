using MiaoWu.Core.Layout;
using Xunit;

namespace MiaoWu.Tests.Layout
{
    /// <summary>
    /// 界面材质档位的解析与降级（docs/01 §7）：
    /// 空 / 未知值跟随系统能力；高对比 / 远程 / Tier 0 一律纸感。
    /// </summary>
    public sealed class MaterialModeTests
    {
        [Theory]
        [InlineData("paper", MaterialMode.Paper)]
        [InlineData("mist", MaterialMode.Mist)]
        [InlineData("glass", MaterialMode.Glass)]
        [InlineData(" MIST ", MaterialMode.Mist)]
        public void ParseRecognizesConfigValues(string value, MaterialMode expected)
        {
            Assert.Equal(expected, MaterialModes.Parse(value));
        }

        [Theory]
        [InlineData("")]
        [InlineData(null)]
        [InlineData("acrylic")]
        [InlineData("纸张")]
        public void ParseReturnsNullForAutoOrUnknown(string value)
        {
            Assert.Null(MaterialModes.Parse(value));
        }

        [Fact]
        public void ConfigRoundTripKeepsStableValues()
        {
            Assert.Equal("paper", MaterialModes.ToConfigValue(MaterialMode.Paper));
            Assert.Equal("mist", MaterialModes.ToConfigValue(MaterialMode.Mist));
            Assert.Equal("glass", MaterialModes.ToConfigValue(MaterialMode.Glass));
            Assert.Equal("纸感", MaterialModes.ToDisplayName(MaterialMode.Paper));
            Assert.Equal("雾光", MaterialModes.ToDisplayName(MaterialMode.Mist));
            Assert.Equal("通透", MaterialModes.ToDisplayName(MaterialMode.Glass));
        }

        [Theory]
        [InlineData(true, 2, false)]
        [InlineData(false, 0, false)]
        [InlineData(false, 2, true)]
        public void HighContrastTierZeroAndRemoteForcePaper(bool highContrast, int tier, bool remote)
        {
            Assert.Equal(MaterialMode.Paper, MaterialModes.Resolve("glass", highContrast, tier, remote));
        }

        [Fact]
        public void AutoFallsBackToMistOnCapableMachine()
        {
            Assert.Equal(MaterialMode.Mist, MaterialModes.Resolve(string.Empty, false, 2, false));
        }

        [Fact]
        public void ExplicitPaperIsHonored()
        {
            Assert.Equal(MaterialMode.Paper, MaterialModes.Resolve("paper", false, 2, false));
        }

        [Fact]
        public void ExplicitGlassIsHonoredWhenTierIsOneOrMore()
        {
            Assert.Equal(MaterialMode.Glass, MaterialModes.Resolve("glass", false, 1, false));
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
