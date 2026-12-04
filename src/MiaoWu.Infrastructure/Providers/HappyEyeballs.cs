using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace MiaoWu.Infrastructure.Providers
{
    /// <summary>
    /// Happy Eyeballs 连接：按 DNS 顺序把 IPv4 / IPv6 交错排开，每个候选地址错开
    /// 250 ms 启动，谁先连上就用谁。.NET Framework 的 HttpClient/HttpWebRequest 只会
    /// 按返回顺序逐个连接，遇到被黑洞的 IPv6 会一直等到上层 20 秒超时，永远不会
    /// 回落到同一域名的 IPv4 地址；这里不改变 DNS 结果，只是不再让一个坏地址拖死全部。
    /// </summary>
    internal static class HappyEyeballs
    {
        /// <summary>相邻候选地址的启动间隔（RFC 8305 的经验值）。</summary>
        internal static readonly TimeSpan DefaultStagger = TimeSpan.FromMilliseconds(250);

        /// <summary>一整次连接（含所有候选）的总预算。</summary>
        internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

        /// <summary>
        /// 把 DNS 返回的地址整理成尝试顺序：先去重，再按第一个地址的协议族交替
        /// 排列 IPv4 / IPv6，保证第二个协议族不会排在几十个同族地址之后。
        /// </summary>
        internal static IReadOnlyList<IPAddress> Plan(IPAddress[] addresses)
        {
            var result = new List<IPAddress>();
            if (addresses == null || addresses.Length == 0)
            {
                return result;
            }

            var v4 = new List<IPAddress>();
            var v6 = new List<IPAddress>();
            var other = new List<IPAddress>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool firstIsV6 = false;
            bool firstSeen = false;

            foreach (IPAddress address in addresses)
            {
                if (address == null)
                {
                    continue;
                }

                string key = address.ToString();
                if (!seen.Add(key))
                {
                    continue;
                }

                if (!firstSeen)
                {
                    firstIsV6 = address.AddressFamily == AddressFamily.InterNetworkV6;
                    firstSeen = true;
                }

                if (address.AddressFamily == AddressFamily.InterNetwork)
                {
                    v4.Add(address);
                }
                else if (address.AddressFamily == AddressFamily.InterNetworkV6)
                {
                    v6.Add(address);
                }
                else
                {
                    other.Add(address);
                }
            }

            bool takeV6 = firstIsV6 && v6.Count > 0;
            int i4 = 0;
            int i6 = 0;
            while (i4 < v4.Count || i6 < v6.Count)
            {
                if (takeV6 && i6 < v6.Count)
                {
                    result.Add(v6[i6++]);
                }
                else if (!takeV6 && i4 < v4.Count)
                {
                    result.Add(v4[i4++]);
                }
                else if (i6 < v6.Count)
                {
                    result.Add(v6[i6++]);
                }
                else
                {
                    result.Add(v4[i4++]);
                }

                takeV6 = !takeV6;
            }

            result.AddRange(other);
            return result;
        }

        /// <summary>
        /// 从候选地址里竞速连出一个 <see cref="TcpClient"/>。任何一次尝试失败只影响
        /// 自己，先成功的那个胜出，其余尝试的 socket 立即释放。
        /// </summary>
        internal static async Task<TcpClient> ConnectAsync(
            IReadOnlyList<IPAddress> addresses,
            int port,
            TimeSpan stagger,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            if (addresses == null || addresses.Count == 0)
            {
                throw new IOException("域名没有解析出可用的 IP 地址。");
            }

            if (port <= 0 || port > 65535)
            {
                throw new ArgumentOutOfRangeException(nameof(port));
            }

            if (stagger <= TimeSpan.Zero)
            {
                stagger = DefaultStagger;
            }

            if (timeout <= TimeSpan.Zero)
            {
                timeout = DefaultTimeout;
            }

            var attempts = new List<Attempt>(addresses.Count);
            var pending = new List<Task<bool>>(addresses.Count);
            Task timeoutTask = Task.Delay(timeout, cancellationToken);
            try
            {
                for (int index = 0; index < addresses.Count; index++)
                {
                    var client = new TcpClient(addresses[index].AddressFamily);
                    var attempt = new Attempt(client);
                    attempt.Task = ConnectOneAsync(
                        attempt,
                        addresses[index],
                        port,
                        TimeSpan.FromMilliseconds(stagger.TotalMilliseconds * index));
                    attempts.Add(attempt);
                    pending.Add(attempt.Task);
                }

                while (pending.Count > 0)
                {
                    var candidates = new List<Task>(pending.Count + 1);
                    candidates.AddRange(pending);
                    candidates.Add(timeoutTask);
                    Task finished = await Task.WhenAny(candidates).ConfigureAwait(false);

                    if (ReferenceEquals(finished, timeoutTask))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        throw new TimeoutException("连接目标地址超时。");
                    }

                    pending.Remove((Task<bool>)finished);
                    if (!await ((Task<bool>)finished).ConfigureAwait(false))
                    {
                        continue;
                    }

                    Attempt winner = null;
                    foreach (Attempt attempt in attempts)
                    {
                        if (ReferenceEquals(attempt.Task, finished))
                        {
                            winner = attempt;
                            break;
                        }
                    }

                    if (winner == null)
                    {
                        continue;
                    }

                    foreach (Attempt attempt in attempts)
                    {
                        if (!ReferenceEquals(attempt, winner))
                        {
                            attempt.Abandon();
                        }
                    }

                    return winner.Client;
                }

                throw new IOException("所有候选地址都无法连接。");
            }
            catch
            {
                foreach (Attempt attempt in attempts)
                {
                    attempt.Abandon();
                }

                throw;
            }
        }

        private static async Task<bool> ConnectOneAsync(
            Attempt attempt,
            IPAddress address,
            int port,
            TimeSpan delay)
        {
            try
            {
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay).ConfigureAwait(false);
                }

                if (attempt.Abandoned)
                {
                    return false;
                }

                await attempt.Client.ConnectAsync(address, port).ConfigureAwait(false);
                return !attempt.Abandoned;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private sealed class Attempt
        {
            internal Attempt(TcpClient client)
            {
                Client = client;
            }

            internal TcpClient Client { get; private set; }

            internal Task<bool> Task { get; set; }

            internal bool Abandoned { get; private set; }

            internal void Abandon()
            {
                Abandoned = true;
                try
                {
                    Client.Dispose();
                }
                catch (Exception)
                {
                }
            }
        }
    }
}
