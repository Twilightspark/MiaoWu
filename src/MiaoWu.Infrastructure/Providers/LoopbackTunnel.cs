using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MiaoWu.Infrastructure.Providers
{
    /// <summary>
    /// 只监听 127.0.0.1 的 CONNECT 隧道。HttpClient 仍然负责 TLS、HTTP/1.1、
    /// 压缩、重定向与流式读取，这里只把「TCP 连到哪个 IP」这一段接管过来：
    /// 收到 <c>CONNECT host:port</c> 后用 <see cref="HappyEyeballs"/> 挑一个
    /// 能连通的地址，再把两条字节流对拷。TLS 是端到端的，SNI 与证书校验不变。
    /// </summary>
    internal sealed class LoopbackTunnel : IDisposable
    {
        private const int MaxHeaderBytes = 8192;
        private const int MaxConcurrentTunnels = 64;
        private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);

        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _lifetime = new CancellationTokenSource();
        private readonly Task _acceptLoop;
        private int _active;
        private int _disposed;

        private LoopbackTunnel(TcpListener listener)
        {
            _listener = listener;
            var endpoint = (IPEndPoint)listener.LocalEndpoint;
            Address = new Uri("http://127.0.0.1:" + endpoint.Port + "/");
            _acceptLoop = AcceptLoopAsync();
        }

        /// <summary>HttpClient 看到的代理地址，例如 <c>http://127.0.0.1:54321/</c>。</summary>
        internal Uri Address { get; private set; }

        /// <summary>绑定一个随机回环端口。绑定失败时抛异常，由调用方回退为直连。</summary>
        internal static LoopbackTunnel Start()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start(64);
            return new LoopbackTunnel(listener);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                _lifetime.Cancel();
            }
            catch (Exception)
            {
            }

            try
            {
                _listener.Stop();
            }
            catch (Exception)
            {
            }
        }

        /// <summary>解析 <c>CONNECT host:port HTTP/1.1</c>；只接受这一种请求行。</summary>
        internal static bool TryParseConnect(string header, out string host, out int port)
        {
            host = null;
            port = 0;
            if (string.IsNullOrEmpty(header))
            {
                return false;
            }

            string firstLine = header;
            int lineEnd = header.IndexOf("\r\n", StringComparison.Ordinal);
            if (lineEnd >= 0)
            {
                firstLine = header.Substring(0, lineEnd);
            }

            string[] parts = firstLine.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3
                || !string.Equals(parts[0], "CONNECT", StringComparison.OrdinalIgnoreCase)
                || !parts[2].StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string target = parts[1];
            string hostPart;
            string portPart;
            if (target.StartsWith("[", StringComparison.Ordinal))
            {
                int close = target.IndexOf(']');
                if (close <= 1 || close + 1 >= target.Length || target[close + 1] != ':')
                {
                    return false;
                }

                hostPart = target.Substring(1, close - 1);
                portPart = target.Substring(close + 2);
            }
            else
            {
                int colon = target.LastIndexOf(':');
                if (colon <= 0 || colon + 1 >= target.Length)
                {
                    return false;
                }

                hostPart = target.Substring(0, colon);
                portPart = target.Substring(colon + 1);
            }

            if (hostPart.Length == 0 || hostPart.Length > 255)
            {
                return false;
            }

            foreach (char ch in hostPart)
            {
                bool allowed = (ch >= 'a' && ch <= 'z')
                    || (ch >= 'A' && ch <= 'Z')
                    || (ch >= '0' && ch <= '9')
                    || ch == '.' || ch == '-' || ch == ':' || ch == '_';
                if (!allowed)
                {
                    return false;
                }
            }

            int parsedPort;
            if (!int.TryParse(portPart, out parsedPort) || parsedPort <= 0 || parsedPort > 65535)
            {
                return false;
            }

            host = hostPart;
            port = parsedPort;
            return true;
        }

        private async Task AcceptLoopAsync()
        {
            while (!_lifetime.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (SocketException)
                {
                    if (_lifetime.IsCancellationRequested)
                    {
                        return;
                    }

                    continue;
                }

                if (client == null)
                {
                    continue;
                }

                if (!IsLoopbackClient(client))
                {
                    SafeDispose(client);
                    continue;
                }

                if (Interlocked.Increment(ref _active) > MaxConcurrentTunnels)
                {
                    Interlocked.Decrement(ref _active);
                    SafeDispose(client);
                    continue;
                }

                var ignored = HandleAsync(client);
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            TcpClient upstream = null;
            try
            {
                client.NoDelay = true;
                NetworkStream clientStream = client.GetStream();
                string header;
                using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token))
                {
                    handshake.CancelAfter(HandshakeTimeout);
                    header = await ReadHeaderAsync(clientStream, handshake.Token).ConfigureAwait(false);
                }

                string host;
                int port;
                if (header == null || !TryParseConnect(header, out host, out port))
                {
                    await WriteAsync(clientStream, "HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n").ConfigureAwait(false);
                    return;
                }

                IPAddress[] resolved = Resolve(host);
                if (resolved == null || resolved.Length == 0)
                {
                    await WriteAsync(clientStream, "HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\n\r\n").ConfigureAwait(false);
                    return;
                }

                IReadOnlyList<IPAddress> plan = HappyEyeballs.Plan(resolved);
                upstream = await HappyEyeballs.ConnectAsync(
                    plan,
                    port,
                    HappyEyeballs.DefaultStagger,
                    HappyEyeballs.DefaultTimeout,
                    _lifetime.Token).ConfigureAwait(false);
                upstream.NoDelay = true;

                await WriteAsync(clientStream, "HTTP/1.1 200 Connection Established\r\nProxy-Agent: MiaoWu\r\n\r\n").ConfigureAwait(false);
                await PumpAsync(client, upstream, _lifetime.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 连接失败、客户端中断、隧道关闭都在这里收口；不给上层抛出。
            }
            finally
            {
                SafeDispose(upstream);
                SafeDispose(client);
                Interlocked.Decrement(ref _active);
            }
        }

        private static IPAddress[] Resolve(string host)
        {
            IPAddress literal;
            if (IPAddress.TryParse(host, out literal))
            {
                return new[] { literal };
            }

            try
            {
                return Dns.GetHostAddresses(host);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static async Task<string> ReadHeaderAsync(NetworkStream stream, CancellationToken cancellationToken)
        {
            var buffer = new byte[MaxHeaderBytes];
            int length = 0;
            while (length < buffer.Length)
            {
                int read = await stream.ReadAsync(buffer, length, buffer.Length - length, cancellationToken).ConfigureAwait(false);
                if (read <= 0)
                {
                    return null;
                }

                length += read;
                string text = Encoding.ASCII.GetString(buffer, 0, length);
                int end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (end >= 0)
                {
                    return text.Substring(0, end);
                }
            }

            return null;
        }

        private static async Task WriteAsync(Stream stream, string text)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(text);
            await stream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }

        private static async Task PumpAsync(TcpClient client, TcpClient upstream, CancellationToken cancellationToken)
        {
            Task up = CopyAsync(client.GetStream(), upstream.GetStream(), upstream.Client, cancellationToken);
            Task down = CopyAsync(upstream.GetStream(), client.GetStream(), client.Client, cancellationToken);
            await Task.WhenAll(up, down).ConfigureAwait(false);
        }

        private static async Task CopyAsync(Stream from, Stream to, Socket toSocket, CancellationToken cancellationToken)
        {
            var buffer = new byte[81920];
            try
            {
                while (true)
                {
                    int read = await from.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    await to.WriteAsync(buffer, 0, read, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
            }
            finally
            {
                try
                {
                    toSocket.Shutdown(SocketShutdown.Send);
                }
                catch (Exception)
                {
                }
            }
        }

        private static bool IsLoopbackClient(TcpClient client)
        {
            try
            {
                var remote = client.Client.RemoteEndPoint as IPEndPoint;
                return remote != null && IPAddress.IsLoopback(remote.Address);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void SafeDispose(TcpClient client)
        {
            if (client == null)
            {
                return;
            }

            try
            {
                client.Dispose();
            }
            catch (Exception)
            {
            }
        }
    }
}
