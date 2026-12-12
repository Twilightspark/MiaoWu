using System;
using System.Collections.Generic;
using System.IO;
using MiaoWu.Core.Abstractions;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.Documents;
using MiaoWu.Core.Layout;
using MiaoWu.Core.Pets;
using MiaoWu.Core.Settings;
using MiaoWu.Infrastructure.Json;

namespace MiaoWu.Infrastructure.Storage
{
    /// <summary>
    /// config.json 存取：schemaVersion + firstLaunch + ui/agent 段；整体原子写。
    /// 未知字段通过保留原始 JsonValue 根对象继续写回，不静默丢弃。
    /// </summary>
    public sealed class SettingsStore : ISettingsStore
    {
        private readonly string _filePath;
        private JsonValue _root;

        public SettingsStore(IAppPaths paths)
            : this(paths == null ? throw new ArgumentNullException(nameof(paths)) : paths.SettingsFilePath)
        {
        }

        public SettingsStore(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("config.json 路径不能为空。", nameof(filePath));
            }

            _filePath = filePath;
        }

        public string FilePath
        {
            get { return _filePath; }
        }

        public AppSettings Load()
        {
            if (!File.Exists(_filePath))
            {
                _root = null;
                return new AppSettings();
            }

            JsonValue root;
            try
            {
                root = JsonParser.Parse(AtomicFile.ReadAllText(_filePath));
            }
            catch (Exception)
            {
                AtomicFile.BackupCorrupt(_filePath, "corrupt");
                _root = null;
                return new AppSettings();
            }

            if (root == null || root.Kind != JsonKind.Object)
            {
                AtomicFile.BackupCorrupt(_filePath, "corrupt");
                _root = null;
                return new AppSettings();
            }

            _root = root;

            int schemaVersion = GetInt(root, "schemaVersion", AppSettings.CurrentSchemaVersion);
            if (schemaVersion > AppSettings.CurrentSchemaVersion)
            {
                // 不允许旧版本降级覆盖新版本配置，直接备份后使用默认值。
                AtomicFile.BackupCorrupt(_filePath, "unsupported");
                _root = null;
                return new AppSettings();
            }

            var settings = new AppSettings
            {
                SchemaVersion = schemaVersion <= 0 ? AppSettings.CurrentSchemaVersion : schemaVersion
            };

            JsonValue ui = root.Get("ui");
            if (ui != null && ui.Kind == JsonKind.Object)
            {
                UiSettings value = settings.Ui;
                value.WindowWidth = GetDouble(ui, "windowWidth", value.WindowWidth);
                value.WindowHeight = GetDouble(ui, "windowHeight", value.WindowHeight);
                // 旧版本没有显式标记：只要曾经落盘过窗口尺寸，就按“已记住”处理。
                value.WindowPlacementSaved = GetBool(
                    ui,
                    "windowPlacementSaved",
                    ui.Get("windowWidth") != null && ui.Get("windowHeight") != null);
                value.WindowMaximized = GetBool(ui, "windowMaximized", false);
                value.RightPaneWidth = GetDouble(ui, "rightPaneWidth", value.RightPaneWidth);
                value.ActiveWorkspaceId = GetString(ui, "activeWorkspaceId");
                value.ActiveSessionId = GetString(ui, "activeSessionId");
                value.ActiveFilePath = GetString(ui, "activeFilePath");
                value.SelectedTabId = GetString(ui, "selectedTabId");
                value.DocumentScrollOffset = GetDouble(ui, "documentScrollOffset", 0);
                value.Language = UiLanguage.Normalize(GetString(ui, "language"));
                value.Material = GetString(ui, "material");
                value.Pet = ReadPet(ui.Get("pet"));
                value.Editor = ReadEditor(ui.Get("editor"));

                JsonValue tabs = ui.Get("tabs");
                if (tabs != null && tabs.Kind == JsonKind.Array)
                {
                    foreach (JsonValue tabValue in tabs.Items)
                    {
                        DocumentTab tab = ReadTab(tabValue);
                        if (tab != null)
                        {
                            value.OpenTabs.Add(tab);
                        }
                    }
                }
            }

            settings.Agent = ReadAgent(root.Get("agent"));
            settings.FirstLaunch = GetBool(
                root,
                "firstLaunch",
                !settings.Agent.OnboardingCompleted);

            // 两个状态字段同源：firstLaunch 是新的首启配置项，onboardingCompleted 保留兼容。
            settings.Agent.OnboardingCompleted = !settings.FirstLaunch;
            return settings;
        }

