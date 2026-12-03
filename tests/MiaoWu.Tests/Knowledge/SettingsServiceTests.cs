using System;
using System.IO;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.Settings;
using MiaoWu.Infrastructure.Settings;
using MiaoWu.Infrastructure.Storage;
using MiaoWu.Infrastructure.Tools;
using Xunit;

namespace MiaoWu.Tests.Knowledge
{
    public sealed class SettingsServiceTests : IDisposable
    {
        private readonly string _directory;
        private readonly string _configPath;
        private readonly AppSettings _settings;
        private readonly SettingsStore _store;
        private readonly SettingsService _service;

        public SettingsServiceTests()
        {
            _directory = Path.Combine(Path.GetTempPath(), "miaowu-settings-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
            _configPath = Path.Combine(_directory, "config.json");
            _settings = new AppSettings();
            _store = new SettingsStore(_configPath);
            _store.Save(_settings);
            _service = new SettingsService(
                () => _settings,
                updated =>
                {
                    _settings.Agent = updated.Agent;
                    _settings.Ui = updated.Ui;
                    _store.Save(_settings);
                },
                _configPath,
                Path.Combine(_directory, "backups"),
                null);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_directory))
                {
                    Directory.Delete(_directory, true);
                }
            }
            catch (Exception)
            {
            }
        }

        [Fact]
        public void GetsMetadataAndSetsBooleanWithBackup()
        {
            SettingsGetResult get = _service.Get("agent.autoUpdate");
            Assert.Equal("agent.autoUpdate", get.Key);
            Assert.Equal("true", get.Value);
            Assert.Equal("bool", get.Type);
            Assert.False(get.RestartRequired);
            Assert.True(get.Writable);

            SettingsSetResult set = _service.Set("agent.autoUpdate", "false", null);
            Assert.True(set.Success, set.Message);
            Assert.False(_settings.Agent.AutoUpdate);
            Assert.NotNull(set.UpdatedAt);
            Assert.True(Directory.Exists(Path.Combine(_directory, "backups", "config")));
            Assert.NotEmpty(Directory.GetFiles(Path.Combine(_directory, "backups", "config")));

            Assert.Equal("false", _service.Get("agent.autoUpdate").Value);
        }

        [Fact]
        public void ValidatesRangeEnumAndReadOnlyKeys()
        {
            Assert.False(_service.Set("agent.maxParallelTools", "99", null).Success);
            Assert.Equal("settings_invalid_value", _service.Set("agent.maxParallelTools", "99", null).ErrorCode);
            Assert.Equal("settings_invalid_value", _service.Set("agent.approvalPolicy", "always", null).ErrorCode);
            Assert.Equal("settings_unknown_key", _service.Set("agent.nope", "1", null).ErrorCode);

            SettingsSetResult root = _service.Set("agent.knowledge.root", @"D:\other", null);
            Assert.False(root.Success);
            Assert.Equal("settings_denied", root.ErrorCode);
            Assert.Equal(string.Empty, _settings.Agent.Knowledge.Root);
        }

        [Fact]
        public void ConflictOnStaleUpdatedAtDoesNotWrite()
        {
            string updatedAt = _service.Get("agent.autoUpdate").UpdatedAt;
            Assert.True(_service.Set("agent.autoUpdate", "false", updatedAt).Success);
            System.Threading.Thread.Sleep(20);

            SettingsSetResult conflict = _service.Set("agent.autoUpdate", "true", updatedAt);
            Assert.False(conflict.Success);
            Assert.Equal("settings_conflict", conflict.ErrorCode);
            Assert.False(_settings.Agent.AutoUpdate);
        }

        [Fact]
        public void ToolsExposePreviewAndMaskAudit()
        {
            var tool = new SettingsSetTool(_service);
            var call = new ToolCall
            {
                Name = ToolNames.SettingsSet,
                ArgumentsJson = "{\"key\":\"agent.autoUpdate\",\"value\":\"false\"}"
            };
            ToolApprovalPreview preview = tool.Describe(call, new ToolContext());

            Assert.Equal("agent.autoUpdate", preview.Target);
            Assert.Contains("true", preview.Summary);
            Assert.Equal("key=agent.autoUpdate", ((IToolAuditRedactor)tool).GetAuditArguments(call, null));
            Assert.Equal(ToolRisk.High, tool.Risk);
            Assert.True(tool.RequiresApproval);

            var getTool = new SettingsGetTool(_service);
            ToolResult result = getTool.ExecuteAsync(
                new ToolCall { Name = ToolNames.SettingsGet, ArgumentsJson = "{\"key\":\"agent.knowledge.enabled\"}" },
                new ToolContext(),
                System.Threading.CancellationToken.None).GetAwaiter().GetResult();

            Assert.Equal(ToolResultStatus.Succeeded, result.Status);
            Assert.Contains("agent.knowledge.enabled", result.Content);
            Assert.Contains("true", result.Content);
        }
    }
}
