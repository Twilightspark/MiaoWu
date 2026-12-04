using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Text;

namespace MiaoWu.Infrastructure.Tools
{
    /// <summary>抓取结果：最终地址、内容类型与原始正文（未做 HTML 转文本）。</summary>
    public sealed class WebPageContent
    {
        public string FinalUrl { get; set; }

        public string ContentType { get; set; }

        public string Body { get; set; }
    }

    /// <summary>抓取一个网页。实现必须自己限制大小与超时，并在失败时抛 <see cref="WebFetchException"/>。</summary>
    public interface IWebPageFetcher
    {
        Task<WebPageContent> FetchAsync(Uri uri, CancellationToken cancellationToken);
    }

    /// <summary>抓取失败的分类原因，供工具转成结构化结果。</summary>
    public sealed class WebFetchException : Exception
    {
        public WebFetchException(string code, string message, Exception inner)
            : base(message, inner)
        {
            Code = code;
        }

        public string Code { get; }
    }

    /// <summary>
    /// 基于 HttpClient 的抓取器：只允许 http/https、2 MB 正文、20 秒超时，重定向自己跟
    /// （最多 5 次）。每一跳都复查目标，避免公网 URL 302 到 <c>127.0.0.1</c> /
    /// <c>169.254.169.254</c> 绕过私网拦截；域名解析出的地址也会复查（<c>nip.io</c> 一类）。
    /// 不做 JS 渲染，取到的就是服务端返回的 HTML/文本。
    /// </summary>
    public sealed class HttpWebPageFetcher : IWebPageFetcher, IDisposable
    {
        private const int MaxBytes = 2 * 1024 * 1024;
        private const int MaxRedirects = 5;
        private const int Redirect308 = 308;

        private readonly HttpClient _client;

        public HttpWebPageFetcher()
        {
            var handler = new HttpClientHandler
            {
                // 自动重定向不复查目标，会把私网拦截整个绕过去：自己跟，每跳都验。
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };

            _client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(20)
            };

            _client.DefaultRequestHeaders.TryAddWithoutValidation(
                "User-Agent",
                "MiaoWu/0.3 (+local desktop agent)");
        }

