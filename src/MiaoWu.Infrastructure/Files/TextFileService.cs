using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Abstractions;
using MiaoWu.Core.Documents;
using MiaoWu.Core.Text;

namespace MiaoWu.Infrastructure.Files
{
    /// <summary>
    /// 右栏编辑器的完整文件读写。
    /// 读取：先按 BOM / 零字节交错 / 严格 UTF-8 / GB18030 往返自动探测编码，再整段解码；
    /// 二进制文件与超过上限的文件也会给出明确结构（编辑器据此切只读或落到“不支持”卡片）。
    /// 保存：按用户选中的编码与文件原有换行风格编码，同目录临时文件 + File.Replace 原子替换。
    /// 与预览服务不同，这里不做 2 MB / 5000 行截断——编辑器要能看到并保存完整文件。
    /// </summary>
    public sealed class TextFileService : ITextFileService
    {
        /// <summary>编辑器能完整打开的上限；超过只读展示前 4 MB。</summary>
        public const int MaxEditableBytes = 4 * 1024 * 1024;

        /// <summary>二进制探测窗口，与预览服务一致。</summary>
        private const int BinaryProbeBytes = 8192;

        public Task<TextFileContent> LoadAsync(
            string filePath,
            TextEncodingOption encoding,
            CancellationToken cancellationToken)
        {
            return Task.Run(() => Load(filePath, encoding, cancellationToken), cancellationToken);
        }

        public Task SaveAsync(
            string filePath,
            string text,
            TextEncodingOption encoding,
            TextNewLineStyle newLine,
            CancellationToken cancellationToken)
        {
            return Task.Run(
                () => Save(filePath, text, encoding, newLine, cancellationToken),
                cancellationToken);
        }

        public TextFileContent Load(string filePath, TextEncodingOption encoding, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return TextFileContent.Failed(filePath, "文件路径为空。");
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(filePath);
            }
            catch (Exception)
            {
                return TextFileContent.Failed(filePath, "文件路径无效。");
            }

            FileInfo info;
            try
            {
                info = new FileInfo(fullPath);
                if (!info.Exists)
                {
                    return TextFileContent.Failed(fullPath, "文件不存在或已被移动。");
                }
            }
            catch (Exception ex)
            {
                return TextFileContent.Failed(fullPath, "无法访问文件：" + ex.Message);
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                long length = info.Length;
                bool tooLarge = length > MaxEditableBytes;
                int readSize = (int)Math.Min(length, (long)MaxEditableBytes);
                byte[] bytes = new byte[readSize];
                int read = ReadAtMost(fullPath, bytes, cancellationToken);
                if (read != bytes.Length)
                {
                    byte[] trimmed = new byte[read];
                    Array.Copy(bytes, trimmed, read);
                    bytes = trimmed;
                }

                // 先探测编码：UTF-16 正文里天然带零字节，不能先按二进制拒掉。
                DetectedTextEncoding detected = TextEncodingCatalog.Detect(bytes, bytes.Length);
                bool isUtf16 = detected.Option.CodePage == 1200 || detected.Option.CodePage == 1201;

                if (!isUtf16 && !tooLarge && IsBinary(bytes, bytes.Length))
                {
                    return new TextFileContent
                    {
                        FilePath = fullPath,
                        Text = string.Empty,
                        Encoding = detected.Option,
                        ByteLength = length,
                        FileStampUtc = info.LastWriteTimeUtc,
                        IsBinary = true
                    };
                }

                TextEncodingOption effective = encoding ?? detected.Option;
                bool forced = encoding != null;
                int bomLength = forced ? BomLength(bytes, effective) : detected.BomLength;
                bool hasBom = bomLength > 0;

                string text = Decode(bytes, bomLength, effective);

                // 末尾被截断的多字节序列会留下一个替换字符，去掉它。
                if (tooLarge && text.Length > 0 && text[text.Length - 1] == '\uFFFD')
                {
                    text = text.Substring(0, text.Length - 1);
                }

                return new TextFileContent
                {
                    FilePath = fullPath,
                    Text = text,
                    Encoding = effective,
                    HasBom = hasBom,
                    NewLine = NewLineDetector.Detect(text),
                    ByteLength = length,
                    FileStampUtc = info.LastWriteTimeUtc,
                    LineCount = TextLineCounter.Count(text),
                    IsBinary = false,
                    IsTooLarge = tooLarge
                };
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (UnauthorizedAccessException)
            {
                return TextFileContent.Failed(fullPath, "没有权限读取此文件。");
            }
            catch (Exception ex)
            {
                return TextFileContent.Failed(fullPath, "读取失败：" + ex.Message);
            }
        }

