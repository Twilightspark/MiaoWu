using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Updates;
using MiaoWu.Infrastructure.Providers;

namespace MiaoWu.Infrastructure.Updates
{
    /// <summary>
    /// 把 GitHub Release 的安装包下载到本地缓存。下载先写 <c>.download</c> 临时文件，
    /// 校验字节数后再改名到最终路径。
    ///
    /// 慢速链路的处理（2026-12-06）：一次尝试有总时长与空闲两道超时——
    /// 连续 <see cref="IdleTimeoutSeconds"/> 秒没有新字节才判停滞，而不是不管快慢
    /// 一律 15 分钟砍断；被判超时 / 停滞时**保留**已下载的部分，下一次尝试带
    /// <c>Range</c> 头从断点续传（服务器不支持 Range 时自动从头重来）。这样即便
    /// 链路只有几 KB/s，多几次尝试也能把十几 MB 的安装包攒完，而不是每次从 0 开始。
    /// 临时文件旁边有一个 <c>.download.src</c> 记录它来自哪个地址：换源（GitHub →
    /// 码云）时不会把两个源的字节拼进同一个文件。
    /// </summary>
    public sealed class GitHubUpdateDownloader : IUpdateDownloader
    {
        /// <summary>单次尝试的总时长上限；到点保留断点，交给下一次尝试接着下。</summary>
        private const int TotalTimeoutSeconds = 900;

        /// <summary>连续多久没有新字节判定为链路停滞（正常抖动不会超过几秒）。</summary>
        private const int IdleTimeoutSeconds = 45;

        private const int BufferSize = 81920;

        private readonly Func<HttpTransport> _transport;
        private readonly string _directory;

        /// <summary><paramref name="directory"/> 通常是 <c>.miaowu\cache\updates</c>。</summary>
        public GitHubUpdateDownloader(HttpTransport transport, string directory)
            : this(() => transport, directory)
        {
        }

        /// <summary>
        /// 每次下载都通过 <paramref name="transport"/> 取当前 transport，代理切换后不会握着
        /// 已释放的旧实例。
        /// </summary>
        public GitHubUpdateDownloader(Func<HttpTransport> transport, string directory)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            if (string.IsNullOrWhiteSpace(directory))
            {
                throw new ArgumentException("更新缓存目录不能为空。", nameof(directory));
            }

            _directory = directory;
        }

