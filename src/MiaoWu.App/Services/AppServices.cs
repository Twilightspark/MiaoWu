using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Abstractions;
using MiaoWu.Core.Agents;
using MiaoWu.Core.Agents.Goals;
using MiaoWu.Core.Agents.Schedules;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.Conversations;
using MiaoWu.Core.Knowledge;
using MiaoWu.Core.Models;
using MiaoWu.Core.Settings;
using MiaoWu.Core.Skills;
using MiaoWu.Core.Updates;
using MiaoWu.Core.Workspaces;
using MiaoWu.Infrastructure;
using MiaoWu.Infrastructure.Auditing;
using MiaoWu.Infrastructure.Conversations;
using MiaoWu.Infrastructure.Documents;
using MiaoWu.Infrastructure.Exports;
using MiaoWu.Infrastructure.Files;
using MiaoWu.Infrastructure.Knowledge;
using MiaoWu.Infrastructure.Logging;
using MiaoWu.Infrastructure.Pets;
using MiaoWu.Infrastructure.Providers;
using MiaoWu.Infrastructure.Sandbox;
using MiaoWu.Infrastructure.Sessions;
using MiaoWu.Infrastructure.ComputerUse;
using MiaoWu.Infrastructure.Settings;
using MiaoWu.Infrastructure.Skills;
using MiaoWu.Infrastructure.Storage;
using MiaoWu.Infrastructure.Subagents;
using MiaoWu.Infrastructure.Tools;
using MiaoWu.Infrastructure.Updates;
using MiaoWu.Infrastructure.Versions;
using MiaoWu.Infrastructure.Workspaces;

namespace MiaoWu.App.Services
{
    /// <summary>
    /// 应用组合根的共享服务：设置、Provider、工具、运行时、日志、导出。
    /// MainWindow 只通过这里拿依赖，不自己 new 基础设施对象。
    /// </summary>
    public sealed class AppServices : IDisposable
    {
        private readonly object _gate = new object();
        private readonly object _catalogWriteGate = new object();
        private readonly SemaphoreSlim _modelRefreshGate = new SemaphoreSlim(1, 1);
        private readonly Dictionary<string, SessionGoalState> _goals =
            new Dictionary<string, SessionGoalState>(StringComparer.Ordinal);
        private readonly Dictionary<string, WorkspaceVersionService> _versionServices =
            new Dictionary<string, WorkspaceVersionService>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, TurnChangesRecorder> _turnChangesRecorders =
            new Dictionary<string, TurnChangesRecorder>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, CachedSkillCatalog> _skillCatalogCache =
            new Dictionary<string, CachedSkillCatalog>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Workspace> _workspaceBySession =
            new Dictionary<string, Workspace>(StringComparer.Ordinal);
        private readonly ISkillCatalogService _skillCatalog;
        private readonly ModelCatalogClient _modelCatalog;
        private bool _disposed;
        private bool _knowledgeEnabled;
        private string _computerUseHotkey;

        public AppServices(IAppPaths paths)
            : this(paths, null)
        {
        }

