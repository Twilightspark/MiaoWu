using System;
using System.Threading.Tasks;
using MiaoWu.Core.Versions;
using MiaoWu.Infrastructure.Versions;
using Xunit;

namespace MiaoWu.Tests.Versions
{
    public sealed class VersionSchedulerTests : IDisposable
    {
        private readonly VersionTestWorkspace _workspace = new VersionTestWorkspace();
        private readonly WorkspaceVersionService _service;
        private readonly VersionScheduler _scheduler;

        public VersionSchedulerTests()
        {
            _service = new WorkspaceVersionService(
                _workspace.Root,
                _workspace.Clock,
                null,
                () => _workspace.Settings);
            _scheduler = new VersionScheduler(
                _workspace.Root,
                _service,
                () => _workspace.Settings,
                _workspace.Clock);
        }

        public void Dispose()
        {
            _scheduler.Dispose();
            _workspace.Dispose();
        }

        [Fact]
        public void StartupTickCapturesFirstSnapshot()
        {
            _workspace.WriteFile("a.txt", "one");
            _scheduler.Start();

            _workspace.Clock.Advance(TimeSpan.FromSeconds(61));
            _scheduler.TickAsync().GetAwaiter().GetResult();

            Assert.Single(_service.ListAsync(10, default(System.Threading.CancellationToken)).Result);
        }

        [Fact]
        public void DisabledSettingsSkipCapture()
        {
            _workspace.Settings.Enabled = false;
            _workspace.WriteFile("a.txt", "one");
            _scheduler.Start();

            _workspace.Clock.Advance(TimeSpan.FromSeconds(61));
            _scheduler.TickAsync().GetAwaiter().GetResult();

            Assert.Empty(_service.ListAsync(10, default(System.Threading.CancellationToken)).Result);
        }

        [Fact]
        public void QuietPeriodDefersCaptureUntilChangesSettle()
        {
            _workspace.WriteFile("a.txt", "one");
            _scheduler.Start();
            _workspace.Clock.Advance(TimeSpan.FromSeconds(61));
            _scheduler.TickAsync().GetAwaiter().GetResult();
            int before = _service.ListAsync(10, default(System.Threading.CancellationToken)).Result.Count;

            _workspace.WriteFile("a.txt", "two");
            _scheduler.MarkDirty();
            _workspace.Clock.Advance(TimeSpan.FromSeconds(10));
            _scheduler.TickAsync().GetAwaiter().GetResult();
            Assert.Equal(before, _service.ListAsync(10, default(System.Threading.CancellationToken)).Result.Count);

            _workspace.Clock.Advance(TimeSpan.FromSeconds(60));
            _scheduler.TickAsync().GetAwaiter().GetResult();
            Assert.Equal(before + 1, _service.ListAsync(10, default(System.Threading.CancellationToken)).Result.Count);
        }

        [Fact]
        public void StopIsIdempotent()
        {
            _scheduler.Start();
            _scheduler.Stop();
            _scheduler.Stop();

            Assert.False(_scheduler.IsPaused);
        }
    }
}
