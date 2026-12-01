using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using MiaoWu.Core.Versions;

namespace MiaoWu.Infrastructure.Versions
{
    /// <summary>对象库里一个 blob 的落盘信息。</summary>
    public sealed class VersionObjectInfo
    {
        public string Hash { get; set; }

        public long StoredBytes { get; set; }

        public DateTimeOffset LastWriteUtc { get; set; }
    }

    /// <summary>
    /// 内容寻址对象库：文件内容按 SHA-256 存成 <c>objects\ab\&lt;hash&gt;</c>。
    /// </summary>
    /// <remarks>
    /// <para>blob 首字节是 codec：<c>0x00</c> 原始字节、<c>0x01</c> Deflate。哈希始终算原始内容，
    /// 压缩算法换代不会改变去重键。</para>
    /// <para>写入先落到 <c>tmp</c> 再改名；目标已存在时直接丢弃临时文件，天然幂等。
    /// 读取时校验哈希，不匹配按损坏处理，绝不返回半份内容。</para>
    /// </remarks>
    public sealed class VersionObjectStore
    {
        public const byte CodecRaw = 0x00;
        public const byte CodecDeflate = 0x01;

        /// <summary>小于 1 KB 的内容不值得压缩。</summary>
        private const int MinCompressLength = 1024;

        /// <summary>压缩后体积达到原始的 90% 就不压缩。</summary>
        private const double CompressRatioThreshold = 0.9;

        /// <summary>解压时的硬上限，防止压缩炸弹；清单声明的 size 更小时以它为准。</summary>
        private const long MaxReadBytes = 64L * 1024 * 1024;

        private readonly string _versionsRoot;

        public VersionObjectStore(string versionsRoot)
        {
            if (string.IsNullOrWhiteSpace(versionsRoot))
            {
                throw new ArgumentException("版本库根目录不能为空。", nameof(versionsRoot));
            }

            _versionsRoot = Path.GetFullPath(versionsRoot);
        }

        public string ObjectsDirectory
        {
            get { return Path.Combine(_versionsRoot, VersionStoreLayout.ObjectsDirectoryName); }
        }

        public string TempDirectory
        {
            get { return Path.Combine(_versionsRoot, VersionStoreLayout.TempDirectoryName); }
        }

        /// <summary>内容是否已经存在（只看文件，不校验哈希）。</summary>
        public bool Contains(string hash)
        {
            if (!VersionStoreLayout.IsValidHash(hash))
            {
                return false;
            }

            return File.Exists(GetObjectPath(hash));
        }

        /// <summary>
        /// 写入一份内容并返回它的 SHA-256。相同内容重复写入不会产生第二个文件。
        /// </summary>
        public string Write(byte[] content)
        {
            long ignored;
            return Write(content, out ignored);
        }

        /// <summary>
        /// 写入一份内容并返回它的 SHA-256；<paramref name="storedBytes"/> 是这个 blob
        /// 实际落盘的字节数，内容已存在时为 0（用于配额统计）。
        /// </summary>
        public string Write(byte[] content, out long storedBytes)
        {
            byte[] data = content ?? new byte[0];
            storedBytes = 0;
            string hash = ComputeHash(data);
            string target = GetObjectPath(hash);
            if (File.Exists(target))
            {
                return hash;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target));
            Directory.CreateDirectory(TempDirectory);

            string tempPath = Path.Combine(
                TempDirectory,
                hash + "." + Guid.NewGuid().ToString("N") + ".tmp");

            try
            {
                byte codec = ChooseCodec(data, out byte[] payload);
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.WriteByte(codec);
                    stream.Write(payload, 0, payload.Length);
                    stream.Flush(true);
                }

                Directory.CreateDirectory(Path.GetDirectoryName(target));
                try
                {
                    // 目标已存在说明另一路已经写完，内容相同，直接丢弃临时文件。
                    File.Move(tempPath, target);
                    storedBytes = payload.Length + 1L;
                }
                catch (IOException)
                {
                    if (!File.Exists(target))
                    {
                        throw;
                    }
                }
            }
            finally
            {
                TryDelete(tempPath);
            }