        /// <summary>
        /// apis 仅供离屏快照/集成测试注入脚本 Provider；生产路径传 null，使用两种真实协议。
        /// modelCatalog 同样只供离屏探针注入，生产路径传 null，按当前 transport 新建。
        /// </summary>
        public AppServices(
            IAppPaths paths,
            IModelApi[] apis,
            ModelCatalogClient modelCatalog = null,
            IUpdateService updates = null,
            IUpdateDownloader updateDownloader = null,
            IUpdateInstaller updateInstaller = null)
        {
            Paths = paths ?? throw new ArgumentNullException(nameof(paths));
            _modelCatalog = modelCatalog;

            SettingsStore = new SettingsStore(paths);
            if (!File.Exists(paths.SettingsFilePath))
            {
                // 首次启动：在 .miaowu 下初始化 config.json，并写入 firstLaunch=true。
                SettingsStore.Save(new AppSettings { FirstLaunch = true });
            }

            // 会话事件的旁路中转：桌宠订阅它来跟随「思考 / 干活 / 完成 / 出错」，
            // 不走 IAgentSession.Subscribe，避免常驻观察者让热会话无法淘汰。
            Activities = new AgentActivityHub();

            Settings = UiSettingsPolicy.Normalize(
                SettingsStore.Load() ?? new AppSettings(),
                new UiLimits());
            Settings.Agent = AgentSettings.Normalize(Settings.Agent);
            _knowledgeEnabled = Settings.Agent.Knowledge.Enabled;

            // 界面材质：主窗口显示前先把暖纸 / 雾光档位落到应用资源，避免首帧闪一下冷白。
            MaterialModeService.Initialize(Settings.Ui.Material);

            WorkspaceStore = new WorkspaceStore(paths);
            SessionCatalog = new WorkspaceConversationCatalog();
            FileCatalog = new FileSystemCatalog();
            PreviewService = new FilePreviewService();
            TextFiles = new TextFileService();
            OfficePreviews = new OoxmlPreviewReader();

            Logger = new RollingFileLogger(paths.LogsDirectory);

            // 电脑操作：helper 常驻按需启动，设置实时读取；关闭时工具返回 cu_disabled。
            ComputerUse = new ComputerUseService(
                paths,
                () => Settings.Agent.ComputerUse,
                message => Logger.Warn("computer-use", message));

            ProviderConfigStore = new ProviderConfigStore(paths.ProvidersFilePath);
            Credentials = new DpapiCredentialStore(paths.SecretsFilePath);
            _skillCatalog = new SkillCatalogService(paths.UserSkillsDirectory);

            Http = new HttpTransport(new HttpTransportOptions
            {
                ProxyMode = Settings.Agent.ProxyMode,
                ProxyUrl = Settings.Agent.ProxyUrl,
                ConnectTimeoutSeconds = 20,
                UserAgent = "MiaoWu/" + MiaoWu.Core.AppInfo.Version
            });

            Models = new ModelRegistry(
                ProviderConfigStore.Load(),
                Credentials,
                apis != null && apis.Length > 0
                    ? apis
                    : new IModelApi[]
                    {
                        new OpenAiCompletionsApi(Http),
                        new AnthropicMessagesApi(Http)
                    });

            DomesticBase = ReleaseSources.DomesticBase(Settings.Agent.MirrorUrl);

            // 传工厂而不是当前实例：设置里切换代理会重建 Http，更新流程要跟着用新 transport。
            // 检查先走 GitHub 两次、再走国内镜像两次（码云同标签、同文件名）；安装包下载反过来
            // 先走码云（国内链路通常几十倍于 GitHub 资产 CDN），GitHub 只作兜底，每次尝试都写日志。
            IUpdateService mirrorUpdates = updates != null ? null : CreateMirrorUpdateService();
            Updates = updates ?? new MirrorUpdateService(
                new GitHubReleaseUpdateService(
                    () => Http,
                    Settings.Agent.UpdateUrl,
                    MiaoWu.Core.AppInfo.Version),
                mirrorUpdates);
            UpdateDownloader = updateDownloader ?? new MirroredUpdateDownloader(
                new GitHubUpdateDownloader(() => Http, paths.UpdatesCacheDirectory),
                DomesticBase,
                ReleaseSources.AttemptsPerSource,
                (category, message) => Logger.Info(category, message),
                (category, message) => Logger.Warn(category, message));
            UpdateInstaller = updateInstaller ?? new SetupUpdateInstaller();

            // 远程动作包：索引与包体都从网上取，落到用户目录（程序目录安装后不可写）。
            PetPacks = new PetPackInstaller(
                () => Http,
                paths.PetsDirectory,
                System.IO.Path.Combine(paths.CacheDirectory, "pets"),
                message => Logger.Warn("pet.pack", message),
                DomesticBase);
            PetPacks.CleanStaging();

            // 所有会话共用这一份模型选择；它同时是 config.json 里记录的默认模型。
            DefaultModelSelection = new ModelSelection();
            ApplyDefaultModelFromSettings();

            BackgroundJobs = new BackgroundJobRegistry();
            Questions = new UserQuestionService();

            // 轮次改动捕获：写工具成功落盘后记一笔前后内容，版本扫描排除的路径靠它兜底。
            // 进程内单例，会话关闭时由 AgentSession.Dispose 丢弃该会话的捕获。
            TurnChangeCapture = new TurnChangeCapture();
            Schedules = new ScheduleService(
                new ScheduleFileStore(System.IO.Path.Combine(paths.RootDirectory, "schedules.json")),
                SystemClock.Instance,
                DeliverScheduleAsync,
                message => Logger.Warn("schedule.deliver", message));
            // 技能池是所有技能的母本：预设技能先释放进池；旧版本直接放在用户级目录里的
            // 技能再补一份进池，保证升级后能力市场不空。只补缺失项，不改用户级目录。
            // 先记下“本次启动前池里已经有哪些预设”：升级新增的默认预设要补建到用户级，
            // 而用户主动删掉的旧预设（池里本来就有）不能每次启动又补回来。
            var poolPresetsBefore = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (PresetSkillPackage package in PresetSkills.All)
            {
                if (Directory.Exists(Path.Combine(paths.SkillPoolDirectory, package.Id)))
                {
                    poolPresetsBefore.Add(package.Id);
                }
            }

            try
            {
                PresetSkillInstallReport poolPresets =
                    new PresetSkillInstaller(paths.SkillPoolDirectory).Install();
                if (poolPresets.HasFailures)
                {
                    Logger.Warn("skill.pool", "预设技能池：" + poolPresets.Describe());
                }

                int seeded = new SkillPoolSeeder(paths.UserSkillsDirectory, paths.SkillPoolDirectory).Seed();
                if (seeded > 0)
                {
                    Logger.Info("skill.pool", "已把 " + seeded + " 个用户级技能补进技能池。");
                }
            }
            catch (Exception exception)
            {
                Logger.Warn("skill.pool", "技能池初始化失败：" + exception.Message);
            }

            // 预设技能激活到用户级：新加入的默认预设（本次启动前池里没有）补建；
            // 已有的默认预设只刷新用户级副本，用户删掉后不再补回。默认关闭的预设只留在池里。
            try
            {
                var installer = new PresetSkillInstaller(paths.UserSkillsDirectory);
                var entries = new List<PresetSkillEntry>();
                foreach (PresetSkillPackage package in PresetSkills.All)
                {
                    if (!package.DefaultActive)
                    {
                        continue;
                    }

                    entries.Add(installer.InstallOne(
                        package,
                        !poolPresetsBefore.Contains(package.Id)));
                }

                PresetSkillInstall = new PresetSkillInstallReport(entries);
                if (PresetSkillInstall.Changed || PresetSkillInstall.HasFailures)
                {
                    Logger.Info("skill.preset", "预设技能：" + PresetSkillInstall.Describe());
                }
            }
            catch (Exception exception)
            {
                Logger.Warn("skill.preset", "预设技能初始化失败：" + exception.Message);
            }

            // 电脑操作：不在默认激活列表里，只按设置开关释放 / 撤销用户级技能。
            SyncComputerUseSkill(Settings.Agent.ComputerUse.Enabled);

            // 设置工具与设置页共用同一份 AppSettings：进程内改完立即保存，不存在外部写文件
            // 被下一次保存覆盖的双写问题。知识库位置迁移要复制目录，只允许走设置页。
            SettingsService = new SettingsService(
                () => Settings,
                updated =>
                {
                    Settings.Agent = updated.Agent;
                    Settings.Ui = updated.Ui;
                    SaveSettings();
                },
                paths.SettingsFilePath,
                paths.BackupsDirectory,
                (category, message) => Logger.Warn(category, message));

            // 个人知识：目录、索引、编译与体检都收在宿主里；模型只经 knowledge_* 工具访问。
            Knowledge = new KnowledgeService(new KnowledgeServiceOptions
            {
                DataDirectory = paths.DataDirectory,
                BackupsDirectory = paths.BackupsDirectory,
                Settings = () => Settings.Agent.Knowledge,
                ModelClient = new KnowledgeModelClient(() => Models, (category, message) => Logger.Warn(category, message)),
                Log = (category, message) => Logger.Warn(category, message)
            });

            Tools = BuiltInToolset.CreateRegistry(
                paths,
                SystemClock.Instance,
                BackgroundJobs,
                Questions,
                null,
                Schedules,
                Knowledge,
                SettingsService,
                TurnChangeCapture,
                Settings.Agent.Subagents.Enabled,
                ComputerUse);
            Approvals = new ToolApprovalService();
            AuditWriter = new ToolAuditLogWriter(paths.LogsDirectory);
            AuditLogs = new ToolAuditLogService(paths.LogsDirectory, paths.ExportsDirectory);
            Dispatcher = new AgentToolDispatcher(Tools, Approvals, AuditWriter, SystemClock.Instance);
            Executor = new AgentToolDispatcherAdapter(Dispatcher);
            ToolDefinitions = new BuiltInToolDefinitionProvider(Tools, tool =>
                tool == null
                || !IsComputerUseTool(tool.Name)
                || Settings.Agent.ComputerUse.Enabled);

            SessionServices = new AgentSessionServices
            {
                Models = Models,
                Store = null,
                Logger = Logger,
                Tools = Executor,
                ToolDefinitions = ToolDefinitions,
                ErrorClassifier = new AgentErrorClassifier(),
                Clock = SystemClock.Instance,
                ModelSelection = DefaultModelSelection,
                SandboxFactory = root => new WorkspacePathSandbox(root, new FileSystemPathProbe())
            };

            // 初始化完成后再订阅：启动时的默认模型落定不需要回写 config.json。
            DefaultModelSelection.Changed += OnDefaultModelSelectionChanged;

            Runtime = new AgentRuntime(SessionServices, new AgentRuntimeOptions
            {
                MaxConcurrentRequests = Settings.Agent.MaxConcurrentRequests,
                MaxHotSessions = Settings.Agent.MaxHotSessions
            });

            // 子智能体协调器：接 IAgentRuntime 与工作区 / 存储工厂，实现 Core 的 ISubagentService。
            // 工具拿到的是绑定调用者的窄接口（会话选项里的 Subagents），不直接碰协调器。
            Subagents = new SubagentCoordinator(new SubagentCoordinatorServices
            {
                Runtime = Runtime,
                Logger = Logger,
                Clock = SystemClock.Instance,
                Settings = () => Settings.Agent.Subagents,
                FindWorkspaceById = FindWorkspace,
                FindWorkspaceBySession = FindWorkspaceBySession,
                GetStore = workspace => GetStore(workspace),
                CreateSessionOptions = (workspace, sessionId, providerId, modelId) =>
                    CreateSessionOptions(workspace, sessionId, providerId, modelId),
                Observer = new SubagentEventRelay(this)
            });

            Logs = new LogFileService(paths.LogsDirectory, paths.ExportsDirectory, BuildDiagnostics);
            Exporter = new ConversationExporter(paths.ExportsDirectory);

            // 定时器随进程启动；关闭应用即停止投递（不注册系统计划任务）。
            Schedules.Start();

            Logger.Info("app.start", "服务初始化完成，Provider " + Models.Providers.Count
                + "，模型 " + Models.Models.Count + "。");
        }

        /// <summary>
        /// 国内镜像的检查服务：码云发行版列表接口，取最高数字版本。没有可换算的码云地址时
        /// 返回 null，检查链退化成只重试 GitHub。
        /// </summary>
        private IUpdateService CreateMirrorUpdateService()
        {
            string releasesPage = DomesticBase + "/releases";
            string listApi = ReleasePages.ToGiteeReleaseListApi(releasesPage);
            return listApi == null
                ? null
                : new ReleaseListUpdateService(
                    () => Http,
                    listApi,
                    MiaoWu.Core.AppInfo.Version,
                    releasesPage);
        }

        public IAppPaths Paths { get; }

        /// <summary>定时任务：进程内到达时间后把 prompt 作为用户消息投递回会话。</summary>
        public ScheduleService Schedules { get; }

        /// <summary>个人知识：页面、工具与编译器共享同一个服务实例。</summary>
        public IKnowledgeService Knowledge { get; }