        public async Task<UpdateDownloadResult> DownloadAsync(
            UpdateCheckResult update,
            IProgress<double> progress,
            CancellationToken cancellationToken)
        {
            if (update == null || !update.HasUpdate)
            {
                return Failure("没有可下载的更新。");
            }

            if (string.IsNullOrWhiteSpace(update.AssetUrl))
            {
                return Failure("这次发布没有附带安装包。");
            }

            Uri uri;
            if (!Uri.TryCreate(update.AssetUrl.Trim(), UriKind.Absolute, out uri)
                || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return Failure("安装包地址不是 HTTPS，已拒绝下载。");
            }

            HttpTransport transport = _transport();
            if (transport == null)
            {
                return Failure("网络服务尚未就绪。");
            }

            string fileName = UpdateAssets.SafeInstallerFileName(update.AssetName, update.LatestVersion);
            string finalPath;
            string tempPath;
            string sourcePath;
            try
            {
                Directory.CreateDirectory(_directory);
                finalPath = Path.Combine(_directory, fileName);
                tempPath = finalPath + ".download";
                sourcePath = tempPath + ".src";
                CleanupOtherTemps(tempPath);
            }
            catch (Exception exception)
            {
                return Failure("无法准备更新缓存目录：" + exception.Message);
            }

            // 已经攒完的断点直接收尾（上次可能在改名之前被关掉）。
            long offset = UpdateResume.ReadOffset(tempPath, sourcePath, uri.AbsoluteUri, update.AssetSize);
            if (offset > 0 && update.AssetSize > 0 && offset == update.AssetSize)
            {
                try
                {
                    return Finish(finalPath, tempPath, sourcePath, offset, progress);
                }
                catch (Exception exception)
                {
                    TryDelete(tempPath);
                    TryDelete(sourcePath);
                    return Failure("无法完成安装包下载：" + exception.Message);
                }
            }

            using (var total = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            using (var idle = CancellationTokenSource.CreateLinkedTokenSource(total.Token))
            {
                total.CancelAfter(TimeSpan.FromSeconds(TotalTimeoutSeconds));

                long written = 0;
                try
                {
                    using (var request = new HttpRequestMessage(HttpMethod.Get, uri))
                    {
                        if (offset > 0)
                        {
                            request.Headers.Range = new RangeHeaderValue(offset, null);
                        }

                        using (HttpResponseMessage response = await transport
                            .SendAsync(request, total.Token)
                            .ConfigureAwait(false))
                        {
                            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && offset > 0)
                            {
                                // 服务器认为断点越界（例如镜像上的这个包被换过）：清掉断点，下次从头来。
                                TryDelete(tempPath);
                                TryDelete(sourcePath);
                                return Failure("下载断点已失效，已重新开始。");
                            }

                            if (!response.IsSuccessStatusCode)
                            {
                                return Failure("下载安装包失败（HTTP " + (int)response.StatusCode + "）。");
                            }

                            bool resumed = response.StatusCode == HttpStatusCode.PartialContent;
                            if (!resumed)
                            {
                                // 服务器不认 Range（或本来就没有断点）：从头写，避免旧字节混进来。
                                offset = 0;
                            }

                            long totalLength = UpdateResume.TotalLength(response.Content.Headers, offset);
                            long expectedTotal = update.AssetSize > 0 ? update.AssetSize : totalLength;
                            UpdateResume.RememberSource(sourcePath, uri.AbsoluteUri);

                            using (Stream source = await response.Content
                                .ReadAsStreamAsync()
                                .ConfigureAwait(false))
                            using (var target = new FileStream(
                                tempPath,
                                offset > 0 ? FileMode.Append : FileMode.Create,
                                FileAccess.Write,
                                FileShare.None,
                                BufferSize,
                                true))
                            {
                                var buffer = new byte[BufferSize];
                                while (true)
                                {
                                    idle.CancelAfter(TimeSpan.FromSeconds(IdleTimeoutSeconds));
                                    int read;
                                    try
                                    {
                                        read = await source
                                            .ReadAsync(buffer, 0, buffer.Length, idle.Token)
                                            .ConfigureAwait(false);
                                    }
                                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                                    {
                                        if (total.IsCancellationRequested)
                                        {
                                            return Failure("下载安装包超时，下次会从断点继续。");
                                        }

                                        return Failure("下载停滞超过 " + IdleTimeoutSeconds + " 秒，下次会从断点继续。");
                                    }

                                    if (read <= 0)
                                    {
                                        break;
                                    }

                                    await target
                                        .WriteAsync(buffer, 0, read, idle.Token)
                                        .ConfigureAwait(false);
                                    written += read;
                                    if (progress != null && expectedTotal > 0)
                                    {
                                        progress.Report(Math.Min(1d, (double)(offset + written) / expectedTotal));
                                    }
                                }
                            }
                        }

                        long received = offset + written;
                        if (received == 0)
                        {
                            TryDelete(tempPath);
                            TryDelete(sourcePath);
                            return Failure("下载到的安装包是空文件。");
                        }

                        if (update.AssetSize > 0 && received != update.AssetSize)
                        {
                            if (received > update.AssetSize)
                            {
                                // 多了说明内容已经不是这个包（典型是错误页 / 换了资产），断点不可信。
                                TryDelete(tempPath);
                                TryDelete(sourcePath);
                            }

                            return Failure(
                                "安装包不完整：应有 " + update.AssetSize + " 字节，实际 " + received
                                + " 字节，下次会从断点继续。");
                        }

                        return Finish(finalPath, tempPath, sourcePath, received, progress);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // 用户取消：保留断点，下次还能接上。
                    throw;
                }
                catch (OperationCanceledException)
                {
                    return Failure("下载安装包超时，下次会从断点继续。");
                }
                catch (TimeoutException)
                {
                    return Failure("下载安装包超时，下次会从断点继续。");
                }
                catch (Exception exception)
                {
                    return Failure("下载安装包失败：" + exception.Message);
                }
            }
        }

        /// <summary>把校验通过的临时文件改名到最终路径，并清掉断点标记与旧包。</summary>
        private UpdateDownloadResult Finish(
            string finalPath,
            string tempPath,
            string sourcePath,
            long bytes,
            IProgress<double> progress)
        {
            if (File.Exists(finalPath))
            {
                File.Delete(finalPath);
            }

            File.Move(tempPath, finalPath);
            TryDelete(sourcePath);
            progress?.Report(1d);
            CleanupOldPackages(finalPath);
            return new UpdateDownloadResult
            {
                Succeeded = true,
                FilePath = finalPath,
                Bytes = bytes,
                Message = "安装包已下载：" + Path.GetFileName(finalPath)
            };
        }

        /// <summary>只保留刚下载的这一个安装包与它的断点，避免缓存里堆垃圾。</summary>
        private void CleanupOldPackages(string keepPath)
        {
            try
            {
                foreach (string path in Directory.GetFiles(_directory, "*.exe"))
                {
                    if (!string.Equals(path, keepPath, StringComparison.OrdinalIgnoreCase))
                    {
                        File.Delete(path);
                    }
                }

                CleanupTemps(keepPath + ".download");
            }
            catch (Exception)
            {
                // 缓存清理失败不影响本次更新。
            }
        }

        /// <summary>别的版本留下的断点（.download / .download.src）在开始新下载前清掉。</summary>
        private void CleanupOtherTemps(string keepTempPath)
        {
            CleanupTemps(keepTempPath);
        }

        private void CleanupTemps(string keepTempPath)
        {
            try
            {
                foreach (string pattern in new[] { "*.download", "*.download.src" })
                {
                    foreach (string path in Directory.GetFiles(_directory, pattern))
                    {
                        if (!string.Equals(path, keepTempPath, StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(path, keepTempPath + ".src", StringComparison.OrdinalIgnoreCase))
                        {
                            File.Delete(path);
                        }
                    }
                }
            }
            catch (Exception)
            {
                // 清理失败不影响下载。
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception)
            {
            }
        }

        private static UpdateDownloadResult Failure(string message)
        {
            return new UpdateDownloadResult
            {
                Succeeded = false,
                Message = message
            };
        }
    }
}
