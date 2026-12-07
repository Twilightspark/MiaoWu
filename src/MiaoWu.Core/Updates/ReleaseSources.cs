using System;
using System.Collections.Generic;
using System.Text;

namespace MiaoWu.Core.Updates
{
    /// <summary>
    /// 发布源与国内镜像之间的地址换算。国内镜像（码云）按同一套标签与文件名存放资产，
    /// 所以只需要换主机与仓库前缀：GitHub 的 release 下载地址对应码云的同路径地址，
    /// raw 文件对应 <c>/raw/{ref}/{path}</c>。下载与校验逻辑因此不用分叉。
    /// </summary>
    public static class ReleaseSources
    {
        /// <summary>设置里没写 <c>agent.mirrorUrl</c> 时使用的国内镜像仓库。</summary>
        public const string DefaultDomesticBase = "https://gitee.com/bloodreed/MiaoWu";

        /// <summary>每个源最多尝试几次；默认 GitHub 两次，再国内两次。</summary>
        public const int AttemptsPerSource = 2;

        private const string RawHost = "raw.githubusercontent.com";
        private const string GiteeHost = "gitee.com";
        private const string GiteeWwwHost = "www.gitee.com";

        /// <summary>
        /// 把配置值归一成可用的镜像仓库根地址（去掉末尾斜杠）。空值、非 HTTPS 或解析不了
        /// 的值都退回 <see cref="DefaultDomesticBase"/>，配置坏了也不会让更新流程停摆。
        /// </summary>
        public static string DomesticBase(string configured)
        {
            if (string.IsNullOrWhiteSpace(configured))
            {
                return DefaultDomesticBase;
            }

            string value = configured.Trim().TrimEnd('/');
            Uri uri;
            if (!Uri.TryCreate(value, UriKind.Absolute, out uri)
                || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrEmpty(uri.Host))
            {
                return DefaultDomesticBase;
            }

            return value;
        }

        /// <summary>地址是否已经指向码云。</summary>
        public static bool IsDomestic(string url)
        {
            Uri uri;
            return Uri.TryCreate((url ?? string.Empty).Trim(), UriKind.Absolute, out uri)
                && (string.Equals(uri.Host, GiteeHost, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(uri.Host, GiteeWwwHost, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// 把 GitHub 地址换算成码云上的同路径地址：<c>github.com/{owner}/{repo}/…</c> →
        /// <c>{domesticBase}/…</c>，<c>raw.githubusercontent.com/{owner}/{repo}/{ref}/{path}</c> →
        /// <c>{domesticBase}/raw/{ref}/{path}</c>。已经是码云、主机不认识或缺 owner/repo 时返回 null。
        /// </summary>
        public static string ToDomestic(string url, string domesticBase)
        {
            Uri uri;
            if (!Uri.TryCreate((url ?? string.Empty).Trim(), UriKind.Absolute, out uri))
            {
                return null;
            }

            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            string host = uri.Host;
            if (string.Equals(host, GiteeHost, StringComparison.OrdinalIgnoreCase)
                || string.Equals(host, GiteeWwwHost, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            string baseUrl = DomesticBase(domesticBase);
            string[] segments = uri.AbsolutePath.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);

            if (string.Equals(host, RawHost, StringComparison.OrdinalIgnoreCase))
            {
                // raw 地址的前两段是 owner/repo，第三段是分支名，之后才是文件路径。
                if (segments.Length < 4)
                {
                    return null;
                }

                var builder = new StringBuilder(baseUrl);
                builder.Append("/raw/").Append(segments[2]);
                for (int i = 3; i < segments.Length; i++)
                {
                    builder.Append('/').Append(segments[i]);
                }

                return builder.ToString();
            }

            if (!string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(host, "www.github.com", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (segments.Length < 2)
            {
                return null;
            }

            if (segments.Length == 2)
            {
                return baseUrl;
            }

            var path = new StringBuilder(baseUrl);
            for (int i = 2; i < segments.Length; i++)
            {
                path.Append('/').Append(segments[i]);
            }

            return path.ToString();
        }

        /// <summary>
        /// 下载安装包时的候选地址：**先国内镜像，再原地址（GitHub）**。
        /// 码云同标签同文件名，国内链路通常几十倍于 GitHub 资产 CDN；GitHub 那份
        /// 只作为镜像缺失时的兜底（2026-12-06：曾有 6 KB/s 的 GitHub 链路把一次
        /// 更新拖成“永远下载中”）。检查更新仍用 <see cref="Candidates"/> 的 GitHub 优先。
        /// </summary>
        public static IList<string> DownloadCandidates(string primaryUrl, string domesticBase)
        {
            var list = new List<string>(2);
            if (string.IsNullOrWhiteSpace(primaryUrl))
            {
                return list;
            }

            string primary = primaryUrl.Trim();
            string domestic = ToDomestic(primary, domesticBase);
            if (!string.IsNullOrEmpty(domestic)
                && !string.Equals(domestic, primary, StringComparison.OrdinalIgnoreCase))
            {
                list.Add(domestic);
            }

            list.Add(primary);
            return list;
        }

        /// <summary>
        /// 一次请求的候选地址：先原地址（GitHub），再国内镜像。两者相同或无法换算时只留原地址。
        /// </summary>
        public static IList<string> Candidates(string primaryUrl, string domesticBase)
        {
            var list = new List<string>(2);
            if (string.IsNullOrWhiteSpace(primaryUrl))
            {
                return list;
            }

            string primary = primaryUrl.Trim();
            list.Add(primary);

            string domestic = ToDomestic(primary, domesticBase);
            if (!string.IsNullOrEmpty(domestic)
                && !string.Equals(domestic, primary, StringComparison.OrdinalIgnoreCase))
            {
                list.Add(domestic);
            }

            return list;
        }
    }
}
