using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Updates;
using MiaoWu.Infrastructure.Updates;
using Xunit;

namespace MiaoWu.Tests.Updates
{
    /// <summary>
    /// 国内镜像：GitHub 地址到码云同路径的换算、每个源两次的检查 / 下载链，以及码云
    /// 发行版列表里挑「版本号最高、且带安装包」的那一条。
    /// </summary>
    public sealed class MirrorSourcesTests
    {
        private const string GiteeBase = "https://gitee.com/bloodreed/MiaoWu";
        private const string SetupUrl =
            "https://github.com/Twilightspark/MiaoWu/releases/download/v0.10.0/MiaoWu-0.10.0-setup.exe";

        [Fact]
        public void MapsGitHubReleaseAssetsAndRawFilesToTheDomesticRepository()
        {
            Assert.Equal(
                GiteeBase + "/releases/download/v0.10.0/MiaoWu-0.10.0-setup.exe",
                ReleaseSources.ToDomestic(SetupUrl, GiteeBase));
            Assert.Equal(
                GiteeBase + "/raw/main/pets/index.json",
                ReleaseSources.ToDomestic(
                    "https://raw.githubusercontent.com/Twilightspark/MiaoWu/main/pets/index.json",
                    GiteeBase));

            // 已经是码云、或主机不认识时没有可换算的镜像地址。
            Assert.Null(ReleaseSources.ToDomestic(GiteeBase + "/releases", GiteeBase));
            Assert.Null(ReleaseSources.ToDomestic("https://example.com/a.zip", GiteeBase));
            Assert.Null(ReleaseSources.ToDomestic(null, GiteeBase));
        }

        [Fact]
        public void CandidatesPutGitHubFirstThenTheMirror()
        {
            IList<string> urls = ReleaseSources.Candidates(SetupUrl, GiteeBase);

            Assert.Equal(2, urls.Count);
            Assert.Equal(SetupUrl, urls[0]);
            Assert.Equal(GiteeBase + "/releases/download/v0.10.0/MiaoWu-0.10.0-setup.exe", urls[1]);

            // 原地址已经是码云：不重复尝试，也不倒推 GitHub。
            Assert.Single(ReleaseSources.Candidates(GiteeBase + "/releases/download/v1/a.exe", GiteeBase));
            Assert.Empty(ReleaseSources.Candidates(null, GiteeBase));
        }

        [Fact]
        public void DownloadCandidatesPutTheMirrorFirst()
        {
            IList<string> urls = ReleaseSources.DownloadCandidates(SetupUrl, GiteeBase);

            Assert.Equal(2, urls.Count);
            Assert.Equal(GiteeBase + "/releases/download/v0.10.0/MiaoWu-0.10.0-setup.exe", urls[0]);
            Assert.Equal(SetupUrl, urls[1]);

            // 原地址已经是码云：只留一个，不重复也不倒推 GitHub。
            Assert.Single(ReleaseSources.DownloadCandidates(
                GiteeBase + "/releases/download/v1/a.exe",
                GiteeBase));
        }

        [Fact]
        public void DomesticBaseFallsBackWhenTheConfiguredValueIsUnusable()
        {
            Assert.Equal(ReleaseSources.DefaultDomesticBase, ReleaseSources.DomesticBase(null));
            Assert.Equal(ReleaseSources.DefaultDomesticBase, ReleaseSources.DomesticBase("  "));
            Assert.Equal(ReleaseSources.DefaultDomesticBase, ReleaseSources.DomesticBase("http://gitee.com/x/y"));
            Assert.Equal(ReleaseSources.DefaultDomesticBase, ReleaseSources.DomesticBase("/relative/path"));
            Assert.Equal("https://gitee.com/x/y", ReleaseSources.DomesticBase("https://gitee.com/x/y/"));
        }

        [Fact]
        public async Task CheckTriesGitHubTwiceBeforeTheMirror()
        {
            var github = new CountingUpdateService(false);
            var mirror = new CountingUpdateService(true);
            var service = new MirrorUpdateService(github, mirror);

            UpdateCheckResult result = await service.CheckAsync(CancellationToken.None);

            Assert.True(result.Succeeded);
            Assert.Equal(ReleaseSources.AttemptsPerSource, github.Calls);
            Assert.Equal(1, mirror.Calls);
        }

