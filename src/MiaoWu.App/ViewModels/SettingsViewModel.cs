using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using MiaoWu.App.Mvvm;
using MiaoWu.App.Resources;
using MiaoWu.App.Services;
using MiaoWu.Core;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.Abstractions;
using MiaoWu.Core.ComputerUse;
using MiaoWu.Core.Knowledge;
using MiaoWu.Core.Layout;
using MiaoWu.Core.Models;
using MiaoWu.Core.Pets;
using MiaoWu.Core.Settings;
using MiaoWu.Core.Updates;
using MiaoWu.Infrastructure.Pets;
using MiaoWu.Infrastructure.Providers;

namespace MiaoWu.App.ViewModels
{
    public enum SettingsPage
    {
        General,
        Agent,
        Models,
        Pet,
        About
    }

    public sealed class SettingsNavItem
    {
        public SettingsNavItem(SettingsPage page, string title)
        {
            Page = page;
            Title = title;
        }

        public SettingsPage Page { get; }

        public string Title { get; }
    }

    /// <summary>设置页“关闭窗口时”的选项；三项并列，Ask（每次询问）为默认。</summary>
    public sealed class CloseActionChoice
    {
        public CloseActionChoice(CloseWindowAction action, string title)
        {
            Action = action;
            Title = title;
        }

        public CloseWindowAction Action { get; }

        public string Title { get; }
    }

    /// <summary>
    /// 设置页“工具审批”的选项。Ask 为默认（有风险就弹通知等确认）；Never 只对已判定为
    /// 需要审批的动作自动放行，Blocked 级风险仍然直接拒绝。
    /// </summary>
    public sealed class ApprovalPolicyChoice
    {
        public ApprovalPolicyChoice(ToolApprovalPolicy policy, string title)
        {
            Policy = policy;
            Title = title;
        }

        public ToolApprovalPolicy Policy { get; }

        public string Title { get; }
    }

    /// <summary>
    /// 设置页“目标续跑”的选项。开启后，一轮正常结束且会话目标仍在进行中时，
    /// 自动接一轮 continuation，直到目标完成或达到轮次预算。
    /// </summary>
    public sealed class GoalContinuationChoice
    {
        public GoalContinuationChoice(bool enabled, string title)
        {
            Enabled = enabled;
            Title = title;
        }

        public bool Enabled { get; }

        public string Title { get; }
    }

    /// <summary>设置页“自动更新”的选项：开时后台定时检查并静默下载，默认开。</summary>
    public sealed class AutoUpdateChoice
    {
        public AutoUpdateChoice(bool enabled, string title)
        {
            Enabled = enabled;
            Title = title;
        }

        public bool Enabled { get; }

        public string Title { get; }
    }

    /// <summary>子智能体设置里的下拉数字选项（委派深度）。</summary>
    public sealed class SubagentNumberChoice
    {
        public SubagentNumberChoice(int value, string title)
        {
            Value = value;
            Title = title;
        }

        public int Value { get; }

        public string Title { get; }
    }

    /// <summary>系统语言选项（中文 / 英文开发中）。</summary>
    public sealed class SystemLanguageChoice
    {
        public SystemLanguageChoice(string value, string title)
        {
            Value = value;
            Title = title;
        }

        public string Value { get; }

        public string Title { get; }
    }

    /// <summary>桌面宠物开关：和自动更新一样是「开 / 关」两项。</summary>
    public sealed class PetToggleChoice
    {
        public PetToggleChoice(bool enabled, string title)
        {
            Enabled = enabled;
            Title = title;
        }

        public bool Enabled { get; }

        public string Title { get; }
    }

    /// <summary>多久没输入就去睡觉：写进 ui.pet.sleepMinutes，0 表示不睡。</summary>
    public sealed class PetSleepChoice
    {
        public PetSleepChoice(int minutes, string title)
        {
            Minutes = minutes;
            Title = title;
        }

        public int Minutes { get; }

        public string Title { get; }
    }

    /// <summary>
    /// 设置页「界面材质」下拉的一项：<see cref="Value"/> 是写回 <c>ui.material</c> 的值。
    /// </summary>
    public sealed class MaterialModeChoice
    {
        public MaterialModeChoice(string value, string title)
        {
            Value = value ?? string.Empty;
            Title = title;
        }

        public string Value { get; }

        public string Title { get; }
    }

    /// <summary>添加供应商表单的两种入口。</summary>
    public enum ProviderFormMode
    {
        ThirdParty,
        Custom
    }    public sealed class ProviderFormModeChoice
    {
        public ProviderFormModeChoice(ProviderFormMode mode, string title)
        {
            Mode = mode;
            Title = title;
        }

        public ProviderFormMode Mode { get; }

        public string Title { get; }
    }

    /// <summary>第三方供应商预设；只提供目录与默认模型，密钥单独填写。</summary>
    public sealed class ProviderPresetChoice
    {
        public ProviderPresetChoice(ProviderDefinition definition)
        {
            Definition = definition;
            DisplayName = definition.DisplayName;
            BaseUrl = definition.BaseUrl;
            ModelCountText = definition.Models.Count + " 个模型";
        }

        public ProviderDefinition Definition { get; }

        public string DisplayName { get; }

        public string BaseUrl { get; }

        public string ModelCountText { get; }
    }

    /// <summary>电脑操作设置里的行内下拉项：写回 config.json 的字符串值。</summary>
    public sealed class ComputerUseValueChoice
    {
        public ComputerUseValueChoice(string value, string title)
        {
            Value = value ?? string.Empty;
            Title = title ?? string.Empty;
        }

        public string Value { get; }

        public string Title { get; }
    }

    /// <summary>
    /// 设置浮层：通用 / 代理 / 模型 / 宠物 / 关于五页。通用、代理与宠物页即时保存；
    /// 代理页先放智能体与子智能体两组，再放电脑操作（唯一激活入口）；
    /// 模型页单列展示已配置供应商，点击卡片或虚线添加按钮后在下方展开表单：第三方预设只填
    /// API Key，自定义供应商填写完整字段并手动添加模型卡片。
    /// 不新开 Window；Esc 关闭由 SettingsView 处理。
    /// </summary>
    public sealed class SettingsViewModel : ObservableObject
    {
        private readonly AppServices _app;
        private readonly System.Windows.Threading.Dispatcher _dispatcher;
        private readonly UpdateCoordinator _updates;
        private readonly IDialogService _dialogs;
        private readonly IFolderPicker _folderPicker;

        private SettingsNavItem _selectedPage;
        private ProviderEditorViewModel _draftProvider;
        private ProviderEditorViewModel _editingProvider;
        private ProviderFormModeChoice _selectedProviderFormMode;
        private ProviderPresetChoice _selectedPreset;
        private string _thirdPartyApiKey;
        private bool _isAddingProvider;
        private bool _isOpen;
        private string _statusText;
        private string _providerStatus;
        private string _providerFormStatus;
        private string _updateButtonText = "检查更新";
        private string _updateError;
        private bool _isCheckingUpdate;
        private bool _isDownloadingUpdate;
        private bool _isInstallingUpdate;
        private bool _installFailed;
        private bool _isTesting;
        private bool _isFetchingModels;
        private string _modelFetchStatus;
        private bool _isFetchingPetPacks;
        private bool _isPetSizeEditing;
        private string _petSizeEditText;

