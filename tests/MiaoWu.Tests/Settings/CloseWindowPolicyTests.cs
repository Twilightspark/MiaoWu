using MiaoWu.Core.Settings;
using Xunit;

namespace MiaoWu.Tests.Settings
{
    public sealed class CloseWindowPolicyTests
    {
        [Fact]
        public void AskAndExitIgnoreTrayAvailability()
        {
            Assert.Equal(
                CloseWindowDisposition.Ask,
                CloseWindowPolicy.Resolve(CloseWindowAction.Ask, true));
            Assert.Equal(
                CloseWindowDisposition.Ask,
                CloseWindowPolicy.Resolve(CloseWindowAction.Ask, false));
            Assert.Equal(
                CloseWindowDisposition.Exit,
                CloseWindowPolicy.Resolve(CloseWindowAction.Exit, true));
            Assert.Equal(
                CloseWindowDisposition.Exit,
                CloseWindowPolicy.Resolve(CloseWindowAction.Exit, false));
        }

        [Fact]
        public void MinimizeUsesTrayAndFallsBackToTaskbar()
        {
            Assert.Equal(
                CloseWindowDisposition.HideToTray,
                CloseWindowPolicy.Resolve(CloseWindowAction.MinimizeToTray, true));
            Assert.Equal(
                CloseWindowDisposition.MinimizeToTaskbar,
                CloseWindowPolicy.Resolve(CloseWindowAction.MinimizeToTray, false));
        }
    }
}
