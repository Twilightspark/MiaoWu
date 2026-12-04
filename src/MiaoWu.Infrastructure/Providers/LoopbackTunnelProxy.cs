using System;
using System.Net;

namespace MiaoWu.Infrastructure.Providers
{
    /// <summary>
    /// 给 HttpClient 用的代理选择器。优先级：
    /// 1. 用户配置的代理（手动地址或系统代理）原样放行；
    /// 2. 用户代理明确 bypass 的 HTTPS 远端请求，交给本机回环隧道，
    ///    由隧道做 Happy Eyeballs 连接（修复 .NET Framework 遇到黑洞 IPv6
    ///    时死等到超时、不回落 IPv4 的问题）；
    /// 3. HTTP 与回环地址保持直连。
    /// 隧道创建失败时安静回退为直连，不影响原有网络配置。
    /// </summary>
    internal sealed class LoopbackTunnelProxy : IWebProxy, IDisposable
    {
        private readonly IWebProxy _inner;
        private readonly object _gate = new object();
        private LoopbackTunnel _tunnel;
        private bool _tunnelFailed;
        private ICredentials _credentials;

        internal LoopbackTunnelProxy(IWebProxy inner)
        {
            _inner = inner;
        }

        /// <summary>测试用：隧道是否已经建立。</summary>
        internal bool HasTunnel
        {
            get
            {
                lock (_gate)
                {
                    return _tunnel != null;
                }
            }
        }

        public ICredentials Credentials
        {
            get
            {
                if (_inner != null)
                {
                    return _inner.Credentials;
                }

                return _credentials;
            }

            set
            {
                _credentials = value;
                if (_inner != null)
                {
                    _inner.Credentials = value;
                }
            }
        }

        public Uri GetProxy(Uri destination)
        {
            if (destination == null)
            {
                throw new ArgumentNullException(nameof(destination));
            }

            if (_inner != null)
            {
                Uri proxied = null;
                try
                {
                    proxied = _inner.GetProxy(destination);
                }
                catch (Exception)
                {
                }

                if (proxied != null && !SameEndpoint(proxied, destination))
                {
                    return proxied;
                }
            }

            if (!NeedsTunnel(destination))
            {
                return destination;
            }

            LoopbackTunnel tunnel = EnsureTunnel();
            return tunnel == null ? destination : tunnel.Address;
        }

        public bool IsBypassed(Uri host)
        {
            if (host == null)
            {
                throw new ArgumentNullException(nameof(host));
            }

            if (_inner != null)
            {
                try
                {
                    if (!_inner.IsBypassed(host))
                    {
                        return false;
                    }
                }
                catch (Exception)
                {
                }
            }

            return !NeedsTunnel(host);
        }

        public void Dispose()
        {
            LoopbackTunnel tunnel;
            lock (_gate)
            {
                tunnel = _tunnel;
                _tunnel = null;
            }

            if (tunnel != null)
            {
                tunnel.Dispose();
            }
        }

        /// <summary>只有 HTTPS 远端请求需要接管；HTTP 与回环地址走原路径。</summary>
        private static bool NeedsTunnel(Uri uri)
        {
            return string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                && !uri.IsLoopback;
        }

        /// <summary>GetProxy 返回同一个 URI 即表示直连，不能把这种结果当成上游代理。</summary>
        private static bool SameEndpoint(Uri left, Uri right)
        {
            return string.Equals(left.AbsoluteUri, right.AbsoluteUri, StringComparison.OrdinalIgnoreCase);
        }

        private LoopbackTunnel EnsureTunnel()
        {
            lock (_gate)
            {
                if (_tunnel != null)
                {
                    return _tunnel;
                }

                if (_tunnelFailed)
                {
                    return null;
                }

                try
                {
                    _tunnel = LoopbackTunnel.Start();
                    return _tunnel;
                }
                catch (Exception)
                {
                    _tunnelFailed = true;
                    return null;
                }
            }
        }
    }
}
