using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.Settings;

namespace MiaoWu.Infrastructure.Settings
{
    /// <summary>
    /// 一项设置值的解析结果：成功时 <see cref="Value"/> 是规范化后的新值文本，
    /// 失败时 <see cref="Error"/> 是一句中文原因。用具名类型而不是 <c>out</c> 参数，
    /// 是为了让各项设置的解析逻辑能以 lambda 形式直接写在描述表里。
    /// </summary>
    internal sealed class SettingParseResult
    {
        private SettingParseResult(string value, string error)
        {
            Value = value;
            Error = error;
        }

        /// <summary>规范化后的新值文本；失败时为 null。</summary>
        public string Value { get; }

        /// <summary>失败原因；成功时为 null。</summary>
        public string Error { get; }

        public static SettingParseResult Ok(string value)
        {
            return new SettingParseResult(value, null);
        }

        public static SettingParseResult Fail(string error)
        {
            return new SettingParseResult(null, error);
        }
    }

    /// <summary>
    /// 一项可读 / 可改设置的描述。<see cref="Apply"/> 负责解析、校验并写入
    /// <see cref="AppSettings"/>：所有校验通过之后才赋值，失败不会留下半截状态。
    /// 只读项（例如 <c>agent.knowledge.root</c>）没有写入实现，调用 <see cref="Apply"/> 会返回拒绝原因。
    /// </summary>
    public sealed class SettingDescriptor
    {
        public SettingDescriptor()
        {
            Values = new string[0];
            Writable = true;
        }

        /// <summary>config.json 里的点分键，例如 <c>agent.knowledge.enabled</c>。</summary>
        public string Key { get; set; }

        /// <summary>值类型：<c>bool</c> / <c>int</c> / <c>number</c> / <c>enum</c> / <c>string</c>。</summary>
        public string Type { get; set; }

        /// <summary>默认值文本，与 <see cref="CurrentValue"/> 同一套写法。</summary>
        public string Default { get; set; }

        /// <summary>设置页里的位置，例如 <c>设置 → 通用 → 基础</c>。</summary>
        public string Ui { get; set; }

        /// <summary>改完是否需要重启应用；本表的键都不需要。</summary>
        public bool RestartRequired { get; set; }

        /// <summary>是否允许 <c>settings_set</c> 修改；知识库位置等只读项为 false。</summary>
        public bool Writable { get; set; }

        /// <summary>枚举取值；非枚举为空列表。</summary>
        public IReadOnlyList<string> Values { get; set; }

        /// <summary>当前生效值文本；由 <see cref="SettingsService.Describe"/> 按调用时刻填充。</summary>
        public string CurrentValue { get; set; }

        /// <summary>config.json 的最后写入时间（<c>yyyy-MM-ddTHH:mm:sszzz</c>）；文件不存在时为空串。</summary>
        public string UpdatedAt { get; set; }

        /// <summary>只读项的拒绝原因，例如“知识库迁移必须走设置页”。</summary>
        internal string DeniedHint { get; set; }

        /// <summary>读取当前值文本。</summary>
        internal Func<AppSettings, string> Reader { get; set; }

        /// <summary>解析 + 校验 + 写入当前设置对象。</summary>
        internal Func<AppSettings, string, SettingParseResult> Applier { get; set; }

        /// <summary>
        /// 解析并写入一项设置。成功返回规范化后的新值文本，失败返回 null 并通过
        /// <paramref name="error"/> 给出一句中文原因。
        /// </summary>
        public string Apply(AppSettings settings, string rawValue, out string error)
        {
            if (Applier == null)
            {
                error = string.IsNullOrWhiteSpace(DeniedHint)
                    ? "这个设置项只读，不能由工具修改。"
                    : DeniedHint;
                return null;
            }

            SettingParseResult result = Applier(settings ?? new AppSettings(), rawValue);
            if (result == null || result.Error != null)
            {
                error = result == null ? "设置值无法解析。" : result.Error;
                return null;
            }

            error = null;
            return result.Value;
        }

        /// <summary>复制一份描述，供每次 Describe 填充实时值；写入实现一起带过去。</summary>
        internal SettingDescriptor Copy()
        {
            return new SettingDescriptor
            {
                Key = Key,
                Type = Type,
                Default = Default,
                Ui = Ui,
                RestartRequired = RestartRequired,
                Writable = Writable,
                Values = Values ?? new string[0],
                CurrentValue = CurrentValue,
                UpdatedAt = UpdatedAt,
                DeniedHint = DeniedHint,
                Reader = Reader,
                Applier = Applier
            };
        }

