using System;
using System.IO;
using MiaoWu.Core.Settings;
using MiaoWu.Infrastructure.Storage;
using Xunit;

namespace MiaoWu.Tests.Versions
{
    public sealed class VersionsSettingsTests : IDisposable
    {
        private readonly string _directory;
        private readonly string _path;

        public VersionsSettingsTests()
        {
            _directory = Path.Combine(
                Path.GetTempPath(),
                "miaowu-settings-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
            _path = Path.Combine(_directory, "config.json");
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(_directory, true);
            }
            catch (Exception)
            {
            }
        }

        [Fact]
        public void MissingSegmentUsesEnabledDefaults()
        {
            File.WriteAllText(
                _path,
                "{\"schemaVersion\":1,\"firstLaunch\":false,\"agent\":{\"temperature\":0.5}}");

            AppSettings loaded = new SettingsStore(_path).Load();

            Assert.True(loaded.Agent.Versions.Enabled);
            Assert.True(loaded.Agent.Versions.CaptureOnTurnStart);
            Assert.Equal(10, loaded.Agent.Versions.IntervalMinutes);
            Assert.Equal(400, loaded.Agent.Versions.MaxSnapshots);
            Assert.Equal(2L * 1024 * 1024 * 1024, loaded.Agent.Versions.MaxBytes);
            Assert.Equal(16 * 1024 * 1024, loaded.Agent.Versions.MaxFileBytes);
            Assert.True(loaded.Agent.Versions.SensitiveExcludes);
            Assert.Empty(loaded.Agent.Versions.Excludes);
        }

        [Fact]
        public void SettingsRoundTrip()
        {
            var store = new SettingsStore(_path);
            AppSettings settings = new AppSettings();
            settings.Agent.Versions.Enabled = false;
            settings.Agent.Versions.IntervalMinutes = 30;
            settings.Agent.Versions.CaptureOnTurnStart = false;
            settings.Agent.Versions.MaxSnapshots = 800;
            settings.Agent.Versions.MaxBytes = 5L * 1024 * 1024 * 1024;
            settings.Agent.Versions.MaxFileBytes = 8 * 1024 * 1024;
            settings.Agent.Versions.SensitiveExcludes = false;
            settings.Agent.Versions.Excludes.Add("*.log");
            settings.Agent.Versions.Excludes.Add("build/**");

            store.Save(settings);
            AppSettings loaded = store.Load();

            Assert.False(loaded.Agent.Versions.Enabled);
            Assert.Equal(30, loaded.Agent.Versions.IntervalMinutes);
            Assert.False(loaded.Agent.Versions.CaptureOnTurnStart);
            Assert.Equal(800, loaded.Agent.Versions.MaxSnapshots);
            Assert.Equal(5L * 1024 * 1024 * 1024, loaded.Agent.Versions.MaxBytes);
            Assert.Equal(8 * 1024 * 1024, loaded.Agent.Versions.MaxFileBytes);
            Assert.False(loaded.Agent.Versions.SensitiveExcludes);
            Assert.Equal(new[] { "*.log", "build/**" }, loaded.Agent.Versions.Excludes);
        }

        [Fact]
        public void OutOfRangeValuesAreClamped()
        {
            File.WriteAllText(
                _path,
                "{\"schemaVersion\":1,\"firstLaunch\":false,\"agent\":{\"versions\":{"
                + "\"intervalMinutes\":1,\"maxSnapshots\":9999,\"maxBytes\":1,"
                + "\"maxFileBytes\":100}}}");

            WorkspaceVersionSettings versions = new SettingsStore(_path).Load().Agent.Versions;

            Assert.Equal(5, versions.IntervalMinutes);
            Assert.Equal(2000, versions.MaxSnapshots);
            Assert.Equal(256L * 1024 * 1024, versions.MaxBytes);
            Assert.Equal(1024 * 1024, versions.MaxFileBytes);
        }
    }
}
