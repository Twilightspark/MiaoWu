using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Abstractions;

namespace MiaoWu.Infrastructure.Providers
{
    public sealed class HttpTransportOptions
    {
        public HttpTransportOptions()
        {
            ProxyMode = ProxyModes.System;
            ConnectTimeoutSeconds = 20;
            IdleTimeoutSeconds = 60;
            UserAgent = "MiaoWu/" + ProductVersion;
        }

        public string ProxyMode { get; set; }

        public string ProxyUrl { get; set; }

        public int ConnectTimeoutSeconds { get; set; }

        public int IdleTimeoutSeconds { get; set; }

        public string UserAgent { get; set; }

        /// <summary>程序集版本的前三段（Major.Minor.Patch），随 `Directory.Build.props` 自动变化。</summary>
        private static string ProductVersion
        {
            get
            {
                Version version = typeof(HttpTransportOptions).Assembly.GetName().Version;
                return version == null
                    ? "0.0.0"
                    : string.Format("{0}.{1}.{2}", version.Major, version.Minor, version.Build);
            }
        }
    }

    /// <summary>
    /// HttpClient 包装：TLS 1.2、代理三模式、连接超时。
    /// 流式响应不设置 HttpClient.Timeout（否则会把整个流算进超时）。
    /// HTTPS 直连（系统/手动代理都 bypass 的情况）会经过本机回环隧道，
    /// 由隧道按 Happy Eyeballs 选地址，避免 .NET Framework 在黑洞 IPv6 上
    /// 死等到 20 秒、始终不回落 IPv4。
    /// </summary>
    public sealed class HttpTransport : IDisposable
    {
        private readonly HttpClient _client;
        private readonly HttpTransportOptions _options;
        private readonly LoopbackTunnelProxy _proxy;
        private bool _disposed;

        public HttpTransport(HttpTransportOptions options)
        {
            _options = options ?? new HttpTransportOptions();
            ConfigureTls();

            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                UseCookies = false,
                AllowAutoRedirect = true
            };

            string mode = _options.ProxyMode ?? ProxyModes.System;
            IWebProxy inner = null;
            if (string.Equals(mode, ProxyModes.Manual, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(_options.ProxyUrl))
            {
                inner = new WebProxy(_options.ProxyUrl.Trim());
            }
            else if (!string.Equals(mode, ProxyModes.Direct, StringComparison.OrdinalIgnoreCase))
            {
                inner = WebRequest.DefaultWebProxy;
            }

            _proxy = new LoopbackTunnelProxy(inner);
            handler.UseProxy = true;
            handler.Proxy = _proxy;

            _client = new HttpClient(handler)
            {
                Timeout = Timeout.InfiniteTimeSpan,
                MaxResponseContentBufferSize = int.MaxValue
            };

            if (!string.IsNullOrWhiteSpace(_options.UserAgent))
            {
                _client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", _options.UserAgent);
            }
        }

        public HttpTransportOptions Options
        {
            get { return _options; }
        }

        public async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                int seconds = _options.ConnectTimeoutSeconds <= 0 ? 20 : _options.ConnectTimeoutSeconds;
                connectCts.CancelAfter(TimeSpan.FromSeconds(seconds));

                try
                {
                    return await _client
                        .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, connectCts.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException("连接或等待响应头超时。");
                }
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _client.Dispose();
            if (_proxy != null)
            {
                _proxy.Dispose();
            }
        }

        private static void ConfigureTls()
        {
            try
            {
                // Win7 默认只启用 TLS 1.0；显式加上 1.1 / 1.2（补丁缺失时连接会失败，
                // 由错误分类给出“TLS 连接失败”的提示）。
                ServicePointManager.SecurityProtocol |=
                    SecurityProtocolType.Tls11 | SecurityProtocolType.Tls12;
                ServicePointManager.DefaultConnectionLimit = 32;
            }
            catch (Exception)
            {
            }
        }
    }

    /// <summary>端点归一化。URL 校验在设置页保存时完成。</summary>
    public static class ProviderEndpoints
    {
        public static string NormalizeBaseUrl(string baseUrl)
        {
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                throw new ArgumentException("Base URL 不能为空。", nameof(baseUrl));
            }

            string value = baseUrl.Trim().TrimEnd('/');
            return value;
        }

        public static string OpenAiChatCompletions(string baseUrl)
        {
            string value = NormalizeBaseUrl(baseUrl);
            const string suffix = "/chat/completions";
            if (value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                value = value.Substring(0, value.Length - suffix.Length);
            }

            return value + suffix;
        }

        public static string AnthropicMessages(string baseUrl)
        {
            string value = NormalizeBaseUrl(baseUrl);
            if (value.EndsWith("/v1/messages", StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }

            if (value.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            {
                return value + "/messages";
            }

            return value + "/v1/messages";
        }

        /// <summary>
        /// 模型列表的候选地址。OpenAI 用 <c>/v1/models</c>，DeepSeek 等把版本前缀放在
        /// Base URL 里、直接用 <c>/models</c>，因此按顺序尝试，404 时再换下一个。
        /// OpenCode Console 的列表固定在套餐根路径（<c>/inference/v1/models</c>、
        /// <c>/inference/go/v1/models</c>），所以先把 <c>/openai/v1</c> 这类协议段剥掉。
        /// </summary>
        public static IReadOnlyList<string> ModelsListCandidates(string baseUrl)
        {
            string value = NormalizeBaseUrl(baseUrl);
            const string completions = "/chat/completions";
            if (value.EndsWith(completions, StringComparison.OrdinalIgnoreCase))
            {
                value = value.Substring(0, value.Length - completions.Length);
            }

            const string messages = "/messages";
            if (value.EndsWith(messages, StringComparison.OrdinalIgnoreCase))
            {
                value = value.Substring(0, value.Length - messages.Length);
            }

            if (value.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
            {
                return new[] { value };
            }

            if (ProviderRequestHeaders.IsOpenCodeEndpoint(value))
            {
                string root = StripOpenCodeApiPath(value);
                return new[] { root + "/v1/models", value + "/models" };
            }

            if (EndsWithVersionSegment(value))
            {
                return new[] { value + "/models" };
            }

            return new[] { value + "/v1/models", value + "/models" };
        }

        private static readonly string[] OpenCodeApiSuffixes =
        {
            "/openai/v1",
            "/anthropic/v1",
            "/google/v1beta",
            "/v1"
        };

        private static string StripOpenCodeApiPath(string value)
        {
            foreach (string suffix in OpenCodeApiSuffixes)
            {
                if (value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    return value.Substring(0, value.Length - suffix.Length);
                }
            }

            return value;
        }

        private static bool EndsWithVersionSegment(string url)
        {
            int slash = url.LastIndexOf('/');
            string segment = slash < 0 ? url : url.Substring(slash + 1);
            if (segment.Length < 2 || (segment[0] != 'v' && segment[0] != 'V'))
            {
                return false;
            }

            for (int i = 1; i < segment.Length; i++)
            {
                char c = segment[i];
                if (!char.IsLetterOrDigit(c))
                {
                    return false;
                }
            }

            return char.IsDigit(segment[1]);
        }
    }
}