        /// <summary>读取 ui.pet；整段缺失或损坏时用默认值（桌宠关闭）。</summary>
        private static PetSettings ReadPet(JsonValue node)
        {
            var value = new PetSettings();
            if (node == null || node.Kind != JsonKind.Object)
            {
                return value;
            }

            value.Enabled = GetBool(node, "enabled", value.Enabled);
            value.Scale = GetDouble(node, "scale", value.Scale);
            value.Gravity = ReadPetGravity(node.Get("gravity"), value.Gravity);
            value.Restitution = GetDouble(node, "restitution", value.Restitution);
            value.SleepMinutes = GetInt(node, "sleepMinutes", value.SleepMinutes);
            value.Topmost = GetBool(node, "topmost", value.Topmost);
            value.HasPosition = GetBool(node, "hasPosition", false);
            value.Left = GetDouble(node, "left", 0);
            value.Top = GetDouble(node, "top", 0);
            value.PacksEnabled = GetBool(node, "packsEnabled", value.PacksEnabled);

            JsonValue packs = node.Get("packs");
            if (packs != null && packs.Kind == JsonKind.Array)
            {
                value.Packs.Clear();
                foreach (JsonValue item in packs.Items)
                {
                    if (item != null && item.Kind == JsonKind.String
                        && !string.IsNullOrWhiteSpace(item.AsString()))
                    {
                        value.Packs.Add(item.AsString());
                    }
                }
            }

            return UiSettingsPolicy.NormalizePet(value);
        }

        /// <summary>读取 ui.editor；整段缺失时自动保存保持关闭。</summary>
        private static EditorSettings ReadEditor(JsonValue node)
        {
            var value = new EditorSettings();
            if (node == null || node.Kind != JsonKind.Object)
            {
                return value;
            }

            value.AutoSave = GetBool(node, "autoSave", false);
            return value;
        }

        /// <summary>
        /// 抛掷重力：新配置是 0–1 的归一化数字；旧配置是 light / medium / heavy 字符串，
        /// 读到就换算成 0.6 / 0.9 / 1.0。
        /// </summary>
        private static double ReadPetGravity(JsonValue node, double fallback)
        {
            if (node == null)
            {
                return fallback;
            }

            if (node.Kind == JsonKind.Number)
            {
                return node.AsDouble(fallback);
            }

            if (node.Kind == JsonKind.String)
            {
                return PetThrowFeel.FromLegacyGravity(node.AsString());
            }

            return fallback;
        }

