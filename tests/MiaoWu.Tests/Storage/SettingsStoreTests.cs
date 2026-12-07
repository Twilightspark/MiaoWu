using System;
using System.Collections.Generic;
using System.IO;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.Documents;
using MiaoWu.Core.Settings;
using MiaoWu.Infrastructure.Json;
using MiaoWu.Infrastructure.Storage;
using Xunit;

namespace MiaoWu.Tests.Storage
{
    public sealed class SettingsStoreTests : IDisposable
    {
        private readonly string _directory;
        private readonly string _path;

        public SettingsStoreTests()
        {
            _directory = Path.Combine(Path.GetTempPath(), "miaowu-settings-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
            _path = Path.Combine(_directory, "settings.json");
        }

        public void Dispose()
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, true);
            }
        }

        [Fact]
        public void MissingFileReturnsDefaults()
        {
            var store = new SettingsStore(_path);

            AppSettings settings = store.Load();

            Assert.Equal(AppSettings.CurrentSchemaVersion, settings.SchemaVersion);
            Assert.Equal(1440, settings.Ui.WindowWidth);
            Assert.False(settings.Ui.WindowPlacementSaved);
            Assert.Empty(settings.Ui.OpenTabs);
            Assert.True(settings.FirstLaunch);
        }

        [Fact]
        public void FirstLaunchRoundTripsAndSyncsLegacyFlag()
        {
            var store = new SettingsStore(_path);
            AppSettings settings = store.Load();
            settings.FirstLaunch = false;

            store.Save(settings);

            JsonValue root = JsonParser.Parse(File.ReadAllText(_path));
            Assert.False(root.Get("firstLaunch").AsBoolean());
            Assert.True(root.Get("agent").Get("onboardingCompleted").AsBoolean());

            AppSettings reloaded = new SettingsStore(_path).Load();
            Assert.False(reloaded.FirstLaunch);
            Assert.True(reloaded.Agent.OnboardingCompleted);
        }

        [Fact]
        public void LegacyOnboardingCompletedMapsToFirstLaunchFalse()
        {
            File.WriteAllText(
                _path,
                "{\"schemaVersion\":1,\"agent\":{\"onboardingCompleted\":true}}");

            AppSettings settings = new SettingsStore(_path).Load();

            Assert.False(settings.FirstLaunch);
            Assert.True(settings.Agent.OnboardingCompleted);
        }

        [Fact]
        public void RoundTripsUiSettingsAndTabs()
        {
            var store = new SettingsStore(_path);
            AppSettings settings = store.Load();
            settings.Ui.WindowWidth = 1280;
            settings.Ui.WindowHeight = 800;
            settings.Ui.RightPaneWidth = 460;
            settings.Ui.WindowPlacementSaved = true;
            settings.Ui.WindowMaximized = true;
            settings.Ui.ActiveWorkspaceId = "w1";
            settings.Ui.SelectedTabId = "tab-diff";
            settings.Ui.OpenTabs = new List<DocumentTab>
            {
                DocumentTab.CreateStatic(DocumentTabKind.Diff, "diff", "tab-diff"),
                DocumentTab.CreateFile(@"C:\work\README.md", "README.md")
            };
            settings.Ui.OpenTabs[1].ScrollOffset = 120;

            store.Save(settings);

            var reloaded = new SettingsStore(_path).Load();
            Assert.Equal(1280, reloaded.Ui.WindowWidth);
            Assert.Equal(800, reloaded.Ui.WindowHeight);
            Assert.Equal(460, reloaded.Ui.RightPaneWidth);
            Assert.True(reloaded.Ui.WindowPlacementSaved);
            Assert.True(reloaded.Ui.WindowMaximized);
            Assert.Equal("w1", reloaded.Ui.ActiveWorkspaceId);
            Assert.Equal("tab-diff", reloaded.Ui.SelectedTabId);
            Assert.Equal(2, reloaded.Ui.OpenTabs.Count);
            Assert.Equal(DocumentTabKind.Diff, reloaded.Ui.OpenTabs[0].Kind);
            Assert.Equal(120, reloaded.Ui.OpenTabs[1].ScrollOffset);
        }

        [Fact]
        public void LegacyWindowSizeWithoutFlagIsTreatedAsSaved()
        {
            File.WriteAllText(
                _path,
                "{\"schemaVersion\":1,\"ui\":{\"windowWidth\":1280,\"windowHeight\":800}}");

            AppSettings settings = new SettingsStore(_path).Load();

            Assert.Equal(1280, settings.Ui.WindowWidth);
            Assert.Equal(800, settings.Ui.WindowHeight);
            Assert.True(settings.Ui.WindowPlacementSaved);
        }

        [Fact]
        public void ExplicitUnsavedWindowSizeIsRespected()
        {
            File.WriteAllText(
                _path,
                "{\"schemaVersion\":1,\"ui\":{\"windowWidth\":1280,\"windowHeight\":800,\"windowPlacementSaved\":false}}");

            AppSettings settings = new SettingsStore(_path).Load();

            Assert.False(settings.Ui.WindowPlacementSaved);
        }

        [Fact]
        public void PreservesUnknownFields()
        {
            File.WriteAllText(
                _path,
                "{\"schemaVersion\":1,\"theme\":\"dark\",\"ui\":{\"windowWidth\":1300,\"futureFlag\":true,\"nested\":{\"a\":1}}}");

            var store = new SettingsStore(_path);
            AppSettings settings = store.Load();
            Assert.Equal(1300, settings.Ui.WindowWidth);

            settings.Ui.RightPaneWidth = 500;
            store.Save(settings);

            JsonValue root = JsonParser.Parse(File.ReadAllText(_path));
            Assert.Equal("dark", root.Get("theme").AsString());
            Assert.True(root.Get("ui").Get("futureFlag").AsBoolean());
            Assert.Equal(1, root.Get("ui").Get("nested").Get("a").AsInt());
            Assert.Equal(500, root.Get("ui").Get("rightPaneWidth").AsDouble());

            // 写而不读的旧字段不再回写：左栏固定 280、右栏启动总是收起、主题没有消费者；
            // 语言现在有消费者（系统语言 / 通知语言），所以会写回 ui.language。
            Assert.Null(root.Get("ui").Get("leftPaneWidth"));
            Assert.Null(root.Get("ui").Get("rightPaneCollapsed"));
            Assert.Null(root.Get("ui").Get("theme"));
            Assert.Equal("zh", root.Get("ui").Get("language").AsString());
        }

        [Fact]
        public void CorruptFileFallsBackToDefaultsAndKeepsBackup()
        {
            File.WriteAllText(_path, "{ broken json ");

            AppSettings settings = new SettingsStore(_path).Load();

            Assert.Equal(1440, settings.Ui.WindowWidth);
            Assert.False(File.Exists(_path));
            Assert.NotEmpty(Directory.GetFiles(_directory, "settings.json.corrupt-*"));
        }

        [Fact]
        public void NewerSchemaIsNotDowngraded()
        {
            File.WriteAllText(_path, "{\"schemaVersion\":99,\"ui\":{\"windowWidth\":1000}}");

            AppSettings settings = new SettingsStore(_path).Load();

            Assert.Equal(1440, settings.Ui.WindowWidth);
            Assert.NotEmpty(Directory.GetFiles(_directory, "settings.json.unsupported-*"));
        }

        [Fact]
        public void SaveIsAtomicAndLeavesNoTempFile()
        {
            var store = new SettingsStore(_path);
            store.Save(new AppSettings());
            store.Save(new AppSettings());

            Assert.True(File.Exists(_path));
            Assert.Empty(Directory.GetFiles(_directory, "*.tmp-*"));
        }

        [Fact]
        public void CloseActionDefaultsToAsk()
        {
            AppSettings settings = new SettingsStore(_path).Load();

            Assert.Equal(CloseWindowAction.Ask, settings.Agent.CloseAction);
        }

        [Fact]
        public void CloseActionRoundTripsThroughConfig()
        {
            var store = new SettingsStore(_path);
            AppSettings settings = store.Load();
            settings.Agent.CloseAction = CloseWindowAction.MinimizeToTray;
            store.Save(settings);

            JsonValue root = JsonParser.Parse(File.ReadAllText(_path));
            Assert.Equal("minimizeToTray", root.Get("agent").Get("closeAction").AsString());
            Assert.Equal(
                CloseWindowAction.MinimizeToTray,
                new SettingsStore(_path).Load().Agent.CloseAction);

            settings.Agent.CloseAction = CloseWindowAction.Exit;
            store.Save(settings);
            Assert.Equal(CloseWindowAction.Exit, new SettingsStore(_path).Load().Agent.CloseAction);
        }

        [Fact]
        public void ApprovalPolicyDefaultsToAsk()
        {
            AppSettings settings = new SettingsStore(_path).Load();

            Assert.Equal(ToolApprovalPolicy.Ask, settings.Agent.ApprovalPolicy);
        }

        [Fact]
        public void ApprovalPolicyRoundTripsThroughConfig()
        {
            var store = new SettingsStore(_path);
            AppSettings settings = store.Load();
            settings.Agent.ApprovalPolicy = ToolApprovalPolicy.Never;
            store.Save(settings);

            JsonValue root = JsonParser.Parse(File.ReadAllText(_path));
            Assert.Equal("never", root.Get("agent").Get("approvalPolicy").AsString());
            Assert.Equal(
                ToolApprovalPolicy.Never,
                new SettingsStore(_path).Load().Agent.ApprovalPolicy);

            settings.Agent.ApprovalPolicy = ToolApprovalPolicy.Ask;
            store.Save(settings);
            Assert.Equal(ToolApprovalPolicy.Ask, new SettingsStore(_path).Load().Agent.ApprovalPolicy);
        }

        [Fact]
        public void UnknownApprovalPolicyFallsBackToAsk()
        {
            File.WriteAllText(
                _path,
                "{\"schemaVersion\":1,\"agent\":{\"approvalPolicy\":\"sometimes\"}}");

            Assert.Equal(
                ToolApprovalPolicy.Ask,
                new SettingsStore(_path).Load().Agent.ApprovalPolicy);
        }

        [Fact]
        public void SystemLanguageDefaultsToChineseAndRoundTrips()
        {
            var store = new SettingsStore(_path);
            AppSettings settings = store.Load();
            Assert.Equal(UiLanguage.Chinese, settings.Ui.Language);
            Assert.Equal(UiLanguage.Chinese, settings.Agent.Subagents.NoticeLocale);

            settings.Ui.Language = UiLanguage.English;
            settings.Agent.Subagents.NoticeLocale = UiLanguage.English;
            store.Save(settings);

            AppSettings loaded = new SettingsStore(_path).Load();
            Assert.Equal(UiLanguage.English, loaded.Ui.Language);
            Assert.Equal(UiLanguage.English, loaded.Agent.Subagents.NoticeLocale);

            // 非法语言值回落中文，通知语言由 Normalize 跟着系统语言走。
            File.WriteAllText(_path, "{\"schemaVersion\":1,\"ui\":{\"language\":\"klingon\"}}");
            AppSettings repaired = UiSettingsPolicy.Normalize(
                new SettingsStore(_path).Load(),
                new UiLimits());
            Assert.Equal(UiLanguage.Chinese, repaired.Ui.Language);
            Assert.Equal(UiLanguage.Chinese, repaired.Agent.Subagents.NoticeLocale);
        }

        [Fact]
        public void MaterialRoundTripsAsConfigValue()
        {
            var store = new SettingsStore(_path);
            AppSettings settings = store.Load();
            Assert.True(string.IsNullOrEmpty(settings.Ui.Material));

            settings.Ui.Material = "mist";
            store.Save(settings);
            Assert.Equal("mist", new SettingsStore(_path).Load().Ui.Material);

            settings.Ui.Material = "acrylic";
            store.Save(settings);
            Assert.Equal(string.Empty, new SettingsStore(_path).Load().Ui.Material);
        }

        [Fact]
        public void ExploreExpandedDefaultsOnAndRoundTrips()
        {
            var store = new SettingsStore(_path);
            AppSettings settings = store.Load();
            Assert.True(settings.Agent.ExploreExpanded);

            settings.Agent.ExploreExpanded = false;
            store.Save(settings);

            JsonValue root = JsonParser.Parse(File.ReadAllText(_path));
            Assert.False(root.Get("agent").Get("exploreExpanded").AsBoolean(true));
            Assert.False(new SettingsStore(_path).Load().Agent.ExploreExpanded);

            File.WriteAllText(_path, "{\"schemaVersion\":1,\"agent\":{}}");
            Assert.True(new SettingsStore(_path).Load().Agent.ExploreExpanded);
        }

        [Fact]
        public void GoalAutoContinueDefaultsOnAndRoundTrips()
        {
            var store = new SettingsStore(_path);
            AppSettings settings = store.Load();
            Assert.True(settings.Agent.GoalAutoContinue);

            settings.Agent.GoalAutoContinue = false;
            store.Save(settings);

            JsonValue root = JsonParser.Parse(File.ReadAllText(_path));
            Assert.False(root.Get("agent").Get("goalAutoContinue").AsBoolean(true));
            Assert.False(new SettingsStore(_path).Load().Agent.GoalAutoContinue);

            File.WriteAllText(_path, "{\"schemaVersion\":1,\"agent\":{}}");
            Assert.True(new SettingsStore(_path).Load().Agent.GoalAutoContinue);
        }

        [Fact]
        public void AutoUpdateDefaultsOnAndRoundTrips()
        {
            var store = new SettingsStore(_path);
            AppSettings settings = store.Load();
            Assert.True(settings.Agent.AutoUpdate);

            settings.Agent.AutoUpdate = false;
            store.Save(settings);

            JsonValue root = JsonParser.Parse(File.ReadAllText(_path));
            Assert.False(root.Get("agent").Get("autoUpdate").AsBoolean(true));
            Assert.False(new SettingsStore(_path).Load().Agent.AutoUpdate);

            // 旧配置没有 autoUpdate：按默认值开启。
            File.WriteAllText(_path, "{\"schemaVersion\":1,\"agent\":{}}");
            Assert.True(new SettingsStore(_path).Load().Agent.AutoUpdate);
        }

        [Fact]
        public void MirrorUrlDefaultsEmptyAndRoundTrips()
        {
            var store = new SettingsStore(_path);
            AppSettings settings = store.Load();
            Assert.Equal(string.Empty, settings.Agent.MirrorUrl);

            settings.Agent.MirrorUrl = "https://gitee.com/bloodreed/MiaoWu/";
            store.Save(settings);

            // 末尾斜杠不进入配置文件；读取时归一。
            JsonValue root = JsonParser.Parse(File.ReadAllText(_path));
            Assert.Equal(
                "https://gitee.com/bloodreed/MiaoWu",
                root.Get("agent").Get("mirrorUrl").AsString());
            Assert.Equal(
                "https://gitee.com/bloodreed/MiaoWu",
                new SettingsStore(_path).Load().Agent.MirrorUrl);

            // 配置写坏了（非 HTTPS）就当没配，由 ReleaseSources 用内置默认值。
            File.WriteAllText(
                _path,
                "{\"schemaVersion\":1,\"agent\":{\"mirrorUrl\":\"http://gitee.com/x/y\"}}");
            Assert.Equal(string.Empty, new SettingsStore(_path).Load().Agent.MirrorUrl);
        }

        [Fact]
        public void ContextSettingsRoundTripAndNormalize()
        {
            var store = new SettingsStore(_path);
            AppSettings settings = store.Load();
            Assert.True(settings.Agent.Context.TimeContextEnabled);
            Assert.Equal(10, settings.Agent.Context.TimeContextIntervalMinutes);
            Assert.Equal(40, settings.Agent.Context.ReminderPercent);
            Assert.Equal(55, settings.Agent.Context.AutoCompactPercent);
            Assert.Equal(20000, settings.Agent.Context.RecentBudgetTokens);

            settings.Agent.Context.TimeContextIntervalMinutes = 0;
            settings.Agent.Context.ReminderPercent = 70;
            settings.Agent.Context.AutoCompactPercent = 60;
            settings.Agent.Context.RecentBudgetTokens = 32000;
            settings.Agent.Context.SummaryTokenLimit = 12000;
            store.Save(settings);

            ContextSettings loaded = new SettingsStore(_path).Load().Agent.Context;
            Assert.Equal(0, loaded.TimeContextIntervalMinutes);
            Assert.Equal(32000, loaded.RecentBudgetTokens);
            Assert.Equal(12000, loaded.SummaryTokenLimit);

            // 自动压缩线不得低于提醒线；越界的窗口预算按默认值修复。
            Assert.Equal(70, loaded.AutoCompactPercent);

            File.WriteAllText(
                _path,
                "{\"schemaVersion\":1,\"agent\":{\"context\":{\"recentBudgetTokens\":1,"
                + "\"summaryTokenLimit\":999999,\"autoCompactPercent\":10,\"reminderPercent\":60}}}");
            ContextSettings repaired = new SettingsStore(_path).Load().Agent.Context;
            Assert.Equal(60, repaired.AutoCompactPercent);
            Assert.Equal(20000, repaired.RecentBudgetTokens);
            Assert.Equal(8192, repaired.SummaryTokenLimit);
            Assert.Equal(60, repaired.ReminderPercent);
        }

        [Fact]
        public void UnknownCloseActionFallsBackToAsk()
        {
            File.WriteAllText(
                _path,
                "{\"schemaVersion\":1,\"agent\":{\"closeAction\":\"bogus\"}}");

            AppSettings settings = new SettingsStore(_path).Load();

            Assert.Equal(CloseWindowAction.Ask, settings.Agent.CloseAction);
        }

        [Fact]
        public void LegacyKeepRunningInTrayFalseMigratesToExit()
        {
            File.WriteAllText(
                _path,
                "{\"schemaVersion\":1,\"agent\":{\"keepRunningInTray\":false}}");

            AppSettings settings = new SettingsStore(_path).Load();

            Assert.Equal(CloseWindowAction.Exit, settings.Agent.CloseAction);
        }

        [Fact]
        public void LegacyKeepRunningInTrayTrueMigratesToAsk()
        {
            File.WriteAllText(
                _path,
                "{\"schemaVersion\":1,\"agent\":{\"keepRunningInTray\":true}}");

            AppSettings settings = new SettingsStore(_path).Load();

            Assert.Equal(CloseWindowAction.Ask, settings.Agent.CloseAction);
        }

        [Fact]
        public void ExplicitCloseActionWinsOverLegacyFlag()
        {
            File.WriteAllText(
                _path,
                "{\"schemaVersion\":1,\"agent\":{\"closeAction\":\"ask\",\"keepRunningInTray\":false}}");

            AppSettings settings = new SettingsStore(_path).Load();

            Assert.Equal(CloseWindowAction.Ask, settings.Agent.CloseAction);
        }
    }
}