        public SettingsViewModel(
            AppServices app,
            UpdateCoordinator updates = null,
            IDialogService dialogs = null,
            IFolderPicker folderPicker = null)
        {
            _app = app ?? throw new ArgumentNullException(nameof(app));
            _updates = updates;
            _dialogs = dialogs;
            _folderPicker = folderPicker;
            _dispatcher = Application.Current == null
                ? System.Windows.Threading.Dispatcher.CurrentDispatcher
                : Application.Current.Dispatcher;

            Pages = new ObservableCollection<SettingsNavItem>
            {
                new SettingsNavItem(SettingsPage.General, "通用"),
                new SettingsNavItem(SettingsPage.Agent, "代理"),
                new SettingsNavItem(SettingsPage.Models, "模型"),
                new SettingsNavItem(SettingsPage.Pet, "宠物"),
                new SettingsNavItem(SettingsPage.About, "关于")
            };

            ProviderEditors = new ObservableCollection<ProviderEditorViewModel>();
            // 三个出口并列：询问（默认）/ 退出应用 / 后台运行。
            CloseActionOptions = new[]
            {
                new CloseActionChoice(CloseWindowAction.Ask, "每次询问"),
                new CloseActionChoice(CloseWindowAction.Exit, "退出应用"),
                new CloseActionChoice(CloseWindowAction.MinimizeToTray, "后台运行")
            };
            ApprovalPolicyOptions = new[]
            {
                new ApprovalPolicyChoice(ToolApprovalPolicy.Ask, "每次询问"),
                new ApprovalPolicyChoice(ToolApprovalPolicy.Never, "从不询问")
            };
            GoalContinuationOptions = new[]
            {
                new GoalContinuationChoice(false, "关闭"),
                new GoalContinuationChoice(true, "自动续跑")
            };
            // 探索展开：开 = 运行中的「正在探索」过程组默认展开；与自动更新各用一份实例，避免下拉串选。
            ExploreExpandedOptions = new[]
            {
                new AutoUpdateChoice(true, "开"),
                new AutoUpdateChoice(false, "关")
            };
            AutoUpdateOptions = new[]
            {
                new AutoUpdateChoice(true, "开"),
                new AutoUpdateChoice(false, "关")
            };
            // 侧边栏编辑器：自动保存默认关，与 config.json 的 ui.editor.autoSave 一致。
            EditorAutoSaveOptions = new[]
            {
                new AutoUpdateChoice(true, "开"),
                new AutoUpdateChoice(false, "关")
            };
            SubagentDepthOptions = new[]
            {
                new SubagentNumberChoice(0, "禁止委派"),
                new SubagentNumberChoice(1, "1 层"),
                new SubagentNumberChoice(2, "2 层"),
                new SubagentNumberChoice(3, "3 层"),
                new SubagentNumberChoice(4, "4 层")
            };
            SystemLanguageOptions = new[]
            {
                new SystemLanguageChoice(UiLanguage.Chinese, "中文"),
                new SystemLanguageChoice(UiLanguage.English, "英文（开发中）")
            };
            // 子智能体在线上限：行内整数输入（单位「个」），与宠物大小同一套交互。
            SubagentOnlineLimitEditor = new InlineNumberEditor(
                () => _app.Settings.Agent.Subagents.MaxActive,
                value =>
                {
                    _app.Settings.Agent.Subagents.MaxActive = value;
                    SaveSettings();
                },
                1,
                16,
                "个");
            // 桌宠四行：开关 / 大小 / 自动睡觉 / 是否置顶。
            PetToggleOptions = new[]
            {
                new PetToggleChoice(false, "关"),
                new PetToggleChoice(true, "开")
            };
            // 抛掷手感：重力与弹性都是 0–1 的行内小数输入，改完立即应用到下一次抛掷。
            PetGravityEditor = new InlineDecimalEditor(
                () => _app.Settings.Ui.Pet.Gravity,
                value =>
                {
                    _app.Settings.Ui.Pet.Gravity = value;
                    ApplyPetSettings();
                },
                0,
                1);
            PetRestitutionEditor = new InlineDecimalEditor(
                () => _app.Settings.Ui.Pet.Restitution,
                value =>
                {
                    _app.Settings.Ui.Pet.Restitution = value;
                    ApplyPetSettings();
                },
                0,
                1);
            PetSleepOptions = new[]
            {
                new PetSleepChoice(2, "2 分钟"),
                new PetSleepChoice(5, "5 分钟"),
                new PetSleepChoice(15, "15 分钟"),
                new PetSleepChoice(30, "30 分钟"),
                new PetSleepChoice(0, "不睡")
            };
            // 与自动更新共用 AutoUpdateChoice 类型，但实例必须各自一份：
            // ComboBox 的 SelectedItem 按引用匹配，共用对象会让两个下拉互相串选。
            PetTopmostOptions = new[]
            {
                new AutoUpdateChoice(true, "开"),
                new AutoUpdateChoice(false, "关")
            };
            PetPacks = new ObservableCollection<PetPackItemViewModel>();
            PetPacksEnabledOptions = new[]
            {
                new AutoUpdateChoice(true, "开"),
                new AutoUpdateChoice(false, "关")
            };
            ProviderFormModeOptions = new[]
            {
                new ProviderFormModeChoice(ProviderFormMode.ThirdParty, "第三方供应商"),
                new ProviderFormModeChoice(ProviderFormMode.Custom, "自定义供应商")
            };
            _selectedProviderFormMode = ProviderFormModeOptions[0];

            var presets = new List<ProviderPresetChoice>();
            foreach (ProviderDefinition provider in ProviderPresets.CreateOnboardingProviders())
            {
                presets.Add(new ProviderPresetChoice(provider));
            }

            PresetChoices = presets;

            // 工作区版本历史：快照上限（个）与磁盘上限（MB）都是行内整数输入。
            VersionsMaxSnapshotsEditor = new InlineNumberEditor(
                () => _app.Settings.Agent.Versions.MaxSnapshots,
                value =>
                {
                    _app.Settings.Agent.Versions.MaxSnapshots = value;
                    SaveSettings();
                },
                WorkspaceVersionSettings.MinMaxSnapshots,
                WorkspaceVersionSettings.MaxMaxSnapshots,
                "个");
            VersionsMaxBytesEditor = new InlineNumberEditor(
                () => (int)(_app.Settings.Agent.Versions.MaxBytes / (1024L * 1024L)),
                value =>
                {
                    _app.Settings.Agent.Versions.MaxBytes = value * 1024L * 1024L;
                    SaveSettings();
                },
                WorkspaceVersionSettings.MinMaxMegabytes,
                WorkspaceVersionSettings.MaxMaxMegabytes,
                "MB");

            // 界面材质：两档，纸感为默认，雾光写 mist。
            MaterialOptions = new[]
            {
                new MaterialModeChoice(
                    MaterialModes.ToConfigValue(MaterialMode.Paper),
                    Strings.SettingsMaterialPaper),
                new MaterialModeChoice(
                    MaterialModes.ToConfigValue(MaterialMode.Mist),
                    Strings.SettingsMaterialMist)
            };

            // 电脑操作：激活入口只有这一页；能力市场不展示这个技能。
            // 输入模式只暴露两档：后台合成消息 / 前台真实键鼠。旧的 ask-foreground 仍可从
            // 配置里读进来（行为与 allow-foreground 相同），但不再作为下拉项。
            ComputerUseInputOptions = new[]
            {
                new ComputerUseValueChoice(ComputerUseSettings.Background, "后台操作"),
                new ComputerUseValueChoice(ComputerUseSettings.AllowForeground, "前台操作")
            };
            ComputerUseScreenshotOptions = new[]
            {
                new SubagentNumberChoice(720, "720"),
                new SubagentNumberChoice(1080, "1080"),
                new SubagentNumberChoice(1280, "1280"),
                new SubagentNumberChoice(2000, "原始")
            };
            ComputerUseRetentionOptions = new[]
            {
                new SubagentNumberChoice(0, "本次运行"),
                new SubagentNumberChoice(24, "1 天"),
                new SubagentNumberChoice(168, "7 天")
            };

            _selectedPage = Pages[0];

            SelectPageCommand = new RelayCommand(parameter => SelectPage(parameter as SettingsNavItem));
            BeginPetSizeEditCommand = new RelayCommand(BeginPetSizeEdit);
            CloseCommand = new RelayCommand(() => IsOpen = false);
            AddProviderCommand = new RelayCommand(OpenNewProvider);
            EditProviderCommand = new RelayCommand(parameter => OpenProviderEditor(parameter as ProviderEditorViewModel));
            SaveProviderCommand = new RelayCommand(SaveProvider);
            CancelProviderCommand = new RelayCommand(CloseProviderForm);
            RemoveProviderCommand = new RelayCommand(RemoveEditingProvider);
            TestProviderCommand = new RelayCommand(() => FireAndForget(TestProviderAsync()));
            FetchModelsCommand = new RelayCommand(() => FireAndForget(FetchModelsAsync()));
            CheckUpdateCommand = new RelayCommand(() => FireAndForget(CheckUpdateAsync()), () => CanCheckUpdate);
            ChangeKnowledgeRootCommand = new RelayCommand(ChangeKnowledgeRoot);
            OpenKnowledgeFolderCommand = new RelayCommand(OpenKnowledgeFolder);

            if (_updates != null)
            {
                _updates.PropertyChanged += OnUpdateCoordinatorChanged;
            }

            RefreshVersionSettings();
            ReloadProviders();
        }

        /// <summary>
        /// 解绑外部事件。设置浮层的生命周期目前与主窗口相同，本来不会泄漏；
        /// 但订阅了 <see cref="IUpdateCoordinator"/> 就必须有对应的解绑点，
        /// 以后把设置页换成可重建的实例时不会静默留下旧引用。
        /// </summary>
        public void Detach()
        {
            if (_updates != null)
            {
                _updates.PropertyChanged -= OnUpdateCoordinatorChanged;
            }
        }

        public ObservableCollection<SettingsNavItem> Pages { get; }

        public ObservableCollection<ProviderEditorViewModel> ProviderEditors { get; }

        public IReadOnlyList<CloseActionChoice> CloseActionOptions { get; }

        public IReadOnlyList<ApprovalPolicyChoice> ApprovalPolicyOptions { get; }

        public IReadOnlyList<GoalContinuationChoice> GoalContinuationOptions { get; }

        /// <summary>「探索展开」：开 / 关，默认开。</summary>
        public IReadOnlyList<AutoUpdateChoice> ExploreExpandedOptions { get; }

        public IReadOnlyList<AutoUpdateChoice> AutoUpdateOptions { get; }

        /// <summary>右栏编辑器：自动保存，开 / 关，默认关。</summary>
        public IReadOnlyList<AutoUpdateChoice> EditorAutoSaveOptions { get; }

        /// <summary>子智能体：0–4（0 禁止委派，1 只允许直接子级）。</summary>
        public IReadOnlyList<SubagentNumberChoice> SubagentDepthOptions { get; }

        /// <summary>子智能体在线上限：行内整数输入，1–16，单位「个」。</summary>
        public InlineNumberEditor SubagentOnlineLimitEditor { get; }

        /// <summary>系统语言：中文 / 英文（开发中）。</summary>
        public IReadOnlyList<SystemLanguageChoice> SystemLanguageOptions { get; }

        /// <summary>个人知识三行开关：开 / 关，复用同一个选项类型。</summary>
        public IReadOnlyList<AutoUpdateChoice> KnowledgeToggleOptions
        {
            get { return AutoUpdateOptions; }
        }

        /// <summary>电脑操作：输入模式 / 截图长边 / 截图保留。</summary>
        public IReadOnlyList<ComputerUseValueChoice> ComputerUseInputOptions { get; }

        public IReadOnlyList<SubagentNumberChoice> ComputerUseScreenshotOptions { get; }

        public IReadOnlyList<SubagentNumberChoice> ComputerUseRetentionOptions { get; }

        public IReadOnlyList<AutoUpdateChoice> ComputerUseToggleOptions
        {
            get { return AutoUpdateOptions; }
        }

        /// <summary>全局开关：打开即释放用户级技能并注入 4 个工具；关闭即撤销。</summary>
        public AutoUpdateChoice SelectedComputerUseEnabled
        {
            get
            {
                bool enabled = _app.Settings.Agent.ComputerUse.Enabled;
                foreach (AutoUpdateChoice choice in AutoUpdateOptions)
                {
                    if (choice.Enabled == enabled)
                    {
                        return choice;
                    }
                }

                return AutoUpdateOptions[0];
            }
            set
            {
                if (value == null || value.Enabled == _app.Settings.Agent.ComputerUse.Enabled)
                {
                    return;
                }

                try
                {
                    _app.SetComputerUseEnabled(value.Enabled);
                    OnPropertyChanged(nameof(SelectedComputerUseEnabled));
                    OnPropertyChanged(nameof(IsComputerUseConfigured));
                }
                catch (Exception exception)
                {
                    StatusText = "保存失败：" + exception.Message;
                }
            }
        }

        public bool IsComputerUseConfigured
        {
            get { return _app.Settings.Agent.ComputerUse.Enabled; }
        }

        public ComputerUseValueChoice SelectedComputerUseInputMode
        {
            get
            {
                string current = ComputerUseSettings.NormalizeInputMode(
                    _app.Settings.Agent.ComputerUse.InputMode);
                // 下拉里已经没有 ask-foreground；旧配置按“前台操作”显示（两者行为一致）。
                if (string.Equals(current, ComputerUseSettings.AskForeground, StringComparison.OrdinalIgnoreCase))
                {
                    current = ComputerUseSettings.AllowForeground;
                }

                foreach (ComputerUseValueChoice choice in ComputerUseInputOptions)
                {
                    if (string.Equals(choice.Value, current, StringComparison.OrdinalIgnoreCase))
                    {
                        return choice;
                    }
                }

                return ComputerUseInputOptions[0];
            }
            set
            {
                if (value == null)
                {
                    return;
                }

                _app.Settings.Agent.ComputerUse.InputMode = value.Value;
                SaveSettings();
                OnPropertyChanged(nameof(SelectedComputerUseInputMode));
            }
        }

        public SubagentNumberChoice SelectedComputerUseScreenshot
        {
            get
            {
                int current = ComputerUseSettings.Normalize(_app.Settings.Agent.ComputerUse).ScreenshotLongEdge;
                foreach (SubagentNumberChoice choice in ComputerUseScreenshotOptions)
                {
                    if (choice.Value == current)
                    {
                        return choice;
                    }
                }

                return ComputerUseScreenshotOptions[2];
            }
            set
            {
                if (value == null)
                {
                    return;
                }

                _app.Settings.Agent.ComputerUse.ScreenshotLongEdge = value.Value;
                SaveSettings();
                OnPropertyChanged(nameof(SelectedComputerUseScreenshot));
            }
        }

        public SubagentNumberChoice SelectedComputerUseRetention
        {
            get
            {
                int current = ComputerUseSettings.Normalize(_app.Settings.Agent.ComputerUse).RetentionHours;
                foreach (SubagentNumberChoice choice in ComputerUseRetentionOptions)
                {
                    if (choice.Value == current)
                    {
                        return choice;
                    }
                }

                return ComputerUseRetentionOptions[1];
            }
            set
            {
                if (value == null)
                {
                    return;
                }

                _app.Settings.Agent.ComputerUse.RetentionHours = value.Value;
                SaveSettings();
                OnPropertyChanged(nameof(SelectedComputerUseRetention));
            }
        }

        public IReadOnlyList<PetToggleChoice> PetToggleOptions { get; }

        /// <summary>抛掷重力：0–1 行内小数输入（1.0 = 2000 DIP/s²）。</summary>
        public InlineDecimalEditor PetGravityEditor { get; }

        /// <summary>抛掷弹性：0–1 行内小数输入，默认 0.90。</summary>
        public InlineDecimalEditor PetRestitutionEditor { get; }

        public IReadOnlyList<PetSleepChoice> PetSleepOptions { get; }

        public IReadOnlyList<AutoUpdateChoice> PetTopmostOptions { get; }

        /// <summary>「扩展动作」开关：关掉之后只播安装包里那套基础片段。</summary>
        public IReadOnlyList<AutoUpdateChoice> PetPacksEnabledOptions { get; }

        /// <summary>设置页里列出的远程动作包；打开宠物页时按索引刷新一次。</summary>
        public ObservableCollection<PetPackItemViewModel> PetPacks { get; }

