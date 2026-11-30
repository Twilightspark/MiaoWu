using System;
using System.Collections.Generic;
using MiaoWu.Core.Pets;
using Xunit;

namespace MiaoWu.Tests.Pets
{
    /// <summary>
    /// 素材模型与摆放换算：manifest 坏掉时桌宠应当变小或消失，而不是让应用崩掉，
    /// 所以这里固定的是「修数据」与「夹回工作区」两条。
    /// </summary>
    public sealed class PetManifestTests
    {
        [Fact]
        public void FindBySlotSkipsClipsWithoutFrames()
        {
            var manifest = new PetManifest();
            manifest.Clips.Add(new PetClip { Id = "empty", Slot = PetSlots.Idle, Frames = 0 });
            manifest.Clips.Add(new PetClip { Id = "idle", Slot = PetSlots.Idle, Frames = 12 });

            Assert.Equal("idle", manifest.FindBySlot(PetSlots.Idle).Id);
            Assert.Null(manifest.FindBySlot(PetSlots.Sleep));
            Assert.Equal("idle", manifest.FindById("idle").Id);
            Assert.Null(manifest.FindById("nope"));
        }

        [Fact]
        public void NormalizeDerivesCanvasAndDropsUnusableClips()
        {
            var manifest = new PetManifest
            {
                CanvasWidth = 0,
                CanvasHeight = 0,
                AnchorX = double.NaN,
                AnchorY = double.NaN
            };
            manifest.Clips.Add(new PetClip
            {
                Id = "idle",
                Slot = PetSlots.Idle,
                Frames = 4,
                Width = 312,
                Height = 232,
                AnchorX = double.NaN,
                AnchorY = double.NaN
            });
            manifest.Clips.Add(new PetClip { Id = "ghost", Frames = 0 });

            manifest.Normalize();

            Assert.Equal(312, manifest.CanvasWidth);
            Assert.Equal(232, manifest.CanvasHeight);
            Assert.Equal(156, manifest.AnchorX, 3);
            Assert.Equal(232, manifest.AnchorY, 3);
            Assert.Single(manifest.Clips);
            Assert.Equal(1, manifest.Version);
        }

        [Fact]
        public void UnknownSlotFallsBackToClipId()
        {
            var manifest = new PetManifest { CanvasWidth = 10, CanvasHeight = 10 };
            manifest.Clips.Add(new PetClip { Id = "custom", Slot = "whatever", Frames = 3 });

            manifest.Normalize();

            Assert.Equal("custom", manifest.Clips[0].Slot);
            Assert.Equal("custom", manifest.Clips[0].Label);
        }

        [Theory]
        [InlineData(0, 0, false)]
        [InlineData(0.99, 0.99, false)]
        [InlineData(0.3, 0.1, true)]
        [InlineData(-0.1, 0.5, false)]
        [InlineData(1.5, 0.5, false)]
        public void FrameMaskMapsNormalizedPointToCell(double x, double y, bool expected)
        {
            // 4×2 网格，只有第一行第二格是实体。
            var cells = new bool[8];
            cells[1] = true;
            var mask = new PetFrameMask(4, 2, cells);

            Assert.Equal(expected, mask.Contains(x, y));
            Assert.False(mask.Empty);
        }

        [Fact]
        public void EmptyMaskNeverBlocksClicks()
        {
            var mask = new PetFrameMask(4, 2, new bool[8]);

            Assert.True(mask.Empty);
            Assert.False(mask.Contains(0.5, 0.5));
        }

        [Fact]
        public void MaskAtFallsBackToWholeCanvasWhenDataIsMissing()
        {
            var clip = new PetClip { Id = "idle", Frames = 3 };

            PetFrameMask mask = clip.MaskAt(2);

            Assert.False(mask.Empty);
            Assert.True(mask.Contains(0.5, 0.5));
        }

        [Theory]
        [InlineData(0, 83)]
        [InlineData(-5, 83)]
        [InlineData(500, 83)]
        [InlineData(24, 42)]
        // .NET Framework 的 TimeSpan.FromMilliseconds 四舍五入到整毫秒，
        // 12fps 的 83.33ms 落成 83ms，24fps 的 41.67ms 落成 42ms。
        public void FrameIntervalFallsBackForImplausibleFps(double fps, double expected)
        {
            var clip = new PetClip { Id = "idle", Fps = fps };

            Assert.Equal(expected, clip.FrameInterval.TotalMilliseconds, 3);
        }

        [Fact]
        public void GeometryRoundTripsAnchorAndOrigin()
        {
            PetManifest manifest = SampleManifest();

            double left;
            double top;
            PetGeometry.GetWindowOrigin(manifest, 1.5, 900, 700, out left, out top);

            double anchorLeft;
            double anchorTop;
            PetGeometry.GetAnchor(manifest, 1.5, left, top, out anchorLeft, out anchorTop);

            Assert.Equal(900, anchorLeft, 3);
            Assert.Equal(700, anchorTop, 3);
            Assert.Equal(900 - 156 * 1.5, left, 3);
            Assert.Equal(700 - 232 * 1.5, top, 3);
        }

        [Fact]
        public void ClampToWorkAreaKeepsThePetReachable()
        {
            double left = 5000;
            double top = -4000;

            PetGeometry.ClampToWorkArea(ref left, ref top, 312, 232, 0, 0, 1920, 1080, 48);

            Assert.Equal(1920 - 48, left, 3);
            Assert.Equal(48 - 232, top, 3);
        }

        [Fact]
        public void ClampToWorkAreaKeepsDefaultWhenPositionWasNeverSaved()
        {
            double left = double.NaN;
            double top = double.NaN;

            PetGeometry.ClampToWorkArea(ref left, ref top, 312, 232, 0, 0, 1920, 1080, 48);

            Assert.Equal(1920 - 312 - 48, left, 3);
            Assert.Equal(1080 - 232 - 48, top, 3);
        }

        [Theory]
        [InlineData(0.1, 0.5)]
        [InlineData(9.0, 2.0)]
        [InlineData(double.NaN, 1.0)]
        public void ScaleIsClampedToUsableRange(double input, double expected)
        {
            Assert.Equal(expected, PetGeometry.NormalizeScale(input), 3);
        }

        private static PetManifest SampleManifest()
        {
            return new PetManifest
            {
                CanvasWidth = 312,
                CanvasHeight = 232,
                AnchorX = 156,
                AnchorY = 232,
                Clips = new List<PetClip>
                {
                    new PetClip { Id = "idle", Slot = PetSlots.Idle, Frames = 12 }
                }
            };
        }
    }
}
