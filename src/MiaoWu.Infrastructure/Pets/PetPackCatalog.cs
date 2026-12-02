using System;
using System.Collections.Generic;
using MiaoWu.Core.Pets;
using MiaoWu.Core.Updates;
using MiaoWu.Infrastructure.Json;

namespace MiaoWu.Infrastructure.Pets
{
    /// <summary>
    /// 远程动作包索引里的一条：够下载、够校验、够在设置页显示，不含片段内容。
    /// </summary>
    public sealed class PetPackInfo
    {
        public PetPackInfo()
        {
            Id = string.Empty;
            Title = string.Empty;
            Description = string.Empty;
            FileName = string.Empty;
            Url = string.Empty;
            Sha256 = string.Empty;
            Version = 1;
        }

        public string Id { get; set; }

        public string Title { get; set; }

        public string Description { get; set; }

        public int Version { get; set; }

        /// <summary>包里的片段数，只用于显示。</summary>
        public int Clips { get; set; }

        /// <summary>压缩包字节数；0 表示索引没写，下载时只校验 SHA-256。</summary>
        public long Bytes { get; set; }

        /// <summary>压缩包的 SHA-256（小写十六进制）；空表示索引没写，此时拒绝安装。</summary>
        public string Sha256 { get; set; }

        /// <summary>压缩包文件名，只用于本地缓存命名。</summary>
        public string FileName { get; set; }

        /// <summary>压缩包的绝对地址。</summary>
        public string Url { get; set; }

        /// <summary>设置页显示的体积，例如 “690 KB”。</summary>
        public string SizeText
        {
            get
            {
                if (Bytes <= 0)
                {
                    return "大小未知";
                }

                if (Bytes >= 1024L * 1024L)
                {
                    return (Bytes / (1024.0 * 1024.0)).ToString("0.0") + " MB";
                }

                return Math.Max(1L, Bytes / 1024L) + " KB";
            }
        }
    }

    /// <summary>
    /// 读 <c>pets/index.json</c>：仓库里只放这一份几百字节的索引，包体挂在 GitHub Release 上。
    /// 解析是防御性的——单条坏数据只丢那一条，整份坏掉才返回空列表。
    /// </summary>
    public static class PetPackCatalog
    {
        /// <summary>打包进程序的官方索引地址；设置页不再开放改来源。</summary>
        public const string DefaultIndexUrl =
            "https://raw.githubusercontent.com/Twilightspark/MiaoWu/main/pets/index.json";

        /// <summary>
        /// 索引的候选地址：GitHub raw 打头，国内镜像（码云同分支的 raw）兜底。两处内容一样，
        /// 只是主机不同；调用方按顺序各试两次。
        /// </summary>
        public static IList<string> IndexUrls(string domesticBase)
        {
            return ReleaseSources.Candidates(DefaultIndexUrl, domesticBase);
        }

        /// <summary>索引里一条能干活的包都读不出时返回空列表，不抛异常。</summary>
        public static IList<PetPackInfo> Parse(string json)
        {
            var packs = new List<PetPackInfo>();
            if (string.IsNullOrWhiteSpace(json))
            {
                return packs;
            }

            JsonValue root;
            try
            {
                root = JsonParser.Parse(json);
            }
            catch (Exception)
            {
                return packs;
            }

            if (root == null || root.Kind != JsonKind.Object)
            {
                return packs;
            }

            JsonValue node = root.Get("packs");
            if (node == null || node.Kind != JsonKind.Array)
            {
                return packs;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonValue item in node.Items)
            {
                PetPackInfo pack = ReadPack(item);
                if (pack != null && seen.Add(pack.Id))
                {
                    packs.Add(pack);
                }
            }

            return packs;
        }

        private static PetPackInfo ReadPack(JsonValue node)
        {
            if (node == null || node.Kind != JsonKind.Object)
            {
                return null;
            }

            string id = ReadString(node, "id");
            string url = ReadString(node, "url");
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(url))
            {
                return null;
            }

            if (!IsSafeId(id))
            {
                return null;
            }

            Uri uri;
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out uri))
            {
                return null;
            }

            if (!IsAllowedSource(uri))
            {
                return null;
            }

            return new PetPackInfo
            {
                Id = id.Trim(),
                Title = ReadString(node, "title") ?? id.Trim(),
                Description = ReadString(node, "description") ?? string.Empty,
                Version = ReadInt(node, "version", 1),
                Clips = ReadInt(node, "clips", 0),
                Bytes = ReadLong(node, "bytes", 0),
                Sha256 = (ReadString(node, "sha256") ?? string.Empty).Trim().ToLowerInvariant(),
                FileName = ReadString(node, "file") ?? (id.Trim() + ".zip"),
                Url = uri.AbsoluteUri
            };
        }

        /// <summary>
        /// 包 id 只允许小写字母数字和连字符：它会变成 <c>pets\{id}</c> 目录名，
        /// 混进 <c>..</c>、分隔符或盘符就等于把解压目录交出去了。
        /// </summary>
        public static bool IsSafeId(string id)
        {
            return PetPackIds.IsValid(id);
        }

        /// <summary>
        /// 只信 HTTPS；本机回环地址允许 HTTP，方便离线自测（也避免为了测试在程序里开口子）。
        /// </summary>
        public static bool IsAllowedSource(Uri uri)
        {
            if (uri == null)
            {
                return false;
            }

            if (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                && uri.IsLoopback;
        }

        private static string ReadString(JsonValue node, string key)
        {
            JsonValue value = node.Get(key);
            return value == null ? null : value.AsString();
        }

        private static int ReadInt(JsonValue node, string key, int fallback)
        {
            JsonValue value = node.Get(key);
            return value == null ? fallback : value.AsInt(fallback);
        }

        private static long ReadLong(JsonValue node, string key, long fallback)
        {
            JsonValue value = node.Get(key);
            return value == null ? fallback : value.AsLong(fallback);
        }
    }
}