        /// <summary>「版本历史」开关：与自动更新共用同一份「开 / 关」选项。</summary>
        public IReadOnlyList<AutoUpdateChoice> VersionEnabledOptions
        {
            get { return AutoUpdateOptions; }
        }

        /// <summary>「快照上限」行内输入（个）。</summary>
        public InlineNumberEditor VersionsMaxSnapshotsEditor { get; }

        /// <summary>「磁盘上限」行内输入（MB）。</summary>
        public InlineNumberEditor VersionsMaxBytesEditor { get; }

        /// <summary>「界面材质」两档：纸感 / 雾光。</summary>
        public IReadOnlyList<MaterialModeChoice> MaterialOptions { get; }

        public IReadOnlyList<ProviderFormModeChoice> ProviderFormModeOptions { get; }

        public IReadOnlyList<ProviderPresetChoice> PresetChoices { get; }

        public IReadOnlyList<string> ApiOptions
        {
            get { return new[] { "openai-completions", "anthropic-messages" }; }
        }

        public RelayCommand SelectPageCommand { get; }

        /// <summary>宠物大小行：点只读数字后进入编辑。</summary>
        public RelayCommand BeginPetSizeEditCommand { get; }

        public RelayCommand CloseCommand { get; }

        public RelayCommand AddProviderCommand { get; }

        public RelayCommand EditProviderCommand { get; }

        public RelayCommand SaveProviderCommand { get; }

        public RelayCommand CancelProviderCommand { get; }

        public RelayCommand RemoveProviderCommand { get; }

        public RelayCommand TestProviderCommand { get; }

        public RelayCommand FetchModelsCommand { get; }

        public RelayCommand CheckUpdateCommand { get; }

        public bool IsOpen
        {
            get { return _isOpen; }
            set
            {
                if (SetProperty(ref _isOpen, value) && value)
                {
                    ReloadProviders();
                    StatusText = null;
                    ProviderFormStatus = null;
                    ResetUpdateState();
                    // 托盘也能切桌宠，打开设置页时按 config.json 重新对齐四个下拉与两个小数输入。
                    OnPropertyChanged(nameof(SelectedPet));
                    PetGravityEditor.CancelEdit();
                    PetGravityEditor.Refresh();
                    PetRestitutionEditor.CancelEdit();
                    PetRestitutionEditor.Refresh();
                    OnPropertyChanged(nameof(SelectedPetSleep));
                    OnPropertyChanged(nameof(SelectedPetTopmost));
                    OnPropertyChanged(nameof(SelectedPetPacksEnabled));
                    OnPropertyChanged(nameof(PetSizeDisplay));
                    CancelPetSizeEdit();
                    // 知识库位置可能在别的入口改过（迁移后刷新）；打开设置时重读一次。
                    OnPropertyChanged(nameof(KnowledgeRootDisplay));
                    OnPropertyChanged(nameof(SelectedExploreExpanded));
                    // 工作区版本历史三行同理：settings_set 工具也能改 agent.versions。
                    RefreshVersionSettings();
                    SubagentOnlineLimitEditor.CancelEdit();
                    SubagentOnlineLimitEditor.Refresh();
                    // 界面材质可能被托盘 / 其它入口改过；高对比状态也在这里重算一次。
                    OnPropertyChanged(nameof(SelectedMaterial));
                    OnPropertyChanged(nameof(IsMaterialRowEnabled));
                    OnPropertyChanged(nameof(MaterialTooltip));
                    // 打开设置时如果正停在宠物页，也当作「打开宠物页」刷新一次扩展动作索引。
                    if (IsPetPage)
                    {
                        RefreshPetPacks();
                    }
                }
            }
        }

        public SettingsNavItem SelectedPage
        {
            get { return _selectedPage; }
            set
            {
                if (SetProperty(ref _selectedPage, value) && value != null)
                {
                    RaisePageFlags();
                    if (value.Page == SettingsPage.Pet)
                    {
                        // 每次翻到宠物页都拉一次动作包索引：扩展动作可能刚更新，
                        // 页面里没有手动刷新入口，重新进入这一页就是重试。
                        RefreshPetPacks();
                    }
                }
            }
        }

        public bool IsGeneralPage
        {
            get { return _selectedPage != null && _selectedPage.Page == SettingsPage.General; }
        }

        public bool IsModelsPage
        {
            get { return _selectedPage != null && _selectedPage.Page == SettingsPage.Models; }
        }

        public bool IsAgentPage
        {
            get { return _selectedPage != null && _selectedPage.Page == SettingsPage.Agent; }
        }

        public bool IsPetPage
        {
            get { return _selectedPage != null && _selectedPage.Page == SettingsPage.Pet; }
        }

        public bool IsAboutPage
        {
            get { return _selectedPage != null && _selectedPage.Page == SettingsPage.About; }
        }

        /// <summary>
        /// 关闭行为选项的选中项。Ask（每次询问）是默认值，配置损坏时由
        /// <c>AgentSettings.Validate</c> 归一为 Ask，因此正常情况下总有一项选中。
        /// </summary>
        public CloseActionChoice SelectedCloseAction
        {
            get
            {
                CloseWindowAction current = _app.Settings.Agent.CloseAction;
                foreach (CloseActionChoice choice in CloseActionOptions)
                {
                    if (choice.Action == current)
                    {
                        return choice;
                    }
                }

                return null;
            }
            set
            {
                if (value == null || _app.Settings.Agent.CloseAction == value.Action)
                {
                    return;
                }

                _app.Settings.Agent.CloseAction = value.Action;
                OnPropertyChanged();
                SaveSettings();
            }
        }

        /// <summary>
        /// 工具审批策略的选中项。保存即生效：会话每次构造工具上下文都会重读该值，
        /// 运行中的一轮也会在下一次工具调用时用上新策略。
        /// </summary>
        public ApprovalPolicyChoice SelectedApprovalPolicy
        {
            get
            {
                ToolApprovalPolicy current = _app.Settings.Agent.ApprovalPolicy;
                foreach (ApprovalPolicyChoice choice in ApprovalPolicyOptions)
                {
                    if (choice.Policy == current)
                    {
                        return choice;
                    }
                }

                return null;
            }
            set
            {
                if (value == null || _app.Settings.Agent.ApprovalPolicy == value.Policy)
                {
                    return;
                }

                _app.Settings.Agent.ApprovalPolicy = value.Policy;
                OnPropertyChanged();
                SaveSettings();
            }
        }

        /// <summary>
        /// 目标自动续跑的选中项。保存即生效：每轮结束判断续跑时都会重读该值，
        /// 关掉它不会打断正在跑的一轮，只是不再自动接下一轮。
        /// </summary>
        public GoalContinuationChoice SelectedGoalContinuation
        {
            get
            {
                bool current = _app.Settings.Agent.GoalAutoContinue;
                foreach (GoalContinuationChoice choice in GoalContinuationOptions)
                {
                    if (choice.Enabled == current)
                    {
                        return choice;
                    }
                }

                return null;
            }
            set
            {
                if (value == null || _app.Settings.Agent.GoalAutoContinue == value.Enabled)
                {
                    return;
                }

                _app.Settings.Agent.GoalAutoContinue = value.Enabled;
                OnPropertyChanged();
                SaveSettings();
            }
        }

        /// <summary>
        /// 「探索展开」的选中项：开时运行中的执行过程组自动展开，关时等这一轮结束再让用户点开。
        /// 保存即生效，下一次开组的判断就会重读该值。
        /// </summary>
        public AutoUpdateChoice SelectedExploreExpanded
        {
            get
            {
                bool current = _app.Settings.Agent.ExploreExpanded;
                foreach (AutoUpdateChoice choice in ExploreExpandedOptions)
                {
                    if (choice.Enabled == current)
                    {
                        return choice;
                    }
                }

                return ExploreExpandedOptions[0];
            }
            set
            {
                if (value == null || _app.Settings.Agent.ExploreExpanded == value.Enabled)
                {
                    return;
                }

                _app.Settings.Agent.ExploreExpanded = value.Enabled;
                OnPropertyChanged();
                SaveSettings();
            }
        }

        /// <summary>
        /// 自动更新的选中项。保存即生效：开启后立即安排下一次后台检查，关闭后停止计时器；
        /// 不会打断已经在下载的安装包。
        /// </summary>
        public AutoUpdateChoice SelectedAutoUpdate
        {
            get
            {
                bool current = _app.Settings.Agent.AutoUpdate;
                foreach (AutoUpdateChoice choice in AutoUpdateOptions)
                {
                    if (choice.Enabled == current)
                    {
                        return choice;
                    }
                }

                return AutoUpdateOptions[0];
            }
            set
            {
                if (value == null || _app.Settings.Agent.AutoUpdate == value.Enabled)
                {
                    return;
                }

                _app.Settings.Agent.AutoUpdate = value.Enabled;
                OnPropertyChanged();
                SaveSettings();
                if (_updates != null)
                {
                    _updates.OnAutoUpdateSettingChanged();
                }
            }
        }

        /// <summary>右栏编辑器自动保存：改完立即写回 config.json，编辑器下一次修改就按新值走。</summary>
        public AutoUpdateChoice SelectedEditorAutoSave
        {
            get
            {
                UiSettings ui = _app.Settings.Ui;
                if (ui.Editor == null)
                {
                    ui.Editor = new EditorSettings();
                }

                foreach (AutoUpdateChoice choice in EditorAutoSaveOptions)
                {
                    if (choice.Enabled == ui.Editor.AutoSave)
                    {
                        return choice;
                    }
                }

                return EditorAutoSaveOptions[1];
            }
            set
            {
                if (value == null || _app.Settings.Ui.Editor == null)
                {
                    return;
                }

                if (_app.Settings.Ui.Editor.AutoSave == value.Enabled)
                {
                    return;
                }

                _app.Settings.Ui.Editor.AutoSave = value.Enabled;
                OnPropertyChanged();
                SaveSettings();
            }
        }

        // ---- 子智能体（docs/01 §16）：开关 / 委派深度 / 在线上限（通知语言跟随系统语言） ----

        /// <summary>子智能体开关：关掉后 subagent 系列工具不注册（模型看不到）。</summary>
        public AutoUpdateChoice SelectedSubagentEnabled
        {
            get
            {
                bool current = _app.Settings.Agent.Subagents.Enabled;
                foreach (AutoUpdateChoice choice in KnowledgeToggleOptions)
                {
                    if (choice.Enabled == current)
                    {
                        return choice;
                    }
                }

                return KnowledgeToggleOptions[0];
            }
            set
            {
                if (value == null || _app.Settings.Agent.Subagents.Enabled == value.Enabled)
                {
                    return;
                }

                _app.Settings.Agent.Subagents.Enabled = value.Enabled;
                OnPropertyChanged();
                SaveSettings();
                _app.Logger.Info("settings.subagents", value.Enabled
                    ? "子智能体已开启（工具清单在下次启动后生效）。"
                    : "子智能体已关闭（工具清单在下次启动后生效）。");
            }
        }

        /// <summary>委派深度上限：0 禁止委派，1 只允许直接子级（默认），最多 4。</summary>
        public SubagentNumberChoice SelectedSubagentMaxDepth
        {
            get
            {
                int current = _app.Settings.Agent.Subagents.MaxDepth;
                foreach (SubagentNumberChoice choice in SubagentDepthOptions)
                {
                    if (choice.Value == current)
                    {
                        return choice;
                    }
                }

                return SubagentDepthOptions[1];
            }
            set
            {
                if (value == null || _app.Settings.Agent.Subagents.MaxDepth == value.Value)
                {
                    return;
                }

                _app.Settings.Agent.Subagents.MaxDepth = value.Value;
                OnPropertyChanged();
                SaveSettings();
            }
        }