        public void Save(
            string filePath,
            string text,
            TextEncodingOption encoding,
            TextNewLineStyle newLine,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("文件路径不能为空。", nameof(filePath));
            }

            cancellationToken.ThrowIfCancellationRequested();

            string fullPath = Path.GetFullPath(filePath);
            string normalized = TextEncodingCatalog.ApplyNewLine(text, newLine);
            TextEncodingOption option = encoding ?? TextEncodingCatalog.Utf8;

            Encoding encoder = option.CreateEncoding();
            byte[] body = encoder.GetBytes(normalized);
            byte[] bytes;
            if (option.WritesBom)
            {
                byte[] preamble = encoder.GetPreamble();
                if (preamble != null && preamble.Length > 0
                    && !StartsWith(body, preamble))
                {
                    bytes = new byte[preamble.Length + body.Length];
                    Array.Copy(preamble, bytes, preamble.Length);
                    Array.Copy(body, 0, bytes, preamble.Length, body.Length);
                }
                else
                {
                    bytes = body;
                }
            }
            else
            {
                bytes = body;
            }

            WriteAtomic(fullPath, bytes);
        }

        private static void WriteAtomic(string path, byte[] bytes)
        {
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string tempPath = path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }

                if (File.Exists(path))
                {
                    // 不保留 .bak：编辑器保存是用户主动操作，旁边多一份备份只会造成困惑。
                    File.Replace(tempPath, path, null, true);
                }
                else
                {
                    File.Move(tempPath, path);
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch (Exception)
                {
                    // 临时文件删不掉不影响保存结果。
                }
            }
        }

        private static bool StartsWith(byte[] body, byte[] prefix)
        {
            if (body.Length < prefix.Length)
            {
                return false;
            }

            for (int index = 0; index < prefix.Length; index++)
            {
                if (body[index] != prefix[index])
                {
                    return false;
                }
            }

            return true;
        }

        private static int BomLength(byte[] bytes, TextEncodingOption option)
        {
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                return option.CodePage == 65001 ? 3 : 0;
            }

            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            {
                return option.CodePage == 1200 ? 2 : 0;
            }

            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            {
                return option.CodePage == 1201 ? 2 : 0;
            }

            return 0;
        }

        private static string Decode(byte[] bytes, int bomLength, TextEncodingOption option)
        {
            string text;
            try
            {
                text = option.CreateEncoding().GetString(bytes, bomLength, bytes.Length - bomLength);
            }
            catch (DecoderFallbackException)
            {
                // 用户强制选的编码解不动：退回替换字符，至少让文件能看见。
                var lenient = (Encoding)option.CreateEncoding().Clone();
                lenient.DecoderFallback = new DecoderReplacementFallback("\uFFFD");
                text = lenient.GetString(bytes, bomLength, bytes.Length - bomLength);
            }

            // UTF-16 / UTF-8 的 BOM 可能在解码后仍作为一个字符出现。
            if (text.Length > 0 && text[0] == '\uFEFF')
            {
                text = text.Substring(1);
            }

            return text;
        }

        private static int ReadAtMost(string fullPath, byte[] buffer, CancellationToken cancellationToken)
        {
            using (var stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete))
            {
                int total = 0;
                while (total < buffer.Length)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int read = stream.Read(buffer, total, buffer.Length - total);
                    if (read <= 0)
                    {
                        break;
                    }

                    total += read;
                }

                return total;
            }
        }

        private static bool IsBinary(byte[] bytes, int count)
        {
            int probe = Math.Min(count, BinaryProbeBytes);
            for (int index = 0; index < probe; index++)
            {
                if (bytes[index] == 0)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
