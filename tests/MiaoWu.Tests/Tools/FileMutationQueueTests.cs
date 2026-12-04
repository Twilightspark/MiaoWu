using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Infrastructure.Tools;
using Xunit;

namespace MiaoWu.Tests.Tools
{
    /// <summary>
    /// 同路径写互斥：并行调度放开后，两个 write 可能同时改同一个文件，
    /// 状态校验必须落在锁内，所以队列本身要保证“同一路径一次只进一个”。
    /// </summary>
    public sealed class FileMutationQueueTests
    {
        [Fact]
        public async Task SamePathWaitsForTheCurrentWriter()
        {
            var queue = new FileMutationQueue();
            string path = Path.Combine(Path.GetTempPath(), "miaowu-lock", "same.txt");

            IDisposable first = queue.Enter(path, CancellationToken.None);
            Task<IDisposable> second = Task.Run(() => queue.Enter(path, CancellationToken.None));

            await Task.Delay(150);
            Assert.False(second.IsCompleted);

            first.Dispose();
            IDisposable secondLease = await second;
            Assert.True(second.IsCompleted);

            secondLease.Dispose();
        }

        [Fact]
        public void DifferentOrEmptyPathsDoNotQueue()
        {
            var queue = new FileMutationQueue();
            string root = Path.Combine(Path.GetTempPath(), "miaowu-lock");

            using (queue.Enter(Path.Combine(root, "a.txt"), CancellationToken.None))
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();

                // 另一个文件与空路径都不该被同一个 writer 挡住：拿锁必须立刻返回。
                using (queue.Enter(Path.Combine(root, "b.txt"), CancellationToken.None))
                using (queue.Enter(null, CancellationToken.None))
                {
                }

                watch.Stop();
                Assert.True(watch.ElapsedMilliseconds < 1000, "不同路径 / 空路径不该排队。");
            }
        }

        [Fact]
        public void CancelledWaitReleasesItsReference()
        {
            var queue = new FileMutationQueue();
            string path = Path.Combine(Path.GetTempPath(), "miaowu-lock", "cancel.txt");

            IDisposable first = queue.Enter(path, CancellationToken.None);
            using (var cts = new CancellationTokenSource())
            {
                cts.Cancel();
                Assert.Throws<OperationCanceledException>(() => queue.Enter(path, cts.Token));
            }

            first.Dispose();

            // 取消的等待者不能把条目留在字典里：清空后同路径仍能立刻进入。
            using (queue.Enter(path, CancellationToken.None))
            {
            }
        }
    }
}