        /// <summary>
        /// 系统语言：中文 / 英文（开发中）。子智能体完成通知的语言跟随它，
        /// 不再单独配置，所以改这里会同步写回 <c>agent.subagents.noticeLocale</c>。
        /// </summary>
        public SystemLanguageChoice SelectedSystemLanguage
        {
            get
            {
                string current = UiLanguage.Normalize(_app.Settings.Ui.Language);
                foreach (SystemLanguageChoice choice in SystemLanguageOptions)
                {
                    if (string.Equals(choice.Value, current, StringComparison.Ordinal))
                    {
                        return choice;
                    }
                }

                return SystemLanguageOptions[0];
            }
            set
            {
                if (value == null
                    || string.Equals(
                        UiLanguage.Normalize(_app.Settings.Ui.Language),
                        value.Value,
                        StringComparison.Ordinal))
                {
                    return;
                }

                _app.Settings.Ui.Language = value.Value;
                _app.Settings.Agent.Subagents.NoticeLocale = value.Value;
                OnPropertyChanged();
                SaveSettings();
            }
        }

        /// <summary>问答里是否显示「存为查询页」。</summary>
        public AutoUpdateChoice SelectedKnowledgeArchiveAnswers
        {
            get
            {
                bool current = _app.Settings.Agent.Knowledge.ArchiveAnswers;
                foreach (AutoUpdateChoice choice in KnowledgeToggleOptions)
                {
                    if (choice.Enabled == current)
                    {
                        return choice;
                    }
                }

                return KnowledgeToggleOptions[0];
            }
            set
            {
                if (value == null || _app.Settings.Agent.Knowledge.ArchiveAnswers == value.Enabled)
                {
                    return;
                }

                _app.Settings.Agent.Knowledge.ArchiveAnswers = value.Enabled;
                OnPropertyChanged();
                SaveSettings();
            }
        }

        /// <summary>知识库位置：优先用服务的实际根；服务读不到时回落到默认根。</summary>
        public string KnowledgeRootDisplay
        {
            get
            {
                try
                {
                    KnowledgeLibraryInfo info = _app.Knowledge == null ? null : _app.Knowledge.GetInfo();
                    if (info != null && !string.IsNullOrWhiteSpace(info.Root))
                    {
                        return info.Root;
                    }
                }
                catch (Exception)
                {
                }

                return KnowledgeRootPolicy.DefaultRoot(_app.Paths.DataDirectory);
            }
        }

        public RelayCommand ChangeKnowledgeRootCommand { get; }

        public RelayCommand OpenKnowledgeFolderCommand { get; }

        /// <summary>
        /// 桌宠开关。改完立刻落盘并通知宿主：开＝马上建窗口，关＝立刻收起，
        /// 不需要重启应用。
        /// </summary>
        public PetToggleChoice SelectedPet
        {
            get
            {
                bool current = _app.Settings.Ui.Pet.Enabled;
                foreach (PetToggleChoice choice in PetToggleOptions)
                {
                    if (choice.Enabled == current)
                    {
                        return choice;
                    }
                }

                return PetToggleOptions[0];
            }
            set
            {
                if (value == null || _app.Settings.Ui.Pet.Enabled == value.Enabled)
                {
                    return;
                }

                _app.Settings.Ui.Pet.Enabled = value.Enabled;
                OnPropertyChanged();
                ApplyPetSettings();
            }
        }

        /// <summary>
        /// 宠物大小：收起态显示「200 px」这类只读文字，点一下才变成输入框。
        /// 文字与输入框都在同一行，与原来的行内下拉同高。
        /// </summary>
        public string PetSizeDisplay
        {
            get { return PetSettings.SizeFromScale(_app.Settings.Ui.Pet.Scale) + " px"; }
        }

        /// <summary>大小行是否处于输入态。</summary>
        public bool IsPetSizeEditing
        {
            get { return _isPetSizeEditing; }
            private set
            {
                if (SetProperty(ref _isPetSizeEditing, value))
                {
                    OnPropertyChanged(nameof(IsPetSizeReading));
                }
            }
        }

        /// <summary>给 XAML 的反向可见性用：收起态显示数字，输入态显示输入框。</summary>
        public bool IsPetSizeReading
        {
            get { return !_isPetSizeEditing; }
        }

        /// <summary>输入框里的草稿（只有数字，不带 px）。</summary>
        public string PetSizeEditText
        {
            get { return _petSizeEditText; }
            set { SetProperty(ref _petSizeEditText, value); }
        }

        /// <summary>点数字进入编辑：把当前像素值填进输入框，由视图聚焦并全选。</summary>
        public void BeginPetSizeEdit()
        {
            if (IsPetSizeEditing)
            {
                return;
            }

            PetSizeEditText = PetSettings.SizeFromScale(_app.Settings.Ui.Pet.Scale)
                .ToString(System.Globalization.CultureInfo.InvariantCulture);
            IsPetSizeEditing = true;
        }

        /// <summary>
        /// 提交大小：接受「200」「200px」「200 px」这几种写法，夹到 120–320px；
        /// 解析不出数字就保持原值并退出编辑。保存后立即通知宿主换尺寸。
        /// </summary>
        public void CommitPetSizeEdit()
        {
            if (!IsPetSizeEditing)
            {
                return;
            }

            double pixels;
            bool parsed = TryParsePetSize(PetSizeEditText, out pixels);
            IsPetSizeEditing = false;
            PetSizeEditText = null;

            if (!parsed)
            {
                OnPropertyChanged(nameof(PetSizeDisplay));
                return;
            }

            double scale = PetSettings.ScaleFromSize(pixels);
            if (Math.Abs(_app.Settings.Ui.Pet.Scale - scale) > 0.0005)
            {
                _app.Settings.Ui.Pet.Scale = scale;
                ApplyPetSettings();
            }

            OnPropertyChanged(nameof(PetSizeDisplay));
        }

        /// <summary>放弃输入（Esc 或重新打开设置）：回到只读数字，不改设置。</summary>
        public void CancelPetSizeEdit()
        {
            if (!IsPetSizeEditing && PetSizeEditText == null)
            {
                return;
            }

            IsPetSizeEditing = false;
            PetSizeEditText = null;
            OnPropertyChanged(nameof(PetSizeDisplay));
        }

        /// <summary>解析大小输入；尾部允许跟 px，前后空白忽略，非法输入返回 false。</summary>
        private static bool TryParsePetSize(string text, out double pixels)
        {
            pixels = 0;
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            string value = text.Trim();
            if (value.EndsWith("px", StringComparison.OrdinalIgnoreCase))
            {
                value = value.Substring(0, value.Length - 2).Trim();
            }

            double parsed;
            if (!double.TryParse(
                value,
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out parsed)
                || double.IsNaN(parsed)
                || double.IsInfinity(parsed))
            {
                return false;
            }

            pixels = parsed;
            return true;
        }

        /// <summary>多久没有输入就去睡觉；「不睡」写 0。</summary>
        public PetSleepChoice SelectedPetSleep
        {
            get
            {
                int current = _app.Settings.Ui.Pet.SleepMinutes;
                foreach (PetSleepChoice choice in PetSleepOptions)
                {
                    if (choice.Minutes == current)
                    {
                        return choice;
                    }
                }

                return PetSleepOptions[0];
            }
            set
            {
                if (value == null || _app.Settings.Ui.Pet.SleepMinutes == value.Minutes)
                {
                    return;
                }

                _app.Settings.Ui.Pet.SleepMinutes = value.Minutes;
                OnPropertyChanged();
                ApplyPetSettings();
            }
        }

        /// <summary>桌宠是否总在最前；关掉之后会被普通窗口盖住。</summary>
        public AutoUpdateChoice SelectedPetTopmost
        {
            get
            {
                bool current = _app.Settings.Ui.Pet.Topmost;
                foreach (AutoUpdateChoice choice in PetTopmostOptions)
                {
                    if (choice.Enabled == current)
                    {
                        return choice;
                    }
                }

                return PetTopmostOptions[0];
            }
            set
            {
                if (value == null || _app.Settings.Ui.Pet.Topmost == value.Enabled)
                {
                    return;
                }

                _app.Settings.Ui.Pet.Topmost = value.Enabled;
                OnPropertyChanged();
                ApplyPetSettings();
            }
        }

        private void ApplyPetSettings()
        {
            SaveSettings();
            _app.NotifyPetSettingsChanged();
        }

        /// <summary>是否启用远程动作包；改完立刻落盘并通知桌宠重新加载素材。</summary>
        public AutoUpdateChoice SelectedPetPacksEnabled
        {
            get
            {
                bool current = _app.Settings.Ui.Pet.PacksEnabled;
                foreach (AutoUpdateChoice choice in PetPacksEnabledOptions)
                {
                    if (choice.Enabled == current)
                    {
                        return choice;
                    }
                }

                return PetPacksEnabledOptions[0];
            }
            set
            {
                if (value == null || _app.Settings.Ui.Pet.PacksEnabled == value.Enabled)
                {
                    return;
                }

                _app.Settings.Ui.Pet.PacksEnabled = value.Enabled;
                OnPropertyChanged();
                ApplyPetSettings();
            }
        }

        /// <summary>
        /// 每次打开宠物页都拉一次扩展动作索引（不受桌宠开关影响）。
        /// 同一时刻只保留一个请求；失败不提示，下次进入这一页自然重试。
        /// </summary>
        private void RefreshPetPacks()
        {
            if (_isFetchingPetPacks)
            {
                return;
            }

            FireAndForget(LoadPetPacksAsync());
        }

        private async Task LoadPetPacksAsync()
        {
            if (_isFetchingPetPacks)
            {
                return;
            }

            _isFetchingPetPacks = true;
            try
            {
                PetPackFetchResult result = await _app.PetPacks
                    .FetchCatalogAsync(PetPackCatalog.IndexUrls(_app.DomesticBase), CancellationToken.None);

                await RunOnUiAsync(() =>
                {
                    if (!result.Succeeded)
                    {
                        // 索引读不到不在页面上报错：扩展动作只是可选素材，失败原因由
                        // PetPackInstaller 写进日志；重新进入宠物页就是重试。
                        return;
                    }

                    RebuildPetPacks(result.Packs);
                });
            }
            catch (Exception)
            {
                // 索引读取失败只写日志，页面保持空白。
            }
            finally
            {
                _isFetchingPetPacks = false;
            }
        }

        /// <summary>
        /// 用索引重建列表。已装 / 已启用取自磁盘与 config.json：索引可能没更新，
        /// 但本地装了什么、开着什么只有本地知道。
        /// </summary>
        private void RebuildPetPacks(IList<PetPackInfo> packs)
        {
            PetPacks.Clear();
            List<string> enabled = _app.Settings.Ui.Pet.Packs ?? new List<string>();
            if (packs != null)
            {
                foreach (PetPackInfo info in packs)
                {
                    var item = new PetPackItemViewModel(
                        info,
                        InstallPetPack,
                        RemovePetPack,
                        TogglePetPack);
                    item.Installed = _app.PetPacks.IsInstalled(info.Id);
                    item.Enabled = item.Installed && enabled.Contains(info.Id);
                    PetPacks.Add(item);
                }
            }
        }

        private void InstallPetPack(PetPackItemViewModel item)
        {
            FireAndForget(InstallPetPackAsync(item));
        }

        private async Task InstallPetPackAsync(PetPackItemViewModel item)
        {
            if (item == null || item.Busy)
            {
                return;
            }

            item.Busy = true;
            item.Progress = 0;
            item.SetStatus(null);
            try
            {
                var progress = new Progress<double>(value => item.Progress = value);
                PetPackInstallResult result = await _app.PetPacks
                    .InstallAsync(item.Info, progress, CancellationToken.None);

                await RunOnUiAsync(() =>
                {
                    item.Busy = false;
                    item.Progress = 0;
                    if (!result.Succeeded)
                    {
                        item.SetStatus(result.Message);
                        return;
                    }

                    item.SetStatus(null);
                    item.Installed = true;
                    item.Enabled = true;
                    SetPackEnabled(item.Id, true);
                });
            }
            catch (Exception exception)
            {
                await RunOnUiAsync(() =>
                {
                    item.Busy = false;
                    item.Progress = 0;
                    item.SetStatus("下载失败：" + exception.Message);
                });
            }
        }