        [Fact]
        public async Task CheckReturnsTheLastFailureWhenEverySourceFails()
        {
            var github = new CountingUpdateService(false);
            var mirror = new CountingUpdateService(false);
            var service = new MirrorUpdateService(github, mirror);

            UpdateCheckResult result = await service.CheckAsync(CancellationToken.None);

            Assert.False(result.Succeeded);
            Assert.Equal(ReleaseSources.AttemptsPerSource, github.Calls);
            Assert.Equal(ReleaseSources.AttemptsPerSource, mirror.Calls);
        }

        [Fact]
        public async Task DownloadStartsAtTheMirrorAndDoesNotTouchGitHubWhenItWorks()
        {
            var inner = new RecordingDownloader();
            var downloader = new MirroredUpdateDownloader(inner, GiteeBase);

            UpdateDownloadResult result = await downloader.DownloadAsync(CreateUpdate(), null, CancellationToken.None);

            Assert.True(result.Succeeded);
            Assert.Single(inner.Urls);
            Assert.Equal(GiteeBase + "/releases/download/v0.10.0/MiaoWu-0.10.0-setup.exe", inner.Urls[0]);
        }

        [Fact]
        public async Task DownloadFallsBackToGitHubAfterTwoMirrorFailures()
        {
            var inner = new RecordingDownloader(failDomestic: true);
            var downloader = new MirroredUpdateDownloader(inner, GiteeBase);

            UpdateDownloadResult result = await downloader.DownloadAsync(CreateUpdate(), null, CancellationToken.None);

            Assert.True(result.Succeeded);
            Assert.Equal(3, inner.Urls.Count);
            Assert.Equal(GiteeBase + "/releases/download/v0.10.0/MiaoWu-0.10.0-setup.exe", inner.Urls[0]);
            Assert.Equal(GiteeBase + "/releases/download/v0.10.0/MiaoWu-0.10.0-setup.exe", inner.Urls[1]);
            Assert.Equal(SetupUrl, inner.Urls[2]);
        }

        [Fact]
        public async Task DownloadLogsEveryAttemptSoASlowChainIsVisible()
        {
            var info = new List<string>();
            var warnings = new List<string>();
            var inner = new RecordingDownloader(failDomestic: true);
            var downloader = new MirroredUpdateDownloader(
                inner,
                GiteeBase,
                ReleaseSources.AttemptsPerSource,
                (category, message) => info.Add(category + "|" + message),
                (category, message) => warnings.Add(category + "|" + message));

            await downloader.DownloadAsync(CreateUpdate(), null, CancellationToken.None);

            // 三次尝试各一行「开始下载」，成功再补一行完成日志。
            Assert.Equal(4, info.Count);
            Assert.Equal(3, info.FindAll(line => line.Contains("开始下载安装包")).Count);
            Assert.All(info, line => Assert.StartsWith("update.download|", line));
            // 前两次（镜像）失败、第三次成功：两条失败日志 + 一条下载完成。
            Assert.Equal(2, warnings.Count);
            Assert.Contains(info, line => line.Contains("gitee.com"));
            Assert.Contains(info, line => line.Contains("github.com"));
            Assert.Contains(warnings, line => line.Contains("gitee.com"));
        }

        private static UpdateCheckResult CreateUpdate()
        {
            return new UpdateCheckResult
            {
                Succeeded = true,
                HasUpdate = true,
                LatestVersion = "0.10.0",
                AssetName = "MiaoWu-0.10.0-setup.exe",
                AssetUrl = SetupUrl,
                AssetSize = 42
            };
        }

