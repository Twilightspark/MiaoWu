using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Updates;
using MiaoWu.Infrastructure.Json;
using MiaoWu.Infrastructure.Providers;

namespace MiaoWu.Infrastructure.Updates
{
    /// <summary>
    /// 码云发行版列表式检查：读仓库的 <c>/releases</c> 列表，只在数字版本标签里挑最高的那个。
    /// 用列表而不是 <c>latest</c>，是因为码云的 latest 按创建时间取：宠物动作包（<c>pet-packs-v1</c>）
    /// 这类发版会把版本发布顶掉，按版本号比较才稳。
    /// </summary>
    public sealed class ReleaseListUpdateService : IUpdateService
    {
        private const string JsonAccept = "application/json";
        private const int TimeoutSeconds = 15;

        private readonly Func<HttpTransport> _transport;
        private readonly string _listUrl;
        private readonly string _currentVersion;
        private readonly string _fallbackReleaseUrl;

        /// <summary>
        /// <paramref name="listUrl"/> 是已经换算好的发行版列表 API（带 <c>?per_page=</c>）；
        /// <paramref name="fallbackReleaseUrl"/> 是响应没有 <c>html_url</c> 时给界面用的兜底地址。
        /// </summary>
        public ReleaseListUpdateService(
            Func<HttpTransport> transport,
            string listUrl,
            string currentVersion,
            string fallbackReleaseUrl)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _listUrl = listUrl;
            _currentVersion = string.IsNullOrWhiteSpace(currentVersion) ? "0.0.0" : currentVersion;
            _fallbackReleaseUrl = fallbackReleaseUrl;
        }

        public async Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(_listUrl))
            {
                return Failure("未配置国内镜像地址。");
            }

            HttpTransport transport = _transport();
            if (transport == null)
            {
                return Failure("网络服务尚未就绪。");
            }

            string body;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));

                try
                {
                    using (var request = new HttpRequestMessage(HttpMethod.Get, _listUrl))
                    {
                        request.Headers.TryAddWithoutValidation("Accept", JsonAccept);
                        using (HttpResponseMessage response = await transport
                            .SendAsync(request, timeout.Token)
                            .ConfigureAwait(false))
                        {
                            if (!response.IsSuccessStatusCode)
                            {
                                return Failure(response.StatusCode == HttpStatusCode.NotFound
                                    ? "镜像仓库还没有发布任何版本。"
                                    : "镜像接口返回 HTTP " + (int)response.StatusCode + "。");
                            }

                            body = await ReadBodyAsync(response).ConfigureAwait(false);
                        }
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return Failure("检查更新超时，请检查网络或代理后重试。");
                }
                catch (TimeoutException)
                {
                    return Failure("检查更新超时，请检查网络或代理后重试。");
                }
                catch (Exception exception)
                {
                    return Failure("检查更新失败：" + exception.Message);
                }
            }

            return ParseHighestRelease(body, _currentVersion, _fallbackReleaseUrl);
        }

        /// <summary>
        /// 从发行版列表里挑版本号最高的一条。非数字标签（宠物包等）不参与比较；优先带安装包的
        /// 发布，避免挑中一条只有说明、没有 exe 的版本。
        /// </summary>
        public static UpdateCheckResult ParseHighestRelease(
            string json,
            string currentVersion,
            string fallbackReleaseUrl)
        {
            JsonValue root;
            try
            {
                root = JsonParser.Parse(json ?? string.Empty);
            }
            catch (Exception exception)
            {
                return Failure("没能解析发布信息：" + exception.Message);
            }

            if (root == null || root.Kind != JsonKind.Array)
            {
                return Failure("没能解析发布信息：返回内容不是列表。");
            }

            UpdateCheckResult bestWithAsset = null;
            UpdateCheckResult best = null;
            foreach (JsonValue item in root.Items)
            {
                if (item == null || item.Kind != JsonKind.Object)
                {
                    continue;
                }

                UpdateCheckResult parsed = GitHubReleaseUpdateService.ParseRelease(
                    item,
                    currentVersion,
                    fallbackReleaseUrl);
                if (!parsed.Succeeded || !UpdateVersions.IsNumericVersion(parsed.LatestVersion))
                {
                    continue;
                }

                if (best == null
                    || UpdateVersions.Compare(parsed.LatestVersion, best.LatestVersion) > 0)
                {
                    best = parsed;
                }

                if (!string.IsNullOrWhiteSpace(parsed.AssetUrl)
                    && (bestWithAsset == null
                        || UpdateVersions.Compare(parsed.LatestVersion, bestWithAsset.LatestVersion) > 0))
                {
                    bestWithAsset = parsed;
                }
            }

            if (bestWithAsset != null)
            {
                return bestWithAsset;
            }

            return best ?? Failure("镜像仓库还没有发布任何版本。");
        }

        private static async Task<string> ReadBodyAsync(HttpResponseMessage response)
        {
            using (Stream stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
            using (var reader = new StreamReader(stream))
            {
                return await reader.ReadToEndAsync().ConfigureAwait(false);
            }
        }

        private static UpdateCheckResult Failure(string message)
        {
            return new UpdateCheckResult
            {
                Succeeded = false,
                HasUpdate = false,
                Message = message
            };
        }
    }
}
