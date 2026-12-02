using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Updates;

namespace MiaoWu.Infrastructure.Updates
{
    /// <summary>
    /// 安装包下载的两段式兜底：同一个文件名在 GitHub 与国内镜像上各存一份，先按原地址下两次，
    /// 失败再换镜像地址下两次。校验（字节数、SHA-256）仍由内层下载器负责，镜像只是换了主机。
    /// </summary>
    public sealed class MirroredUpdateDownloader : IUpdateDownloader
    {
        private readonly IUpdateDownloader _inner;
        private readonly string _domesticBase;
        private readonly int _attemptsPerSource;

        public MirroredUpdateDownloader(
            IUpdateDownloader inner,
            string domesticBase = null,
            int attemptsPerSource = ReleaseSources.AttemptsPerSource)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _domesticBase = domesticBase;
            _attemptsPerSource = attemptsPerSource <= 0 ? 1 : attemptsPerSource;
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

            IList<string> urls = ReleaseSources.Candidates(update.AssetUrl, _domesticBase);
            if (urls.Count <= 1)
            {
                return await _inner.DownloadAsync(update, progress, cancellationToken).ConfigureAwait(false);
            }

            UpdateDownloadResult last = null;
            foreach (string url in urls)
            {
                for (int attempt = 0; attempt < _attemptsPerSource; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    UpdateDownloadResult result = await _inner
                        .DownloadAsync(WithAssetUrl(update, url), progress, cancellationToken)
                        .ConfigureAwait(false);
                    if (result != null && result.Succeeded)
                    {
                        return result;
                    }

                    last = result;
                }
            }

            return last ?? new UpdateDownloadResult
            {
                Succeeded = false,
                Message = "下载安装包失败。"
            };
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