        internal string ReadValue(AppSettings settings)
        {
            if (Reader == null)
            {
                return string.Empty;
            }

            try
            {
                return Reader(settings ?? new AppSettings()) ?? string.Empty;
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }
    }

    /// <summary><c>settings_get</c> 的结果：单项时填满标量字段，前缀查询时用 <see cref="Items"/>。</summary>
    public sealed class SettingsGetResult
    {
        public SettingsGetResult()
        {
            Items = new SettingDescriptor[0];
        }

        /// <summary>查询用的键（单项时就是该键本身，前缀时是前缀）。</summary>
        public string Key { get; set; }

        /// <summary>单项查询时的当前值。</summary>
        public string Value { get; set; }

        public string Type { get; set; }

        public string Default { get; set; }

        public string Ui { get; set; }

        public bool RestartRequired { get; set; }

        public bool Writable { get; set; }

        /// <summary>config.json 的最后写入时间；文件不存在时为空串。</summary>
        public string UpdatedAt { get; set; }

        /// <summary>命中的设置项；无命中时为空列表。</summary>
        public IReadOnlyList<SettingDescriptor> Items { get; set; }

        /// <summary>失败码，例如 <c>settings_unknown_key</c>；成功时为 null。</summary>
        public string ErrorCode { get; set; }

        /// <summary>失败说明；成功时为 null。</summary>
        public string Message { get; set; }
    }

    /// <summary><c>settings_set</c> 的结果：成功时带上旧值、新值、是否需重启与新的 updatedAt。</summary>
    public sealed class SettingsSetResult
    {
        public bool Success { get; set; }

        /// <summary>失败码：<c>settings_unknown_key</c> / <c>settings_denied</c> / <c>settings_conflict</c> 等。</summary>
        public string ErrorCode { get; set; }

        /// <summary>给用户与模型看的一句话。</summary>
        public string Message { get; set; }

        public string Key { get; set; }

        public string OldValue { get; set; }

        public string NewValue { get; set; }

        /// <summary>是否必须重启才生效；本表所有键为 false。</summary>
        public bool RestartRequired { get; set; }

        /// <summary>保存完成后 config.json 的 updatedAt（供下一次写入做冲突校验）。</summary>
        public string UpdatedAt { get; set; }
    }

    /// <summary>
    /// 受控设置服务：工具（<c>settings_get / settings_set</c>）与设置页可以共用同一套
    /// 描述、校验、备份、保存与审计。它只处理白名单内的键：
    /// 未知键、应用内部字段（schemaVersion / firstLaunch）、密钥（secrets*）与只读项一律拒绝。
    ///
    /// 构造时由调用方注入“读当前设置”与“保存设置”两个回调，因此不依赖 App 层类型；
    /// 改值会直接写进调用方持有的那份 <see cref="AppSettings"/> 并交给保存回调落盘。
    /// </summary>
    public sealed class SettingsService
    {
        /// <summary>备份目录下的子目录名：<c>&lt;backups&gt;\config\</c>。</summary>
        public const string ConfigBackupFolder = "config";

        /// <summary>单个设置值文本的长度上限，防止模型塞进整段 JSON。</summary>
        private const int MaxRawValueLength = 512;

        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

        private readonly Func<AppSettings> _current;
        private readonly Action<AppSettings> _save;
        private readonly string _configFilePath;
        private readonly string _backupsDirectory;
        private readonly Action<string, string> _log;
        private readonly List<SettingDescriptor> _descriptors;
        private readonly Dictionary<string, SettingDescriptor> _byKey;

        /// <summary>
        /// 创建设置服务。
        /// </summary>
        /// <param name="current">读取应用内存里那份设置；为 null 时按默认值处理。</param>
        /// <param name="save">保存设置的回调（由 App 写成 config.json）；为 null 时写入一律失败。</param>
        /// <param name="configFilePath">config.json 的绝对路径，用于备份与 updatedAt。</param>
        /// <param name="backupsDirectory">全局 backups 目录；备份落在其下的 <c>config</c> 子目录。</param>
        /// <param name="log">日志回调（事件名, 正文）；为 null 时不记日志。</param>
        public SettingsService(
            Func<AppSettings> current,
            Action<AppSettings> save,
            string configFilePath,
            string backupsDirectory,
            Action<string, string> log = null)
        {
            _current = current;
            _save = save;
            _log = log;
            _configFilePath = string.IsNullOrWhiteSpace(configFilePath)
                ? null
                : configFilePath.Trim();
            _backupsDirectory = string.IsNullOrWhiteSpace(backupsDirectory)
                ? null
                : backupsDirectory.Trim();

            _descriptors = CreateDescriptors();
            _byKey = new Dictionary<string, SettingDescriptor>(StringComparer.OrdinalIgnoreCase);
            foreach (SettingDescriptor descriptor in _descriptors)
            {
                _byKey[descriptor.Key] = descriptor;
            }
        }

