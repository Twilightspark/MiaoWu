using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Updates;

namespace MiaoWu.Infrastructure.Updates
{
    /// <summary>
    /// 安装包下载的两段式兜底：先国内镜像（码云，同一文件名），再原地址（GitHub）；
    /// 每个源最多尝试 <see cref="ReleaseSources.AttemptsPerSource"/> 次。校验（字节数）仍由
    /// 内层下载器负责，镜像只是换了主机。
    ///
    /// 内层下载器会保留断点，所以重试不是从 0 重来：同一次更新里多次尝试的字节数会累加。
    /// 每次尝试都写一行日志（源主机、已下载字节、耗时），出问题时能从日志看出卡在哪一步，
    /// 而不是像以前那样在整个链条结束前一片空白。
    /// </summary>
    public sealed class MirroredUpdateDownloader : IUpdateDownloader
    {
        private readonly IUpdateDownloader _inner;
        private readonly string _domesticBase;
        private readonly int _attemptsPerSource;
        private readonly Action<string, string> _logInfo;
        private readonly Action<string, string> _logWarn;

        /// <summary><paramref name="logInfo"/> / <paramref name="logWarn"/> 可为 null（测试与未装配日志的宿主）。</summary>
        public MirroredUpdateDownloader(
            IUpdateDownloader inner,
            string domesticBase = null,
            int attemptsPerSource = ReleaseSources.AttemptsPerSource,
            Action<string, string> logInfo = null,
            Action<string, string> logWarn = null)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _domesticBase = domesticBase;
            _attemptsPerSource = attemptsPerSource <= 0 ? 1 : attemptsPerSource;
            _logInfo = logInfo;
            _logWarn = logWarn;
        }

        public async Task<UpdateDownloadResult> DownloadAsync(
            UpdateCheckResult update,
            IProgress<double> progress,
            CancellationToken cancellationToken)
        {
            if (update == null || !update.HasUpdate || string.IsNullOrWhiteSpace(update.AssetUrl))
            {
                return await _inner.DownloadAsync(update, progress, cancellationToken).ConfigureAwait(false);
            }

            IList<string> urls = ReleaseSources.DownloadCandidates(update.AssetUrl, _domesticBase);
            if (urls.Count <= 1)
            {
                return await _inner.DownloadAsync(update, progress, cancellationToken).ConfigureAwait(false);
            }

            UpdateDownloadResult last = null;
            int total = urls.Count * _attemptsPerSource;
            int attempt = 0;
            foreach (string url in urls)
            {
                for (int round = 0; round < _attemptsPerSource; round++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    attempt++;
                    string host = Host(url);
                    Info("开始下载安装包（第 " + attempt + "/" + total + " 次，源 " + host + "）。");

                    Stopwatch watch = Stopwatch.StartNew();
                    UpdateDownloadResult result = await _inner
                        .DownloadAsync(WithAssetUrl(update, url), progress, cancellationToken)
                        .ConfigureAwait(false);
                    watch.Stop();

                    if (result != null && result.Succeeded)
                    {
                        Info(
                            "安装包下载完成：源 " + host + "，" + result.Bytes + " 字节，用时 "
                                + Math.Round(watch.Elapsed.TotalSeconds, 1) + " 秒。");
                        return result;
                    }

                    last = result;
                    Warn(
                        "第 " + attempt + "/" + total + " 次下载失败（源 " + host + "，已用 "
                            + Math.Round(watch.Elapsed.TotalSeconds, 1) + " 秒）："
                            + (result == null ? "没有返回结果" : result.Message));
                }
            }

            return last ?? new UpdateDownloadResult
            {
                Succeeded = false,
                Message = "下载安装包失败。"
            };
        }

        private static string Host(string url)
        {
            Uri uri;
            return Uri.TryCreate(url, UriKind.Absolute, out uri) ? uri.Host : url;
        }

        private void Info(string message)
        {
            if (_logInfo != null)
            {
                _logInfo("update.download", message);
            }
        }

        private void Warn(string message)
        {
            if (_logWarn != null)
            {
                _logWarn("update.download", message);
            }
        }

        private static UpdateCheckResult WithAssetUrl(UpdateCheckResult update, string url)
        {
            return new UpdateCheckResult
            {
                Succeeded = update.Succeeded,
                HasUpdate = update.HasUpdate,
                CurrentVersion = update.CurrentVersion,
                LatestVersion = update.LatestVersion,
                ReleaseUrl = update.ReleaseUrl,
                AssetName = update.AssetName,
                AssetUrl = url,
                AssetSize = update.AssetSize,
                Message = update.Message
            };
        }
    }
}
