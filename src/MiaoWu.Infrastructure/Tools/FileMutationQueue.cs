using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace MiaoWu.Infrastructure.Tools
{
    /// <summary>
    /// 同路径写互斥：并行调度放开之后，两个 <c>write</c> / <c>edit</c> 可能同时改同一个文件。
    /// 审批阶段记下的 <c>StateToken</c> 只有在锁内重新读一次文件状态才有意义，所以写工具的顺序是
    /// “先解析路径 → 拿锁 → 重新读状态 → 校验 → 写入”。按规范化绝对路径分锁（Windows 不区分大小写），
    /// 引用归零即移除条目，字典不会随处理过的文件数无限增长。
    /// </summary>
    public sealed class FileMutationQueue
    {
        /// <summary>进程内共享实例：不同工具、不同会话写同一个文件也要排队。</summary>
        public static readonly FileMutationQueue Shared = new FileMutationQueue();

        private readonly Dictionary<string, Entry> _entries =
            new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

        private readonly object _gate = new object();

        /// <summary>
        /// 进入某个路径的写临界区，返回的租赁对象 Dispose 时释放。路径为空时不排队。
        /// 等待期间取消会抛 <see cref="OperationCanceledException"/>，且不会留下引用。
        /// </summary>
        public IDisposable Enter(string path, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return NoopLease.Instance;
            }

            string key = Normalize(path);
            Entry entry;
            lock (_gate)
            {
                if (!_entries.TryGetValue(key, out entry))
                {
                    entry = new Entry();
                    _entries[key] = entry;
                }

                entry.References++;
            }

            try
            {
                entry.Semaphore.Wait(cancellationToken);
            }
            catch
            {
                ReleaseReference(key, entry);
                throw;
            }

            return new Lease(this, key, entry);
        }

        /// <summary>把路径归一成字典键；归一失败时退回原字符串（仍按不区分大小写比较）。</summary>
        private static string Normalize(string path)
        {
            try
            {
                return Path.GetFullPath(path).TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar);
            }
            catch (Exception)
            {
                return path.Trim();
            }
        }

        private void ReleaseReference(string key, Entry entry)
        {
            lock (_gate)
            {
                entry.References--;
                if (entry.References <= 0)
                {
                    _entries.Remove(key);
                }
            }
        }

        private sealed class Entry
        {
            public readonly SemaphoreSlim Semaphore = new SemaphoreSlim(1, 1);

            /// <summary>持有者与等待者之和；归零才移除条目，避免删除正在等待的信号量。</summary>
            public int References;
        }

        private sealed class Lease : IDisposable
        {
            private readonly FileMutationQueue _owner;
            private readonly string _key;
            private readonly Entry _entry;
            private bool _disposed;

            public Lease(FileMutationQueue owner, string key, Entry entry)
            {
                _owner = owner;
                _key = key;
                _entry = entry;
            }

            public void Dispose()
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _entry.Semaphore.Release();
                _owner.ReleaseReference(_key, _entry);
            }
        }

        private sealed class NoopLease : IDisposable
        {
            public static readonly NoopLease Instance = new NoopLease();

            public void Dispose()
            {
            }
        }
    }
}