        public async Task<WebPageContent> FetchAsync(Uri uri, CancellationToken cancellationToken)
        {
            try
            {
                Uri current = uri;
                for (int hop = 0; ; hop++)
                {
                    await EnsurePublicTargetAsync(current).ConfigureAwait(false);

                    using (var request = new HttpRequestMessage(HttpMethod.Get, current))
                    using (HttpResponseMessage response = await _client
                        .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                        .ConfigureAwait(false))
                    {
                        if (IsRedirect(response.StatusCode))
                        {
                            current = ResolveRedirect(response, current, hop);
                            continue;
                        }

                        if (!response.IsSuccessStatusCode)
                        {
                            throw new WebFetchException(
                                "http_status",
                                "服务器返回 " + (int)response.StatusCode + " " + response.ReasonPhrase + "。",
                                null);
                        }

                        string contentType = response.Content.Headers.ContentType == null
                            ? string.Empty
                            : response.Content.Headers.ContentType.MediaType ?? string.Empty;

                        string body;
                        using (Stream stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        {
                            byte[] bytes = await ReadCappedBytesAsync(stream, cancellationToken).ConfigureAwait(false);
                            string charset = response.Content.Headers.ContentType == null
                                ? null
                                : response.Content.Headers.ContentType.CharSet;
                            body = DecodeBody(bytes, charset);
                        }

                        return new WebPageContent
                        {
                            FinalUrl = current.ToString(),
                            ContentType = contentType,
                            Body = body
                        };
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (TaskCanceledException exception)
            {
                throw new WebFetchException("timeout", "抓取超时（20 秒）。", exception);
            }
            catch (HttpRequestException exception)
            {
                throw new WebFetchException("network_error", "网络请求失败：" + exception.Message, exception);
            }
        }

        private static bool IsRedirect(HttpStatusCode status)
        {
            return status == HttpStatusCode.MovedPermanently
                || status == HttpStatusCode.Found
                || status == HttpStatusCode.SeeOther
                || status == HttpStatusCode.TemporaryRedirect
                || (int)status == Redirect308;
        }

        private static Uri ResolveRedirect(HttpResponseMessage response, Uri current, int hop)
        {
            if (hop >= MaxRedirects)
            {
                throw new WebFetchException(
                    "too_many_redirects",
                    "重定向超过 " + MaxRedirects + " 次。",
                    null);
            }

            Uri location = response.Headers.Location;
            if (location == null)
            {
                throw new WebFetchException("bad_redirect", "服务器返回重定向但没有 Location。", null);
            }

            if (!location.IsAbsoluteUri)
            {
                location = new Uri(current, location);
            }

            if (!string.Equals(location.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(location.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                throw new WebFetchException(
                    "bad_redirect",
                    "重定向到不支持的协议：" + location.Scheme,
                    null);
            }

            return location;
        }

        /// <summary>
        /// 目标复查：字面量私网地址直接拒绝；域名先解析，解析结果里只要有一个私网地址也拒绝。
        /// 解析失败不拦（交给 HttpClient 报网络错误）。
        /// </summary>
        private static async Task EnsurePublicTargetAsync(Uri uri)
        {
            if (WebFetchTool.IsLocalOrPrivate(uri))
            {
                throw new WebFetchException(
                    "blocked_host",
                    "拒绝抓取本机 / 内网地址：" + uri.Host,
                    null);
            }

            IPAddress literal;
            if (IPAddress.TryParse(uri.Host.Trim('[', ']'), out literal))
            {
                return;
            }

            IPAddress[] addresses;
            try
            {
                string host = uri.DnsSafeHost;
                addresses = await Task.Run(() => Dns.GetHostAddresses(host)).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return;
            }

            foreach (IPAddress address in addresses)
            {
                if (WebFetchTool.IsLocalOrPrivateAddress(address))
                {
                    throw new WebFetchException(
                        "blocked_host",
                        "域名解析到本机 / 内网地址：" + uri.Host,
                        null);
                }
            }
        }

        public void Dispose()
        {
            _client.Dispose();
        }

        /// <summary>
        /// 按响应头声明的 charset 解码正文。与 DSH 的 web-fetch 对齐：未声明时按 UTF-8；
        /// 声明了就用该编码解码，未知编码返回结构化失败而不是静默乱码。
        /// </summary>
        public static string DecodeBody(byte[] bytes, string charset)
        {
            if (bytes == null)
            {
                throw new ArgumentNullException(nameof(bytes));
            }

            string label = (charset ?? string.Empty).Trim().Trim('"');
            Encoding encoding;
            if (label.Length == 0
                || string.Equals(label, "utf-8", StringComparison.OrdinalIgnoreCase)
                || string.Equals(label, "utf8", StringComparison.OrdinalIgnoreCase))
            {
                encoding = TextEncodings.Utf8;
            }
            else
            {
                try
                {
                    encoding = Encoding.GetEncoding(label);
                }
                catch (ArgumentException exception)
                {
                    throw new WebFetchException(
                        "unsupported_charset",
                        "网页声明了不支持的编码：" + label,
                        exception);
                }
                catch (NotSupportedException exception)
                {
                    throw new WebFetchException(
                        "unsupported_charset",
                        "网页声明了不支持的编码：" + label,
                        exception);
                }
            }

            return encoding.GetString(bytes);
        }

        private static async Task<byte[]> ReadCappedBytesAsync(Stream stream, CancellationToken cancellationToken)
        {
            var buffer = new byte[81920];
            using (var memory = new MemoryStream())
            {
                while (true)
                {
                    int read = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken)
                        .ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    int remaining = MaxBytes - (int)memory.Length;
                    if (remaining <= 0)
                    {
                        break;
                    }

                    memory.Write(buffer, 0, Math.Min(read, remaining));
                }

                return memory.ToArray();
            }
        }
    }

    /// <summary>极简 HTML → 文本：去掉脚本/样式，块级标签转换行，解码实体并压缩空白。</summary>
    public static class HtmlText
    {
        private static readonly Regex ScriptStyle = new Regex(
            "<(script|style)[^>]*>.*?</\\1>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

        private static readonly Regex BlockTags = new Regex(
            "</?(p|div|br|li|tr|h[1-6]|section|article|header|footer|blockquote|pre)[^>]*>",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex AnyTag = new Regex("<[^>]+>", RegexOptions.Compiled);

        private static readonly Regex ManyNewlines = new Regex("\n{3,}", RegexOptions.Compiled);

        public static string Convert(string html)
        {
            if (string.IsNullOrEmpty(html))
            {
                return string.Empty;
            }

            string text = ScriptStyle.Replace(html, " ");
            text = BlockTags.Replace(text, "\n");
            text = AnyTag.Replace(text, string.Empty);
            text = WebUtility.HtmlDecode(text);
            text = text.Replace("\r\n", "\n").Replace('\r', '\n');
            text = ManyNewlines.Replace(text, "\n\n");
            return text.Trim();
        }
    }
}
