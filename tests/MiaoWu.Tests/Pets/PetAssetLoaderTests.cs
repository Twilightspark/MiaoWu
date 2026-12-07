using System;
using System.IO;
using System.Text;
using MiaoWu.Core.Pets;
using MiaoWu.Infrastructure.Pets;
using MiaoWu.Infrastructure.Storage;
using MiaoWu.Core.Settings;
using Xunit;

namespace MiaoWu.Tests.Pets
{
    /// <summary>
    /// 素材加载与 ui.pet 配置的往返。素材是随应用发布的静态资源，
    /// 缺文件、坏 JSON、坏 base64 都只能让桌宠不出现，不能抛异常。
    /// </summary>
    public sealed class PetAssetLoaderTests : IDisposable
    {
        private readonly string _directory;

        public PetAssetLoaderTests()
        {
            _directory = Path.Combine(Path.GetTempPath(), "miaowu-pet-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
        }

        public void Dispose()
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, true);
            }
        }

        [Fact]
        public void MissingManifestReturnsNull()
        {
            var loader = new PetAssetLoader();

            Assert.Null(loader.Load(_directory));
            Assert.Null(loader.Load(null));
        }

        [Fact]
        public void MalformedManifestReturnsNull()
        {
            File.WriteAllText(Path.Combine(_directory, "pet.json"), "{ not json");

            Assert.Null(new PetAssetLoader().Load(_directory));
        }

        [Fact]
        public void ManifestWithoutIdleClipReturnsNull()
        {
            File.WriteAllText(Path.Combine(_directory, "idle.png"), "dummy");
            WriteManifest(
                "{\"canvas\":{\"width\":40,\"height\":30,\"anchorX\":20,\"anchorY\":30}," +
                "\"clips\":[{\"id\":\"sleep\",\"slot\":\"sleep\",\"sheet\":\"idle.png\"," +
                "\"frames\":2,\"width\":40,\"height\":30}]}");

            Assert.Null(new PetAssetLoader().Load(_directory));
        }

        [Fact]
        public void LoadsClipWithOccupancyMasks()
        {
            File.WriteAllText(Path.Combine(_directory, "idle.png"), "dummy");
            // 4×2 网格：0b01000001 → 第 0 格与第 6 格是实体。
            string mask = Convert.ToBase64String(new byte[] { 0x41 });
            WriteManifest(
                "{\"version\":1,\"canvas\":{\"width\":40,\"height\":30,\"anchorX\":20,\"anchorY\":30}," +
                "\"clips\":[{\"id\":\"idle\",\"slot\":\"idle\",\"label\":\"待机\"," +
                "\"sheet\":\"idle.png\",\"fps\":12,\"frames\":2,\"width\":40,\"height\":30," +
                "\"anchorX\":20,\"anchorY\":30,\"loop\":true,\"grid\":[4,2]," +
                "\"masks\":[\"" + mask + "\",\"\"]}]}");

            PetManifest manifest = new PetAssetLoader().Load(_directory);

            Assert.NotNull(manifest);
            PetClip clip = manifest.FindBySlot(PetSlots.Idle);
            Assert.NotNull(clip);
            Assert.Equal("待机", clip.Label);
            Assert.True(clip.Loop);
            Assert.Equal(2, clip.Frames);
            Assert.Equal(40, manifest.CanvasWidth);

            PetFrameMask first = clip.MaskAt(0);
            Assert.True(first.Contains(0.1, 0.2));
            Assert.False(first.Contains(0.6, 0.2));

            // 第二帧的 mask 是空串：退回「整块画布都算命中」，不能当空帧处理。
            Assert.True(clip.MaskAt(1).Contains(0.6, 0.2));
        }

        [Fact]
        public void ClipWithMissingSheetIsDropped()
        {
            File.WriteAllText(Path.Combine(_directory, "idle.png"), "dummy");
            WriteManifest(
                "{\"canvas\":{\"width\":40,\"height\":30,\"anchorX\":20,\"anchorY\":30}," +
                "\"clips\":[" +
                "{\"id\":\"idle\",\"slot\":\"idle\",\"sheet\":\"idle.png\",\"frames\":1,\"width\":40,\"height\":30}," +
                "{\"id\":\"sleep\",\"slot\":\"sleep\",\"sheet\":\"sleep.png\",\"frames\":1,\"width\":40,\"height\":30}]}");

            PetManifest manifest = new PetAssetLoader().Load(_directory);

            Assert.NotNull(manifest);
            Assert.Single(manifest.Clips);
            Assert.Null(manifest.FindBySlot(PetSlots.Sleep));
        }

        [Fact]
        public void PetSettingsDefaultsToDisabledAndRoundTrips()
        {
            string path = Path.Combine(_directory, "config.json");
            var store = new SettingsStore(path);

            AppSettings defaults = store.Load();
            Assert.False(defaults.Ui.Pet.Enabled);
            Assert.Equal(1.0, defaults.Ui.Pet.Scale, 3);
            Assert.Equal(PetThrowFeel.DefaultGravity, defaults.Ui.Pet.Gravity, 3);
            Assert.Equal(PetThrowFeel.DefaultRestitution, defaults.Ui.Pet.Restitution, 3);
            Assert.Equal(200, PetSettings.SizeFromScale(defaults.Ui.Pet.Scale));
            Assert.Equal(5, defaults.Ui.Pet.SleepMinutes);
            Assert.True(defaults.Ui.Pet.Topmost);
            Assert.False(defaults.Ui.Pet.HasPosition);

            defaults.Ui.Pet.Enabled = true;
            defaults.Ui.Pet.Scale = 1.25;
            defaults.Ui.Pet.Gravity = 0.55;
            defaults.Ui.Pet.Restitution = 0.8;
            defaults.Ui.Pet.SleepMinutes = 0;
            defaults.Ui.Pet.Topmost = false;
            defaults.Ui.Pet.HasPosition = true;
            defaults.Ui.Pet.Left = 640;
            defaults.Ui.Pet.Top = 320;
            defaults.Ui.Pet.PacksEnabled = false;
            defaults.Ui.Pet.Packs.Add("click-extra");
            store.Save(defaults);

            PetSettings loaded = new SettingsStore(path).Load().Ui.Pet;
            Assert.True(loaded.Enabled);
            Assert.Equal(1.25, loaded.Scale, 3);
            Assert.Equal(0.55, loaded.Gravity, 3);
            Assert.Equal(0.8, loaded.Restitution, 3);
            Assert.Equal(0, loaded.SleepMinutes);
            Assert.False(loaded.Topmost);
            Assert.True(loaded.HasPosition);
            Assert.Equal(640, loaded.Left, 3);
            Assert.Equal(320, loaded.Top, 3);
            Assert.False(loaded.PacksEnabled);
            Assert.Equal(new[] { "click-extra" }, loaded.Packs);
        }

        [Fact]
        public void PetSettingsAreClampedOnLoad()
        {
            PetSettings pet = UiSettingsPolicy.NormalizePet(new PetSettings
            {
                Scale = 12,
                SleepMinutes = -3,
                Left = double.NaN,
                Top = 10,
                HasPosition = true
            });

            Assert.Equal(PetSettings.MaxScale, pet.Scale, 3);
            Assert.Equal(0, pet.SleepMinutes);
            Assert.False(pet.HasPosition);
            Assert.Equal(0, pet.Left, 3);

            Assert.Equal(PetSettings.MinScale, UiSettingsPolicy.NormalizePet(new PetSettings { Scale = 0.1 }).Scale, 3);
            Assert.Equal(180, UiSettingsPolicy.NormalizePet(new PetSettings { SleepMinutes = 9999 }).SleepMinutes);
            Assert.Equal(
                0.0,
                UiSettingsPolicy.NormalizePet(new PetSettings { Gravity = -3 }).Gravity,
                3);
            Assert.Equal(
                1.0,
                UiSettingsPolicy.NormalizePet(new PetSettings { Restitution = 4 }).Restitution,
                3);
        }

        [Theory]
        [InlineData(200, 1.0)]
        [InlineData(240, 1.2)]
        [InlineData(120, PetSettings.MinScale)]
        [InlineData(9999, PetSettings.MaxScale)]
        [InlineData(0, PetSettings.MinScale)]
        public void PetSizePixelsMapToDisplayScale(double pixels, double expectedScale)
        {
            Assert.Equal(expectedScale, PetSettings.ScaleFromSize(pixels), 3);
        }

        [Theory]
        [InlineData(1.0, 200)]
        [InlineData(0.75, 150)]
        [InlineData(1.25, 250)]
        public void DisplayScaleMapsBackToPetSizePixels(double scale, int expectedPixels)
        {
            Assert.Equal(expectedPixels, PetSettings.SizeFromScale(scale));
        }

        private void WriteManifest(string json)
        {
            File.WriteAllText(
                Path.Combine(_directory, "pet.json"),
                json,
                new UTF8Encoding(false));
        }
    }
}
