using System;
using System.IO;
using MiaoWu.Core.ComputerUse;
using MiaoWu.Core.Settings;
using MiaoWu.Infrastructure.Storage;
using Xunit;

namespace MiaoWu.Tests.ComputerUse
{
    public sealed class ComputerUseSettingsStoreTests
    {
        [Fact]
        public void ConfigRoundTripsComputerUseSection()
        {
            string directory = Path.Combine(Path.GetTempPath(), "miaowu-cu-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                string path = Path.Combine(directory, "config.json");
                var store = new SettingsStore(path);
                var settings = new AppSettings();
                settings.Agent.ComputerUse.Enabled = true;
                settings.Agent.ComputerUse.InputMode = ComputerUseSettings.AskForeground;
                settings.Agent.ComputerUse.ScreenshotLongEdge = 1080;
                settings.Agent.ComputerUse.RetentionHours = 0;
                settings.Agent.ComputerUse.MaxActionsPerTurn = 7;
                settings.Agent.ComputerUse.ExtraBlockedApps.Add("bank.exe");
                store.Save(settings);

                AppSettings loaded = new SettingsStore(path).Load();
                Assert.True(loaded.Agent.ComputerUse.Enabled);
                Assert.Equal(ComputerUseSettings.AskForeground, loaded.Agent.ComputerUse.InputMode);
                Assert.Equal(1080, loaded.Agent.ComputerUse.ScreenshotLongEdge);
                Assert.Equal(0, loaded.Agent.ComputerUse.RetentionHours);
                Assert.Equal(7, loaded.Agent.ComputerUse.MaxActionsPerTurn);
                Assert.Contains("bank.exe", loaded.Agent.ComputerUse.ExtraBlockedApps);
            }
            finally
            {
                try
                {
                    Directory.Delete(directory, true);
                }
                catch (Exception)
                {
                }
            }
        }
    }
}