        /// <summary>电脑操作：4 个 computer_* 工具共享这个服务；helper 按需启动。</summary>
        public ComputerUseService ComputerUse { get; }

        /// <summary>受控设置读写：settings_get / settings_set 与设置页共用这份服务。</summary>
        public SettingsService SettingsService { get; }

        public AppSettings Settings { get; private set; }

        public SettingsStore SettingsStore { get; }

        public WorkspaceStore WorkspaceStore { get; }

        public WorkspaceConversationCatalog SessionCatalog { get; }

        public FileSystemCatalog FileCatalog { get; }

        public FilePreviewService PreviewService { get; }

        /// <summary>右栏文本编辑器的完整读写（不截断、可变编码）。</summary>
        public TextFileService TextFiles { get; }

        /// <summary>Word / Excel / PowerPoint 只读预览（OOXML）。</summary>
        public IOfficePreviewService OfficePreviews { get; }

        public RollingFileLogger Logger { get; }

        public ProviderConfigStore ProviderConfigStore { get; }

        public DpapiCredentialStore Credentials { get; }

        public HttpTransport Http { get; private set; }

        public ModelRegistry Models { get; private set; }

        /// <summary>会话事件的旁路中转，桌宠用它跟随智能体的工作状态（不进订阅计数）。</summary>
        public AgentActivityHub Activities { get; }

        /// <summary>检查 GitHub Releases 最新版本；只读发布信息，不写本地状态。</summary>
        public IUpdateService Updates { get; }

        /// <summary>下载发布里的安装包到 <see cref="IAppPaths.UpdatesCacheDirectory"/>。</summary>
        public IUpdateDownloader UpdateDownloader { get; }

        /// <summary>启动已下载的安装包；安装器自身负责提权与关闭旧版本。</summary>
        public IUpdateInstaller UpdateInstaller { get; }

        /// <summary>国内镜像仓库根地址（码云）；宠物索引与更新下载都按它换算地址。</summary>
        public string DomesticBase { get; }

        /// <summary>
        /// 远程动作包：拉索引、下载、校验（字节数 + SHA-256）、解压到
        /// <see cref="IAppPaths.PetsDirectory"/>。装完删完都要通知桌宠重新加载素材。
        /// </summary>
        public PetPackInstaller PetPacks { get; }

        /// <summary>
        /// 全局共享的模型选择（所有会话共用）。在任一会话里换模型都会改到这里，
        /// 同时写回 `agent.defaultProviderId / defaultModelId`，下次启动沿用。
        /// </summary>
        public ModelSelection DefaultModelSelection { get; }

        public ToolRegistry Tools { get; }

        /// <summary>本次启动的预设技能释放结果；能力市场与技能工具读的是同一份目录。</summary>
        public PresetSkillInstallReport PresetSkillInstall { get; }

        /// <summary>后台任务注册表：pwsh 的 run_in_background 与 job_* 工具共用；退出时统一终止。</summary>
        public BackgroundJobRegistry BackgroundJobs { get; }

        public ToolApprovalService Approvals { get; }

        /// <summary>提问通道：ask_user_question 挂起选择题，UI 通过 Changed 增删通知。</summary>
        public UserQuestionService Questions { get; }

        public ToolAuditLogWriter AuditWriter { get; }

        public ToolAuditLogService AuditLogs { get; }

        public AgentToolDispatcher Dispatcher { get; }

        public AgentToolDispatcherAdapter Executor { get; }

        public BuiltInToolDefinitionProvider ToolDefinitions { get; }

        public AgentSessionServices SessionServices { get; }

        public AgentRuntime Runtime { get; }

        /// <summary>子智能体协调器：委派准入、结算与完成通知都在这里。</summary>
        public SubagentCoordinator Subagents { get; }

        public LogFileService Logs { get; }

        public ConversationExporter Exporter { get; }

        /// <summary>Provider 或模型目录变化；设置页保存后触发，UI 刷新模型胶囊。</summary>
        public event EventHandler ProvidersChanged;

        /// <summary>
        /// 桌宠设置变化（开关、大小、睡觉时间、置顶）。设置页保存后触发，
        /// <see cref="Pet.PetHost"/> 据此立即生效，不用重启应用。
        /// </summary>
        public event EventHandler PetSettingsChanged;

        /// <summary>个人知识开关变化：关闭后左栏入口隐藏，已展开的知识库上下文收起。</summary>
        public event EventHandler KnowledgeSettingsChanged;

        /// <summary>
        /// 子智能体生命周期事件（父会话上的 <c>subagent.start</c> / <c>subagent.settled</c>）。
        /// 只供观察：UI 的树模型据此刷新，不落盘、不进模型。
        /// </summary>
        public event EventHandler<SubagentEventArgs> SubagentEventReceived;

        /// <summary>协调器把事件交到这里，再由 UI 线程订阅者消费。</summary>
        public void RaiseSubagentEvent(string parentSessionId, AgentEvent evt)
        {
            OnSubagentEvent(parentSessionId, evt);
        }

        /// <summary>协调器把事件交到这里，再由 UI 线程订阅者消费。</summary>
        private void OnSubagentEvent(string parentSessionId, AgentEvent evt)
        {
            EventHandler<SubagentEventArgs> handler = SubagentEventReceived;
            if (handler == null)
            {
                return;
            }

            try
            {
                handler(this, new SubagentEventArgs
                {
                    ParentSessionId = parentSessionId,
                    Event = evt
                });
            }
            catch (Exception exception)
            {
                Logger.Warn("subagent.event", "分发子智能体事件失败：" + exception.Message);
            }
        }

        /// <summary>设置页改完个人知识开关后调用；没有订阅者时什么都不做。</summary>
        public void NotifyKnowledgeSettingsChanged()
        {
            EventHandler handler = KnowledgeSettingsChanged;
            if (handler == null)
            {
                return;
            }

            try
            {
                handler(this, EventArgs.Empty);
            }
            catch (Exception exception)
            {
                Logger.Warn("knowledge.settings", "个人知识设置应用失败：" + exception.Message);
            }
        }

        /// <summary>设置页改完桌宠设置后调用；没有订阅者时什么都不做。</summary>
        public void NotifyPetSettingsChanged()
        {
            EventHandler handler = PetSettingsChanged;
            if (handler == null)
            {
                return;
            }

            try
            {
                handler(this, EventArgs.Empty);
            }
            catch (Exception exception)
            {
                Logger.Warn("pet.settings", "桌宠设置应用失败：" + exception.Message);
            }
        }

        /// <summary>
        /// 电脑操作的唯一激活入口（设置 → 代理 → 电脑操作）。打开时把 <c>computer-use</c> 预设释放成
        /// 用户级技能、工具进入模型清单；关闭时删掉由应用释放的副本并隐藏工具。
        /// 能力市场不展示这个技能，也不能从市场激活。
        /// </summary>
        public void SetComputerUseEnabled(bool enabled)
        {
            Settings.Agent.ComputerUse.Enabled = enabled;
            SaveSettings();
            SyncComputerUseSkill(enabled);
            if (!enabled && ComputerUse != null)
            {
                // 关闭开关立即释放桌面：不等设置页刷新，异步结束 helper 并隐藏光标。
                Task.Run(async () =>
                {
                    try
                    {
                        await ComputerUse.StopAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                    }
                });
            }

            lock (_gate)
            {
                // 技能目录缓存 60 秒；开关变化要让下一次请求立刻看到 / 看不到技能。
                _skillCatalogCache.Clear();
            }

            NotifyComputerUseSettingsChanged();
            Logger.Info(
                "computer-use.toggle",
                enabled ? "电脑操作已启用（用户级技能 + 工具注入）。" : "电脑操作已关闭（技能与工具已移除）。");
        }

        /// <summary>电脑操作设置变化：设置页刷新状态、主壳重算胶囊可见性。</summary>
        public event EventHandler ComputerUseSettingsChanged;

        public void NotifyComputerUseSettingsChanged()
        {
            EventHandler handler = ComputerUseSettingsChanged;
            if (handler == null)
            {
                return;
            }

            try
            {
                handler(this, EventArgs.Empty);
            }
            catch (Exception exception)
            {
                Logger.Warn("computer-use.settings", "电脑操作设置应用失败：" + exception.Message);
            }
        }