        [Fact]
        public void ReleaseListPicksTheHighestNumericVersionAndSkipsPackTags()
        {
            const string json = "[" +
                "{\"tag_name\":\"v0.9.1\",\"assets\":[{\"name\":\"MiaoWu-0.9.1-setup.exe\"," +
                "\"browser_download_url\":\"" + GiteeBase + "/releases/download/v0.9.1/MiaoWu-0.9.1-setup.exe\"}]}," +
                "{\"tag_name\":\"pet-packs-v1\",\"assets\":[{\"name\":\"pet-pack-sleep-v1.zip\"," +
                "\"browser_download_url\":\"" + GiteeBase + "/releases/download/pet-packs-v1/pet-pack-sleep-v1.zip\"}]}," +
                "{\"tag_name\":\"v0.10.0\",\"assets\":[{\"name\":\"MiaoWu-0.10.0-setup.exe\"," +
                "\"browser_download_url\":\"" + GiteeBase + "/releases/download/v0.10.0/MiaoWu-0.10.0-setup.exe\"}]}" +
                "]";

            UpdateCheckResult result = ReleaseListUpdateService.ParseHighestRelease(
                json,
                "0.9.1",
                GiteeBase + "/releases");

            Assert.True(result.Succeeded);
            Assert.True(result.HasUpdate);
            Assert.Equal("0.10.0", result.LatestVersion);
            // 码云资产没有 size：按 0 处理，下载时跳过字节数校验。
            Assert.Equal(0, result.AssetSize);
            Assert.EndsWith("MiaoWu-0.10.0-setup.exe", result.AssetUrl);
        }

        [Fact]
        public void ReleaseListPrefersANewerVersionThatCarriesAnInstaller()
        {
            const string json = "[" +
                "{\"tag_name\":\"v0.11.0\",\"assets\":[]}," +
                "{\"tag_name\":\"v0.10.0\",\"assets\":[{\"name\":\"MiaoWu-0.10.0-setup.exe\"," +
                "\"browser_download_url\":\"" + GiteeBase + "/releases/download/v0.10.0/MiaoWu-0.10.0-setup.exe\"}]}" +
                "]";

            UpdateCheckResult result = ReleaseListUpdateService.ParseHighestRelease(
                json,
                "0.9.1",
                GiteeBase + "/releases");

            Assert.True(result.Succeeded);
            Assert.Equal("0.10.0", result.LatestVersion);
            Assert.NotNull(result.AssetUrl);
        }

        [Fact]
        public void ReleaseListWithoutNumericVersionsFails()
        {
            const string json = "[{\"tag_name\":\"pet-packs-v1\"}]";

            UpdateCheckResult result = ReleaseListUpdateService.ParseHighestRelease(
                json,
                "0.9.1",
                GiteeBase + "/releases");

            Assert.False(result.Succeeded);
            Assert.Contains("还没有发布", result.Message);
        }

        private sealed class CountingUpdateService : IUpdateService
        {
            private readonly bool _succeeds;

            public CountingUpdateService(bool succeeds)
            {
                _succeeds = succeeds;
            }

            public int Calls { get; private set; }

            public Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken)
            {
                Calls++;
                return Task.FromResult(_succeeds
                    ? new UpdateCheckResult
                    {
                        Succeeded = true,
                        HasUpdate = true,
                        CurrentVersion = "0.9.1",
                        LatestVersion = "0.10.0"
                    }
                    : new UpdateCheckResult { Succeeded = false, Message = "离线" });
            }
        }

        private sealed class RecordingDownloader : IUpdateDownloader
        {
            private readonly bool _failDomestic;

            public RecordingDownloader(bool failDomestic = false)
            {
                _failDomestic = failDomestic;
                Urls = new List<string>();
            }

            public IList<string> Urls { get; }

            public Task<UpdateDownloadResult> DownloadAsync(
                UpdateCheckResult update,
                IProgress<double> progress,
                CancellationToken cancellationToken)
            {
                Urls.Add(update.AssetUrl);
                bool domestic = update.AssetUrl.IndexOf("gitee.com", StringComparison.OrdinalIgnoreCase) >= 0;
                bool ok = domestic ? !_failDomestic : true;
                return Task.FromResult(new UpdateDownloadResult
                {
                    Succeeded = ok,
                    Bytes = ok ? 42 : 0,
                    FilePath = ok ? "setup.exe" : null,
                    Message = ok ? "ok" : "连接超时"
                });
            }
        }
    }
}