        private static AgentSettings ReadAgent(JsonValue node)
        {
            AgentSettings value = AgentSettings.Normalize(new AgentSettings());
            if (node == null || node.Kind != JsonKind.Object)
            {
                return value;
            }

            value.SystemPrompt = GetString(node, "systemPrompt") ?? value.SystemPrompt;
            value.DefaultProviderId = GetString(node, "defaultProviderId");
            value.DefaultModelId = GetString(node, "defaultModelId");
            value.ReasoningEffort = GetString(node, "reasoningEffort");
            value.Temperature = GetDouble(node, "temperature", value.Temperature);
            value.HistoryLimit = GetInt(node, "historyLimit", value.HistoryLimit);
            value.MaxConcurrentRequests = GetInt(node, "maxConcurrentRequests", value.MaxConcurrentRequests);
            value.MaxHotSessions = GetInt(node, "maxHotSessions", value.MaxHotSessions);
            value.CloseAction = ReadCloseAction(node);
            value.RequestTimeoutSeconds = GetInt(node, "requestTimeoutSeconds", value.RequestTimeoutSeconds);
            value.IdleTimeoutSeconds = GetInt(node, "idleTimeoutSeconds", value.IdleTimeoutSeconds);
            value.ToolsEnabled = GetBool(node, "toolsEnabled", value.ToolsEnabled);
            value.MaxToolCallsPerTurn = GetInt(node, "maxToolCallsPerTurn", value.MaxToolCallsPerTurn);
            // 旧配置键 maxParallelReadTools 只在没有新键时兜底：并行池现在也覆盖写文件与命令。
            value.MaxParallelTools = GetInt(
                node,
                "maxParallelTools",
                GetInt(node, "maxParallelReadTools", value.MaxParallelTools));
            value.ApprovalPolicy = ReadApprovalPolicy(node);
            value.SkillsEnabled = GetBool(node, "skillsEnabled", value.SkillsEnabled);
            value.ContextFilesEnabled = GetBool(node, "contextFilesEnabled", value.ContextFilesEnabled);
            value.AutoTitle = GetBool(node, "autoTitle", value.AutoTitle);
            value.ExploreExpanded = GetBool(node, "exploreExpanded", value.ExploreExpanded);
            value.GoalAutoContinue = GetBool(node, "goalAutoContinue", value.GoalAutoContinue);
            value.ShowLogOnError = GetBool(node, "showLogOnError", value.ShowLogOnError);
            value.OnboardingCompleted = GetBool(node, "onboardingCompleted", value.OnboardingCompleted);
            value.ProxyMode = GetString(node, "proxyMode") ?? value.ProxyMode;
            value.ProxyUrl = GetString(node, "proxyUrl");
            value.StartMinimized = GetBool(node, "startMinimized", value.StartMinimized);
            value.CheckUpdatesOnStartup = GetBool(node, "checkUpdatesOnStartup", value.CheckUpdatesOnStartup);
            value.AutoUpdate = GetBool(node, "autoUpdate", value.AutoUpdate);
            value.UpdateUrl = GetString(node, "updateUrl") ?? value.UpdateUrl;
            value.MirrorUrl = GetString(node, "mirrorUrl") ?? value.MirrorUrl;

            JsonValue maxOutput = node.Get("maxOutputTokens");
            if (maxOutput != null && maxOutput.Kind == JsonKind.Number)
            {
                value.MaxOutputTokens = maxOutput.AsInt(value.MaxOutputTokens ?? 0);
            }

            JsonValue versions = node.Get("versions");
            if (versions != null && versions.Kind == JsonKind.Object)
            {
                value.Versions.Enabled = GetBool(versions, "enabled", value.Versions.Enabled);
                value.Versions.IntervalMinutes = GetInt(
                    versions,
                    "intervalMinutes",
                    value.Versions.IntervalMinutes);
                value.Versions.CaptureOnTurnStart = GetBool(
                    versions,
                    "captureOnTurnStart",
                    value.Versions.CaptureOnTurnStart);
                value.Versions.CaptureOnTurnEnd = GetBool(
                    versions,
                    "captureOnTurnEnd",
                    value.Versions.CaptureOnTurnEnd);
                value.Versions.MaxSnapshots = GetInt(
                    versions,
                    "maxSnapshots",
                    value.Versions.MaxSnapshots);
                value.Versions.MaxBytes = GetLong(
                    versions,
                    "maxBytes",
                    value.Versions.MaxBytes);
                value.Versions.MaxFileBytes = GetInt(
                    versions,
                    "maxFileBytes",
                    value.Versions.MaxFileBytes);
                value.Versions.SensitiveExcludes = GetBool(
                    versions,
                    "sensitiveExcludes",
                    value.Versions.SensitiveExcludes);

                JsonValue excludes = versions.Get("excludes");
                if (excludes != null && excludes.Kind == JsonKind.Array)
                {
                    value.Versions.Excludes.Clear();
                    foreach (JsonValue item in excludes.Items)
                    {
                        if (item != null
                            && item.Kind == JsonKind.String
                            && !string.IsNullOrWhiteSpace(item.AsString()))
                        {
                            value.Versions.Excludes.Add(item.AsString());
                        }
                    }
                }
            }

            JsonValue turnChanges = node.Get("turnChanges");
            if (turnChanges != null && turnChanges.Kind == JsonKind.Object)
            {
                value.TurnChanges.MaxFiles = GetInt(
                    turnChanges,
                    "maxFiles",
                    value.TurnChanges.MaxFiles);
                value.TurnChanges.MaxFileBytes = GetInt(
                    turnChanges,
                    "maxFileBytes",
                    value.TurnChanges.MaxFileBytes);
                value.TurnChanges.PreviewMaxLines = GetInt(
                    turnChanges,
                    "previewMaxLines",
                    value.TurnChanges.PreviewMaxLines);
            }

            JsonValue context = node.Get("context");
            if (context != null && context.Kind == JsonKind.Object)
            {
                value.Context.TimeContextEnabled = GetBool(
                    context,
                    "timeContextEnabled",
                    value.Context.TimeContextEnabled);
                value.Context.TimeContextIntervalMinutes = GetInt(
                    context,
                    "timeContextIntervalMinutes",
                    value.Context.TimeContextIntervalMinutes);
                value.Context.ReminderEnabled = GetBool(
                    context,
                    "reminderEnabled",
                    value.Context.ReminderEnabled);
                value.Context.ReminderPercent = GetInt(
                    context,
                    "reminderPercent",
                    value.Context.ReminderPercent);
                value.Context.AutoCompactEnabled = GetBool(
                    context,
                    "autoCompactEnabled",
                    value.Context.AutoCompactEnabled);
                value.Context.AutoCompactPercent = GetInt(
                    context,
                    "autoCompactPercent",
                    value.Context.AutoCompactPercent);
                value.Context.RecentBudgetTokens = GetInt(
                    context,
                    "recentBudgetTokens",
                    value.Context.RecentBudgetTokens);
                value.Context.SummaryTokenLimit = GetInt(
                    context,
                    "summaryTokenLimit",
                    value.Context.SummaryTokenLimit);
            }

            JsonValue knowledge = node.Get("knowledge");
            if (knowledge != null && knowledge.Kind == JsonKind.Object)
            {
                KnowledgeSettings settings = value.Knowledge;
                settings.Enabled = GetBool(knowledge, "enabled", settings.Enabled);
                settings.Root = GetString(knowledge, "root") ?? settings.Root;
                settings.ArchiveAnswers = GetBool(knowledge, "archiveAnswers", settings.ArchiveAnswers);
                settings.MaxPages = GetInt(knowledge, "maxPages", settings.MaxPages);
                settings.HistoryVersions = GetInt(knowledge, "historyVersions", settings.HistoryVersions);

                JsonValue excludes = knowledge.Get("excludes");
                if (excludes != null && excludes.Kind == JsonKind.Array)
                {
                    settings.Excludes.Clear();
                    foreach (JsonValue item in excludes.Items)
                    {
                        if (item != null && item.Kind == JsonKind.String
                            && !string.IsNullOrWhiteSpace(item.AsString()))
                        {
                            settings.Excludes.Add(item.AsString());
                        }
                    }
                }
            }

            JsonValue subagents = node.Get("subagents");
            if (subagents != null && subagents.Kind == JsonKind.Object)
            {
                SubagentSettings settings = value.Subagents;
                settings.Enabled = GetBool(subagents, "enabled", settings.Enabled);
                settings.MaxDepth = GetInt(subagents, "maxDepth", settings.MaxDepth);
                settings.MaxActive = GetInt(subagents, "maxActive", settings.MaxActive);
                settings.NoticeLocale = GetString(subagents, "noticeLocale") ?? settings.NoticeLocale;
                settings.MaxPromptChars = GetInt(
                    subagents,
                    "maxPromptChars",
                    settings.MaxPromptChars);
            }

            JsonValue computerUse = node.Get("computerUse");
            if (computerUse != null && computerUse.Kind == JsonKind.Object)
            {
                MiaoWu.Core.ComputerUse.ComputerUseSettings settings = value.ComputerUse;
                settings.Enabled = GetBool(computerUse, "enabled", settings.Enabled);
                settings.InputMode = GetString(computerUse, "inputMode") ?? settings.InputMode;
                settings.ScreenshotLongEdge = GetInt(
                    computerUse,
                    "screenshotLongEdge",
                    settings.ScreenshotLongEdge);
                settings.RetentionHours = GetInt(
                    computerUse,
                    "retentionHours",
                    settings.RetentionHours);
                settings.IncludeScreenshotByDefault = GetBool(
                    computerUse,
                    "includeScreenshotByDefault",
                    settings.IncludeScreenshotByDefault);
                settings.StopHotkey = GetString(computerUse, "stopHotkey") ?? settings.StopHotkey;
                settings.MaxElements = GetInt(computerUse, "maxElements", settings.MaxElements);
                settings.MaxDepth = GetInt(computerUse, "maxDepth", settings.MaxDepth);
                settings.MaxActionsPerTurn = GetInt(
                    computerUse,
                    "maxActionsPerTurn",
                    settings.MaxActionsPerTurn);

                JsonValue blocked = computerUse.Get("blockedApps");
                if (blocked != null && blocked.Kind == JsonKind.Array)
                {
                    settings.ExtraBlockedApps.Clear();
                    foreach (JsonValue item in blocked.Items)
                    {
                        if (item != null && item.Kind == JsonKind.String
                            && !string.IsNullOrWhiteSpace(item.AsString()))
                        {
                            settings.ExtraBlockedApps.Add(item.AsString());
                        }
                    }
                }
            }

            JsonValue skillPaths = node.Get("skillPaths");
            if (skillPaths != null && skillPaths.Kind == JsonKind.Array)
            {
                value.SkillPaths.Clear();
                foreach (JsonValue item in skillPaths.Items)
                {
                    if (item != null && item.Kind == JsonKind.String
                        && !string.IsNullOrWhiteSpace(item.AsString()))
                    {
                        value.SkillPaths.Add(item.AsString());
                    }
                }
            }

            return AgentSettings.Normalize(value);
        }