        /// <summary>当前 config.json 路径；未配置时为空串。</summary>
        public string ConfigFilePath
        {
            get { return _configFilePath ?? string.Empty; }
        }

        /// <summary>
        /// 列出匹配前缀的设置项（<c>agent.knowledge</c> 会命中它下面的所有键）；
        /// 前缀为空返回全部。返回的是带实时值的副本，调用方修改它不影响服务。
        /// </summary>
        public IReadOnlyList<SettingDescriptor> Describe(string keyPrefix)
        {
            string prefix = NormalizePrefix(keyPrefix);
            string updatedAt = GetUpdatedAt();
            AppSettings settings = CurrentSettings();
            var list = new List<SettingDescriptor>();
            foreach (SettingDescriptor descriptor in _descriptors)
            {
                if (prefix.Length > 0
                    && !descriptor.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                SettingDescriptor copy = descriptor.Copy();
                copy.CurrentValue = copy.ReadValue(settings);
                copy.UpdatedAt = updatedAt;
                list.Add(copy);
            }

            return list;
        }

        /// <summary>
        /// 读取一项或一组设置。单个键填满标量字段；前缀查询把命中项放进 <see cref="SettingsGetResult.Items"/>。
        /// 没有命中时返回 <c>settings_unknown_key</c>，不抛异常。
        /// </summary>
        public SettingsGetResult Get(string keyPrefix)
        {
            IReadOnlyList<SettingDescriptor> items = Describe(keyPrefix);
            var result = new SettingsGetResult
            {
                Key = NormalizePrefix(keyPrefix),
                Items = items,
                UpdatedAt = GetUpdatedAt()
            };

            if (items.Count == 0)
            {
                result.ErrorCode = "settings_unknown_key";
                result.Message = string.IsNullOrWhiteSpace(keyPrefix)
                    ? "没有可读的设置项。"
                    : "没有匹配 “" + keyPrefix.Trim() + "” 的设置键。";
                return result;
            }

            if (items.Count == 1)
            {
                SettingDescriptor descriptor = items[0];
                result.Key = descriptor.Key;
                result.Value = descriptor.CurrentValue;
                result.Type = descriptor.Type;
                result.Default = descriptor.Default;
                result.Ui = descriptor.Ui;
                result.RestartRequired = descriptor.RestartRequired;
                result.Writable = descriptor.Writable;
                result.UpdatedAt = descriptor.UpdatedAt;
            }

            return result;
        }

        /// <summary>
        /// 修改一项设置：校验类型 / 范围 / 枚举 → 冲突校验 → 备份 → 保存 → 记日志。
        /// 失败时返回结构化错误码，绝不抛异常，也不留下半写状态。
        /// </summary>
        public SettingsSetResult Set(string key, string rawValue, string expectedUpdatedAt)
        {
            var result = new SettingsSetResult { Key = key ?? string.Empty };
            string normalizedKey = (key ?? string.Empty).Trim();

            if (normalizedKey.Length == 0)
            {
                result.ErrorCode = "settings_unknown_key";
                result.Message = "缺少设置键；先用 settings_get 列出可改的键。";
                return result;
            }

            if (IsDeniedKey(normalizedKey))
            {
                result.ErrorCode = "settings_denied";
                result.Message = "“" + normalizedKey
                    + "” 是应用内部字段或密钥，不允许由工具修改。";
                return result;
            }

            SettingDescriptor descriptor;
            if (!_byKey.TryGetValue(normalizedKey, out descriptor))
            {
                result.ErrorCode = "settings_unknown_key";
                result.Message = "没有 “" + normalizedKey + "” 这个设置键；先用 settings_get 列出可改的键。";
                return result;
            }

            result.Key = descriptor.Key;
            if (!descriptor.Writable)
            {
                result.ErrorCode = "settings_denied";
                result.Message = "“" + descriptor.Key + "” 不能由工具修改："
                    + (string.IsNullOrWhiteSpace(descriptor.DeniedHint)
                        ? "这个设置项只读。"
                        : descriptor.DeniedHint);
                return result;
            }

            string text = rawValue == null ? string.Empty : rawValue.Trim();
            if (text.Length > MaxRawValueLength)
            {
                result.ErrorCode = "settings_invalid_value";
                result.Message = "设置值太长（上限 " + MaxRawValueLength + " 个字符）。";
                return result;
            }

            // 先在一次性对象上跑一遍解析与校验：校验不通过时真实设置对象一点没动。
            string probeError;
            descriptor.Apply(new AppSettings(), text, out probeError);
            if (probeError != null)
            {
                result.ErrorCode = "settings_invalid_value";
                result.Message = probeError;
                return result;
            }

            string updatedAt = GetUpdatedAt();
            if (!MatchesUpdatedAt(expectedUpdatedAt, updatedAt))
            {
                result.ErrorCode = "settings_conflict";
                result.Message = "config.json 在读取之后被改过（当前 updatedAt："
                    + (updatedAt.Length == 0 ? "（文件不存在）" : updatedAt)
                    + "）。这次没有写入。";
                result.UpdatedAt = updatedAt;
                return result;
            }

            AppSettings settings = CurrentSettings();
            string oldValue = descriptor.ReadValue(settings);

            if (_save == null)
            {
                result.ErrorCode = "settings_unavailable";
                result.Message = "当前进程没有设置保存通道，改值没有落盘。";
                return result;
            }

            string backupPath;
            string backupError;
            if (!TryBackupConfig(out backupPath, out backupError))
            {
                result.ErrorCode = "settings_io_error";
                result.Message = backupError;
                return result;
            }

            string newValue;
            string applyError;
            newValue = descriptor.Apply(settings, text, out applyError);
            if (applyError != null)
            {
                result.ErrorCode = "settings_invalid_value";
                result.Message = applyError;
                return result;
            }

            try
            {
                _save(settings);
            }
            catch (Exception exception)
            {
                // 保存失败时尽量把内存里的值恢复成旧值，避免界面显示与磁盘不一致。
                try
                {
                    string rollbackError;
                    descriptor.Apply(settings, oldValue, out rollbackError);
                }
                catch (Exception)
                {
                }

                result.ErrorCode = "settings_save_failed";
                result.Message = "保存 config.json 失败：" + Shorten(exception.Message);
                return result;
            }

            Log("settings.set", descriptor.Key + "：" + oldValue + " → " + newValue
                + (backupPath == null ? string.Empty : "（已备份）"));

            result.Success = true;
            result.OldValue = oldValue;
            result.NewValue = newValue;
            result.RestartRequired = descriptor.RestartRequired;
            result.UpdatedAt = GetUpdatedAt();
            result.Message = descriptor.Key + "：" + oldValue + " → " + newValue
                + (descriptor.RestartRequired ? "（需要重启后生效）" : "（已生效）");
            return result;
        }

        private AppSettings CurrentSettings()
        {
            if (_current == null)
            {
                return new AppSettings();
            }

            try
            {
                return _current() ?? new AppSettings();
            }
            catch (Exception)
            {
                return new AppSettings();
            }
        }

        /// <summary>把 config.json 复制到 <c>&lt;backups&gt;\config\&lt;yyyyMMdd-HHmmssfff&gt;.json</c>。</summary>
        private bool TryBackupConfig(out string backupPath, out string message)
        {
            backupPath = null;
            message = null;
            if (_configFilePath == null || !File.Exists(_configFilePath))
            {
                // 还没有 config.json：没有可备份的旧内容，直接写第一份。
                return true;
            }

            if (_backupsDirectory == null)
            {
                message = "没有备份目录，改值没有写入。";
                return false;
            }

            try
            {
                string directory = Path.Combine(_backupsDirectory, ConfigBackupFolder);
                Directory.CreateDirectory(directory);
                string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", Invariant);
                string candidate = Path.Combine(directory, stamp + ".json");
                int suffix = 1;
                while (File.Exists(candidate))
                {
                    candidate = Path.Combine(directory, stamp + "-" + suffix.ToString(Invariant) + ".json");
                    suffix++;
                }

                File.Copy(_configFilePath, candidate, false);
                backupPath = candidate;
                return true;
            }
            catch (Exception exception)
            {
                message = "备份 config.json 失败，改值没有写入：" + Shorten(exception.Message);
                return false;
            }
        }

        /// <summary>updatedAt 与文件最后写入时间是否同一时刻（毫秒级，容忍不同时区写法）。</summary>
        private static bool MatchesUpdatedAt(string expected, string actual)
        {
            if (string.IsNullOrWhiteSpace(expected))
            {
                return true;
            }

            if (string.IsNullOrWhiteSpace(actual))
            {
                return false;
            }

            DateTimeOffset left;
            DateTimeOffset right;
            if (!DateTimeOffset.TryParse(expected.Trim(), Invariant, DateTimeStyles.None, out left))
            {
                return false;
            }

            if (!DateTimeOffset.TryParse(actual, Invariant, DateTimeStyles.None, out right))
            {
                return false;
            }

            return Math.Abs((left - right).TotalMilliseconds) < 1.0;
        }

        /// <summary>
        /// config.json 的最后写入时间，格式与设置工具返回的 updatedAt 一致；
        /// 文件不存在或读不到时返回空串。
        /// </summary>
        private string GetUpdatedAt()
        {
            if (_configFilePath == null)
            {
                return string.Empty;
            }

            try
            {
                if (!File.Exists(_configFilePath))
                {
                    return string.Empty;
                }

                return new DateTimeOffset(File.GetLastWriteTimeUtc(_configFilePath))
                    .ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", Invariant);
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        private void Log(string eventName, string message)
        {
            if (_log == null)
            {
                return;
            }

            try
            {
                _log(eventName, message);
            }
            catch (Exception)
            {
            }
        }

        private static string NormalizePrefix(string keyPrefix)
        {
            string prefix = (keyPrefix ?? string.Empty).Trim();
            return prefix.TrimEnd('.');
        }

        /// <summary>应用内部字段与密钥永远不经由工具修改。</summary>
        private static bool IsDeniedKey(string key)
        {
            if (string.Equals(key, "schemaVersion", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "firstLaunch", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return key.StartsWith("secrets", StringComparison.OrdinalIgnoreCase);
        }

        private static string Shorten(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            string value = text.Replace("\r", " ").Replace('\n', ' ').Trim();
            return value.Length <= 160 ? value : value.Substring(0, 160) + "…";
        }

        // ---------- 描述表 ----------

        private static List<SettingDescriptor> CreateDescriptors()
        {
            var list = new List<SettingDescriptor>
            {
                BoolDescriptor(
                    "agent.autoUpdate",
                    "true",
                    "设置 → 通用 → 基础",
                    s => Agent(s).AutoUpdate,
                    (s, value) => Agent(s).AutoUpdate = value),
                EnumDescriptor(
                    "agent.approvalPolicy",
                    "ask",
                    "设置 → 通用 → 智能体",
                    new[] { "ask", "never" },
                    s => Agent(s).ApprovalPolicy == ToolApprovalPolicy.Never ? "never" : "ask",
                    (s, value) => Agent(s).ApprovalPolicy = string.Equals(value, "never", StringComparison.Ordinal)
                        ? ToolApprovalPolicy.Never
                        : ToolApprovalPolicy.Ask),
                BoolDescriptor(
                    "agent.goalAutoContinue",
                    "true",
                    "设置 → 通用 → 智能体",
                    s => Agent(s).GoalAutoContinue,
                    (s, value) => Agent(s).GoalAutoContinue = value),
                BoolDescriptor(
                    "agent.exploreExpanded",
                    "true",
                    "设置 → 通用 → 智能体（探索展开）",
                    s => Agent(s).ExploreExpanded,
                    (s, value) => Agent(s).ExploreExpanded = value),
                BoolDescriptor(
                    "agent.skillsEnabled",
                    "true",
                    ConfigOnlyUi,
                    s => Agent(s).SkillsEnabled,
                    (s, value) => Agent(s).SkillsEnabled = value),
                BoolDescriptor(
                    "agent.autoTitle",
                    "true",
                    ConfigOnlyUi,
                    s => Agent(s).AutoTitle,
                    (s, value) => Agent(s).AutoTitle = value),
                BoolDescriptor(
                    "agent.contextFilesEnabled",
                    "true",
                    ConfigOnlyUi,
                    s => Agent(s).ContextFilesEnabled,
                    (s, value) => Agent(s).ContextFilesEnabled = value),
                IntDescriptor(
                    "agent.maxParallelTools",
                    "8",
                    1,
                    16,
                    ConfigOnlyUi,
                    s => Agent(s).MaxParallelTools,
                    (s, value) => Agent(s).MaxParallelTools = value),
                NumberDescriptor(
                    "agent.temperature",
                    "0.7",
                    0,
                    2,
                    ConfigOnlyUi,
                    s => Agent(s).Temperature,
                    (s, value) => Agent(s).Temperature = value),
                IntDescriptor(
                    "agent.historyLimit",
                    "200",
                    10,
                    5000,
                    ConfigOnlyUi,
                    s => Agent(s).HistoryLimit,
                    (s, value) => Agent(s).HistoryLimit = value),
                BoolDescriptor(
                    "agent.context.autoCompactEnabled",
                    "true",
                    ConfigOnlyUi,
                    s => Context(s).AutoCompactEnabled,
                    (s, value) => Context(s).AutoCompactEnabled = value),
                IntDescriptor(
                    "agent.context.autoCompactPercent",
                    "55",
                    20,
                    95,
                    ConfigOnlyUi,
                    s => Context(s).AutoCompactPercent,
                    (s, value) => Context(s).AutoCompactPercent = value),
                BoolDescriptor(
                    "agent.context.timeContextEnabled",
                    "true",
                    ConfigOnlyUi,
                    s => Context(s).TimeContextEnabled,
                    (s, value) => Context(s).TimeContextEnabled = value),
                BoolDescriptor(
                    "agent.context.reminderEnabled",
                    "true",
                    ConfigOnlyUi,
                    s => Context(s).ReminderEnabled,
                    (s, value) => Context(s).ReminderEnabled = value),
                BoolDescriptor(
                    "agent.knowledge.enabled",
                    "true",
                    ConfigOnlyUi,
                    s => Knowledge(s).Enabled,
                    (s, value) => Knowledge(s).Enabled = value),
                BoolDescriptor(
                    "agent.knowledge.archiveAnswers",
                    "true",
                    KnowledgeUi,
                    s => Knowledge(s).ArchiveAnswers,
                    (s, value) => Knowledge(s).ArchiveAnswers = value),
                IntDescriptor(
                    "agent.knowledge.maxPages",
                    "5000",
                    100,
                    100000,
                    "无界面入口（settings_set）",
                    s => Knowledge(s).MaxPages,
                    (s, value) => Knowledge(s).MaxPages = value),
                new SettingDescriptor
                {
                    Key = "agent.knowledge.root",
                    Type = "string",
                    Default = "空（默认 用户目录\\.miaowu\\knowledge）",
                    Ui = "设置 → 通用 → 知识库 → 知识位置",
                    Writable = false,
                    RestartRequired = false,
                    Values = new string[0],
                    DeniedHint = "知识库迁移必须走设置页（设置 → 通用 → 知识库 → 知识位置）。",
                    Reader = s => Knowledge(s).Root ?? string.Empty
                },
                new SettingDescriptor
                {
                    Key = "agent.computerUse.enabled",
                    Type = "bool",
                    Default = "false",
                    Ui = "设置 → 代理 → 电脑操作 → 自动操作",
                    Writable = false,
                    RestartRequired = false,
                    Values = new[] { "true", "false" },
                    DeniedHint = "电脑操作只能从设置页启用：它会释放用户级技能并注入工具，不接受模型或配置工具打开。",
                    Reader = s => ComputerUse(s).Enabled ? "true" : "false"
                },
                EnumDescriptor(
                    "agent.computerUse.inputMode",
                    MiaoWu.Core.ComputerUse.ComputerUseSettings.Background,
                    "设置 → 代理 → 电脑操作 → 输入模式",
                    new[]
                    {
                        MiaoWu.Core.ComputerUse.ComputerUseSettings.Background,
                        MiaoWu.Core.ComputerUse.ComputerUseSettings.AskForeground,
                        MiaoWu.Core.ComputerUse.ComputerUseSettings.AllowForeground
                    },
                    s => MiaoWu.Core.ComputerUse.ComputerUseSettings.NormalizeInputMode(
                        ComputerUse(s).InputMode),
                    (s, value) => ComputerUse(s).InputMode = value),
                IntDescriptor(
                    "agent.computerUse.screenshotLongEdge",
                    "1280",
                    480,
                    2000,
                    "设置 → 代理 → 电脑操作 → 截图质量",
                    s => ComputerUse(s).ScreenshotLongEdge,
                    (s, value) => ComputerUse(s).ScreenshotLongEdge = value),
                IntDescriptor(
                    "agent.computerUse.retentionHours",
                    "24",
                    0,
                    168,
                    "设置 → 代理 → 电脑操作 → 截图保留",
                    s => ComputerUse(s).RetentionHours,
                    (s, value) => ComputerUse(s).RetentionHours = value),
                BoolDescriptor(
                    "agent.computerUse.includeScreenshotByDefault",
                    "true",
                    "设置 → 代理 → 电脑操作",
                    s => ComputerUse(s).IncludeScreenshotByDefault,
                    (s, value) => ComputerUse(s).IncludeScreenshotByDefault = value),
                IntDescriptor(
                    "agent.computerUse.maxActionsPerTurn",
                    "20",
                    0,
                    200,
                    "无界面入口（settings_set）",
                    s => ComputerUse(s).MaxActionsPerTurn,
                    (s, value) => ComputerUse(s).MaxActionsPerTurn = value),
                EnumDescriptor(
                    "ui.language",
                    UiLanguage.Chinese,
                    "设置 → 通用 → 系统语言",
                    new[] { UiLanguage.Chinese, UiLanguage.English },
                    s => UiLanguage.Normalize(Ui(s).Language),
                    (s, value) =>
                    {
                        Ui(s).Language = value;
                        // 通知语言跟随系统语言：设置工具改语言时同步子智能体的通知文案语言。
                        Subagents(s).NoticeLocale = value;
                    }),
                BoolDescriptor(
                    "ui.pet.enabled",
                    "false",
                    "设置 → 宠物",
                    s => Pet(s).Enabled,
                    (s, value) => Pet(s).Enabled = value),
                NumberDescriptor(
                    "ui.pet.scale",
                    "1",
                    0.25,
                    3,
                    "设置 → 宠物（宠物大小）",
                    s => Pet(s).Scale,
                    (s, value) => Pet(s).Scale = value)
            };

            return list;
        }

        /// <summary>设置页没有对应控件的键；工具改完立即生效，但不引导用户去界面找。</summary>
        private const string ConfigOnlyUi = "config.json（设置页暂无入口）";

        private const string KnowledgeUi = "设置 → 通用 → 知识库";

        private static AgentSettings Agent(AppSettings settings)
        {
            if (settings.Agent == null)
            {
                settings.Agent = new AgentSettings();
            }

            return settings.Agent;
        }

        private static SubagentSettings Subagents(AppSettings settings)
        {
            AgentSettings agent = Agent(settings);
            if (agent.Subagents == null)
            {
                agent.Subagents = new SubagentSettings();
            }

            return agent.Subagents;
        }

        private static KnowledgeSettings Knowledge(AppSettings settings)
        {
            AgentSettings agent = Agent(settings);
            if (agent.Knowledge == null)
            {
                agent.Knowledge = new KnowledgeSettings();
            }

            return agent.Knowledge;
        }

        private static MiaoWu.Core.ComputerUse.ComputerUseSettings ComputerUse(AppSettings settings)
        {
            AgentSettings agent = Agent(settings);
            if (agent.ComputerUse == null)
            {
                agent.ComputerUse = new MiaoWu.Core.ComputerUse.ComputerUseSettings();
            }

            return agent.ComputerUse;
        }

        private static ContextSettings Context(AppSettings settings)
        {
            AgentSettings agent = Agent(settings);
            if (agent.Context == null)
            {
                agent.Context = new ContextSettings();
            }

            return agent.Context;
        }

        private static UiSettings Ui(AppSettings settings)
        {
            if (settings.Ui == null)
            {
                settings.Ui = new UiSettings();
            }

            return settings.Ui;
        }

        private static PetSettings Pet(AppSettings settings)
        {
            UiSettings ui = Ui(settings);
            if (ui.Pet == null)
            {
                ui.Pet = new PetSettings();
            }

            return ui.Pet;
        }

        private static SettingDescriptor BoolDescriptor(
            string key,
            string defaultValue,
            string ui,
            Func<AppSettings, bool> read,
            Action<AppSettings, bool> write)
        {
            return new SettingDescriptor
            {
                Key = key,
                Type = "bool",
                Default = defaultValue,
                Ui = ui,
                Writable = true,
                RestartRequired = false,
                Values = new string[0],
                Reader = s => read(s) ? "true" : "false",
                Applier = (s, raw) =>
                {
                    bool value;
                    string error;
                    if (!TryParseBool(raw, out value, out error))
                    {
                        return SettingParseResult.Fail(key + " " + error);
                    }

                    write(s, value);
                    return SettingParseResult.Ok(value ? "true" : "false");
                }
            };
        }

        private static SettingDescriptor IntDescriptor(
            string key,
            string defaultValue,
            int min,
            int max,
            string ui,
            Func<AppSettings, int> read,
            Action<AppSettings, int> write)
        {
            return new SettingDescriptor
            {
                Key = key,
                Type = "int",
                Default = defaultValue,
                Ui = ui,
                Writable = true,
                RestartRequired = false,
                Values = new string[0],
                Reader = s => read(s).ToString(Invariant),
                Applier = (s, raw) =>
                {
                    string text = (raw ?? string.Empty).Trim();
                    int value;
                    if (!int.TryParse(text, NumberStyles.Integer, Invariant, out value))
                    {
                        return SettingParseResult.Fail(key + " 需要整数，收到：" + ShortenText(text));
                    }

                    if (value < min || value > max)
                    {
                        return SettingParseResult.Fail(
                            key + " 必须在 " + min.ToString(Invariant) + "–"
                            + max.ToString(Invariant) + " 之间，收到：" + value.ToString(Invariant));
                    }

                    write(s, value);
                    return SettingParseResult.Ok(value.ToString(Invariant));
                }
            };
        }

        private static SettingDescriptor NumberDescriptor(
            string key,
            string defaultValue,
            double min,
            double max,
            string ui,
            Func<AppSettings, double> read,
            Action<AppSettings, double> write)
        {
            return new SettingDescriptor
            {
                Key = key,
                Type = "number",
                Default = defaultValue,
                Ui = ui,
                Writable = true,
                RestartRequired = false,
                Values = new string[0],
                Reader = s => FormatNumber(read(s)),
                Applier = (s, raw) =>
                {
                    string text = (raw ?? string.Empty).Trim();
                    double value;
                    if (!double.TryParse(text, NumberStyles.Float, Invariant, out value)
                        || double.IsNaN(value)
                        || double.IsInfinity(value))
                    {
                        return SettingParseResult.Fail(key + " 需要数字，收到：" + ShortenText(text));
                    }

                    if (value < min || value > max)
                    {
                        return SettingParseResult.Fail(
                            key + " 必须在 " + FormatNumber(min) + "–" + FormatNumber(max)
                            + " 之间，收到：" + FormatNumber(value));
                    }

                    write(s, value);
                    return SettingParseResult.Ok(FormatNumber(value));
                }
            };
        }

        private static SettingDescriptor EnumDescriptor(
            string key,
            string defaultValue,
            string ui,
            string[] values,
            Func<AppSettings, string> read,
            Action<AppSettings, string> write)
        {
            return new SettingDescriptor
            {
                Key = key,
                Type = "enum",
                Default = defaultValue,
                Ui = ui,
                Writable = true,
                RestartRequired = false,
                Values = values,
                Reader = read,
                Applier = (s, raw) =>
                {
                    string text = (raw ?? string.Empty).Trim();
                    string match = null;
                    foreach (string candidate in values)
                    {
                        if (string.Equals(candidate, text, StringComparison.OrdinalIgnoreCase))
                        {
                            match = candidate;
                            break;
                        }
                    }

                    if (match == null)
                    {
                        return SettingParseResult.Fail(
                            key + " 只支持 " + string.Join(" / ", values) + "，收到：" + ShortenText(text));
                    }

                    write(s, match);
                    return SettingParseResult.Ok(match);
                }
            };
        }

        private static bool TryParseBool(string raw, out bool value, out string error)
        {
            value = false;
            error = null;
            string text = (raw ?? string.Empty).Trim();
            if (text.Length == 0)
            {
                error = "需要 true 或 false。";
                return false;
            }

            if (IsTrueWord(text))
            {
                value = true;
                return true;
            }

            if (IsFalseWord(text))
            {
                value = false;
                return true;
            }

            error = "需要 true 或 false，收到：" + ShortenText(text);
            return false;
        }

        private static bool IsTrueWord(string text)
        {
            return string.Equals(text, "true", StringComparison.OrdinalIgnoreCase)
                || text == "1"
                || string.Equals(text, "yes", StringComparison.OrdinalIgnoreCase)
                || string.Equals(text, "on", StringComparison.OrdinalIgnoreCase)
                || text == "开"
                || text == "是";
        }

        private static bool IsFalseWord(string text)
        {
            return string.Equals(text, "false", StringComparison.OrdinalIgnoreCase)
                || text == "0"
                || string.Equals(text, "no", StringComparison.OrdinalIgnoreCase)
                || string.Equals(text, "off", StringComparison.OrdinalIgnoreCase)
                || text == "关"
                || text == "否";
        }

        private static string FormatNumber(double value)
        {
            return value.ToString("0.####", Invariant);
        }

        private static string ShortenText(string text)
        {
            string value = (text ?? string.Empty).Replace("\r", " ").Replace('\n', ' ').Trim();
            return value.Length <= 40 ? value : value.Substring(0, 40) + "…";
        }
    }
}
