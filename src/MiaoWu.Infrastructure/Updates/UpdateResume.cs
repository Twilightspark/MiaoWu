using System;
using System.IO;
using System.Net.Http.Headers;

namespace MiaoWu.Infrastructure.Updates
{
    /// <summary>
    /// 安装包断点续传的判定与记录。临时文件旁边有一份 <c>.download.src</c>，
    /// 只有「同一地址」的断点才能接着下：GitHub 与国内镜像各存一份资产，
    /// 把两个源的字节拼在一起是坏包。读到的偏移永远是临时文件的实际长度，
    /// 网络中断、进程被杀都能接上。
    /// </summary>
    public static class UpdateResume
    {
        /// <summary>
        /// 读取可续传的偏移：来源不一致、文件不存在、断点已经超过资产大小、
        /// 或断点文件损坏时都返回 0（从头开始），并清掉不可用的断点。
        /// </summary>
        public static long ReadOffset(string tempPath, string sourcePath, string sourceUrl, long assetSize)
        {
            if (string.IsNullOrEmpty(tempPath) || string.IsNullOrEmpty(sourcePath))
            {
                return 0;
            }

            long length;
            try
            {
                if (!File.Exists(tempPath) || !File.Exists(sourcePath))
                {
                    return 0;
                }

                string recorded = File.ReadAllText(sourcePath).Trim();
                if (!string.Equals(recorded, (sourceUrl ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    // 换了下载源：旧的半截包不能续，交给调用方按从头下载处理。
                    return 0;
                }

                length = new FileInfo(tempPath).Length;
            }
            catch (Exception)
            {
                return 0;
            }

            if (length <= 0 || (assetSize > 0 && length > assetSize))
            {
                return 0;
            }

            return length;
        }

        /// <summary>记下这份断点属于哪个下载地址。</summary>
        public static void RememberSource(string sourcePath, string sourceUrl)
        {
            if (string.IsNullOrEmpty(sourcePath))
            {
                return;
            }

            try
            {
                File.WriteAllText(sourcePath, (sourceUrl ?? string.Empty).Trim());
            }
            catch (Exception)
            {
                // 记不下来源只影响下一次能否续传，不影响本次下载。
            }
        }

        /// <summary>
        /// 这次响应的总字节数：206 用 <c>Content-Range</c> 的总长，否则用
        /// <c>Content-Length</c> 加已有偏移；两样都没有时返回 0（进度未知）。
        /// </summary>
        public static long TotalLength(HttpContentHeaders headers, long offset)
        {
            if (headers != null)
            {
                ContentRangeHeaderValue range = headers.ContentRange;
                if (range != null && range.Length.HasValue && range.Length.Value > 0)
                {
                    return range.Length.Value;
                }

                if (headers.ContentLength.HasValue && headers.ContentLength.Value > 0)
                {
                    return offset + headers.ContentLength.Value;
                }
            }

            return 0;
        }
    }
}