        /// <summary>
        /// 读取关闭行为。新字段缺失时兼容旧 keepRunningInTray：旧版明确取消勾选
        /// （false）表示“关闭即退出”，迁移为 Exit；true/缺失回落到 Ask，
        /// 让升级后的用户第一次关窗能看到新的选择浮层。
        /// </summary>
        private static CloseWindowAction ReadCloseAction(JsonValue node)
        {
            JsonValue action = node.Get("closeAction");
            if (action != null && action.Kind == JsonKind.String)
            {
                return CloseWindowActionText.Parse(action.AsString());
            }

            JsonValue legacy = node.Get("keepRunningInTray");
            if (legacy != null && legacy.Kind == JsonKind.Boolean && !legacy.AsBoolean(true))
            {
                return CloseWindowAction.Exit;
            }

            return CloseWindowAction.Ask;
        }

        private static ToolApprovalPolicy ReadApprovalPolicy(JsonValue node)
        {
            JsonValue policy = node.Get("approvalPolicy");
            if (policy != null && policy.Kind == JsonKind.String)
            {
                return string.Equals(policy.AsString(), "never", StringComparison.OrdinalIgnoreCase)
                    ? ToolApprovalPolicy.Never
                    : ToolApprovalPolicy.Ask;
            }

            return ToolApprovalPolicy.Ask;
        }