            return hash;
        }

        /// <summary>
        /// 读取并校验一份内容。<paramref name="expectedSize"/> 为清单里声明的大小，
        /// 用来限制解压体积；传 0 时使用硬上限。
        /// </summary>
        public byte[] Read(string hash, long expectedSize)
        {
            if (!VersionStoreLayout.IsValidHash(hash))
            {
                throw new VersionStoreException(
                    VersionErrorKind.Corrupt,
                    "对象哈希格式不合法。",
                    "从版本列表删除损坏的版本后重新保存。");
            }

            string path = GetObjectPath(hash);
            if (!File.Exists(path))
            {
                throw new VersionStoreException(
                    VersionErrorKind.Corrupt,
                    "版本内容缺失：对象 " + hash.Substring(0, 8) + " 不在版本库里。",
                    "该文件无法恢复；其他文件仍可继续。");
            }

            byte[] stored;
            try
            {
                stored = ReadAllBytes(path);
            }
            catch (Exception exception) when (
                exception is IOException
                || exception is UnauthorizedAccessException)
            {
                throw new VersionStoreException(
                    VersionErrorKind.Io,
                    "读取版本内容失败：" + exception.Message,
                    "关闭占用该文件的程序后重试。",
                    exception);
            }

            if (stored.Length == 0)
            {
                throw new VersionStoreException(
                    VersionErrorKind.Corrupt,
                    "版本内容为空，已判为损坏。",
                    "从版本列表删除损坏的版本后重新保存。");
            }

            byte codec = stored[0];
            long limit = expectedSize > 0 ? expectedSize : MaxReadBytes;
            if (limit > MaxReadBytes)
            {
                limit = MaxReadBytes;
            }

            byte[] content;
            if (codec == CodecRaw)
            {
                content = new byte[stored.Length - 1];
                Buffer.BlockCopy(stored, 1, content, 0, content.Length);
            }
            else if (codec == CodecDeflate)
            {
                content = Inflate(stored, limit);
            }
            else
            {
                throw new VersionStoreException(
                    VersionErrorKind.Corrupt,
                    "未知的版本内容编码，已判为损坏。",
                    "请升级到较新版本再打开这个历史。");
            }

            string actual = ComputeHash(content);
            if (!string.Equals(actual, hash, StringComparison.Ordinal))
            {
                throw new VersionStoreException(
                    VersionErrorKind.Corrupt,
                    "版本内容校验失败（哈希不匹配），未写入任何文件。",
                    "删除损坏的版本或重新保存一次。");
            }

            return content;
        }

        /// <summary>落盘字节数；不存在返回 0。</summary>
        public long GetStoredBytes(string hash)
        {
            if (!VersionStoreLayout.IsValidHash(hash))
            {
                return 0;
            }

            try
            {
                var info = new FileInfo(GetObjectPath(hash));
                return info.Exists ? info.Length : 0;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        public bool Delete(string hash)
        {
            if (!VersionStoreLayout.IsValidHash(hash))
            {
                return false;
            }

            try
            {
                string path = GetObjectPath(hash);
                if (!File.Exists(path))
                {
                    return false;
                }

                File.Delete(path);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>枚举全部 blob；损坏的分桶 / 文件名直接跳过。</summary>
        public IReadOnlyList<VersionObjectInfo> Enumerate()
        {
            var list = new List<VersionObjectInfo>();
            if (!Directory.Exists(ObjectsDirectory))
            {
                return list;
            }

            string[] buckets;
            try
            {
                buckets = Directory.GetDirectories(ObjectsDirectory);
            }
            catch (Exception)
            {
                return list;
            }

            foreach (string bucket in buckets)
            {
                string[] files;
                try
                {
                    files = Directory.GetFiles(bucket);
                }
                catch (Exception)
                {
                    continue;
                }

                foreach (string file in files)
                {
                    string hash = Path.GetFileName(file);
                    if (!VersionStoreLayout.IsValidHash(hash))
                    {
                        continue;
                    }

                    try
                    {
                        var info = new FileInfo(file);
                        list.Add(new VersionObjectInfo
                        {
                            Hash = hash,
                            StoredBytes = info.Length,
                            LastWriteUtc = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero)
                        });
                    }
                    catch (Exception)
                    {
                        // 枚举期间被删除：忽略。
                    }
                }
            }

            return list;
        }

        /// <summary>清空 tmp 目录里遗留的临时文件；启动与每次快照后调用。</summary>
        public int CleanTemp()
        {
            if (!Directory.Exists(TempDirectory))
            {
                return 0;
            }

            int removed = 0;
            try
            {
                foreach (string file in Directory.GetFiles(TempDirectory))
                {
                    try
                    {
                        File.Delete(file);
                        removed++;
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            catch (Exception)
            {
            }

            return removed;
        }

        public static string ComputeHash(byte[] content)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(content ?? new byte[0]);
                var builder = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                {
                    builder.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                }

                return builder.ToString();
            }
        }

        private string GetObjectPath(string hash)
        {
            return Path.Combine(ObjectsDirectory, hash.Substring(0, 2), hash);
        }

        private static byte ChooseCodec(byte[] content, out byte[] payload)
        {
            payload = content;
            if (content.Length < MinCompressLength)
            {
                return CodecRaw;
            }

            byte[] compressed = Deflate(content);
            if (compressed.Length >= content.Length * CompressRatioThreshold)
            {
                return CodecRaw;
            }

            payload = compressed;
            return CodecDeflate;
        }

        private static byte[] Deflate(byte[] content)
        {
            using (var output = new MemoryStream())
            {
                using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, true))
                {
                    deflate.Write(content, 0, content.Length);
                }

                return output.ToArray();
            }
        }

        private static byte[] Inflate(byte[] stored, long limit)
        {
            using (var input = new MemoryStream(stored, 1, stored.Length - 1, false))
            using (var deflate = new DeflateStream(input, CompressionMode.Decompress))
            using (var output = new MemoryStream())
            {
                var buffer = new byte[81920];
                long total = 0;
                while (true)
                {
                    int read;
                    try
                    {
                        read = deflate.Read(buffer, 0, buffer.Length);
                    }
                    catch (InvalidDataException)
                    {
                        throw new VersionStoreException(
                            VersionErrorKind.Corrupt,
                            "版本内容解压失败，已判为损坏。",
                            "删除损坏的版本或重新保存一次。");
                    }

                    if (read <= 0)
                    {
                        break;
                    }

                    total += read;
                    if (total > limit)
                    {
                        throw new VersionStoreException(
                            VersionErrorKind.Corrupt,
                            "版本内容超过清单声明的大小，已拒绝解压。",
                            "该版本可能已损坏，删除后重新保存。");
                    }

                    output.Write(buffer, 0, read);
                }

                return output.ToArray();
            }
        }

        private static byte[] ReadAllBytes(string path)
        {
            using (var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                81920,
                FileOptions.SequentialScan))
            using (var copy = new MemoryStream())
            {
                stream.CopyTo(copy);
                return copy.ToArray();
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception)
            {
            }
        }
    }
}
