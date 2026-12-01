using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using MiaoWu.Core.Pets;
using MiaoWu.Core.Settings;
using MiaoWu.Infrastructure.Pets;
using Xunit;

namespace MiaoWu.Tests.Pets
{
    /// <summary>
    /// 远程动作包：索引解析、安全边界（id / 地址 / zip 越界 / 校验值）、
    /// 解压落地与「并进 manifest 后能被随机挑到」。
    /// </summary>
    public sealed class PetPackTests : IDisposable
    {
        private readonly string _root;

        public PetPackTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "miaowu-petpack-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
        }

        public void Dispose()
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }

        [Fact]
        public void PackOnAnotherCanvasIsRejected()
        {
            PetManifest manifest = new PetAssetLoader().Load(
                CreateBaseAssets(),
                new[] { CreatePackDirectory("click-extra", canvasWidth: 60) });

            Assert.Equal(2, manifest.Clips.Count);
            Assert.Null(manifest.FindById("react-sit"));
        }

        [Fact]
        public void PackClipsJoinTheManifestAndDuplicateIdsAreIgnored()
        {
            PetManifest manifest = new PetAssetLoader().Load(
                CreateBaseAssets(),
                new[]
                {
                    CreatePackDirectory("click-extra"),
                    CreatePackDirectory("duplicate", clipId: "react")
                });

            Assert.Equal(3, manifest.Clips.Count);
            Assert.NotNull(manifest.FindById("react-sit"));
            Assert.Equal(2, manifest.CountBySlot(PetSlots.React));
            // 同名 id 不会被后来的包顶掉：基础片段永远优先。
            Assert.Same(manifest.Clips[1], manifest.FindById("react"));
        }

        [Fact]
        public void PickBySlotRandomizesWithinTheSlot()
        {
            PetManifest manifest = new PetAssetLoader().Load(
                CreateBaseAssets(),
                new[] { CreatePackDirectory("click-extra") });

            var random = new Random(7);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < 40; i++)
            {
                PetClip clip = manifest.PickBySlot(PetSlots.React, random);
                Assert.NotNull(clip);
                Assert.Equal(PetSlots.React, clip.Slot);
                ids.Add(clip.Id);
            }

            Assert.Equal(2, ids.Count);
            Assert.Null(manifest.PickBySlot("nothing-here", random));
        }

        [Theory]
        [InlineData("click-extra", true)]
        [InlineData("p2", true)]
        [InlineData("Click", false)]
        [InlineData("a/b", false)]
        [InlineData("..", false)]
        [InlineData("-x", false)]
        [InlineData("", false)]
        public void PackIdWhitelist(string id, bool expected)
        {
            Assert.Equal(expected, PetPackIds.IsValid(id));
        }

        [Fact]
        public void CatalogDropsUnsafeAndDuplicateEntries()
        {
            string json = "{\"packs\":[" +
                "{\"id\":\"click-extra\",\"title\":\"点击彩蛋\",\"url\":\"https://example.com/a.zip\"," +
                "\"sha256\":\"ABC\",\"bytes\":2048,\"clips\":1}," +
                "{\"id\":\"Bad_Id\",\"url\":\"https://example.com/b.zip\"}," +
                "{\"id\":\"plain\",\"url\":\"http://example.com/c.zip\"}," +
                "{\"id\":\"click-extra\",\"url\":\"https://example.com/dup.zip\"}]}";

            IList<PetPackInfo> packs = PetPackCatalog.Parse(json);

            Assert.Single(packs);
            Assert.Equal("click-extra", packs[0].Id);
            Assert.Equal("abc", packs[0].Sha256);
            Assert.Equal("2 KB", packs[0].SizeText);
        }

        [Theory]
        [InlineData("https://example.com/a.zip", true)]
        [InlineData("http://127.0.0.1:8080/a.zip", true)]
        [InlineData("http://example.com/a.zip", false)]
        public void PackSourceMustBeHttps(string url, bool expected)
        {
            Assert.Equal(expected, PetPackCatalog.IsAllowedSource(new Uri(url)));
        }

        [Fact]
        public void InstallArchiveVerifiesTheHashAndExtractsIntoThePackDirectory()
        {
            string archive = CreatePackArchive("good.zip", "click-extra", "click-extra");
            PetPackInstaller installer = CreateInstaller();
            var info = new PetPackInfo
            {
                Id = "click-extra",
                Title = "点击彩蛋",
                Version = 1,
                FileName = "good.zip",
                Url = "https://example.com/good.zip",
                Bytes = new FileInfo(archive).Length,
                Sha256 = Sha256(archive)
            };

            PetPackInstallResult result = installer.InstallArchive(archive, info);

            Assert.True(result.Succeeded, result.Message);
            Assert.True(installer.IsInstalled("click-extra"));
            Assert.True(File.Exists(Path.Combine(result.Directory, "pack.json")));
            Assert.True(File.Exists(Path.Combine(result.Directory, "react-sit.png")));

            Assert.True(installer.Remove("click-extra"));
            Assert.False(installer.IsInstalled("click-extra"));
        }

        [Fact]
        public void InstallArchiveRejectsAMismatchedHash()
        {
            string archive = CreatePackArchive("tampered.zip", "click-extra", "click-extra");
            PetPackInstaller installer = CreateInstaller();
            var info = new PetPackInfo
            {
                Id = "click-extra",
                FileName = "tampered.zip",
                Url = "https://example.com/tampered.zip",
                Sha256 = new string('0', 64)
            };

            PetPackInstallResult result = installer.InstallArchive(archive, info);

            Assert.False(result.Succeeded);
            Assert.Contains("SHA-256", result.Message);
            Assert.False(installer.IsInstalled("click-extra"));
        }

        [Fact]
        public void InstallArchiveRejectsZipSlipEntries()
        {
            var entries = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                { "pack.json", PackJson("click-extra") },
                { "../escaped.txt", "boom" }
            };
            string archive = CreateArchive("slip.zip", entries);
            PetPackInstaller installer = CreateInstaller();

            PetPackInstallResult result = installer.InstallArchive(
                archive,
                new PetPackInfo
                {
                    Id = "click-extra",
                    FileName = "slip.zip",
                    Url = "https://example.com/slip.zip",
                    Sha256 = Sha256(archive)
                });

            Assert.False(result.Succeeded);
            Assert.False(installer.IsInstalled("click-extra"));
            Assert.False(File.Exists(Path.Combine(_root, "escaped.txt")));
        }

        [Fact]
        public void InstallArchiveRejectsAPackWhoseIdDisagreesWithTheIndex()
        {
            string archive = CreatePackArchive("mismatch.zip", "other-pack", "click-extra");
            PetPackInstaller installer = CreateInstaller();

            PetPackInstallResult result = installer.InstallArchive(
                archive,
                new PetPackInfo
                {
                    Id = "click-extra",
                    FileName = "mismatch.zip",
                    Url = "https://example.com/mismatch.zip",
                    Sha256 = Sha256(archive)
                });

            Assert.False(result.Succeeded);
            Assert.Contains("标识不一致", result.Message);
            Assert.False(installer.IsInstalled("click-extra"));
        }

        [Fact]
        public void PetSettingsKeepOnlyValidPackIds()
        {
            var ids = new List<string> { "click-extra", "Bad", "click-extra", "a/b" };
            for (int i = 0; i < PetSettings.MaxPacks + 5; i++)
            {
                ids.Add("pack-" + i);
            }

            PetSettings pet = UiSettingsPolicy.NormalizePet(new PetSettings
            {
                Packs = ids,
                PackSourceUrl = "  https://mirror.example.com/pets/index.json  "
            });

            Assert.True(pet.PacksEnabled);
            Assert.Equal(PetSettings.MaxPacks, pet.Packs.Count);
            Assert.Equal("click-extra", pet.Packs[0]);
            Assert.Equal("https://mirror.example.com/pets/index.json", pet.PackSourceUrl);
        }

        private PetPackInstaller CreateInstaller()
        {
            return new PetPackInstaller(
                () => null,
                Path.Combine(_root, "pets"),
                Path.Combine(_root, "cache"));
        }

        private string CreateBaseAssets()
        {
            string directory = Path.Combine(_root, "pet");
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "idle.png"), "dummy");
            File.WriteAllText(Path.Combine(directory, "react.png"), "dummy");
            File.WriteAllText(
                Path.Combine(directory, "pet.json"),
                "{\"version\":1,\"canvas\":{\"width\":40,\"height\":30,\"anchorX\":20,\"anchorY\":30}," +
                "\"clips\":[" +
                "{\"id\":\"idle\",\"slot\":\"idle\",\"sheet\":\"idle.png\",\"fps\":12,\"frames\":2," +
                "\"width\":40,\"height\":30,\"loop\":true}," +
                "{\"id\":\"react\",\"slot\":\"react\",\"sheet\":\"react.png\",\"fps\":12,\"frames\":2," +
                "\"width\":40,\"height\":30}]}");
            return directory;
        }

        private string CreatePackDirectory(string packId, int canvasWidth = 40, string clipId = "react-sit")
        {
            string directory = Path.Combine(_root, "pack-" + packId + "-" + clipId);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, clipId + ".png"), "dummy");
            File.WriteAllText(
                Path.Combine(directory, "pack.json"),
                "{\"id\":\"" + packId + "\",\"title\":\"彩蛋\",\"version\":1," +
                "\"canvas\":{\"width\":" + canvasWidth + ",\"height\":30,\"anchorX\":20,\"anchorY\":30}," +
                "\"clips\":[{\"id\":\"" + clipId + "\",\"slot\":\"react\",\"label\":\"坐下\"," +
                "\"sheet\":\"" + clipId + ".png\",\"fps\":12,\"frames\":2,\"width\":" + canvasWidth +
                ",\"height\":30,\"anchorX\":20,\"anchorY\":30,\"loop\":false,\"holdLast\":false}]}");
            return directory;
        }

        private string CreatePackArchive(string fileName, string declaredId, string packId)
        {
            var entries = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                { "pack.json", PackJson(declaredId) },
                { "react-sit.png", "dummy" }
            };
            return CreateArchive(packId + "-" + fileName, entries);
        }

        private static string PackJson(string packId)
        {
            return "{\"id\":\"" + packId + "\",\"title\":\"点击彩蛋\",\"version\":1," +
                "\"canvas\":{\"width\":40,\"height\":30,\"anchorX\":20,\"anchorY\":30}," +
                "\"clips\":[{\"id\":\"react-sit\",\"slot\":\"react\",\"sheet\":\"react-sit.png\"," +
                "\"fps\":12,\"frames\":2,\"width\":40,\"height\":30,\"anchorX\":20,\"anchorY\":30}]}";
        }

        private string CreateArchive(string fileName, IDictionary<string, string> entries)
        {
            string path = Path.Combine(_root, fileName);
            using (ZipArchive archive = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                foreach (KeyValuePair<string, string> pair in entries)
                {
                    ZipArchiveEntry entry = archive.CreateEntry(pair.Key);
                    using (var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false)))
                    {
                        writer.Write(pair.Value);
                    }
                }
            }

            return path;
        }

        private static string Sha256(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read))
            using (SHA256 sha = SHA256.Create())
            {
                var text = new StringBuilder();
                foreach (byte value in sha.ComputeHash(stream))
                {
                    text.Append(value.ToString("x2"));
                }

                return text.ToString();
            }
        }
    }
}
