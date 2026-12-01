using System;
using MiaoWu.Core.Abstractions;

namespace MiaoWu.Tests.TestSupport
{
    /// <summary>版本 / 调度测试用的可推进时钟。</summary>
    internal sealed class TestClock : IClock
    {
        public TestClock(DateTimeOffset start)
        {
            UtcNow = start;
        }

        public DateTimeOffset UtcNow { get; set; }

        public void Advance(TimeSpan delta)
        {
            UtcNow += delta;
        }
    }
}