        /// <summary>把 computer-use 预设安装 / 撤销到用户级技能目录；失败只写日志。</summary>
        private void SyncComputerUseSkill(bool enabled)
        {
            PresetSkillPackage package = PresetSkills.Find(PresetSkills.ComputerUseId);
            if (package == null)
            {
                return;
            }

            try
            {
                var installer = new PresetSkillInstaller(Paths.UserSkillsDirectory);
                if (!enabled)
                {
                    installer.RemoveManaged(package);
                    return;
                }

                PresetSkillEntry entry = installer.InstallOne(package, true);
                if (entry.Action == PresetSkillAction.Failed || entry.Action == PresetSkillAction.Conflict)
                {
                    Logger.Warn("computer-use.skill", "电脑操作技能释放失败：" + entry.Describe());
                }
            }
            catch (Exception exception)
            {
                Logger.Warn("computer-use.skill", "电脑操作技能同步失败：" + exception.Message);
            }
        }

        private static bool IsComputerUseTool(string name)
        {
            return string.Equals(name, ToolNames.ComputerState, StringComparison.Ordinal)
                || string.Equals(name, ToolNames.ComputerAct, StringComparison.Ordinal)
                || string.Equals(name, ToolNames.ComputerApp, StringComparison.Ordinal)
                || string.Equals(name, ToolNames.ComputerEnd, StringComparison.Ordinal);
        }

        /// <summary>
        /// 读取供应商 /models 列表。每次都用当前 <see cref="Http"/>，代理切换后不会拿到旧连接。
        /// 网络与 HTTP 错误以异常抛出，由设置页转成表单提示。
        /// </summary>
        public Task<IReadOnlyList<ModelCatalogEntry>> ListModelsAsync(
            string baseUrl,
            string api,
            string apiKey,
            System.Threading.CancellationToken cancellationToken)
        {
            ModelCatalogClient client = _modelCatalog ?? new ModelCatalogClient(Http);
            return client.ListAsync(baseUrl, api, apiKey, cancellationToken);
        }

        /// <summary>把当前设置写回 config.json。异常向上抛，由调用方提示。</summary>
        public void SaveSettings()
        {
            Settings.Agent = AgentSettings.Normalize(Settings.Agent);
            SettingsStore.Save(Settings);

            bool enabled = Settings.Agent.Knowledge.Enabled;
            if (_knowledgeEnabled != enabled)
            {
                _knowledgeEnabled = enabled;
                NotifyKnowledgeSettingsChanged();
            }

            string hotkey = Settings.Agent.ComputerUse.StopHotkey;
            if (!string.Equals(_computerUseHotkey, hotkey, StringComparison.Ordinal))
            {
                _computerUseHotkey = hotkey;
                NotifyComputerUseSettingsChanged();
            }
        }

