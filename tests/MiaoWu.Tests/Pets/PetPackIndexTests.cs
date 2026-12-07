using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using MiaoWu.Core.Updates;
using MiaoWu.Infrastructure.Pets;
using Xunit;

namespace MiaoWu.Tests.Pets
{
    /// <summary>
    /// 动作包分发的一致性：索引里写的字节数 / SHA-256 / 地址必须和仓库里的
    /// <c>pets/packs/*.zip</c> 对得上。2026-12-06 之前包体挂在 GitHub Release 的
    /// <c>pet-packs-v1</c> 上，而那个发行版从未创建，用户点下载只会拿到 404；
    /// 现在包体随仓库走 raw 地址，这条用例就是防止索引与包体再次走散。
    /// </summary>
    public sealed class PetPackIndexTests
    {
        private const string GiteeBase = "https://gitee.com/bloodreed/MiaoWu";

        [Fact]
        public void IndexPointsAtPackFilesThatShipWithTheRepository()
        {
            string root = FindRepositoryRoot();
            if (root == null)
            {
                // 从别处（例如打包后的测试目录）跑时没有仓库结构，跳过内容校验。
                return;
            }

            string index = Path.Combine(root, "pets", "index.json");
            Assert.True(File.Exists(index), "缺少 pets/index.json。");

            IList<PetPackInfo> packs = PetPackCatalog.Parse(File.ReadAllText(index, Encoding.UTF8));
            Assert.Equal(4, packs.Count);

            foreach (PetPackInfo pack in packs)
            {
                Assert.StartsWith(
                    "https://raw.githubusercontent.com/Twilightspark/MiaoWu/main/pets/packs/",
                    pack.Url);
                Assert.EndsWith("/" + pack.FileName, pack.Url);

                string file = Path.Combine(root, "pets", "packs", pack.FileName);
                Assert.True(File.Exists(file), "索引里的包体不在仓库里：" + pack.FileName);

                byte[] bytes = File.ReadAllBytes(file);
                Assert.Equal(pack.Bytes, bytes.Length);
                Assert.Equal(pack.Sha256, Sha256(bytes));

                // 国内镜像按 raw 规则换主机，路径不变。
                Assert.Equal(
                    GiteeBase + "/raw/main/pets/packs/" + pack.FileName,
                    ReleaseSources.ToDomestic(pack.Url, GiteeBase));
            }
        }

        [Fact]
        public void IndexHasNoDuplicateIdentifiers()
        {
            string root = FindRepositoryRoot();
            if (root == null)
            {
                return;
            }

            string index = Path.Combine(root, "pets", "index.json");
            IList<PetPackInfo> packs = PetPackCatalog.Parse(File.ReadAllText(index, Encoding.UTF8));
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (PetPackInfo pack in packs)
            {
                Assert.True(ids.Add(pack.Id), "索引里有重复的动作包 id：" + pack.Id);
            }
        }

        private static string Sha256(byte[] bytes)
        {
            using (var sha = SHA256.Create())
            {
                var builder = new StringBuilder();
                foreach (byte value in sha.ComputeHash(bytes))
                {
                    builder.Append(value.ToString("x2"));
                }

                return builder.ToString();
            }
        }

        /// <summary>从测试输出目录往上找带 MiaoWu.sln 的目录；找不到返回 null。</summary>
        private static string FindRepositoryRoot()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            for (int i = 0; i < 8 && directory != null; i++)
            {
                if (File.Exists(Path.Combine(directory.FullName, "MiaoWu.sln")))
                {
                    return directory.FullName;
                }

                directory = directory.Parent;
            }

            return null;
        }
    }
}