        public void Save(AppSettings settings)
        {
            if (settings == null)
            {
                throw new ArgumentNullException(nameof(settings));
            }

            settings.Agent = settings.Agent ?? new AgentSettings();
            settings.Agent.OnboardingCompleted = !settings.FirstLaunch;

            JsonValue root = _root ?? JsonValue.NewObject();
            root["schemaVersion"] = JsonValue.From(settings.SchemaVersion);
            root["firstLaunch"] = JsonValue.From(settings.FirstLaunch);

            JsonValue ui = root.Get("ui");
            if (ui == null || ui.Kind != JsonKind.Object)
            {
                ui = JsonValue.NewObject();
                root["ui"] = ui;
            }

            UiSettings value = settings.Ui ?? new UiSettings();
            ui["windowWidth"] = JsonValue.From(value.WindowWidth);
            ui["windowHeight"] = JsonValue.From(value.WindowHeight);
            ui["windowPlacementSaved"] = JsonValue.From(value.WindowPlacementSaved);
            ui["windowMaximized"] = JsonValue.From(value.WindowMaximized);
            ui["rightPaneWidth"] = JsonValue.From(value.RightPaneWidth);
            ui["activeWorkspaceId"] = StringValue(value.ActiveWorkspaceId);
            ui["activeSessionId"] = StringValue(value.ActiveSessionId);
            ui["activeFilePath"] = StringValue(value.ActiveFilePath);
            ui["selectedTabId"] = StringValue(value.SelectedTabId);
            ui["documentScrollOffset"] = JsonValue.From(value.DocumentScrollOffset);
            ui["language"] = StringValue(UiLanguage.Normalize(value.Language));
            MaterialMode? material = MaterialModes.Parse(value.Material);
            ui["material"] = StringValue(
                material.HasValue ? MaterialModes.ToConfigValue(material.Value) : string.Empty);

            var tabs = JsonValue.NewArray();
            if (value.OpenTabs != null)
            {
                foreach (DocumentTab tab in value.OpenTabs)
                {
                    if (tab == null)
                    {
                        continue;
                    }

                    var item = JsonValue.NewObject();
                    item["id"] = StringValue(tab.Id);
                    item["kind"] = JsonValue.From(tab.Kind.ToString());
                    item["title"] = StringValue(tab.Title);
                    item["filePath"] = StringValue(tab.FilePath);
                    item["scrollOffset"] = JsonValue.From(tab.ScrollOffset);
                    tabs.Add(item);
                }
            }

            ui["tabs"] = tabs;

            PetSettings pet = UiSettingsPolicy.NormalizePet(value.Pet);
            var petNode = JsonValue.NewObject();
            petNode["enabled"] = JsonValue.From(pet.Enabled);
            petNode["scale"] = JsonValue.From(pet.Scale);
            petNode["gravity"] = JsonValue.From(pet.Gravity);
            petNode["restitution"] = JsonValue.From(pet.Restitution);
            petNode["sleepMinutes"] = JsonValue.From(pet.SleepMinutes);
            petNode["topmost"] = JsonValue.From(pet.Topmost);
            petNode["hasPosition"] = JsonValue.From(pet.HasPosition);
            petNode["left"] = JsonValue.From(pet.Left);
            petNode["top"] = JsonValue.From(pet.Top);
            petNode["packsEnabled"] = JsonValue.From(pet.PacksEnabled);
            var petPacks = JsonValue.NewArray();
            if (pet.Packs != null)
            {
                foreach (string id in pet.Packs)
                {
                    petPacks.Add(JsonValue.From(id));
                }
            }

            petNode["packs"] = petPacks;
            ui["pet"] = petNode;

            EditorSettings editor = value.Editor ?? new EditorSettings();
            var editorNode = JsonValue.NewObject();
            editorNode["autoSave"] = JsonValue.From(editor.AutoSave);
            ui["editor"] = editorNode;

            JsonValue agent = root.Get("agent");
            if (agent == null || agent.Kind != JsonKind.Object)
            {
                agent = JsonValue.NewObject();
                root["agent"] = agent;
            }

            AgentSettings agentValue = AgentSettings.Normalize(settings.Agent ?? new AgentSettings());
            agent["systemPrompt"] = JsonValue.From(agentValue.SystemPrompt ?? string.Empty);
            agent["defaultProviderId"] = StringValue(agentValue.DefaultProviderId);
            agent["defaultModelId"] = StringValue(agentValue.DefaultModelId);
            agent["reasoningEffort"] = StringValue(agentValue.ReasoningEffort);
            agent["temperature"] = JsonValue.From(agentValue.Temperature);
            agent["maxOutputTokens"] = agentValue.MaxOutputTokens.HasValue
                ? JsonValue.From(agentValue.MaxOutputTokens.Value)
                : JsonValue.Null;
            agent["historyLimit"] = JsonValue.From(agentValue.HistoryLimit);
            agent["maxConcurrentRequests"] = JsonValue.From(agentValue.MaxConcurrentRequests);
            agent["maxHotSessions"] = JsonValue.From(agentValue.MaxHotSessions);
            agent["closeAction"] = JsonValue.From(CloseWindowActionText.ToJson(agentValue.CloseAction));
            agent["requestTimeoutSeconds"] = JsonValue.From(agentValue.RequestTimeoutSeconds);
            agent["idleTimeoutSeconds"] = JsonValue.From(agentValue.IdleTimeoutSeconds);
            agent["toolsEnabled"] = JsonValue.From(agentValue.ToolsEnabled);
            agent["maxToolCallsPerTurn"] = JsonValue.From(agentValue.MaxToolCallsPerTurn);
            agent["maxParallelTools"] = JsonValue.From(agentValue.MaxParallelTools);
            agent["approvalPolicy"] = JsonValue.From(
                agentValue.ApprovalPolicy == ToolApprovalPolicy.Never ? "never" : "ask");
            agent["skillsEnabled"] = JsonValue.From(agentValue.SkillsEnabled);
            agent["contextFilesEnabled"] = JsonValue.From(agentValue.ContextFilesEnabled);
            agent["autoTitle"] = JsonValue.From(agentValue.AutoTitle);
            agent["exploreExpanded"] = JsonValue.From(agentValue.ExploreExpanded);
            agent["goalAutoContinue"] = JsonValue.From(agentValue.GoalAutoContinue);
            agent["showLogOnError"] = JsonValue.From(agentValue.ShowLogOnError);
            agent["onboardingCompleted"] = JsonValue.From(agentValue.OnboardingCompleted);
            agent["proxyMode"] = JsonValue.From(agentValue.ProxyMode ?? "system");
            agent["proxyUrl"] = StringValue(agentValue.ProxyUrl);
            agent["startMinimized"] = JsonValue.From(agentValue.StartMinimized);
            agent["checkUpdatesOnStartup"] = JsonValue.From(agentValue.CheckUpdatesOnStartup);
            agent["autoUpdate"] = JsonValue.From(agentValue.AutoUpdate);
            agent["updateUrl"] = StringValue(agentValue.UpdateUrl);
            agent["mirrorUrl"] = StringValue(agentValue.MirrorUrl);

            JsonValue versions = JsonValue.NewObject();
            versions["enabled"] = JsonValue.From(agentValue.Versions.Enabled);
            versions["intervalMinutes"] = JsonValue.From(agentValue.Versions.IntervalMinutes);
            versions["captureOnTurnStart"] = JsonValue.From(agentValue.Versions.CaptureOnTurnStart);
            versions["captureOnTurnEnd"] = JsonValue.From(agentValue.Versions.CaptureOnTurnEnd);
            versions["maxSnapshots"] = JsonValue.From(agentValue.Versions.MaxSnapshots);
            versions["maxBytes"] = JsonValue.From(agentValue.Versions.MaxBytes);
            versions["maxFileBytes"] = JsonValue.From(agentValue.Versions.MaxFileBytes);
            versions["sensitiveExcludes"] = JsonValue.From(agentValue.Versions.SensitiveExcludes);

            var excludes = JsonValue.NewArray();
            foreach (string pattern in agentValue.Versions.Excludes ?? new System.Collections.Generic.List<string>())
            {
                if (!string.IsNullOrWhiteSpace(pattern))
                {
                    excludes.Add(JsonValue.From(pattern));
                }
            }

            versions["excludes"] = excludes;
            agent["versions"] = versions;

            TurnChangesSettings turnChangesValue = TurnChangesSettings.Normalize(agentValue.TurnChanges);
            JsonValue turnChanges = JsonValue.NewObject();
            turnChanges["maxFiles"] = JsonValue.From(turnChangesValue.MaxFiles);
            turnChanges["maxFileBytes"] = JsonValue.From(turnChangesValue.MaxFileBytes);
            turnChanges["previewMaxLines"] = JsonValue.From(turnChangesValue.PreviewMaxLines);
            agent["turnChanges"] = turnChanges;

            ContextSettings contextValue = ContextSettings.Normalize(agentValue.Context);
            JsonValue context = JsonValue.NewObject();
            context["timeContextEnabled"] = JsonValue.From(contextValue.TimeContextEnabled);
            context["timeContextIntervalMinutes"] = JsonValue.From(contextValue.TimeContextIntervalMinutes);
            context["reminderEnabled"] = JsonValue.From(contextValue.ReminderEnabled);
            context["reminderPercent"] = JsonValue.From(contextValue.ReminderPercent);
            context["autoCompactEnabled"] = JsonValue.From(contextValue.AutoCompactEnabled);
            context["autoCompactPercent"] = JsonValue.From(contextValue.AutoCompactPercent);
            context["recentBudgetTokens"] = JsonValue.From(contextValue.RecentBudgetTokens);
            context["summaryTokenLimit"] = JsonValue.From(contextValue.SummaryTokenLimit);
            agent["context"] = context;

            KnowledgeSettings knowledgeValue = KnowledgeSettings.Normalize(agentValue.Knowledge);
            JsonValue knowledge = JsonValue.NewObject();
            knowledge["enabled"] = JsonValue.From(knowledgeValue.Enabled);
            knowledge["root"] = JsonValue.From(knowledgeValue.Root ?? string.Empty);
            knowledge["archiveAnswers"] = JsonValue.From(knowledgeValue.ArchiveAnswers);
            knowledge["maxPages"] = JsonValue.From(knowledgeValue.MaxPages);
            knowledge["historyVersions"] = JsonValue.From(knowledgeValue.HistoryVersions);
            var knowledgeExcludes = JsonValue.NewArray();
            foreach (string pattern in knowledgeValue.Excludes)
            {
                if (!string.IsNullOrWhiteSpace(pattern))
                {
                    knowledgeExcludes.Add(JsonValue.From(pattern));
                }
            }

            knowledge["excludes"] = knowledgeExcludes;
            agent["knowledge"] = knowledge;

            SubagentSettings subagentValue = SubagentSettings.Normalize(agentValue.Subagents);
            JsonValue subagents = JsonValue.NewObject();
            subagents["enabled"] = JsonValue.From(subagentValue.Enabled);
            subagents["maxDepth"] = JsonValue.From(subagentValue.MaxDepth);
            subagents["maxActive"] = JsonValue.From(subagentValue.MaxActive);
            subagents["noticeLocale"] = JsonValue.From(
                subagentValue.NoticeLocale ?? SubagentSettings.LocaleChinese);
            subagents["maxPromptChars"] = JsonValue.From(subagentValue.MaxPromptChars);
            agent["subagents"] = subagents;

            MiaoWu.Core.ComputerUse.ComputerUseSettings computerUseValue =
                MiaoWu.Core.ComputerUse.ComputerUseSettings.Normalize(agentValue.ComputerUse);
            JsonValue computerUse = JsonValue.NewObject();
            computerUse["enabled"] = JsonValue.From(computerUseValue.Enabled);
            computerUse["inputMode"] = JsonValue.From(computerUseValue.InputMode ?? string.Empty);
            computerUse["screenshotLongEdge"] = JsonValue.From(computerUseValue.ScreenshotLongEdge);
            computerUse["retentionHours"] = JsonValue.From(computerUseValue.RetentionHours);
            computerUse["includeScreenshotByDefault"] = JsonValue.From(
                computerUseValue.IncludeScreenshotByDefault);
            computerUse["stopHotkey"] = JsonValue.From(computerUseValue.StopHotkey ?? string.Empty);
            computerUse["maxElements"] = JsonValue.From(computerUseValue.MaxElements);
            computerUse["maxDepth"] = JsonValue.From(computerUseValue.MaxDepth);
            computerUse["maxActionsPerTurn"] = JsonValue.From(computerUseValue.MaxActionsPerTurn);
            var computerUseBlocked = JsonValue.NewArray();
            if (computerUseValue.ExtraBlockedApps != null)
            {
                foreach (string app in computerUseValue.ExtraBlockedApps)
                {
                    if (!string.IsNullOrWhiteSpace(app))
                    {
                        computerUseBlocked.Add(JsonValue.From(app));
                    }
                }
            }

            computerUse["blockedApps"] = computerUseBlocked;
            agent["computerUse"] = computerUse;

            var skillPaths = JsonValue.NewArray();
            if (agentValue.SkillPaths != null)
            {
                foreach (string path in agentValue.SkillPaths)
                {
                    if (!string.IsNullOrWhiteSpace(path))
                    {
                        skillPaths.Add(JsonValue.From(path));
                    }
                }
            }

            agent["skillPaths"] = skillPaths;

            AtomicFile.WriteAllText(_filePath, JsonWriter.WriteIndented(root));
        }