        /// <summary>
        /// 自动刷新已配置供应商的模型目录：对每个有 Base URL 的供应商请求 <c>/models</c>
        /// （密钥取 secrets.dat，缺失时回退环境变量），只把缺失的模型追加进 providers.json。
        /// 已有模型保留用户设置，不删除、不覆盖；网络失败按供应商跳过并写日志，不中断其它供应商。
        /// 同一时刻只允许一次刷新，第二次调用会返回 <see cref="ProviderModelRefreshResult.Skipped"/>。
        /// </summary>
        public async Task<ProviderModelRefreshResult> RefreshProviderModelsAsync(
            CancellationToken cancellationToken)
        {
            if (!await _modelRefreshGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            {
                return new ProviderModelRefreshResult { Skipped = true };
            }

            try
            {
                ProviderCatalog catalog = ProviderConfigStore.Load();
                var providers = new List<ProviderDefinition>();
                if (catalog != null && catalog.Providers != null)
                {
                    foreach (ProviderDefinition provider in catalog.Providers)
                    {
                        if (provider != null && !string.IsNullOrWhiteSpace(provider.BaseUrl))
                        {
                            providers.Add(provider);
                        }
                    }
                }

                if (providers.Count == 0)
                {
                    return new ProviderModelRefreshResult();
                }

                var tasks = new Task<ProviderModelFetch>[providers.Count];
                for (int i = 0; i < providers.Count; i++)
                {
                    tasks[i] = FetchProviderModelsAsync(providers[i], cancellationToken);
                }

                ProviderModelFetch[] fetches = await Task.WhenAll(tasks).ConfigureAwait(false);
                var successes = new List<ProviderModelFetch>();
                int failed = 0;
                foreach (ProviderModelFetch fetch in fetches)
                {
                    if (fetch == null)
                    {
                        continue;
                    }

                    if (fetch.Failed)
                    {
                        failed++;
                    }
                    else if (fetch.Entries != null)
                    {
                        successes.Add(fetch);
                    }
                }

                var result = new ProviderModelRefreshResult
                {
                    AttemptedProviders = providers.Count,
                    FetchedProviders = successes.Count,
                    FailedProviders = failed
                };

                if (successes.Count == 0)
                {
                    if (failed > 0)
                    {
                        Logger.Warn(
                            "providers.autorefresh",
                            "自动刷新模型目录：没有供应商返回列表，失败 " + failed + " 个。");
                    }

                    return result;
                }

                await ApplyFetchedModelsAsync(successes, result).ConfigureAwait(false);
                return result;
            }
            finally
            {
                _modelRefreshGate.Release();
            }
        }

        /// <summary>
        /// 启动 / 首次引导完成后调用：后台自动刷新模型目录，不阻塞 UI，失败只写日志。
        /// </summary>
        public void RefreshProviderModelsInBackground()
        {
            Task task = RefreshProviderModelsAsync(CancellationToken.None);
            task.ContinueWith(
                t =>
                {
                    if (t.Exception != null)
                    {
                        Logger.Warn(
                            "providers.autorefresh",
                            "自动刷新模型目录失败：" + t.Exception.GetBaseException().Message);
                    }
                },
                TaskScheduler.Default);
        }

        /// <summary>
        /// 切换全局默认模型：所有会话共用，立即持久化。返回 false 表示这个模型不在目录里。
        /// </summary>
        public bool SetDefaultModel(string providerId, string modelId)
        {
            ModelDescriptor model = Models.Resolve(providerId, modelId);
            if (model == null)
            {
                return false;
            }

            return DefaultModelSelection.Set(model.ProviderId, model.ModelId);
        }

        /// <summary>当前默认模型描述符；目录里找不到时退回注册表的兜底模型。</summary>
        public ModelDescriptor ResolveDefaultModel()
        {
            ModelSelection selection = DefaultModelSelection;
            return Models.Resolve(selection.ProviderId, selection.ModelId) ?? Models.GetDefault();
        }

        /// <summary>
        /// 设置全局推理等级（<c>null</c> / <c>low</c> / <c>medium</c> / <c>high</c>）并立即落盘。
        /// 和模型一样是所有会话共用的配置：改完之后下一次请求就按新等级发送。
        /// </summary>
        public void SetReasoningEffort(string effort)
        {
            string normalized = NormalizeReasoningEffort(effort);
            if (string.Equals(Settings.Agent.ReasoningEffort, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            Settings.Agent.ReasoningEffort = normalized;
            SaveSettings();
        }

        /// <summary>空串与未知值都归一成 <c>null</c>（默认档，不发 reasoning_effort）。</summary>
        public static string NormalizeReasoningEffort(string effort)
        {
            return AgentSettings.NormalizeReasoningEffort(effort);
        }

        /// <summary>保存 Provider 配置并热切换注册表。校验失败返回错误列表，不写盘。</summary>
        public IReadOnlyList<string> SaveProviders(ProviderCatalog catalog)
        {
            // 与自动刷新共用一把写锁：后台刷新不会在用户保存到一半时覆盖目录。
            lock (_catalogWriteGate)
            {
                return SaveProvidersCore(catalog);
            }
        }

        private IReadOnlyList<string> SaveProvidersCore(ProviderCatalog catalog)
        {
            IReadOnlyList<string> errors = ProviderConfigValidator.Validate(catalog);
            if (errors.Count > 0)
            {
                return errors;
            }

            ProviderConfigStore.Save(catalog);
            RebuildHttpTransport();

            // 目录变化后保留用户当前选的模型；它已经不在目录里时才退回兜底模型。
            ModelDescriptor fallback = Models.Resolve(
                DefaultModelSelection.ProviderId,
                DefaultModelSelection.ModelId) ?? Models.GetDefault();
            if (fallback == null)
            {
                // 目录被清空：共享选择与设置一起清掉，下次拿到模型时再落定。
                DefaultModelSelection.Set(null, null);
                Settings.Agent.DefaultProviderId = null;
                Settings.Agent.DefaultModelId = null;
                SaveSettings();
            }
            else
            {
                DefaultModelSelection.Set(fallback.ProviderId, fallback.ModelId);
            }

            Logger.Info("providers.saved", "Provider 配置已更新：" + catalog.Providers.Count + " 个。");

            EventHandler handler = ProvidersChanged;
            if (handler != null)
            {
                try
                {
                    handler(this, EventArgs.Empty);
                }
                catch (Exception)
                {
                }
            }

            return errors;
        }

        public void RebuildHttpTransport()
        {
            // HttpClient 的代理设置在构造时确定；代理变化后重建 transport 与注册表。
            // 旧 transport 延迟释放，避免打断正在流式生成的请求。
            HttpTransport previous = Http;
            Http = new HttpTransport(new HttpTransportOptions
            {
                ProxyMode = Settings.Agent.ProxyMode,
                ProxyUrl = Settings.Agent.ProxyUrl,
                ConnectTimeoutSeconds = 20,
                UserAgent = "MiaoWu/" + MiaoWu.Core.AppInfo.Version
            });

            Models = new ModelRegistry(
                ProviderConfigStore.Load(),
                Credentials,
                new IModelApi[]
                {
                    new OpenAiCompletionsApi(Http),
                    new AnthropicMessagesApi(Http)
                });

            SessionServices.Models = Models;

            if (previous != null)
            {
                System.Threading.Tasks.Task.Run(async () =>
                {
                    await System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(90)).ConfigureAwait(false);
                    try
                    {
                        previous.Dispose();
                    }
                    catch (Exception)
                    {
                    }
                });
            }
        }

        /// <summary>
        /// 切换知识库位置（设置页「知识库位置 → 更改」）。目标已有库就直接切换，
        /// 空目录则从旧库复制一份再切换；失败保留旧配置，返回中文原因。
        /// settings_set 永远不允许改这个键，因为迁移必须由用户确认。
        /// </summary>
        public bool TryChangeKnowledgeRoot(string newRoot, out string error)
        {
            error = null;
            KnowledgeSettings knowledge = Settings.Agent.Knowledge ?? new KnowledgeSettings();
            Settings.Agent.Knowledge = knowledge;
            string oldRoot = KnowledgeRootPolicy.Resolve(knowledge.Root, Paths.DataDirectory);

            if (string.IsNullOrWhiteSpace(newRoot))
            {
                knowledge.Root = string.Empty;
                SaveSettings();
                return true;
            }

            var workspacePaths = new List<string>();
            WorkspaceCollection collection = WorkspaceStore.Load();
            if (collection != null && collection.Workspaces != null)
            {
                foreach (Workspace workspace in collection.Workspaces)
                {
                    if (workspace != null && !string.IsNullOrWhiteSpace(workspace.Path))
                    {
                        workspacePaths.Add(workspace.Path);
                    }
                }
            }

            error = KnowledgeRootPolicy.Validate(
                newRoot,
                KnowledgeRootPolicy.DefaultRoot(Paths.DataDirectory),
                AppDomain.CurrentDomain.BaseDirectory,
                Environment.GetEnvironmentVariable("windir"),
                workspacePaths);
            if (error != null)
            {
                return false;
            }

            string target = Path.GetFullPath(newRoot.Trim());
            if (string.Equals(target, oldRoot, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            try
            {
                bool targetHasLibrary = File.Exists(Path.Combine(target, "knowledge.json"))
                    || Directory.Exists(Path.Combine(target, "wiki"));

                if (!targetHasLibrary && Directory.Exists(target))
                {
                    string[] existing = Directory.GetFileSystemEntries(target);
                    if (existing.Length > 0)
                    {
                        error = "目标目录不是空的，也不是知识库；请换一个空目录。";
                        return false;
                    }
                }

                if (!targetHasLibrary && Directory.Exists(oldRoot))
                {
                    CopyDirectory(oldRoot, target);
                }
                else if (!Directory.Exists(target))
                {
                    Directory.CreateDirectory(target);
                }

                knowledge.Root = target;
                SaveSettings();
                try
                {
                    Knowledge.RebuildIndex();
                }
                catch (Exception exception)
                {
                    Logger.Warn("knowledge.root", "切换知识库后重建索引失败：" + exception.Message);
                }

                Logger.Info("knowledge.root", "知识库位置已切换到 " + target);
                return true;
            }
            catch (Exception exception)
            {
                error = "迁移知识库失败：" + exception.Message;
                Logger.Warn("knowledge.root", error);
                return false;
            }
        }

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (string file in Directory.GetFiles(source))
            {
                string target = Path.Combine(destination, Path.GetFileName(file));
                File.Copy(file, target, true);
            }

            foreach (string directory in Directory.GetDirectories(source))
            {
                CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
            }
        }

        public WorkspaceConversationStore GetStore(Workspace workspace)
        {
            return SessionCatalog.GetStore(workspace);
        }

        /// <summary>
        /// 工作区版本服务：按工作区路径缓存。版本库跟着工作区走
        /// （<c>&lt;workspace&gt;\.miaowu\versions</c>），切换工作区就换实例。
        /// </summary>
        public WorkspaceVersionService GetVersionService(Workspace workspace)
        {
            if (workspace == null || string.IsNullOrWhiteSpace(workspace.Path))
            {
                throw new ArgumentException("工作区路径不能为空。", nameof(workspace));
            }

            lock (_gate)
            {
                WorkspaceVersionService service;
                if (_versionServices.TryGetValue(workspace.Path, out service))
                {
                    return service;
                }

                service = new WorkspaceVersionService(
                    workspace.Path,
                    SystemClock.Instance,
                    Logger,
                    () => Settings.Agent.Versions,
                    Paths.LogsDirectory);
                _versionServices[workspace.Path] = service;
                return service;
            }
        }

        /// <summary>写工具的轮次改动捕获；随应用生命周期存在，会话关闭时丢弃该会话的记录。</summary>
        public TurnChangeCapture TurnChangeCapture { get; private set; }

        /// <summary>
        /// 每轮改动统计：按工作区缓存（底层是同一个工作区的版本库）。
        /// 版本历史关闭时它仍然可用——卡片只列写工具改过的文件。
        /// </summary>
        public TurnChangesRecorder GetTurnChangesRecorder(Workspace workspace)
        {
            if (workspace == null || string.IsNullOrWhiteSpace(workspace.Path))
            {
                return null;
            }

            lock (_gate)
            {
                TurnChangesRecorder recorder;
                if (_turnChangesRecorders.TryGetValue(workspace.Path, out recorder))
                {
                    return recorder;
                }

                recorder = new TurnChangesRecorder(
                    workspace.Path,
                    GetVersionService(workspace),
                    TurnChangeCapture,
                    () => Settings.Agent.Versions,
                    () => Settings.Agent.TurnChanges,
                    Logger,
                    SystemClock.Instance);
                _turnChangesRecorders[workspace.Path] = recorder;
                return recorder;
            }
        }

        /// <summary>
        /// 右栏版本页的按文件对比：与每轮改动卡片的悬停预览共用同一份构建器
        /// （只读清单 + 按哈希读 blob + 统一 diff）。
        /// </summary>
        public Task<MiaoWu.Core.Versions.TurnFileDiff> GetVersionFileDiffAsync(
            Workspace workspace,
            string snapshotId,
            string parentId,
            string relativePath,
            CancellationToken cancellationToken)
        {
            WorkspaceVersionService service = GetVersionService(workspace);
            int maxBytes = Settings.Agent.TurnChanges == null
                ? MiaoWu.Core.Settings.TurnChangesSettings.DefaultMaxFileBytes
                : Settings.Agent.TurnChanges.MaxFileBytes;
            return VersionFileDiffBuilder.BuildAsync(
                service,
                snapshotId,
                parentId,
                relativePath,
                maxBytes,
                cancellationToken);
        }

        /// <summary>
        /// 每轮提问前的检查点：没开自动保存 / 每轮提问前保存时返回 <c>null</c>；
        /// 失败只写日志，不阻塞这一轮发送。
        /// </summary>
        public async Task<string> CaptureTurnCheckpointAsync(
            Workspace workspace,
            string sessionId,
            int turn,
            CancellationToken cancellationToken)
        {
            WorkspaceVersionSettings settings = Settings.Agent.Versions;
            if (settings == null || !settings.Enabled || !settings.CaptureOnTurnStart)
            {
                return null;
            }

            try
            {
                // 上一轮的改动统计可能超时留在后台：先等它收尾，否则基线会混进它的写入。
                TurnChangesRecorder recorder = GetTurnChangesRecorder(workspace);
                if (recorder != null)
                {
                    await recorder
                        .WaitForIdleAsync(sessionId, cancellationToken)
                        .ConfigureAwait(false);
                }

                WorkspaceVersionService service = GetVersionService(workspace);
                MiaoWu.Core.Versions.TurnCheckpoint checkpoint = await service
                    .CaptureTurnCheckpointAsync(sessionId, turn, cancellationToken)
                    .ConfigureAwait(false);
                return checkpoint == null ? null : checkpoint.SnapshotId;
            }
            catch (Exception exception)
            {
                Logger.Warn("versions.checkpoint", "提问前快照失败：" + exception.Message);
                return null;
            }
        }

        /// <summary>
        /// 会话目标状态：按会话 ID 缓存，首次访问时从 <c>.miaowu\goals\{sessionId}.json</c> 载入。
        /// 工作区路径非法或会话 ID 不合法时退回纯内存状态，不影响会话本身。
        /// </summary>
        public SessionGoalState GetGoalState(Workspace workspace, string sessionId)
        {
            if (workspace == null || string.IsNullOrWhiteSpace(sessionId))
            {
                return null;
            }

            lock (_gate)
            {
                SessionGoalState state;
                if (_goals.TryGetValue(sessionId, out state))
                {
                    return state;
                }

                try
                {
                    string path = AgentWorkspaceLayout.GetGoalFilePath(workspace.Path, sessionId);
                    state = new SessionGoalState(new GoalFileStore(path));
                }
                catch (Exception exception)
                {
                    Logger.Warn("goal.store", "目标状态文件不可用，退回内存状态：" + exception.Message);
                    state = new SessionGoalState();
                }

                _goals[sessionId] = state;
                return state;
            }
        }

        /// <summary>轮末统计的薄包装：服务按工作区缓存，异常已经在 recorder 里吞掉。</summary>
        private Task<MiaoWu.Core.Versions.TurnChanges> RecordTurnChangesAsync(
            Workspace workspace,
            MiaoWu.Core.Versions.TurnChangesRequest request,
            CancellationToken cancellationToken)
        {
            TurnChangesRecorder recorder = GetTurnChangesRecorder(workspace);
            if (recorder == null)
            {
                return Task.FromResult<MiaoWu.Core.Versions.TurnChanges>(null);
            }

            return recorder.RecordAsync(request, cancellationToken);
        }

        public AgentSessionOptions CreateSessionOptions(
            Workspace workspace,
            string sessionId,
            string providerId,
            string modelId)
        {
            // 子智能体：每个会话都带一个绑定自身的委派窄接口与树内身份。
            // 关掉开关时两者都不注入，身份段与深度段因此不渲染（模型也看不到工具）。
            SubagentSettings subagentSettings = Settings.Agent.Subagents ?? new SubagentSettings();
            MiaoWu.Core.Agents.Subagents.SubagentIdentity identity = null;
            MiaoWu.Core.Agents.Subagents.ISubagentDelegation delegation = null;
            if (subagentSettings.Enabled && Subagents != null)
            {
                identity = Subagents.ResolveIdentityForSession(sessionId, workspace);
                delegation = Subagents.CreateDelegation(identity, subagentSettings.MaxDepth);
            }

            return new AgentSessionOptions
            {
                SessionId = sessionId,
                WorkspaceId = workspace.Id,
                WorkspaceRoot = workspace.Path,
                Store = GetStore(workspace),
                SystemPrompt = Settings.Agent.SystemPrompt,
                ProviderId = providerId ?? DefaultModelSelection.ProviderId ?? Settings.Agent.DefaultProviderId,
                ModelId = modelId ?? DefaultModelSelection.ModelId ?? Settings.Agent.DefaultModelId,
                Temperature = Settings.Agent.Temperature,
                MaxOutputTokens = Settings.Agent.MaxOutputTokens,
                ReasoningEffort = NormalizeReasoningEffort(Settings.Agent.ReasoningEffort),
                ReasoningEffortProvider = () => NormalizeReasoningEffort(Settings.Agent.ReasoningEffort),
                HistoryLimit = Settings.Agent.HistoryLimit,
                Context = Settings.Agent.Context,
                ContextProvider = () => Settings.Agent.Context,
                SkillCatalogProvider = Settings.Agent.SkillsEnabled
                    ? (Func<IReadOnlyList<string>>)(() => BuildSkillCatalog(workspace))
                    : null,
                MaxToolCallsPerTurn = Settings.Agent.MaxToolCallsPerTurn,
                MaxParallelToolCalls = Settings.Agent.MaxParallelTools,
                ApprovalPolicy = Settings.Agent.ApprovalPolicy,
                ApprovalPolicyProvider = () => Settings.Agent.ApprovalPolicy,
                // 权限档位是会话级状态：新会话默认“默认权限”，之后由输入框切换。
                PermissionMode = PermissionMode.WorkspaceWrite,
                // 命令沙箱按工作区复用：受限令牌 + 工作区 ACL，初始化失败会自动退回逐次审批。
                CommandSandboxFactory = CommandSandboxFactory.ForWorkspace,
                Goals = GetGoalState(workspace, sessionId),
                GoalContinuation = Settings.Agent.GoalAutoContinue,
                GoalContinuationProvider = () => Settings.Agent.GoalAutoContinue,
                AutoTitle = Settings.Agent.AutoTitle,
                // 子智能体身份与委派通道：根是 lead，子级由协调器覆盖这些字段。
                Self = identity,
                Subagents = delegation,
                SubagentMaxDepth = subagentSettings.MaxDepth,
                // 每轮提问前拍一个工作区检查点，供「编辑历史提问」回退（docs/04 §11.3）。
                TurnCheckpointProvider = (checkpointSessionId, checkpointTurn, checkpointToken) =>
                    CaptureTurnCheckpointAsync(workspace, checkpointSessionId, checkpointTurn, checkpointToken),
                // 轮末改动卡片：版本快照对 + 写工具捕获，结果落进 turn.changes 并发布事件。
                TurnChangesRecorder = (request, token) =>
                    RecordTurnChangesAsync(workspace, request, token),
                TurnChangeCapture = TurnChangeCapture,
                // 桌宠只观察，不订阅：不占 SubscriberCount，也不影响热会话淘汰。
                ActivitySink = Activities
            };
        }

        /// <summary>
        /// 会话系统提示里的技能目录：一行一个“名称：一句话”，只列当前工作区启用的有效技能。
        /// 扫描磁盘较慢，按工作区缓存 60 秒；技能启停后最多一分钟生效（正文仍按 skill 工具实时加载）。
        /// </summary>
        private IReadOnlyList<string> BuildSkillCatalog(Workspace workspace)
        {
            if (!Settings.Agent.SkillsEnabled || workspace == null || string.IsNullOrWhiteSpace(workspace.Path))
            {
                return null;
            }

            string root = workspace.Path;
            DateTimeOffset now = SystemClock.Instance.UtcNow;
            lock (_gate)
            {
                CachedSkillCatalog cached;
                if (_skillCatalogCache.TryGetValue(root, out cached)
                    && now - cached.At < TimeSpan.FromSeconds(60))
                {
                    return cached.Lines;
                }
            }

            var lines = new List<string>();
            try
            {
                SkillCatalog catalog = _skillCatalog.Load(root);
                foreach (SkillDescriptor skill in catalog.Skills ?? new List<SkillDescriptor>())
                {
                    if (skill == null || !skill.IsValid || !skill.IsEnabled)
                    {
                        continue;
                    }

                    // 电脑操作关闭时连用户自己放的同名技能也不进目录：
                    // 激活入口只有设置页，工具不在清单里时技能正文没有意义。
                    if (PresetSkills.IsHiddenFromMarket(skill.Name)
                        && !Settings.Agent.ComputerUse.Enabled)
                    {
                        continue;
                    }

                    string description = (skill.Description ?? string.Empty)
                        .Replace("\r", " ")
                        .Replace("\n", " ")
                        .Trim();
                    if (description.Length > 120)
                    {
                        description = description.Substring(0, 120) + "…";
                    }

                    lines.Add(string.IsNullOrEmpty(description)
                        ? skill.Name
                        : skill.Name + "：" + description);
                }

                lines.Sort(StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception exception)
            {
                Logger.Warn("skill.catalog", "读取技能目录失败：" + exception.Message);
            }

            lock (_gate)
            {
                _skillCatalogCache[root] = new CachedSkillCatalog
                {
                    At = now,
                    Lines = lines
                };
            }

            return lines;
        }

        private sealed class CachedSkillCatalog
        {
            public DateTimeOffset At;
            public IReadOnlyList<string> Lines;
        }

        /// <summary>导出当前工作区的全部会话。</summary>
        public string ExportWorkspace(Workspace workspace)
        {
            WorkspaceConversationStore store = GetStore(workspace);
            ConversationIndex index = store.LoadIndexAsync(System.Threading.CancellationToken.None)
                .GetAwaiter()
                .GetResult();

            var transcripts = new List<ConversationTranscript>();
            foreach (ConversationIndexEntry entry in index.Sessions)
            {
                ConversationTranscript transcript = store
                    .LoadAsync(entry.SessionId, System.Threading.CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();

                if (transcript != null)
                {
                    transcripts.Add(transcript);
                }
            }

            return Exporter.ExportAll(transcripts, workspace.Path);
        }

        /// <summary>导出所有已添加工作区的会话。</summary>
        public string ExportAllWorkspaces()
        {
            WorkspaceCollection collection = WorkspaceStore.Load() ?? new WorkspaceCollection();
            var transcripts = new List<ConversationTranscript>();

            foreach (Workspace workspace in collection.Workspaces ?? new List<Workspace>())
            {
                try
                {
                    WorkspaceConversationStore store = GetStore(workspace);
                    ConversationIndex index = store.LoadIndexAsync(System.Threading.CancellationToken.None)
                        .GetAwaiter()
                        .GetResult();

                    foreach (ConversationIndexEntry entry in index.Sessions)
                    {
                        ConversationTranscript transcript = store
                            .LoadAsync(entry.SessionId, System.Threading.CancellationToken.None)
                            .GetAwaiter()
                            .GetResult();

                        if (transcript != null)
                        {
                            transcripts.Add(transcript);
                        }
                    }
                }
                catch (Exception exception)
                {
                    Logger.Warn("export.workspace", "导出工作区失败：" + exception.Message);
                }
            }

            return Exporter.ExportAll(transcripts, null);
        }

        public void CleanupToolOutputCache()
        {
            try
            {
                string root = Paths.ToolOutputCacheDirectory;
                if (!Directory.Exists(root))
                {
                    return;
                }

                DateTime cutoff = DateTime.UtcNow.AddDays(-7);
                foreach (string directory in Directory.GetDirectories(root))
                {
                    var info = new DirectoryInfo(directory);
                    if (info.CreationTimeUtc < cutoff && info.GetFiles().Length == 0)
                    {
                        info.Delete(true);
                    }
                }

                foreach (string file in Directory.GetFiles(root, "*.txt", SearchOption.AllDirectories))
                {
                    var info = new FileInfo(file);
                    if (info.LastWriteTimeUtc < cutoff)
                    {
                        info.Delete();
                    }
                }
            }
            catch (Exception)
            {
            }
        }

        /// <summary>
        /// 日程投递：把 prompt 作为用户消息排进目标会话。只支持“当前会话”目标；
        /// 会话不在内存时按 workspaceId 重新装载，工作区已删除则只记日志。
        /// </summary>
        private async Task DeliverScheduleAsync(ScheduleDefinition definition)
        {
            if (definition == null || string.IsNullOrWhiteSpace(definition.Prompt))
            {
                return;
            }

            try
            {
                IAgentSession session;
                if (definition.Target == ScheduleTarget.ThisSession)
                {
                    session = string.IsNullOrWhiteSpace(definition.SessionId)
                        ? null
                        : Runtime.Find(definition.SessionId);

                    if (session == null)
                    {
                        Workspace workspace = FindWorkspace(definition.WorkspaceId);
                        if (workspace == null || string.IsNullOrWhiteSpace(definition.SessionId))
                        {
                            Logger.Warn("schedule.deliver", "找不到定时任务的会话或工作区：" + definition.Id);
                            return;
                        }

                        session = await Runtime.GetOrCreateAsync(
                            CreateSessionOptions(
                                workspace,
                                definition.SessionId,
                                definition.ProviderId,
                                definition.ModelId),
                            CancellationToken.None);
                    }
                }
                else
                {
                    Workspace workspace = FindWorkspace(definition.WorkspaceId);
                    if (workspace == null)
                    {
                        Logger.Warn("schedule.deliver", "找不到定时任务的工作区：" + definition.Id);
                        return;
                    }

                    // new_once 复用首次创建的会话；new 每次都开一个新会话。
                    bool reuse = definition.Target == ScheduleTarget.NewOnce
                        && !string.IsNullOrWhiteSpace(definition.SessionId);
                    string sessionId = reuse
                        ? definition.SessionId
                        : "s_" + Guid.NewGuid().ToString("N").Substring(0, 12);

                    if (!reuse)
                    {
                        Schedules.UpdateSession(definition.Id, sessionId);
                    }

                    session = await Runtime.GetOrCreateAsync(
                        CreateSessionOptions(
                            workspace,
                            sessionId,
                            definition.ProviderId,
                            definition.ModelId),
                        CancellationToken.None);
                }

                var input = new AgentInput
                {
                    ClientMessageId = "m_" + Guid.NewGuid().ToString("N").Substring(0, 10),
                    Blocks = new List<AgentContentBlock>
                    {
                        new AgentContentBlock { Type = "text", Text = definition.Prompt }
                    },
                    ProviderId = definition.ProviderId,
                    ModelId = definition.ModelId,
                    ReasoningEffort = definition.ReasoningEffort
                };

                await session.SendAsync(input, AgentSendMode.Queue, CancellationToken.None);
                Logger.Info("schedule.deliver", "已投递定时任务 " + definition.Id + "。");
            }
            catch (Exception exception)
            {
                Logger.Warn("schedule.deliver", "投递定时任务失败：" + exception.Message);
            }
        }

        private Workspace FindWorkspace(string workspaceId)
        {
            if (string.IsNullOrWhiteSpace(workspaceId))
            {
                return null;
            }

            WorkspaceCollection collection = WorkspaceStore.Load();
            if (collection == null || collection.Workspaces == null)
            {
                return null;
            }

            for (int i = 0; i < collection.Workspaces.Count; i++)
            {
                Workspace workspace = collection.Workspaces[i];
                if (workspace != null && string.Equals(workspace.Id, workspaceId, StringComparison.Ordinal))
                {
                    return workspace;
                }
            }

            return null;
        }

        /// <summary>
        /// 按会话 id 找它所属的工作区（子智能体的冷恢复要用）：扫各工作区索引，
        /// 命中后缓存；索引里没有这个会话时返回 <c>null</c>。
        /// </summary>
        private Workspace FindWorkspaceBySession(string sessionId)
        {
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                return null;
            }

            lock (_gate)
            {
                Workspace cached;
                if (_workspaceBySession.TryGetValue(sessionId, out cached))
                {
                    return cached;
                }
            }

            WorkspaceCollection collection = WorkspaceStore.Load();
            if (collection == null || collection.Workspaces == null)
            {
                return null;
            }

            for (int i = 0; i < collection.Workspaces.Count; i++)
            {
                Workspace workspace = collection.Workspaces[i];
                if (workspace == null || string.IsNullOrWhiteSpace(workspace.Path))
                {
                    continue;
                }

                try
                {
                    ConversationIndex index = GetStore(workspace)
                        .LoadIndexAsync(CancellationToken.None)
                        .GetAwaiter()
                        .GetResult();
                    if (index == null || index.Sessions == null)
                    {
                        continue;
                    }

                    foreach (ConversationIndexEntry entry in index.Sessions)
                    {
                        if (entry != null
                            && string.Equals(entry.SessionId, sessionId, StringComparison.Ordinal))
                        {
                            lock (_gate)
                            {
                                _workspaceBySession[sessionId] = workspace;
                            }

                            return workspace;
                        }
                    }
                }
                catch (Exception exception)
                {
                    Logger.Warn("subagent.workspace", "扫描工作区索引失败：" + exception.Message);
                }
            }

            return null;
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
            }

            try
            {
                DefaultModelSelection.Changed -= OnDefaultModelSelectionChanged;
            }
            catch (Exception)
            {
            }

            try
            {
                ComputerUse.Dispose();
            }
            catch (Exception)
            {
            }

            try
            {
                Subagents.Dispose();
            }
            catch (Exception)
            {
            }

            try
            {
                Runtime.Dispose();
            }
            catch (Exception)
            {
            }

            try
            {
                BackgroundJobs.Dispose();
            }
            catch (Exception)
            {
            }

            try
            {
                Schedules.Dispose();
            }
            catch (Exception)
            {
            }

            try
            {
                Http.Dispose();
            }
            catch (Exception)
            {
            }

            Logger.Info("app.exit", "服务已释放。");
            Logger.Dispose();
        }

        /// <summary>
        /// 请求单个供应商的模型列表。没有密钥时跳过（不失败）；
        /// 超时或网络错误只记日志，不影响其它供应商。
        /// </summary>
        private async Task<ProviderModelFetch> FetchProviderModelsAsync(
            ProviderDefinition provider,
            CancellationToken cancellationToken)
        {
            try
            {
                ProviderCredential credential = await Models
                    .ResolveCredentialAsync(provider.Id, cancellationToken)
                    .ConfigureAwait(false);
                if (credential == null || !credential.HasKey)
                {
                    return ProviderModelFetch.Skipped(provider.Id);
                }

                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(20));
                    IReadOnlyList<ModelCatalogEntry> entries = await ListModelsAsync(
                            provider.BaseUrl,
                            provider.Api,
                            credential.ApiKey,
                            timeout.Token)
                        .ConfigureAwait(false);
                    return ProviderModelFetch.Success(provider.Id, entries);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                Logger.Warn("providers.autorefresh", provider.Id + "：获取模型列表超时。");
                return ProviderModelFetch.Failure(provider.Id);
            }
            catch (Exception exception)
            {
                Logger.Warn(
                    "providers.autorefresh",
                    provider.Id + "：获取模型列表失败：" + exception.Message);
                return ProviderModelFetch.Failure(provider.Id);
            }
        }

        /// <summary>
        /// 把取到的模型列表合并进最新的 providers.json 并热切换注册表。
        /// 有 UI 线程时切回 Dispatcher 执行，避免与设置页的读改写并发。
        /// </summary>
        private Task ApplyFetchedModelsAsync(
            IReadOnlyList<ProviderModelFetch> fetches,
            ProviderModelRefreshResult result)
        {
            Func<ProviderModelRefreshResult> apply = () =>
            {
                lock (_catalogWriteGate)
                {
                    ProviderCatalog latest = ProviderConfigStore.Load();
                    var additions = new List<string>();
                    int addedTotal = 0;

                    foreach (ProviderModelFetch fetch in fetches)
                    {
                        ProviderDefinition provider = latest.FindProvider(fetch.ProviderId);
                        if (provider == null)
                        {
                            continue;
                        }

                        int added = ProviderModelCatalogMerge.Merge(provider, fetch.Entries);
                        if (added > 0)
                        {
                            addedTotal += added;
                            additions.Add(provider.Id + " +" + added);
                        }
                    }

                    if (addedTotal == 0)
                    {
                        Logger.Info("providers.autorefresh", "模型目录已是最新，没有新增模型。");
                        return result;
                    }

                    IReadOnlyList<string> errors = SaveProviders(latest);
                    if (errors.Count > 0)
                    {
                        Logger.Warn(
                            "providers.autorefresh",
                            "模型目录保存失败：" + string.Join("；", errors));
                        return result;
                    }

                    result.AddedModels = addedTotal;
                    Logger.Info(
                        "providers.autorefresh",
                        "自动更新模型目录：" + string.Join("，", additions) + "。");
                    return result;
                }
            };

            System.Windows.Threading.Dispatcher dispatcher = System.Windows.Application.Current == null
                ? null
                : System.Windows.Application.Current.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                return dispatcher.InvokeAsync(apply).Task;
            }

            apply();
            return Task.CompletedTask;
        }

        /// <summary>一次供应商模型列表请求的结果；Entries 为空表示没取到列表。</summary>
        private sealed class ProviderModelFetch
        {
            private ProviderModelFetch(
                string providerId,
                IReadOnlyList<ModelCatalogEntry> entries,
                bool failed)
            {
                ProviderId = providerId;
                Entries = entries;
                Failed = failed;
            }

            public string ProviderId { get; }

            public IReadOnlyList<ModelCatalogEntry> Entries { get; }

            public bool Failed { get; }

            public static ProviderModelFetch Success(
                string providerId,
                IReadOnlyList<ModelCatalogEntry> entries)
            {
                return new ProviderModelFetch(providerId, entries, false);
            }

            public static ProviderModelFetch Failure(string providerId)
            {
                return new ProviderModelFetch(providerId, null, true);
            }

            public static ProviderModelFetch Skipped(string providerId)
            {
                return new ProviderModelFetch(providerId, null, false);
            }
        }

        private void ApplyDefaultModelFromSettings()
        {
            ModelDescriptor fallback = Models.Resolve(
                Settings.Agent.DefaultProviderId,
                Settings.Agent.DefaultModelId);

            if (fallback == null)
            {
                fallback = Models.GetDefault();
            }

            if (fallback == null)
            {
                return;
            }

            Settings.Agent.DefaultProviderId = fallback.ProviderId;
            Settings.Agent.DefaultModelId = fallback.ModelId;
            DefaultModelSelection.Set(fallback.ProviderId, fallback.ModelId);
        }

        /// <summary>共享模型变了：写回 config.json，下次启动仍是同一个模型。</summary>
        private void OnDefaultModelSelectionChanged(object sender, EventArgs e)
        {
            Settings.Agent.DefaultProviderId = DefaultModelSelection.ProviderId;
            Settings.Agent.DefaultModelId = DefaultModelSelection.ModelId;

            try
            {
                SaveSettings();
            }
            catch (Exception exception)
            {
                Logger.Warn("settings.model", "默认模型保存失败：" + exception.Message);
            }
        }

        private IReadOnlyDictionary<string, string> BuildDiagnostics()
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                { "版本", MiaoWu.Core.AppInfo.Version },
                { "数据目录", Paths.RootDirectory },
                { "Provider 数", Models.Providers.Count.ToString() },
                { "模型数", Models.Models.Count.ToString() },
                { "工具数", Tools.GetAll().Count.ToString() },
                { "待审批", Approvals.GetPendingCount().ToString() },
                { "代理模式", Settings.Agent.ProxyMode ?? "system" },
                { "工具启用", Settings.Agent.ToolsEnabled ? "是" : "否" },
                { "高对比", System.Windows.SystemParameters.HighContrast ? "是" : "否" }
            };

            return values;
        }
    }
}
