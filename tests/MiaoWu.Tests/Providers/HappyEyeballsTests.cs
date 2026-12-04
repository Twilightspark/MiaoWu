using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Infrastructure.Providers;
using Xunit;

namespace MiaoWu.Tests.Providers
{
    /// <summary>
    /// 传输层 IPv6 黑洞修复：地址排序、CONNECT 解析、回环隧道字节对拷与代理选择。
    /// </summary>
    public sealed class HappyEyeballsTests
    {
        [Fact]
        public void PlanInterleavesFamiliesStartingWithDnsFirst()
        {
            var v6a = IPAddress.Parse("2606:4700::6812:a42");
            var v6b = IPAddress.Parse("2606:4700::6812:b42");
            var v4a = IPAddress.Parse("104.18.10.66");
            var v4b = IPAddress.Parse("104.18.11.66");

            IReadOnlyList<IPAddress> plan = HappyEyeballs.Plan(new[] { v6a, v6b, v4a, v4b });

            Assert.Equal(new[] { v6a, v4a, v6b, v4b }, plan);
        }

        [Fact]
        public void PlanDeduplicatesAndKeepsSingleFamilyOrder()
        {
            var v4a = IPAddress.Parse("104.18.10.66");
            var v4b = IPAddress.Parse("104.18.11.66");

            IReadOnlyList<IPAddress> plan = HappyEyeballs.Plan(new[] { v4a, v4a, v4b });

            Assert.Equal(new[] { v4a, v4b }, plan);
        }

        [Fact]
        public async Task ConnectFailsFastWhenEveryCandidateIsRefused()
        {
            int closedPort = ReserveClosedPort();

            await Assert.ThrowsAsync<IOException>(() => HappyEyeballs.ConnectAsync(
                new[] { IPAddress.Loopback },
                closedPort,
                TimeSpan.FromMilliseconds(20),
                TimeSpan.FromSeconds(3),
                CancellationToken.None));
        }

        [Fact]
        public async Task ConnectSucceedsForListeningEndpoint()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                using (TcpClient client = await HappyEyeballs.ConnectAsync(
                    new[] { IPAddress.Loopback },
                    port,
                    TimeSpan.FromMilliseconds(20),
                    TimeSpan.FromSeconds(3),
                    CancellationToken.None))
                {
                    Assert.True(client.Connected);
                }
            }
            finally
            {
                listener.Stop();
            }
        }

        [Theory]
        [InlineData("CONNECT example.com:443 HTTP/1.1", "example.com", 443)]
        [InlineData("CONNECT 104.18.10.66:8443 HTTP/1.0", "104.18.10.66", 8443)]
        [InlineData("CONNECT [2606:4700::6812:a42]:443 HTTP/1.1", "2606:4700::6812:a42", 443)]
        public void ParsesConnectRequest(string header, string host, int port)
        {
            string parsedHost;
            int parsedPort;

            Assert.True(LoopbackTunnel.TryParseConnect(header, out parsedHost, out parsedPort));
            Assert.Equal(host, parsedHost);
            Assert.Equal(port, parsedPort);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("GET / HTTP/1.1")]
        [InlineData("CONNECT example.com HTTP/1.1")]
        [InlineData("CONNECT example.com:0 HTTP/1.1")]
        [InlineData("CONNECT example.com:70000 HTTP/1.1")]
        [InlineData("CONNECT bad host:443 HTTP/1.1")]
        [InlineData("CONNECT bad\r\nhost:443 HTTP/1.1")]
        public void RejectsMalformedConnectRequest(string header)
        {
            string host;
            int port;

            Assert.False(LoopbackTunnel.TryParseConnect(header, out host, out port));
        }

        [Fact]
        public async Task TunnelForwardsBytes()
        {
            var target = new TcpListener(IPAddress.Loopback, 0);
            target.Start();
            int targetPort = ((IPEndPoint)target.LocalEndpoint).Port;
            Task echo = Task.Run(async () =>
            {
                using (TcpClient accepted = await target.AcceptTcpClientAsync())
                {
                    NetworkStream stream = accepted.GetStream();
                    var buffer = new byte[8];
                    int read = await stream.ReadAsync(buffer, 0, buffer.Length);
                    await stream.WriteAsync(buffer, 0, read);
                }
            });

            try
            {
                using (LoopbackTunnel tunnel = LoopbackTunnel.Start())
                using (var client = new TcpClient())
                {
                    await client.ConnectAsync(IPAddress.Loopback, tunnel.Address.Port);
                    NetworkStream stream = client.GetStream();
                    byte[] connect = Encoding.ASCII.GetBytes(
                        "CONNECT 127.0.0.1:" + targetPort + " HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n");
                    await stream.WriteAsync(connect, 0, connect.Length);

                    string response = await ReadHeaderAsync(stream);
                    Assert.StartsWith("HTTP/1.1 200", response);

                    byte[] payload = Encoding.ASCII.GetBytes("ping");
                    await stream.WriteAsync(payload, 0, payload.Length);

                    var echoed = new byte[payload.Length];
                    int total = 0;
                    while (total < echoed.Length)
                    {
                        int read = await stream.ReadAsync(echoed, total, echoed.Length - total);
                        if (read <= 0)
                        {
                            break;
                        }

                        total += read;
                    }

                    Assert.Equal(payload.Length, total);
                    Assert.Equal("ping", Encoding.ASCII.GetString(echoed));
                }
            }
            finally
            {
                target.Stop();
                await echo;
            }
        }

        [Fact]
        public void ProxyRoutesHttpsThroughTunnelAndLeavesHttpDirect()
        {
            using (var proxy = new LoopbackTunnelProxy(null))
            {
                var https = new Uri("https://opencode.ai/inference/go/v1");
                Uri routed = proxy.GetProxy(https);
                Assert.NotEqual(https, routed);
                Assert.Equal(Uri.UriSchemeHttp, routed.Scheme);
                Assert.Equal("127.0.0.1", routed.Host);
                Assert.False(proxy.IsBypassed(https));

                var http = new Uri("http://opencode.ai/");
                Assert.Equal(http, proxy.GetProxy(http));
                Assert.True(proxy.IsBypassed(http));

                var local = new Uri("https://127.0.0.1:8443/");
                Assert.Equal(local, proxy.GetProxy(local));
                Assert.True(proxy.IsBypassed(local));
            }
        }

        [Fact]
        public void ManualProxyWinsOverTunnel()
        {
            using (var proxy = new LoopbackTunnelProxy(new WebProxy("http://127.0.0.1:7897")))
            {
                Uri routed = proxy.GetProxy(new Uri("https://opencode.ai/"));

                Assert.Equal("127.0.0.1", routed.Host);
                Assert.Equal(7897, routed.Port);
                Assert.False(proxy.HasTunnel);
            }
        }

        private static int ReserveClosedPort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private static async Task<string> ReadHeaderAsync(NetworkStream stream)
        {
            var buffer = new byte[1024];
            int length = 0;
            while (length < buffer.Length)
            {
                int read = await stream.ReadAsync(buffer, length, buffer.Length - length);
                if (read <= 0)
                {
                    break;
                }

                length += read;
                string text = Encoding.ASCII.GetString(buffer, 0, length);
                int end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (end >= 0)
                {
                    return text.Substring(0, end);
                }
            }

            return Encoding.ASCII.GetString(buffer, 0, length);
        }
    }
}