        private static DocumentTab ReadTab(JsonValue value)
        {
            if (value == null || value.Kind != JsonKind.Object)
            {
                return null;
            }

            string kindText = GetString(value, "kind");
            DocumentTabKind kind;
            if (string.IsNullOrEmpty(kindText)
                || !Enum.TryParse(kindText, true, out kind)
                || !Enum.IsDefined(typeof(DocumentTabKind), kind))
            {
                return null;
            }

            var tab = new DocumentTab
            {
                Id = GetString(value, "id") ?? Guid.NewGuid().ToString("N"),
                Kind = kind,
                Title = GetString(value, "title"),
                FilePath = GetString(value, "filePath"),
                ScrollOffset = GetDouble(value, "scrollOffset", 0)
            };

            if (kind == DocumentTabKind.File && string.IsNullOrWhiteSpace(tab.FilePath))
            {
                return null;
            }

            return tab;
        }

        private static JsonValue StringValue(string value)
        {
            return value == null ? JsonValue.Null : JsonValue.From(value);
        }

        private static string GetString(JsonValue parent, string key)
        {
            JsonValue value = parent == null ? null : parent.Get(key);
            return value == null ? null : value.AsString(null);
        }

        private static double GetDouble(JsonValue parent, string key, double fallback)
        {
            JsonValue value = parent == null ? null : parent.Get(key);
            return value == null ? fallback : value.AsDouble(fallback);
        }

        private static int GetInt(JsonValue parent, string key, int fallback)
        {
            JsonValue value = parent == null ? null : parent.Get(key);
            return value == null ? fallback : value.AsInt(fallback);
        }

        private static long GetLong(JsonValue parent, string key, long fallback)
        {
            JsonValue value = parent == null ? null : parent.Get(key);
            return value == null ? fallback : value.AsLong(fallback);
        }

        private static bool GetBool(JsonValue parent, string key, bool fallback)
        {
            JsonValue value = parent == null ? null : parent.Get(key);
            return value == null ? fallback : value.AsBoolean(fallback);
        }
    }
}