        private void RemovePetPack(PetPackItemViewModel item)
        {
            if (item == null || item.Busy)
            {
                return;
            }

            if (!_app.PetPacks.Remove(item.Id))
            {
                item.SetStatus("删除失败：文件可能正被占用，稍后再试。");
                return;
            }

            item.Installed = false;
            item.Enabled = false;
            item.SetStatus(null);
            SetPackEnabled(item.Id, false);
        }

        private void TogglePetPack(PetPackItemViewModel item)
        {
            if (item == null || item.Busy || !item.Installed)
            {
                return;
            }

            bool enabled = !item.Enabled;
            item.Enabled = enabled;
            SetPackEnabled(item.Id, enabled);
        }

        /// <summary>写 ui.pet.packs 并让桌宠按新素材集合重新加载。</summary>
        private void SetPackEnabled(string id, bool enabled)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return;
            }

            PetSettings pet = _app.Settings.Ui.Pet;
            if (pet.Packs == null)
            {
                pet.Packs = new List<string>();
            }

            if (enabled)
            {
                if (!pet.Packs.Contains(id))
                {
                    pet.Packs.Add(id);
                }
            }
            else
            {
                pet.Packs.Remove(id);
            }

            SaveSettings();
            _app.NotifyPetSettingsChanged();
        }

        // ---- 工作区版本历史（versions-ui，docs/03 §19.6）----

        /// <summary>「版本历史」开关：写 agent.versions.enabled，保存即生效。</summary>
        public AutoUpdateChoice SelectedVersionsEnabled
        {
            get
            {
                bool current = _app.Settings.Agent.Versions.Enabled;
                foreach (AutoUpdateChoice choice in VersionEnabledOptions)
                {
                    if (choice.Enabled == current)
                    {
                        return choice;
                    }
                }

                return VersionEnabledOptions[0];
            }
            set
            {
                if (value == null || _app.Settings.Agent.Versions.Enabled == value.Enabled)
                {
                    return;
                }

                _app.Settings.Agent.Versions.Enabled = value.Enabled;
                OnPropertyChanged();
                SaveSettings();
            }
        }

        /// <summary>打开设置 / 外部（settings_set 工具）改过配置后重新对齐三行。</summary>
        public void RefreshVersionSettings()
        {
            OnPropertyChanged(nameof(SelectedVersionsEnabled));
            if (VersionsMaxSnapshotsEditor != null)
            {
                VersionsMaxSnapshotsEditor.CancelEdit();
                VersionsMaxSnapshotsEditor.Refresh();
            }

            if (VersionsMaxBytesEditor != null)
            {
                VersionsMaxBytesEditor.CancelEdit();
                VersionsMaxBytesEditor.Refresh();
            }
        }

        // ---- 界面材质（基础组，docs/01 §7）----

        /// <summary>
        /// 「界面材质」选中项：只有纸感与雾光，配置为空时按纸感显示。
        /// 改档先让 <see cref="MaterialModeService"/> 立刻换材质，再走既有 SaveSettings 写回。
        /// </summary>
        public MaterialModeChoice SelectedMaterial
        {
            get
            {
                string current = NormalizedMaterialValue();
                foreach (MaterialModeChoice choice in MaterialOptions)
                {
                    if (string.Equals(choice.Value, current, StringComparison.OrdinalIgnoreCase))
                    {
                        return choice;
                    }
                }

                return MaterialOptions[0];
            }
            set
            {
                if (value == null
                    || string.Equals(
                        value.Value,
                        NormalizedMaterialValue(),
                        StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                _app.Settings.Ui.Material = value.Value;
                MaterialModeService.SetRequested(value.Value);
                OnPropertyChanged();
                OnPropertyChanged(nameof(MaterialTooltip));
                SaveSettings();
            }
        }

        /// <summary>系统当前高对比时这一行禁用：材质被强制成纸感，选了也不会生效。</summary>
        public bool IsMaterialRowEnabled
        {
            get { return !SystemParameters.HighContrast; }
        }

        /// <summary>
        /// 降级 / 高对比的说明；没有要解释的时候返回 <c>null</c>，不弹空 tooltip。
        /// </summary>
        public string MaterialTooltip
        {
            get
            {
                if (SystemParameters.HighContrast)
                {
                    return Strings.SettingsMaterialHighContrastTooltip;
                }

                string requested = NormalizedMaterialValue();
                if (!string.Equals(
                        requested,
                        MaterialModes.ToConfigValue(MaterialMode.Paper),
                        StringComparison.OrdinalIgnoreCase)
                    && MaterialModeService.Effective == MaterialMode.Paper)
                {
                    return Strings.SettingsMaterialDowngradedTooltip;
                }

                return null;
            }
        }

        /// <summary>配置值归一成稳定的 paper / mist；缺失或未知值按纸感。</summary>
        private string NormalizedMaterialValue()
        {
            MaterialMode mode = MaterialModes.Parse(_app.Settings.Ui.Material) ?? MaterialMode.Paper;
            return MaterialModes.ToConfigValue(mode);
        }

        /// <summary>关闭浮层“记住”后由 MainWindowViewModel 调用，刷新选中项。</summary>
        public void NotifyCloseActionChanged()
        {
            OnPropertyChanged(nameof(SelectedCloseAction));
        }

        public string StatusText
        {
            get { return _statusText; }
            private set
            {
                if (SetProperty(ref _statusText, value))
                {
                    OnPropertyChanged(nameof(HasStatus));
                }
            }
        }

        public bool HasStatus
        {
            get { return !string.IsNullOrEmpty(_statusText); }
        }

        public string ProviderStatus
        {
            get { return _providerStatus; }
            private set
            {
                if (SetProperty(ref _providerStatus, value))
                {
                    OnPropertyChanged(nameof(HasProviderStatus));
                }
            }
        }

        public bool HasProviderStatus
        {
            get { return !string.IsNullOrEmpty(_providerStatus); }
        }

        /// <summary>是否是“添加供应商”流程；编辑已有供应商时不显示两个标签。</summary>
        public bool IsAddingProvider
        {
            get { return _isAddingProvider; }
            private set
            {
                if (SetProperty(ref _isAddingProvider, value))
                {
                    OnPropertyChanged(nameof(IsEditingProvider));
                }
            }
        }

        public bool IsEditingProvider
        {
            get { return !_isAddingProvider; }
        }

        public ProviderFormModeChoice SelectedProviderFormMode
        {
            get { return _selectedProviderFormMode; }
            set
            {
                if (value == null || !SetProperty(ref _selectedProviderFormMode, value))
                {
                    return;
                }

                OnPropertyChanged(nameof(IsThirdPartyMode));
                OnPropertyChanged(nameof(IsCustomMode));
            }
        }

        public bool IsThirdPartyMode
        {
            get
            {
                return _selectedProviderFormMode != null
                    && _selectedProviderFormMode.Mode == ProviderFormMode.ThirdParty;
            }
        }

        public bool IsCustomMode
        {
            get
            {
                return _selectedProviderFormMode != null
                    && _selectedProviderFormMode.Mode == ProviderFormMode.Custom;
            }
        }

        /// <summary>第三方供应商标签中选中的预设。</summary>
        public ProviderPresetChoice SelectedPreset
        {
            get { return _selectedPreset; }
            set
            {
                if (value == null || !SetProperty(ref _selectedPreset, value))
                {
                    return;
                }

                ThirdPartyApiKey = null;
                OnPropertyChanged(nameof(ThirdPartyKeyStatus));
            }
        }

        /// <summary>第三方供应商标签中输入的 API Key；不回显已保存的密钥。</summary>
        public string ThirdPartyApiKey
        {
            get { return _thirdPartyApiKey; }
            set
            {
                if (SetProperty(ref _thirdPartyApiKey, value))
                {
                    OnPropertyChanged(nameof(ThirdPartyKeyStatus));
                }
            }
        }

        public string ThirdPartyKeyStatus
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(_thirdPartyApiKey))
                {
                    return "已填写新密钥（保存后 DPAPI 加密）";
                }

                if (_selectedPreset == null)
                {
                    return string.Empty;
                }

                ProviderEditorViewModel existing = ProviderEditors.FirstOrDefault(
                    editor => string.Equals(editor.Id, _selectedPreset.Definition.Id, StringComparison.OrdinalIgnoreCase));
                return existing != null && existing.HasStoredKey
                    ? "已配置（留空保持不变）"
                    : "未配置密钥";
            }
        }

        /// <summary>模型页草稿表单的供应商；null 表示当前没有打开表单。</summary>
        public ProviderEditorViewModel DraftProvider
        {
            get { return _draftProvider; }
            private set
            {
                if (SetProperty(ref _draftProvider, value))
                {
                    OnPropertyChanged(nameof(HasProviderForm));
                    OnPropertyChanged(nameof(ProviderFormTitle));
                }
            }
        }

        public bool HasProviderForm
        {
            get { return _draftProvider != null; }
        }

        public string ProviderFormTitle
        {
            get
            {
                return _editingProvider == null ? "添加供应商" : "编辑供应商";
            }
        }

        public bool CanRemoveProvider
        {
            get { return _editingProvider != null; }
        }

        public string ProviderFormStatus
        {
            get { return _providerFormStatus; }
            private set
            {
                if (SetProperty(ref _providerFormStatus, value))
                {
                    OnPropertyChanged(nameof(HasProviderFormStatus));
                }
            }
        }

        public bool HasProviderFormStatus
        {
            get { return !string.IsNullOrEmpty(_providerFormStatus); }
        }

        public bool IsTesting
        {
            get { return _isTesting; }
            private set
            {
                if (SetProperty(ref _isTesting, value))
                {
                    OnPropertyChanged(nameof(IsNotTesting));
                }
            }
        }

        public bool IsNotTesting
        {
            get { return !_isTesting; }
        }

        /// <summary>正在 GET /models；按钮在此期间禁用，避免重复请求。</summary>
        public bool IsFetchingModels
        {
            get { return _isFetchingModels; }
            private set
            {
                if (SetProperty(ref _isFetchingModels, value))
                {
                    OnPropertyChanged(nameof(CanFetchModels));
                }
            }
        }

        public bool CanFetchModels
        {
            get { return !_isFetchingModels; }
        }

        /// <summary>“自动获取”的结果提示，显示在模型标题下方。</summary>
        public string ModelFetchStatus
        {
            get { return _modelFetchStatus; }
            private set
            {
                if (SetProperty(ref _modelFetchStatus, value))
                {
                    OnPropertyChanged(nameof(HasModelFetchStatus));
                }
            }
        }

        public bool HasModelFetchStatus
        {
            get { return !string.IsNullOrEmpty(_modelFetchStatus); }
        }

        /// <summary>
        /// 检查更新按钮的文字：默认「检查更新」；已是最新时「已是最新」；
        /// 有已下载安装包时「安装更新」；检查 / 下载 / 安装进行中显示对应状态。
        /// </summary>
        public string CheckUpdateText
        {
            get
            {
                if (_isInstallingUpdate)
                {
                    return "正在安装…";
                }

                if (_isDownloadingUpdate)
                {
                    return "下载中…";
                }

                if (_isCheckingUpdate)
                {
                    return "检查更新";
                }

                if (_installFailed)
                {
                    return "安装失败，重试";
                }

                if (_updates != null && _updates.IsUpdateReady)
                {
                    return "安装更新";
                }

                return _updateButtonText;
            }
        }

        /// <summary>失败原因只放 tooltip，不在按钮下方再占一行提醒文字。</summary>
        public string UpdateButtonToolTip
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(_updateError))
                {
                    return _updateError;
                }

                if (_updates != null && _updates.IsUpdateReady)
                {
                    return string.IsNullOrWhiteSpace(_updates.ReadyVersion)
                        ? "安装更新"
                        : "安装更新 " + _updates.ReadyVersion;
                }

                return "检查更新";
            }
        }

        /// <summary>检查 / 下载 / 安装任一进行中：按钮置灰，避免并发请求。</summary>
        public bool IsUpdateBusy
        {
            get
            {
                return _isCheckingUpdate
                    || _isDownloadingUpdate
                    || _isInstallingUpdate
                    || (_updates != null && _updates.IsBusy);
            }
        }

        public bool CanCheckUpdate
        {
            get { return !IsUpdateBusy; }
        }

        /// <summary>检查进行中：按钮保持禁用，旋转图标由 <see cref="IsUpdateBusy"/> 驱动。</summary>
        public bool IsCheckingUpdate
        {
            get { return _isCheckingUpdate; }
            private set
            {
                if (SetProperty(ref _isCheckingUpdate, value))
                {
                    RaiseUpdateStateChanged();
                }
            }
        }

        /// <summary>下载安装包进行中；按钮文字改为「下载中…」。</summary>
        public bool IsDownloadingUpdate
        {
            get { return _isDownloadingUpdate; }
            private set
            {
                if (SetProperty(ref _isDownloadingUpdate, value))
                {
                    RaiseUpdateStateChanged();
                }
            }
        }

        /// <summary>已拉起安装程序；按钮保持禁用，等待安装器关闭当前进程。</summary>
        public bool IsInstallingUpdate
        {
            get { return _isInstallingUpdate; }
            private set
            {
                if (SetProperty(ref _isInstallingUpdate, value))
                {
                    RaiseUpdateStateChanged();
                }
            }
        }

        public string AboutLine
        {
            get { return "MiaoWu " + AppInfo.Version + " · 本地优先的智能体工作台"; }
        }

        public void Open()
        {
            IsOpen = true;
            SelectPage(SettingsPage.General);
        }

        public void Close()
        {
            IsOpen = false;
        }

        public void SelectPage(SettingsPage page)
        {
            foreach (SettingsNavItem item in Pages)
            {
                if (item.Page == page)
                {
                    SelectedPage = item;
                    return;
                }
            }
        }

        public void ReloadProviders(string selectedProviderId = null)
        {
            CloseProviderForm();

            ProviderEditors.Clear();
            ProviderCatalog catalog = _app.ProviderConfigStore.Load();
            IReadOnlyDictionary<string, string> keys = _app.Credentials.LoadAll();

            foreach (ProviderDefinition provider in catalog.Providers)
            {
                string key;
                keys.TryGetValue(provider.Id, out key);
                ProviderEditors.Add(new ProviderEditorViewModel(provider, null, !string.IsNullOrEmpty(key)));
            }

            ProviderStatus = null;

            if (selectedProviderId != null)
            {
                ProviderEditorViewModel selected = ProviderEditors.FirstOrDefault(
                    editor => string.Equals(editor.Id, selectedProviderId, StringComparison.OrdinalIgnoreCase));
                if (selected != null)
                {
                    ProviderStatus = "已保存 " + selected.DisplayName + "。";
                }
            }
        }

        private void SelectPage(SettingsNavItem item)
        {
            if (item != null)
            {
                SelectedPage = item;
            }
        }

        private void SaveSettings()
        {
            try
            {
                _app.SaveSettings();
                StatusText = null;
            }
            catch (Exception exception)
            {
                StatusText = "保存失败：" + exception.Message;
            }
        }

        /// <summary>知识库位置「更改」：选目录、确认迁移，再交给宿主复制并切换。</summary>
        private void ChangeKnowledgeRoot()
        {
            if (_app.Knowledge == null)
            {
                StatusText = "个人知识服务不可用，无法更换知识库位置。";
                return;
            }

            if (_folderPicker == null)
            {
                StatusText = "当前环境没有文件夹选择器，无法更换知识库位置。";
                return;
            }

            string current = KnowledgeRootDisplay;
            string folder = _folderPicker.PickFolder(
                "选择个人知识库位置",
                Directory.Exists(current) ? current : null);
            if (string.IsNullOrWhiteSpace(folder))
            {
                return;
            }

            if (string.Equals(
                folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                (current ?? string.Empty).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (_dialogs == null
                || !_dialogs.Confirm(
                    "更换知识库位置",
                    "把个人知识库迁移到：\n" + folder
                    + "\n\n迁移会复制 wiki / raw / .state 后切换配置；失败自动回滚并保留旧库。",
                    "迁移",
                    "取消",
                    false))
            {
                return;
            }

            string error;
            if (!_app.TryChangeKnowledgeRoot(folder, out error))
            {
                StatusText = string.IsNullOrWhiteSpace(error) ? "更换知识库位置失败。" : error;
                return;
            }

            OnPropertyChanged(nameof(KnowledgeRootDisplay));
            SaveSettings();
        }

        /// <summary>「打开」/「打开知识库文件夹」：在资源管理器里定位知识根。</summary>
        private void OpenKnowledgeFolder()
        {
            string root = KnowledgeRootDisplay;
            if (string.IsNullOrWhiteSpace(root))
            {
                StatusText = "还没有可打开的知识库目录。";
                return;
            }

            try
            {
                Directory.CreateDirectory(root);
                Process.Start("explorer.exe", "\"" + root + "\"");
            }
            catch (Exception exception)
            {
                StatusText = "打不开知识库文件夹：" + exception.Message;
            }
        }

        private void OpenNewProvider()
        {
            CloseProviderForm();

            IsAddingProvider = true;
            SelectedProviderFormMode = ProviderFormModeOptions[0];
            SelectedPreset = PresetChoices.Count > 0 ? PresetChoices[0] : null;
            ThirdPartyApiKey = null;
            DraftProvider = new ProviderEditorViewModel(CreateBlankProviderDefinition(), null);
            ProviderFormStatus = null;
            ProviderStatus = null;
            ModelFetchStatus = null;
        }

        private void OpenProviderEditor(ProviderEditorViewModel source)
        {
            if (source == null)
            {
                return;
            }

            ProviderDefinition definition = source.ToDefinition(out string error);
            if (definition == null)
            {
                ProviderStatus = string.IsNullOrEmpty(error) ? "无法打开供应商。" : error;
                return;
            }

            CloseProviderForm();
            IsAddingProvider = false;
            SelectedProviderFormMode = ProviderFormModeOptions[1];
            _editingProvider = source;
            source.IsEditing = true;
            DraftProvider = new ProviderEditorViewModel(definition, null, source.HasStoredKey);
            ProviderFormStatus = null;
            ProviderStatus = null;
            ModelFetchStatus = null;
            OnPropertyChanged(nameof(ProviderFormTitle));
            OnPropertyChanged(nameof(CanRemoveProvider));
        }

        private void CloseProviderForm()
        {
            if (_editingProvider != null)
            {
                _editingProvider.IsEditing = false;
                _editingProvider = null;
            }

            DraftProvider = null;
            _thirdPartyApiKey = null;
            OnPropertyChanged(nameof(ThirdPartyApiKey));
            OnPropertyChanged(nameof(ThirdPartyKeyStatus));
            SetProperty(ref _selectedPreset, null, nameof(SelectedPreset));
            IsAddingProvider = false;
            ProviderFormStatus = null;
            ModelFetchStatus = null;
            IsFetchingModels = false;
            OnPropertyChanged(nameof(CanRemoveProvider));
            OnPropertyChanged(nameof(ProviderFormTitle));
        }

        private static ProviderDefinition CreateBlankProviderDefinition()
        {
            // 新建表单默认没有模型：由“自动获取”或“添加模型”生成，避免空卡片占位。
            return new ProviderDefinition
            {
                Id = string.Empty,
                DisplayName = string.Empty,
                Api = "openai-completions",
                BaseUrl = string.Empty
            };
        }

        private void SaveProvider()
        {
            if (IsAddingProvider && IsThirdPartyMode)
            {
                SaveThirdPartyProvider();
                return;
            }

            SaveCustomProvider();
        }

        private void SaveCustomProvider()
        {
            ProviderEditorViewModel draft = _draftProvider;
            if (draft == null)
            {
                return;
            }

            if (draft.Models.Count == 0)
            {
                ProviderFormStatus = "请至少添加一个模型（可点“自动获取”）。";
                return;
            }

            ProviderDefinition draftDefinition = draft.ToDefinition(out string draftError);
            if (draftDefinition == null)
            {
                ProviderFormStatus = draftError;
                return;
            }

            var catalog = new ProviderCatalog
            {
                ActiveProviderId = _app.Settings.Agent.DefaultProviderId
            };
            var errors = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (ProviderEditorViewModel editor in ProviderEditors)
            {
                ProviderDefinition definition;
                if (ReferenceEquals(editor, _editingProvider))
                {
                    definition = draftDefinition;
                }
                else
                {
                    definition = editor.ToDefinition(out string error);
                    if (definition == null)
                    {
                        errors.Add(error);
                        continue;
                    }
                }

                if (!seen.Add(definition.Id))
                {
                    errors.Add("Provider ID 重复：" + definition.Id);
                    continue;
                }

                catalog.Providers.Add(definition);
            }

            if (_editingProvider == null)
            {
                if (!seen.Add(draftDefinition.Id))
                {
                    errors.Add("Provider ID 重复：" + draftDefinition.Id);
                }
                else
                {
                    catalog.Providers.Add(draftDefinition);
                }
            }

            if (errors.Count > 0)
            {
                ProviderFormStatus = string.Join("\n", errors);
                return;
            }

            string previousId = _editingProvider == null ? null : _editingProvider.Id;

            try
            {
                IReadOnlyList<string> validation = _app.SaveProviders(catalog);
                if (validation.Count > 0)
                {
                    ProviderFormStatus = string.Join("\n", validation);
                    return;
                }

                PersistKey(draft, previousId);

                string savedId = draftDefinition.Id;
                CloseProviderForm();
                ReloadProviders(savedId);
            }
            catch (Exception exception)
            {
                ProviderFormStatus = "保存失败：" + exception.Message;
            }
        }

        private void SaveThirdPartyProvider()
        {
            ProviderPresetChoice preset = _selectedPreset;
            if (preset == null)
            {
                ProviderFormStatus = "请选择第三方供应商。";
                return;
            }

            var catalog = new ProviderCatalog
            {
                ActiveProviderId = _app.Settings.Agent.DefaultProviderId
            };
            var errors = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool existing = false;

            foreach (ProviderEditorViewModel editor in ProviderEditors)
            {
                ProviderDefinition definition = editor.ToDefinition(out string error);
                if (definition == null)
                {
                    errors.Add(error);
                    continue;
                }

                if (!seen.Add(definition.Id))
                {
                    errors.Add("Provider ID 重复：" + definition.Id);
                    continue;
                }

                if (string.Equals(definition.Id, preset.Definition.Id, StringComparison.OrdinalIgnoreCase))
                {
                    existing = true;
                }

                catalog.Providers.Add(definition);
            }

            if (!existing)
            {
                if (!seen.Add(preset.Definition.Id))
                {
                    errors.Add("Provider ID 重复：" + preset.Definition.Id);
                }
                else
                {
                    catalog.Providers.Add(preset.Definition);
                }
            }

            if (errors.Count > 0)
            {
                ProviderFormStatus = string.Join("\n", errors);
                return;
            }

            try
            {
                IReadOnlyList<string> validation = _app.SaveProviders(catalog);
                if (validation.Count > 0)
                {
                    ProviderFormStatus = string.Join("\n", validation);
                    return;
                }

                if (!string.IsNullOrWhiteSpace(_thirdPartyApiKey))
                {
                    _app.Credentials.SetKey(preset.Definition.Id, _thirdPartyApiKey);
                }
                else if (!existing)
                {
                    _app.Credentials.Remove(preset.Definition.Id);
                }

                string savedId = preset.Definition.Id;
                string savedName = preset.DisplayName;
                CloseProviderForm();
                ReloadProviders(savedId);
                ProviderStatus = "已保存 " + savedName + "。";
            }
            catch (Exception exception)
            {
                ProviderFormStatus = "保存失败：" + exception.Message;
            }
        }


        private void RemoveEditingProvider()
        {
            ProviderEditorViewModel removed = _editingProvider;
            if (removed == null)
            {
                return;
            }

            var catalog = new ProviderCatalog
            {
                ActiveProviderId = _app.Settings.Agent.DefaultProviderId
            };
            var errors = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (ProviderEditorViewModel editor in ProviderEditors)
            {
                if (ReferenceEquals(editor, removed))
                {
                    continue;
                }

                ProviderDefinition definition = editor.ToDefinition(out string error);
                if (definition == null)
                {
                    errors.Add(error);
                    continue;
                }

                if (!seen.Add(definition.Id))
                {
                    errors.Add("Provider ID 重复：" + definition.Id);
                    continue;
                }

                catalog.Providers.Add(definition);
            }

            if (errors.Count > 0)
            {
                ProviderFormStatus = string.Join("\n", errors);
                return;
            }

            try
            {
                IReadOnlyList<string> validation = _app.SaveProviders(catalog);
                if (validation.Count > 0)
                {
                    ProviderFormStatus = string.Join("\n", validation);
                    return;
                }

                _app.Credentials.Remove(removed.Id);
                CloseProviderForm();
                ReloadProviders();
                ProviderStatus = "已移除供应商 " + removed.DisplayName + "。";
            }
            catch (Exception exception)
            {
                ProviderFormStatus = "移除失败：" + exception.Message;
            }
        }

        /// <summary>
        /// 只处理当前草稿的密钥：新输入的 Key 写入 DPAPI；留空时保留已有密钥；
        /// 新建供应商留空则清除；Provider ID 改名时把旧密钥迁移到新 ID。
        /// </summary>
        private void PersistKey(ProviderEditorViewModel draft, string previousId)
        {
            if (!string.IsNullOrWhiteSpace(draft.ApiKey))
            {
                _app.Credentials.SetKey(draft.Id, draft.ApiKey);
            }
            else if (!draft.HasStoredKey)
            {
                _app.Credentials.Remove(draft.Id);
            }
            else if (previousId != null
                && !string.Equals(previousId, draft.Id, StringComparison.OrdinalIgnoreCase))
            {
                string stored = _app.Credentials.GetKey(previousId);
                if (!string.IsNullOrWhiteSpace(stored))
                {
                    _app.Credentials.SetKey(draft.Id, stored);
                }
            }

            if (previousId != null
                && !string.Equals(previousId, draft.Id, StringComparison.OrdinalIgnoreCase))
            {
                _app.Credentials.Remove(previousId);
            }
        }

        /// <summary>
        /// 设置 → 关于的「检查更新」：检查 → 已是最新就停在按钮文案上；发现新版本先弹
        /// 应用内确认，确认后下载并拉起安装程序。按钮本身承担全部状态，不再显示状态行。
        /// 已经有下载好的安装包时，按钮表现为「安装更新」。
        /// </summary>
        private async Task CheckUpdateAsync()
        {
            if (IsUpdateBusy)
            {
                return;
            }

            if (_updates != null && _updates.IsUpdateReady)
            {
                InstallReadyUpdate();
                return;
            }

            _installFailed = false;
            SetUpdateButtonText("检查更新");
            SetUpdateError(null);
            IsCheckingUpdate = true;
            try
            {
                UpdateCheckResult result = _updates != null
                    ? await _updates.CheckAsync(CancellationToken.None)
                    : await _app.Updates.CheckAsync(CancellationToken.None);

                // await 之后可能回到线程池（服务内部 ConfigureAwait(false)）：所有按钮状态
                // 都切回设置页 Dispatcher 再改，离屏探针与真实 UI 才不会偶发不刷新。
                bool shouldDownload = await RunOnUiAsync(() => ApplyCheckResult(result));
                if (!shouldDownload)
                {
                    return;
                }

                UpdateDownloadResult download = _updates != null
                    ? await _updates.DownloadAsync(result, null, CancellationToken.None)
                    : new UpdateDownloadResult
                    {
                        Succeeded = false,
                        Message = "更新下载服务不可用。"
                    };

                await RunOnUiAsync(() => ApplyDownloadResult(download));
            }
            catch (Exception exception)
            {
                await RunOnUiAsync(() =>
                {
                    SetUpdateError("检查更新失败：" + exception.Message);
                    SetUpdateButtonText("检查失败，重试");
                });
            }
            finally
            {
                await RunOnUiAsync(() =>
                {
                    IsCheckingUpdate = false;
                    IsDownloadingUpdate = false;
                });
            }
        }

        /// <summary>检查结果落到按钮上；返回 true 表示已确认下载、可以进入下载阶段。</summary>
        private bool ApplyCheckResult(UpdateCheckResult result)
        {
            if (result == null)
            {
                SetUpdateButtonText("检查更新");
                return false;
            }

            if (!result.Succeeded)
            {
                SetUpdateError(result.Message);
                SetUpdateButtonText("检查失败，重试");
                return false;
            }

            if (!result.HasUpdate)
            {
                SetUpdateButtonText("已是最新");
                return false;
            }

            if (string.IsNullOrWhiteSpace(result.AssetUrl))
            {
                SetUpdateError("这次发布没有附带可下载的安装包。");
                SetUpdateButtonText("未找到安装包");
                return false;
            }

            // 检查期间用户关掉了设置：不要在设置浮层外突然弹确认。
            if (!IsOpen)
            {
                SetUpdateButtonText("检查更新");
                return false;
            }

            bool accepted = _dialogs != null && _dialogs.Confirm(
                "发现新版本",
                "新版本 " + result.LatestVersion + " 已发布（当前 " + result.CurrentVersion + "）。\n"
                    + "是否现在下载并安装？",
                "下载并安装",
                "以后再说",
                false);

            if (!accepted)
            {
                SetUpdateButtonText("检查更新");
                return false;
            }

            IsCheckingUpdate = false;
            IsDownloadingUpdate = true;
            return true;
        }

        private void ApplyDownloadResult(UpdateDownloadResult download)
        {
            if (download == null || !download.Succeeded)
            {
                SetUpdateError(download == null ? "下载安装包失败。" : download.Message);
                SetUpdateButtonText("下载失败，重试");
                return;
            }

            InstallReadyUpdate();
        }

        /// <summary>拉起已下载的安装程序；成功后保持禁用，等安装器关闭当前进程。</summary>
        private void InstallReadyUpdate()
        {
            if (_updates == null)
            {
                SetUpdateError("更新安装服务不可用。");
                SetUpdateButtonText("安装失败，重试");
                return;
            }

            string error;
            if (_updates.TryInstall(out error))
            {
                _installFailed = false;
                SetUpdateError(null);
                IsInstallingUpdate = true;
                return;
            }

            _installFailed = true;
            SetUpdateError(error);
            OnPropertyChanged(nameof(CheckUpdateText));
        }

        private void ResetUpdateState()
        {
            IsCheckingUpdate = false;
            IsDownloadingUpdate = false;
            IsInstallingUpdate = false;
            _installFailed = false;
            SetUpdateButtonText("检查更新");
            SetUpdateError(null);
        }

        private void SetUpdateButtonText(string text)
        {
            _updateButtonText = text;
            OnPropertyChanged(nameof(CheckUpdateText));
        }

        private void SetUpdateError(string message)
        {
            _updateError = message;
            OnPropertyChanged(nameof(UpdateButtonToolTip));
        }

        private void RaiseUpdateStateChanged()
        {
            OnPropertyChanged(nameof(IsUpdateBusy));
            OnPropertyChanged(nameof(CanCheckUpdate));
            OnPropertyChanged(nameof(CheckUpdateText));
            CommandManager.InvalidateRequerySuggested();
        }

        /// <summary>自动检查 / 静默下载也会占用按钮，避免用户同时点手动检查。</summary>
        private void OnUpdateCoordinatorChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(UpdateCoordinator.IsBusy)
                || e.PropertyName == nameof(UpdateCoordinator.IsUpdateReady)
                || e.PropertyName == nameof(UpdateCoordinator.IsChecking)
                || e.PropertyName == nameof(UpdateCoordinator.IsDownloading))
            {
                OnPropertyChanged(nameof(UpdateButtonToolTip));
                RaiseUpdateStateChanged();
            }
        }

        /// <summary>
        /// 从供应商 /models 接口拉取模型，合并进当前草稿（已有 ID 不重复）。
        /// 用草稿里刚输入的 Base URL 与 Key；编辑已有供应商时可回退到已存密钥。
        /// </summary>
        private async Task FetchModelsAsync()
        {
            ProviderEditorViewModel draft = _draftProvider;
            if (draft == null)
            {
                return;
            }

            string baseUrl = (draft.BaseUrl ?? string.Empty).Trim();
            if (baseUrl.Length == 0)
            {
                ModelFetchStatus = "请先填写 Base URL。";
                return;
            }

            string apiKey = draft.ApiKey;
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                apiKey = _app.Credentials.GetKey(draft.Id);
            }

            if (string.IsNullOrWhiteSpace(apiKey) && _editingProvider != null)
            {
                apiKey = _app.Credentials.GetKey(_editingProvider.Id);
            }

            IsFetchingModels = true;
            ModelFetchStatus = "正在获取模型列表…";
            try
            {
                IReadOnlyList<ModelCatalogEntry> entries;
                using (var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(20)))
                {
                    entries = await _app.ListModelsAsync(baseUrl, draft.Api, apiKey, timeout.Token);
                }

                await RunOnUiAsync(() =>
                {
                    if (!ReferenceEquals(_draftProvider, draft))
                    {
                        return;
                    }

                    if (entries.Count == 0)
                    {
                        ModelFetchStatus = "接口没有返回模型。";
                        return;
                    }

                    int added = draft.MergeModels(entries);
                    ModelFetchStatus = added == 0
                        ? "已获取 " + entries.Count + " 个模型，均已存在。"
                        : "已获取 " + entries.Count + " 个模型，新增 " + added + " 个。";
                });
            }
            catch (OperationCanceledException)
            {
                await RunOnUiAsync(() => ModelFetchStatus = "获取超时：检查 Base URL 或网络。");
            }
            catch (Exception exception)
            {
                await RunOnUiAsync(() => ModelFetchStatus = "获取失败：" + exception.Message);
            }
            finally
            {
                await RunOnUiAsync(() => IsFetchingModels = false);
            }
        }

        /// <summary>
        /// await 之后的 UI 变更切回设置页 Dispatcher。真实应用有 SynchronizationContext，
        /// 离屏探针没有；显式切回来才能安全改 ObservableCollection。
        /// </summary>
        private Task RunOnUiAsync(Action action)
        {
            if (_dispatcher.CheckAccess())
            {
                action();
                return Task.CompletedTask;
            }

            return _dispatcher.InvokeAsync(action).Task;
        }

        private Task<T> RunOnUiAsync<T>(Func<T> func)
        {
            if (_dispatcher.CheckAccess())
            {
                return Task.FromResult(func());
            }

            return _dispatcher.InvokeAsync(func).Task;
        }

        private async Task TestProviderAsync()
        {
            ProviderEditorViewModel editor = _draftProvider;
            if (editor == null)
            {
                return;
            }

            if (IsAddingProvider && IsThirdPartyMode)
            {
                ProviderPresetChoice preset = _selectedPreset;
                if (preset == null)
                {
                    ProviderFormStatus = "请选择第三方供应商。";
                    return;
                }

                editor = new ProviderEditorViewModel(preset.Definition, ThirdPartyApiKey, false);
            }

            IsTesting = true;
            ProviderFormStatus = "正在连接…";
            try
            {
                ProviderDefinition definition = editor.ToDefinition(out string error);
                if (definition == null)
                {
                    ProviderFormStatus = error;
                    return;
                }

                var catalog = new ProviderCatalog();
                catalog.Providers.Add(definition);
                string testKey = !string.IsNullOrWhiteSpace(editor.ApiKey)
                    ? editor.ApiKey
                    : _app.Credentials.GetKey(editor.Id);
                if (string.IsNullOrWhiteSpace(testKey) && _editingProvider != null)
                {
                    // 草稿改了 Provider ID 时，测试连接仍可回退到原 ID 的已存密钥。
                    testKey = _app.Credentials.GetKey(_editingProvider.Id);
                }

                if (string.IsNullOrWhiteSpace(testKey))
                {
                    ProviderFormStatus = "未填写 API Key。";
                    return;
                }

                var registry = new ModelRegistry(catalog, new TestCredentialStore(editor.Id, testKey), new IModelApi[]
                {
                    new MiaoWu.Infrastructure.Providers.OpenAiCompletionsApi(_app.Http),
                    new MiaoWu.Infrastructure.Providers.AnthropicMessagesApi(_app.Http)
                });

                ModelDescriptor model = registry.GetDefault();
                if (model == null)
                {
                    ProviderFormStatus = "供应商没有模型。";
                    return;
                }

                ProviderCredential credential = await registry.ResolveCredentialAsync(
                    model.ProviderId,
                    System.Threading.CancellationToken.None);

                if (!credential.HasKey)
                {
                    ProviderFormStatus = "未填写 API Key。";
                    return;
                }

                IModelApi api = registry.GetApi(model.Api);
                var request = new LlmRequest
                {
                    SystemPrompt = "ping",
                    MaxOutputTokens = 1,
                    Messages = new List<LlmMessage>
                    {
                        new LlmMessage
                        {
                            Role = "user",
                            Content = new List<LlmContent>
                            {
                                new LlmContent { Type = "text", Text = "ping" }
                            }
                        }
                    }
                };

                using (var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(20)))
                using (ILlmStream stream = api.Open(model, request, credential, timeout.Token))
                {
                    while (true)
                    {
                        LlmStreamEvent evt = await stream.ReadAsync(timeout.Token);
                        if (evt == null)
                        {
                            ProviderFormStatus = "连接成功：模型已响应。";
                            return;
                        }

                        var failed = evt as LlmFailed;
                        if (failed != null)
                        {
                            ProviderFormStatus = "失败：" + (failed.Error == null ? "未知错误" : failed.Error.Message);
                            return;
                        }

                        if (evt is LlmStarted || evt is LlmTextDelta || evt is LlmCompleted)
                        {
                            ProviderFormStatus = "连接成功：TLS / 代理 / Key / 模型均可用。";
                            return;
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                ProviderFormStatus = "超时：检查网络、代理或系统 TLS 1.2 补丁。";
            }
            catch (Exception exception)
            {
                ProviderFormStatus = "失败：" + exception.Message;
            }
            finally
            {
                IsTesting = false;
            }
        }

        private void RaisePageFlags()
        {
            OnPropertyChanged(nameof(IsGeneralPage));
            OnPropertyChanged(nameof(IsAgentPage));
            OnPropertyChanged(nameof(IsModelsPage));
            OnPropertyChanged(nameof(IsPetPage));
            OnPropertyChanged(nameof(IsAboutPage));
        }

        private void FireAndForget(Task task)
        {
            MiaoWu.App.Mvvm.FireAndForgetHelper.Run(
                task,
                _dispatcher,
                exception => ProviderFormStatus = "操作失败：" + exception.Message);
        }

        /// <summary>连接测试要使用表单里刚输入、尚未保存的 Key。</summary>
        private sealed class TestCredentialStore : ICredentialStore
        {
            private readonly string _providerId;
            private readonly string _key;

            public TestCredentialStore(string providerId, string key)
            {
                _providerId = providerId;
                _key = key;
            }

            public string GetKey(string providerId)
            {
                return string.Equals(providerId, _providerId, StringComparison.OrdinalIgnoreCase)
                    ? _key
                    : null;
            }

            public void SetKey(string providerId, string apiKey)
            {
            }

            public void Remove(string providerId)
            {
            }

            public IReadOnlyDictionary<string, string> LoadAll()
            {
                var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrWhiteSpace(_key))
                {
                    values[_providerId] = _key;
                }

                return values;
            }
        }
    }

    /// <summary>Provider 编辑草稿。保存前不写盘；取消时整份草稿丢弃。</summary>
    public sealed class ProviderEditorViewModel : ObservableObject
    {
        private readonly ProviderDefinition _definition;
        private string _apiKey;
        private ModelEditorViewModel _selectedModel;
        private string _displayName;
        private string _id;
        private string _api;
        private string _baseUrl;
        private bool _isEditing;
        private readonly bool _hasStoredKey;

        public ProviderEditorViewModel(ProviderDefinition definition, string apiKey, bool hasStoredKey = false)
        {
            _definition = definition ?? throw new ArgumentNullException(nameof(definition));
            _apiKey = apiKey;
            _hasStoredKey = hasStoredKey || !string.IsNullOrWhiteSpace(apiKey);
            _displayName = definition.DisplayName;
            _id = definition.Id;
            _api = definition.Api;
            _baseUrl = definition.BaseUrl;

            Models = new ObservableCollection<ModelEditorViewModel>();
            foreach (ModelDefinition model in definition.Models)
            {
                Models.Add(new ModelEditorViewModel(model));
            }

            AddModelCommand = new RelayCommand(AddModel);
            RemoveModelCommand = new RelayCommand(parameter => RemoveModel(parameter as ModelEditorViewModel));
            _selectedModel = Models.FirstOrDefault();
        }

        public ObservableCollection<ModelEditorViewModel> Models { get; }

        public RelayCommand AddModelCommand { get; }

        public RelayCommand RemoveModelCommand { get; }

        public ModelEditorViewModel SelectedModel
        {
            get { return _selectedModel; }
            set { SetProperty(ref _selectedModel, value); }
        }

        public string Id
        {
            get { return _id; }
            set { SetProperty(ref _id, value); }
        }

        public string DisplayName
        {
            get { return _displayName; }
            set { SetProperty(ref _displayName, value); }
        }

        public string Api
        {
            get { return _api; }
            set { SetProperty(ref _api, value); }
        }

        public string BaseUrl
        {
            get { return _baseUrl; }
            set { SetProperty(ref _baseUrl, value); }
        }

        public string ApiKey
        {
            get { return _apiKey; }
            set
            {
                if (SetProperty(ref _apiKey, value))
                {
                    OnPropertyChanged(nameof(KeyStatus));
                }
            }
        }

        public string KeyStatus
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(_apiKey))
                {
                    return "已填写新密钥（保存后 DPAPI 加密）";
                }

                return _hasStoredKey ? "已配置（留空保持不变）" : "未配置密钥";
            }
        }

        /// <summary>secrets.dat 中是否已有该供应商的密钥；表单不回显明文。</summary>
        public bool HasStoredKey
        {
            get { return _hasStoredKey; }
        }

        public string ModelCountText
        {
            get { return Models.Count + " 个模型"; }
        }

        /// <summary>卡片是否处于编辑态；由 SettingsViewModel 在打开/关闭表单时设置。</summary>
        public bool IsEditing
        {
            get { return _isEditing; }
            set { SetProperty(ref _isEditing, value); }
        }

        public ProviderDefinition ToDefinition(out string error)
        {
            error = null;
            string id = (_id ?? string.Empty).Trim();
            if (id.Length == 0)
            {
                error = "Provider ID 不能为空。";
                return null;
            }

            var definition = new ProviderDefinition
            {
                Id = id,
                DisplayName = string.IsNullOrWhiteSpace(_displayName) ? id : _displayName.Trim(),
                Api = _api,
                BaseUrl = (_baseUrl ?? string.Empty).Trim(),
                Temperature = _definition.Temperature,
                TimeoutSeconds = _definition.TimeoutSeconds,
                MaxRetries = _definition.MaxRetries,
                Compat = _definition.Compat == null ? new OpenAiCompat() : _definition.Compat.Clone()
            };

            foreach (ModelEditorViewModel model in Models)
            {
                ModelDefinition value = model.ToModel(out string modelError);
                if (!string.IsNullOrEmpty(modelError))
                {
                    error = modelError;
                    return null;
                }

                definition.Models.Add(value);
            }

            return definition;
        }

        private void AddModel()
        {
            var model = new ModelEditorViewModel(new ModelDefinition
            {
                Id = string.Empty,
                Name = string.Empty,
                ContextWindow = ModelOutputBudget.DefaultContextWindow,
                // 与目录合并同一套策略：默认按窗口推导，不再默认 8K。
                MaxOutputTokens = ModelOutputBudget.ForContext(ModelOutputBudget.DefaultContextWindow)
            });
            Models.Add(model);
            SelectedModel = model;
            OnPropertyChanged(nameof(ModelCountText));
        }

        private void RemoveModel(ModelEditorViewModel model)
        {
            if (model != null)
            {
                Models.Remove(model);
                if (ReferenceEquals(_selectedModel, model))
                {
                    SelectedModel = Models.FirstOrDefault();
                }

                OnPropertyChanged(nameof(ModelCountText));
            }
        }

        /// <summary>
        /// 把 /models 返回的条目合并进草稿：已存在的 ID 跳过，新模型用接口的展示名。
        /// 返回新增数量。
        /// </summary>
        public int MergeModels(IEnumerable<ModelCatalogEntry> entries)
        {
            if (entries == null)
            {
                return 0;
            }

            var existing = new HashSet<string>(
                Models.Select(model => (model.Id ?? string.Empty).Trim()),
                StringComparer.OrdinalIgnoreCase);
            int added = 0;

            foreach (ModelCatalogEntry entry in entries)
            {
                if (entry == null || string.IsNullOrWhiteSpace(entry.Id) || !existing.Add(entry.Id.Trim()))
                {
                    continue;
                }

                Models.Add(new ModelEditorViewModel(ProviderModelCatalogMerge.CreateModel(entry)));
                added++;
            }

            if (added > 0)
            {
                SelectedModel = Models.FirstOrDefault();
                OnPropertyChanged(nameof(ModelCountText));
            }

            return added;
        }
    }

    public sealed class ModelEditorViewModel : ObservableObject
    {
        private string _id;
        private string _name;
        private int _contextWindow;
        private int _maxOutputTokens;
        private bool _supportsImages;
        private bool _supportsReasoning;

        public ModelEditorViewModel(ModelDefinition model)
        {
            _id = model.Id;
            _name = model.Name;
            _contextWindow = model.ContextWindow;
            _maxOutputTokens = model.MaxOutputTokens;
            _supportsImages = model.SupportsImages;
            _supportsReasoning = model.SupportsReasoning;
        }

        public string Id
        {
            get { return _id; }
            set { SetProperty(ref _id, value); }
        }

        public string Name
        {
            get { return _name; }
            set { SetProperty(ref _name, value); }
        }

        public int ContextWindow
        {
            get { return _contextWindow; }
            set { SetProperty(ref _contextWindow, value); }
        }

        public int MaxOutputTokens
        {
            get { return _maxOutputTokens; }
            set { SetProperty(ref _maxOutputTokens, value); }
        }

        public bool SupportsImages
        {
            get { return _supportsImages; }
            set { SetProperty(ref _supportsImages, value); }
        }

        public bool SupportsReasoning
        {
            get { return _supportsReasoning; }
            set { SetProperty(ref _supportsReasoning, value); }
        }

        public ModelDefinition ToModel(out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(_id))
            {
                error = "模型 ID 不能为空。";
                return null;
            }

            if (_contextWindow < 1024)
            {
                error = "模型 " + _id + " 的上下文窗口至少 1024。";
                return null;
            }

            if (_maxOutputTokens > _contextWindow / 2)
            {
                error = "模型 " + _id + " 的最大输出不能超过上下文窗口的一半。";
                return null;
            }

            return new ModelDefinition
            {
                Id = _id.Trim(),
                Name = string.IsNullOrWhiteSpace(_name) ? _id.Trim() : _name.Trim(),
                ContextWindow = _contextWindow,
                MaxOutputTokens = _maxOutputTokens,
                SupportsImages = _supportsImages,
                SupportsReasoning = _supportsReasoning
            };
        }
    }
}
