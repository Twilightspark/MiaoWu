using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using MiaoWu.App.Mvvm;
using MiaoWu.App.Services;
using MiaoWu.Core.Knowledge;
using MiaoWu.Core.Markdown;

namespace MiaoWu.App.ViewModels
{
    /// <summary>导入面板的来源类型：文件 / 文件夹 / 网页 / 粘贴。</summary>
    public enum KnowledgeImportMode
    {
        File = 0,
        Folder = 1,
        Url = 2,
        Text = 3
    }

    /// <summary>筛选 chip 的绑定项；Type 为 null 表示全部。</summary>
    public sealed class KnowledgeFilterOption
    {
        public KnowledgeFilterOption(KnowledgePageType? type, string label)
        {
            Type = type;
            Label = label;
        }

        public KnowledgePageType? Type { get; }

        public string Label { get; }
    }

    /// <summary>详情页签：正文 / 关系 / 来源；模板页是结构 / 变量。</summary>
    public enum KnowledgeTabKind
    {
        Body = 0,
        Relations = 1,
        Sources = 2,
        Structure = 3,
        Variables = 4
    }

    public sealed class KnowledgeTabOption
    {
        public KnowledgeTabOption(KnowledgeTabKind kind, string label)
        {
            Kind = kind;
            Label = label;
        }

        public KnowledgeTabKind Kind { get; }

        public string Label { get; }
    }

    /// <summary>导入类型 chip。</summary>
    public sealed class KnowledgeImportModeOption
    {
        public KnowledgeImportModeOption(KnowledgeImportMode mode, string label)
        {
            Mode = mode;
            Label = label;
        }

        public KnowledgeImportMode Mode { get; }

        public string Label { get; }
    }

    /// <summary>
    /// 页面列表里的一行。列表只持有轻量快照；正文与关系在选中后才读取，
    /// 2,000 页时页面打开路径只有一次 Read。
    /// </summary>
    public sealed class KnowledgePageRowViewModel : ObservableObject
    {
        private readonly DateTimeOffset _now;
        private int _variableCount;

        public KnowledgePageRowViewModel(KnowledgePageSummary summary, DateTimeOffset now)
        {
            if (summary == null)
            {
                throw new ArgumentNullException(nameof(summary));
            }

            _now = now;
            Id = summary.Id;
            Type = summary.Type;
            Status = summary.Status;
            Review = summary.Review;
            Title = string.IsNullOrWhiteSpace(summary.Title) ? "（未命名）" : summary.Title;
            SummaryText = string.IsNullOrWhiteSpace(summary.Summary) ? "没有摘要" : summary.Summary;
            Updated = summary.Updated;
            RelativePath = summary.RelativePath;
            IsBuiltInTemplate = summary.IsBuiltInTemplate;
        }

        public KnowledgePageRowViewModel(KnowledgeSearchHit hit, DateTimeOffset now)
        {
            if (hit == null)
            {
                throw new ArgumentNullException(nameof(hit));
            }

            _now = now;
            Id = hit.Id;
            Type = hit.Type;
            Status = hit.Status;
            Review = KnowledgeReviewState.None;
            Title = string.IsNullOrWhiteSpace(hit.Title) ? "（未命名）" : hit.Title;
            SummaryText = !string.IsNullOrWhiteSpace(hit.Snippet)
                ? hit.Snippet
                : (string.IsNullOrWhiteSpace(hit.Summary) ? "没有摘要" : hit.Summary);
            Updated = hit.Updated;
            RelativePath = null;
            IsBuiltInTemplate = false;
        }

        public string Id { get; }

        public KnowledgePageType Type { get; }

        public KnowledgePageStatus Status { get; }

        public KnowledgeReviewState Review { get; }

        public string Title { get; }

        public string SummaryText { get; }

        public DateTimeOffset Updated { get; }

        public string RelativePath { get; }

        public bool IsBuiltInTemplate { get; }

        public bool IsTemplate
        {
            get { return Type == KnowledgePageType.Template; }
        }

        public int VariableCount
        {
            get { return _variableCount; }
        }

        public string TypeLabel
        {
            get { return KnowledgePageTypes.DisplayName(Type); }
        }

        public string StatusLabel
        {
            get
            {
                switch (Status)
                {
                    case KnowledgePageStatus.Stable: return "稳定";
                    case KnowledgePageStatus.Stale: return "过时";
                    case KnowledgePageStatus.Archived: return "已归档";
                    default: return "草稿";
                }
            }
        }

        /// <summary>模板行显示「内置模板 / 用户模板」，其余行为空。</summary>
        public string BadgeText
        {
            get
            {
                if (!IsTemplate)
                {
                    return string.Empty;
                }

                return IsBuiltInTemplate ? "内置模板" : "用户模板";
            }
        }

        public bool HasBadge
        {
            get { return IsTemplate; }
        }

        /// <summary>标题行右侧的元信息：概念 · 2 天前；模板行是模板 · 变量 3 个。</summary>
        public string MetaText
        {
            get
            {
                if (IsTemplate)
                {
                    return "模板 · 变量 " + _variableCount.ToString(CultureInfo.InvariantCulture) + " 个";
                }

                string updated = FormatRelative(Updated, _now);
                return string.IsNullOrEmpty(updated) ? TypeLabel : TypeLabel + " · " + updated;
            }
        }

        public string AutomationName
        {
            get
            {
                string state = IsTemplate ? "模板页" : StatusLabel;
                return Title + "，" + TypeLabel + "，" + state
                    + (Review == KnowledgeReviewState.Pending ? "，待复核" : string.Empty);
            }
        }

        public void SetVariableCount(int count)
        {
            if (_variableCount == count)
            {
                return;
            }

            _variableCount = count;
            OnPropertyChanged(nameof(VariableCount));
            OnPropertyChanged(nameof(MetaText));
        }

        /// <summary>相对时间：刚刚 / N 分钟前 / N 小时前 / N 天前；超过 30 天给日期。</summary>
        public static string FormatRelative(DateTimeOffset value, DateTimeOffset now)
        {
            if (value == default(DateTimeOffset))
            {
                return string.Empty;
            }

            TimeSpan delta = now - value;
            if (delta < TimeSpan.Zero)
            {
                delta = TimeSpan.Zero;
            }

            if (delta.TotalMinutes < 1)
            {
                return "刚刚";
            }

            if (delta.TotalMinutes < 60)
            {
                return ((int)delta.TotalMinutes).ToString(CultureInfo.InvariantCulture) + " 分钟前";
            }

            if (delta.TotalHours < 24)
            {
                return ((int)delta.TotalHours).ToString(CultureInfo.InvariantCulture) + " 小时前";
            }

            if (delta.TotalDays < 30)
            {
                return ((int)delta.TotalDays).ToString(CultureInfo.InvariantCulture) + " 天前";
            }

            return value.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>关系页签的一条链接（反向 / 出链 / 相关 / 同来源）。</summary>
    public sealed class KnowledgeRelationRowViewModel
    {
        public KnowledgeRelationRowViewModel(KnowledgePageSummary summary)
        {
            if (summary == null)
            {
                return;
            }

            Id = summary.Id;
            Title = string.IsNullOrWhiteSpace(summary.Title) ? summary.Id : summary.Title;
            MetaText = KnowledgePageTypes.DisplayName(summary.Type);
        }

        public string Id { get; }

        public string Title { get; }

        public string MetaText { get; }
    }

    /// <summary>来源页签的一行：raw 相对路径 + 重新整理。</summary>
    public sealed class KnowledgeSourceRowViewModel : ObservableObject
    {
        private bool _isCompiling;
        private string _statusText;

        public KnowledgeSourceRowViewModel(string rawPath)
        {
            RawPath = rawPath ?? string.Empty;
        }

        public string RawPath { get; }

        public string DisplayPath
        {
            get { return RawPath.Replace('/', '\\'); }
        }

        public bool IsCompiling
        {
            get { return _isCompiling; }
            set
            {
                if (SetProperty(ref _isCompiling, value))
                {
                    OnPropertyChanged(nameof(CanCompile));
                    OnPropertyChanged(nameof(AutomationName));
                }
            }
        }

        /// <summary>整理中禁用「重新整理」，避免同一份 raw 并发编译。</summary>
        public bool CanCompile
        {
            get { return !_isCompiling; }
        }

        public string StatusText
        {
            get { return _statusText; }
            set
            {
                if (SetProperty(ref _statusText, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(HasStatus));
                }
            }
        }

        public bool HasStatus
        {
            get { return !string.IsNullOrEmpty(_statusText); }
        }

        public string AutomationName
        {
            get { return "来源 " + DisplayPath + (IsCompiling ? "，正在重新整理" : string.Empty); }
        }
    }

    /// <summary>体检报告的一条发现。</summary>
    public sealed class KnowledgeLintFindingViewModel
    {
        public KnowledgeLintFindingViewModel(KnowledgeLintFinding finding)
        {
            Finding = finding;
            Code = finding == null ? string.Empty : finding.Code ?? string.Empty;
            Title = finding == null || string.IsNullOrWhiteSpace(finding.Title)
                ? "（无标题页）"
                : finding.Title;
            Detail = finding == null ? string.Empty : finding.Detail ?? string.Empty;
        }

        public KnowledgeLintFinding Finding { get; }

        public string Code { get; }

        public string Title { get; }

        public string Detail { get; }

        public bool CanOpen
        {
            get
            {
                return Finding != null
                    && !string.IsNullOrWhiteSpace(Finding.PageId)
                    && !string.Equals(Finding.PageId, "-", StringComparison.Ordinal);
            }
        }

        public string AutomationName
        {
            get { return Code + "，" + Title + "，" + Detail; }
        }
    }

    /// <summary>体检报告按级别分组（错误 / 警告 / 提示）。</summary>
    public sealed class KnowledgeLintGroupViewModel
    {
        public KnowledgeLintGroupViewModel(
            string title,
            IList<KnowledgeLintFindingViewModel> findings)
        {
            Title = title;
            Findings = new ObservableCollection<KnowledgeLintFindingViewModel>(
                findings ?? new List<KnowledgeLintFindingViewModel>());
            CountText = Findings.Count.ToString(CultureInfo.InvariantCulture) + " 条";
        }

        public string Title { get; }

        public string CountText { get; }

        public ObservableCollection<KnowledgeLintFindingViewModel> Findings { get; }
    }

    /// <summary>
    /// 知识详情：正文用 <see cref="MarkdownParser"/> + 既有块模板渲染；关系与来源按页签懒加载。
    /// 所有写动作都回到 <see cref="KnowledgeViewModel"/>，这里不直接改文件。
    /// </summary>
    public sealed class KnowledgeDetailViewModel : ObservableObject
    {
        private static readonly KnowledgeTabOption[] NormalTabs =
        {
            new KnowledgeTabOption(KnowledgeTabKind.Body, "正文"),
            new KnowledgeTabOption(KnowledgeTabKind.Relations, "关系"),
            new KnowledgeTabOption(KnowledgeTabKind.Sources, "来源")
        };

        private static readonly KnowledgeTabOption[] TemplateTabs =
        {
            new KnowledgeTabOption(KnowledgeTabKind.Structure, "结构"),
            new KnowledgeTabOption(KnowledgeTabKind.Variables, "变量")
        };

        /// <summary>内链 <c>[[id|label]]</c> / <c>[[id#section]]</c>；渲染成标签文字。</summary>
        private static readonly Regex WikiLink = new Regex(
            @"\[\[([^\]\|#]+)(?:#[^\]\|]*)?(?:\|([^\]]+))?\]\]",
            RegexOptions.Compiled);

        private readonly KnowledgeViewModel _owner;
        private readonly KnowledgePage _page;
        private KnowledgeTabOption _selectedTab;
        private ObservableCollection<MarkdownBlockViewModel> _blocks;
        private bool _bodyLoaded;
        private string _errorText;

        public KnowledgeDetailViewModel(
            KnowledgeViewModel owner,
            KnowledgePage page,
            KnowledgePageRowViewModel row)
        {
            _owner = owner;
            _page = page;
            Row = row;
            _selectedTab = Tabs[0];

            Sources = new ObservableCollection<KnowledgeSourceRowViewModel>();
            if (page.Sources != null)
            {
                for (int i = 0; i < page.Sources.Count; i++)
                {
                    if (!string.IsNullOrWhiteSpace(page.Sources[i]))
                    {
                        Sources.Add(new KnowledgeSourceRowViewModel(page.Sources[i]));
                    }
                }
            }

            Variables = new ObservableCollection<string>();
            if (page.Variables != null)
            {
                for (int i = 0; i < page.Variables.Count; i++)
                {
                    if (!string.IsNullOrWhiteSpace(page.Variables[i]))
                    {
                        Variables.Add(page.Variables[i]);
                    }
                }
            }

            Inbound = new ObservableCollection<KnowledgeRelationRowViewModel>();
            Outbound = new ObservableCollection<KnowledgeRelationRowViewModel>();
            Related = new ObservableCollection<KnowledgeRelationRowViewModel>();
            SameSource = new ObservableCollection<KnowledgeRelationRowViewModel>();

            SelectRelationCommand = new RelayCommand(
                parameter => _owner.SelectById((parameter as KnowledgeRelationRowViewModel)?.Id));
            CompileSourceCommand = new RelayCommand(
                parameter => _owner.RecompileSource(parameter as KnowledgeSourceRowViewModel));
            OpenSourceCommand = new RelayCommand(
                parameter => _owner.OpenSource(parameter as KnowledgeSourceRowViewModel));
            GenerateCommand = new RelayCommand(Generate);
            CopyIdCommand = new RelayCommand(() => _owner.CopyPageId(_page.Id));

            LoadRelations();
        }

        public KnowledgePageRowViewModel Row { get; }

        public KnowledgePage Model
        {
            get { return _page; }
        }

        public string Id
        {
            get { return _page.Id; }
        }

        public string Title
        {
            get { return string.IsNullOrWhiteSpace(_page.Title) ? "（未命名）" : _page.Title; }
        }

        public string RelativePath
        {
            get { return _page.RelativePath ?? string.Empty; }
        }

        public bool IsTemplate
        {
            get { return _page.Type == KnowledgePageType.Template; }
        }

        public IReadOnlyList<KnowledgeTabOption> Tabs
        {
            get { return IsTemplate ? TemplateTabs : NormalTabs; }
        }

        public KnowledgeTabOption SelectedTab
        {
            get { return _selectedTab; }
            set
            {
                if (value == null || ReferenceEquals(_selectedTab, value))
                {
                    return;
                }

                _selectedTab = value;
                OnPropertyChanged(nameof(SelectedTab));
                OnPropertyChanged(nameof(IsBody));
                OnPropertyChanged(nameof(IsRelations));
                OnPropertyChanged(nameof(IsSources));
                OnPropertyChanged(nameof(IsStructure));
                OnPropertyChanged(nameof(IsVariables));

                if (_selectedTab.Kind == KnowledgeTabKind.Body || _selectedTab.Kind == KnowledgeTabKind.Structure)
                {
                    EnsureBody();
                }
            }
        }

        public bool IsBody
        {
            get { return _selectedTab.Kind == KnowledgeTabKind.Body; }
        }

        public bool IsRelations
        {
            get { return _selectedTab.Kind == KnowledgeTabKind.Relations; }
        }

        public bool IsSources
        {
            get { return _selectedTab.Kind == KnowledgeTabKind.Sources; }
        }

        public bool IsStructure
        {
            get { return _selectedTab.Kind == KnowledgeTabKind.Structure; }
        }

        public bool IsVariables
        {
            get { return _selectedTab.Kind == KnowledgeTabKind.Variables; }
        }

        /// <summary>详情头的元信息：类型 · status · N 个来源 · 更新于 …</summary>
        public string MetaText
        {
            get
            {
                string updated = _page.Updated == default(DateTimeOffset)
                    ? string.Empty
                    : " · 更新于 " + _page.Updated.ToLocalTime()
                        .ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

                if (IsTemplate)
                {
                    string kind = Row != null && Row.IsBuiltInTemplate ? "内置" : "用户";
                    return "模板 · " + kind + " · "
                        + Variables.Count.ToString(CultureInfo.InvariantCulture) + " 个变量" + updated;
                }

                return KnowledgePageTypes.DisplayName(_page.Type)
                    + " · " + KnowledgePageTypes.ToText(_page.Status)
                    + " · " + Sources.Count.ToString(CultureInfo.InvariantCulture) + " 个来源"
                    + updated;
            }
        }

        public bool HasPendingReview
        {
            get { return _page.Review == KnowledgeReviewState.Pending; }
        }

        public string ReviewText
        {
            get
            {
                return "有未合并的整理结果（review: pending）。先复核「争议与冲突」，"
                    + "确认无误后再把状态改回稳定。";
            }
        }

        public ObservableCollection<MarkdownBlockViewModel> Blocks
        {
            get
            {
                EnsureBody();
                return _blocks;
            }
        }

        public string ErrorText
        {
            get { return _errorText ?? string.Empty; }
        }

        public bool HasError
        {
            get { return !string.IsNullOrEmpty(_errorText); }
        }

        public ObservableCollection<KnowledgeRelationRowViewModel> Inbound { get; }

        public ObservableCollection<KnowledgeRelationRowViewModel> Outbound { get; }

        public ObservableCollection<KnowledgeRelationRowViewModel> Related { get; }

        public ObservableCollection<KnowledgeRelationRowViewModel> SameSource { get; }

        public bool HasInbound
        {
            get { return Inbound.Count > 0; }
        }

        public bool HasOutbound
        {
            get { return Outbound.Count > 0; }
        }

        public bool HasRelated
        {
            get { return Related.Count > 0; }
        }

        public bool HasSameSource
        {
            get { return SameSource.Count > 0; }
        }

        public bool HasRelations
        {
            get { return HasInbound || HasOutbound || HasRelated || HasSameSource; }
        }

        public string RelationsEmptyText
        {
            get { return "没有反向链接、出链或相关页。整理这份来源后会自动补上关系。"; }
        }

        public ObservableCollection<KnowledgeSourceRowViewModel> Sources { get; }

        public bool HasSources
        {
            get { return Sources.Count > 0; }
        }

        public ObservableCollection<string> Variables { get; }

        public bool HasVariables
        {
            get { return Variables.Count > 0; }
        }

        public RelayCommand SelectRelationCommand { get; }

        public RelayCommand CompileSourceCommand { get; }

        public RelayCommand OpenSourceCommand { get; }

        public RelayCommand GenerateCommand { get; }

        public RelayCommand CopyIdCommand { get; }

        private void Generate()
        {
            _owner.GenerateFromTemplate(_page);
        }

        private void LoadRelations()
        {
            if (!_owner.HasService)
            {
                return;
            }

            try
            {
                KnowledgePageRelations relations = _owner.Service.GetRelations(_page.Id);
                Append(Inbound, relations == null ? null : relations.Inbound);
                Append(Outbound, relations == null ? null : relations.Outbound);
                Append(Related, relations == null ? null : relations.Related);
                Append(SameSource, relations == null ? null : relations.SameSource);
            }
            catch (Exception ex)
            {
                _errorText = "关系读取失败：" + ex.Message;
                OnPropertyChanged(nameof(ErrorText));
                OnPropertyChanged(nameof(HasError));
            }

            OnPropertyChanged(nameof(HasInbound));
            OnPropertyChanged(nameof(HasOutbound));
            OnPropertyChanged(nameof(HasRelated));
            OnPropertyChanged(nameof(HasSameSource));
            OnPropertyChanged(nameof(HasRelations));
        }

        private static void Append(
            ObservableCollection<KnowledgeRelationRowViewModel> target,
            List<KnowledgePageSummary> source)
        {
            if (source == null)
            {
                return;
            }

            for (int i = 0; i < source.Count; i++)
            {
                KnowledgePageSummary summary = source[i];
                if (summary != null && !string.IsNullOrWhiteSpace(summary.Id))
                {
                    target.Add(new KnowledgeRelationRowViewModel(summary));
                }
            }
        }

        private void EnsureBody()
        {
            if (_bodyLoaded)
            {
                return;
            }

            _bodyLoaded = true;
            _blocks = new ObservableCollection<MarkdownBlockViewModel>();

            try
            {
                MarkdownDocument document = MarkdownParser.Parse(NormalizeWikiLinks(_page.Body));
                bool first = true;
                foreach (MarkdownBlock block in document.Blocks)
                {
                    MarkdownBlockViewModel blockViewModel = MarkdownViewModelFactory.Create(
                        block,
                        _owner.Clipboard,
                        first);
                    if (blockViewModel == null)
                    {
                        continue;
                    }

                    _blocks.Add(blockViewModel);
                    first = false;
                }

                if (_blocks.Count > 0)
                {
                    _blocks[_blocks.Count - 1].IsLast = true;
                }
            }
            catch (Exception ex)
            {
                _errorText = "正文渲染失败：" + ex.Message;
            }

            OnPropertyChanged(nameof(Blocks));
            OnPropertyChanged(nameof(ErrorText));
            OnPropertyChanged(nameof(HasError));
        }

        /// <summary>
        /// MarkdownTextBlock 只放行 http / https 链接，不放行 <c>kn:</c>。
        /// 这里把内链还原成可读文字（有 label 用 label，否则查页面标题）。
        /// 页面内跳转仍可从关系页签完成。
        /// </summary>
        private string NormalizeWikiLinks(string body)
        {
            if (string.IsNullOrEmpty(body))
            {
                return string.Empty;
            }

            return WikiLink.Replace(body, match =>
            {
                string id = match.Groups[1].Value.Trim();
                string label = match.Groups[2].Success ? match.Groups[2].Value.Trim() : null;
                if (!string.IsNullOrEmpty(label))
                {
                    return label;
                }

                return _owner.ResolveTitle(id);
            });
        }
    }

    /// <summary>
    /// 个人知识页面：列表 / 搜索 / 详情 / 导入 / 体检 / 模板与会话入口。
    /// 页面不内置聊天；需要模型时通过 <c>startSession</c> 投递一条普通用户消息并离开整页。
    /// </summary>
    public sealed class KnowledgeViewModel : ObservableObject, IDisposable
    {
        private const string OrganizePrompt =
            "加载 miaowu 技能，先调用 knowledge_list 看未编译来源，再用 knowledge_compile 处理；"
            + "需要写入时按工具契约执行，不要直接用 write/edit 改知识库。";

        private const string ArchivePrompt =
            "加载 miaowu 技能，把当前会话的结论归档成个人知识来源：用 knowledge_ingest 落 raw"
            + "（把本轮结论整理成文本），再用 knowledge_compile 编译；需要写页时用 knowledge_write。"
            + "不要直接用 write/edit 改知识库，也不要编造没有出处的结论。";

        private const string SemanticLintPrompt =
            "加载 miaowu 技能，按 references/knowledge.md 的语义检查清单体检个人知识库："
            + "矛盾、过时、孤儿、缺页、缺链接与数据缺口。报告写到 wiki/lint-<date>.md，不要自动改页面。";

        private static readonly KnowledgeFilterOption[] FilterOptions =
        {
            new KnowledgeFilterOption(null, "全部"),
            new KnowledgeFilterOption(KnowledgePageType.Overview, "概览"),
            new KnowledgeFilterOption(KnowledgePageType.Entity, "实体"),
            new KnowledgeFilterOption(KnowledgePageType.Concept, "概念"),
            new KnowledgeFilterOption(KnowledgePageType.Comparison, "对比"),
            new KnowledgeFilterOption(KnowledgePageType.Synthesis, "综合"),
            new KnowledgeFilterOption(KnowledgePageType.Query, "查询"),
            new KnowledgeFilterOption(KnowledgePageType.Source, "来源"),
            new KnowledgeFilterOption(KnowledgePageType.Template, "模板")
        };

        private static readonly KnowledgeImportModeOption[] ImportModeOptions =
        {
            new KnowledgeImportModeOption(KnowledgeImportMode.File, "文件"),
            new KnowledgeImportModeOption(KnowledgeImportMode.Folder, "文件夹"),
            new KnowledgeImportModeOption(KnowledgeImportMode.Url, "网页"),
            new KnowledgeImportModeOption(KnowledgeImportMode.Text, "粘贴")
        };

        private readonly IKnowledgeService _service;
        private readonly IFolderPicker _folderPicker;
        private readonly IFilePicker _filePicker;
        private readonly IClipboardService _clipboard;
        private readonly Action _closeRequested;
        private readonly Func<string, Task> _startSession;
        private readonly Func<string, string, string, string, bool, bool> _confirm;
        private readonly Action _openSettings;
        private readonly Action<string> _openPath;
        private readonly Func<DateTimeOffset> _now;

        private readonly List<KnowledgePageRowViewModel> _all = new List<KnowledgePageRowViewModel>();
        private readonly HashSet<string> _aliasLoaded = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, List<string>> _aliases =
            new Dictionary<string, List<string>>(StringComparer.Ordinal);
        private readonly HashSet<string> _ignoredFindings = new HashSet<string>(StringComparer.Ordinal);
        private readonly ObservableCollection<KnowledgePageRowViewModel> _items =
            new ObservableCollection<KnowledgePageRowViewModel>();

        private List<KnowledgePageRowViewModel> _searchResults;
        private string _searchQuery;
        private string _searchText = string.Empty;
        private string _statusMessage = string.Empty;
        private KnowledgeFilterOption _selectedFilter = FilterOptions[0];
        private KnowledgePageRowViewModel _selected;
        private KnowledgeDetailViewModel _detail;
        private KnowledgeLibraryInfo _info;
        private KnowledgeStats _stats;
        private KnowledgeLintReport _lintReport;
        private bool _isOpen;
        private bool _isImportOpen;
        private bool _isLintOpen;
        private bool _applyingFilter;
        private bool _disposed;
        private DispatcherTimer _searchTimer;

        private KnowledgeImportModeOption _selectedImportMode = ImportModeOptions[0];
        private string _importPath = string.Empty;
        private string _importUrl = string.Empty;
        private string _importText = string.Empty;
        private string _importTitle = string.Empty;
        private string _importTags = string.Empty;
        private string _importStatus = string.Empty;
        private bool _isImporting;
        private IReadOnlyList<string> _pickedFiles = new string[0];
        private CancellationTokenSource _importCts;

        public KnowledgeViewModel(
            IKnowledgeService service,
            IFolderPicker folderPicker,
            IClipboardService clipboard,
            Action closeRequested,
            Func<string, Task> startSession,
            Func<string, string, string, string, bool, bool> confirm = null,
            IFilePicker filePicker = null,
            Action openSettings = null,
            Action<string> openPath = null,
            Func<DateTimeOffset> now = null)
        {
            _service = service;
            _folderPicker = folderPicker;
            _filePicker = filePicker;
            _clipboard = clipboard;
            _closeRequested = closeRequested;
            _startSession = startSession;
            _confirm = confirm;
            _openSettings = openSettings;
            _openPath = openPath;
            _now = now ?? (() => DateTimeOffset.Now);

            CloseCommand = new RelayCommand(Close);
            ImportCommand = new RelayCommand(OpenImportPanel);
            OrganizeCommand = new RelayCommand(Organize);
            LintCommand = new RelayCommand(OpenLint);
            CloseLintCommand = new RelayCommand(() => IsLintOpen = false);
            RunLintCommand = new RelayCommand(RunLint);
            ExportLintCommand = new RelayCommand(ExportLint);
            SemanticLintCommand = new RelayCommand(SemanticLint);
            OpenFindingCommand = new RelayCommand(OpenFinding);
            IgnoreFindingCommand = new RelayCommand(IgnoreFinding);
            SearchCommand = new RelayCommand(Search);
            ClearSearchCommand = new RelayCommand(() => SearchText = string.Empty);
            ArchiveCommand = new RelayCommand(ArchiveConversation);
            OpenSettingsCommand = new RelayCommand(OpenKnowledgeSettings);
            OpenKnowledgeFolderCommand = new RelayCommand(OpenKnowledgeFolder);
            CollapseCommand = new RelayCommand(CollapseDetail, () => _detail != null);

            BrowseCommand = new RelayCommand(Browse, () => CanBrowse);
            StartImportCommand = new RelayCommand(StartImport, () => CanStartImport);
            CancelImportCommand = new RelayCommand(CancelOrCloseImport);
            CloseImportCommand = new RelayCommand(CloseImportPanel);

            try
            {
                _searchTimer = new DispatcherTimer(DispatcherPriority.Background)
                {
                    Interval = TimeSpan.FromMilliseconds(300)
                };
                _searchTimer.Tick += OnSearchTimerTick;
            }
            catch (Exception)
            {
                _searchTimer = null;
            }

            // 忽略项落在服务端的 lint-ignore.json 里，启动时先读回来，体检面板与左栏提醒点才一致。
            LoadIgnoredLintKeys();
        }

        public ObservableCollection<KnowledgePageRowViewModel> Items
        {
            get { return _items; }
        }

        public IReadOnlyList<KnowledgeFilterOption> Filters
        {
            get { return FilterOptions; }
        }

        public IReadOnlyList<KnowledgeImportModeOption> ImportModes
        {
            get { return ImportModeOptions; }
        }

        /// <summary>页面打开状态；由主壳切换中/右栏显示。</summary>
        public bool IsOpen
        {
            get { return _isOpen; }
            private set { SetProperty(ref _isOpen, value); }
        }

        public KnowledgeFilterOption SelectedFilter
        {
            get { return _selectedFilter; }
            set
            {
                if (value == null || ReferenceEquals(_selectedFilter, value))
                {
                    return;
                }

                _selectedFilter = value;
                OnPropertyChanged(nameof(SelectedFilter));
                ApplyFilter(null);
            }
        }

        public string SearchText
        {
            get { return _searchText; }
            set
            {
                if (!SetProperty(ref _searchText, value ?? string.Empty))
                {
                    return;
                }

                if (_searchTimer == null)
                {
                    OnSearchTextSettled();
                    return;
                }

                _searchTimer.Stop();
                _searchTimer.Start();
            }
        }

        public string StatsText
        {
            get
            {
                if (IsDisabled)
                {
                    return "已关闭 · 文件仍保留在磁盘上";
                }

                if (IsUnavailable)
                {
                    return "不可用";
                }

                int pages = _stats != null ? _stats.PageCount : _info.PageCount;
                int sources = _stats != null ? _stats.SourceCount : _info.SourceCount;
                int pending = _stats != null ? _stats.PendingReviewCount : _info.PendingReviewCount;
                return pages.ToString(CultureInfo.InvariantCulture) + " 页 · "
                    + sources.ToString(CultureInfo.InvariantCulture) + " 个来源 · "
                    + pending.ToString(CultureInfo.InvariantCulture) + " 条待处理";
            }
        }

        /// <summary>左栏入口的琥珀点：有未处理体检结果。</summary>
        public bool HasUnresolvedLint
        {
            get { return _stats != null && _stats.HasUnresolvedLint; }
        }

        public bool IsUnavailable
        {
            get { return _service == null || _info == null || !_info.Available; }
        }

        public bool IsDisabled
        {
            get { return _service != null && _info != null && !_info.Enabled; }
        }

        public bool CanUse
        {
            get { return !IsUnavailable && !IsDisabled; }
        }

        /// <summary>只读 / 不可用横幅：服务缺失、根不可用或已在设置里关闭。</summary>
        public bool HasBanner
        {
            get { return IsUnavailable || IsDisabled; }
        }

        public string BannerText
        {
            get
            {
                if (_service == null)
                {
                    return "个人知识不可用：当前进程没有装载知识服务。";
                }

                if (_info == null)
                {
                    return "知识库不可用：读不到知识库信息，文件可能被占用或路径不可访问。";
                }

                if (!_info.Enabled)
                {
                    return "个人知识已在设置里关闭；已有文件保留在磁盘上，重新开启后恢复。";
                }

                return "知识库当前不可用：" + (_info.Root ?? "知识库目录")
                    + "（可能是只读、被占用或路径无效）。可以到设置 → 通用 → 个人知识里更换位置。";
            }
        }

        public bool ShowEmpty
        {
            get { return Items.Count == 0; }
        }

        public string EmptyTitle
        {
            get
            {
                if (IsDisabled)
                {
                    return "个人知识已关闭";
                }

                if (IsUnavailable)
                {
                    return "知识库不可用";
                }

                if (!string.IsNullOrWhiteSpace(_searchText))
                {
                    return "没有匹配的知识页";
                }

                if (_selectedFilter.Type.HasValue)
                {
                    return "还没有" + _selectedFilter.Label + "页";
                }

                return "还没有知识页";
            }
        }

        public string EmptyText
        {
            get
            {
                if (IsDisabled)
                {
                    return "到设置 → 通用 → 个人知识里打开「启用个人知识」。";
                }

                if (IsUnavailable)
                {
                    return "知识库根目录读不到。检查路径是否存在、是否可写，或在设置里更换位置。";
                }

                if (!string.IsNullOrWhiteSpace(_searchText))
                {
                    return "没有匹配「" + _searchText.Trim() + "」的标题、摘要或别名。按回车再搜全文。";
                }

                if (_selectedFilter.Type.HasValue)
                {
                    return "换一个筛选，或导入一份资料后由编译器生成这类页面。";
                }

                return "导入一份资料，或把当前会话的结论归档到个人知识。";
            }
        }

        /// <summary>空态的两个动作只在「库为空且没有筛选 / 搜索」时显示。</summary>
        public bool ShowEmptyActions
        {
            get
            {
                return CanUse
                    && Items.Count == 0
                    && _all.Count == 0
                    && string.IsNullOrWhiteSpace(_searchText)
                    && !_selectedFilter.Type.HasValue;
            }
        }

        public KnowledgePageRowViewModel Selected
        {
            get { return _selected; }
            set
            {
                // 重建 Items 时 WPF 会先回写一次 null；不能因此把详情收起或丢掉页签。
                if (_applyingFilter && value == null)
                {
                    return;
                }

                if (ReferenceEquals(_selected, value))
                {
                    return;
                }

                _selected = value;
                OnPropertyChanged(nameof(Selected));

                if (value == null)
                {
                    SetDetail(null);
                    return;
                }

                ActivateDetail(value);
            }
        }

        public KnowledgeDetailViewModel Detail
        {
            get { return _detail; }
        }

        public bool HasSelection
        {
            get { return _detail != null; }
        }

        public bool IsDetailCollapsed
        {
            get { return _detail == null; }
        }

        public string StatusText
        {
            get
            {
                return string.IsNullOrEmpty(_statusMessage) ? string.Empty : _statusMessage;
            }
        }

        public RelayCommand CloseCommand { get; }

        public RelayCommand ImportCommand { get; }

        public RelayCommand OrganizeCommand { get; }

        public RelayCommand LintCommand { get; }

        public RelayCommand CloseLintCommand { get; }

        public RelayCommand RunLintCommand { get; }

        public RelayCommand ExportLintCommand { get; }

        public RelayCommand SemanticLintCommand { get; }

        public RelayCommand OpenFindingCommand { get; }

        public RelayCommand IgnoreFindingCommand { get; }

        public RelayCommand SearchCommand { get; }

        public RelayCommand ClearSearchCommand { get; }

        public RelayCommand ArchiveCommand { get; }

        public RelayCommand OpenSettingsCommand { get; }

        public RelayCommand OpenKnowledgeFolderCommand { get; }

        public RelayCommand CollapseCommand { get; }

        // ===== 导入面板 =====

        public bool IsImportOpen
        {
            get { return _isImportOpen; }
            private set
            {
                if (SetProperty(ref _isImportOpen, value))
                {
                    OnPropertyChanged(nameof(IsImportCollapsed));
                }
            }
        }

        public bool IsImportCollapsed
        {
            get { return !_isImportOpen; }
        }

        public KnowledgeImportModeOption SelectedImportMode
        {
            get { return _selectedImportMode; }
            set
            {
                if (value == null || ReferenceEquals(_selectedImportMode, value))
                {
                    return;
                }

                _selectedImportMode = value;
                OnPropertyChanged(nameof(SelectedImportMode));
                OnPropertyChanged(nameof(IsFileImport));
                OnPropertyChanged(nameof(IsFolderImport));
                OnPropertyChanged(nameof(IsUrlImport));
                OnPropertyChanged(nameof(IsTextImport));
                OnPropertyChanged(nameof(CanBrowse));
                RaiseImportCommands();
            }
        }

        public bool IsFileImport
        {
            get { return _selectedImportMode.Mode == KnowledgeImportMode.File; }
        }

        public bool IsFolderImport
        {
            get { return _selectedImportMode.Mode == KnowledgeImportMode.Folder; }
        }

        public bool IsUrlImport
        {
            get { return _selectedImportMode.Mode == KnowledgeImportMode.Url; }
        }

        public bool IsTextImport
        {
            get { return _selectedImportMode.Mode == KnowledgeImportMode.Text; }
        }

        /// <summary>文件 / 文件夹输入框的文本；浏览选择文件后显示「已选择 N 个文件」。</summary>
        public string ImportPath
        {
            get { return _importPath; }
            set
            {
                if (!SetProperty(ref _importPath, value ?? string.Empty))
                {
                    return;
                }

                // 用户手动改了路径就不再使用上一轮浏览选中的文件。
                _pickedFiles = new string[0];
                RaiseImportCommands();
            }
        }

        public string ImportUrl
        {
            get { return _importUrl; }
            set
            {
                if (SetProperty(ref _importUrl, value ?? string.Empty))
                {
                    RaiseImportCommands();
                }
            }
        }

        public string ImportText
        {
            get { return _importText; }
            set
            {
                if (SetProperty(ref _importText, value ?? string.Empty))
                {
                    RaiseImportCommands();
                }
            }
        }

        public string ImportTitle
        {
            get { return _importTitle; }
            set { SetProperty(ref _importTitle, value ?? string.Empty); }
        }

        public string ImportTags
        {
            get { return _importTags; }
            set { SetProperty(ref _importTags, value ?? string.Empty); }
        }

        public string ImportStatus
        {
            get { return _importStatus; }
            private set
            {
                if (SetProperty(ref _importStatus, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(HasImportStatus));
                }
            }
        }

        public bool HasImportStatus
        {
            get { return !string.IsNullOrEmpty(_importStatus); }
        }

        public bool IsImporting
        {
            get { return _isImporting; }
            private set
            {
                if (SetProperty(ref _isImporting, value))
                {
                    OnPropertyChanged(nameof(IsImportInputEnabled));
                    OnPropertyChanged(nameof(ImportActionText));
                    OnPropertyChanged(nameof(ImportCancelLabel));
                    RaiseImportCommands();
                }
            }
        }

        public bool IsImportInputEnabled
        {
            get { return !_isImporting; }
        }

        public string ImportActionText
        {
            get { return _isImporting ? "正在导入…" : "开始导入"; }
        }

        public string ImportCancelLabel
        {
            get { return _isImporting ? "取消导入" : "关闭"; }
        }

        public bool CanBrowse
        {
            get
            {
                if (_isImporting)
                {
                    return false;
                }

                if (IsFileImport)
                {
                    return _filePicker != null;
                }

                if (IsFolderImport)
                {
                    return _folderPicker != null;
                }

                return false;
            }
        }

        public bool CanStartImport
        {
            get
            {
                if (_isImporting || !CanUse)
                {
                    return false;
                }

                switch (_selectedImportMode.Mode)
                {
                    case KnowledgeImportMode.File:
                        return _pickedFiles.Count > 0 || !string.IsNullOrWhiteSpace(_importPath);
                    case KnowledgeImportMode.Folder:
                        return !string.IsNullOrWhiteSpace(_importPath);
                    case KnowledgeImportMode.Url:
                        return !string.IsNullOrWhiteSpace(_importUrl);
                    default:
                        return !string.IsNullOrWhiteSpace(_importText);
                }
            }
        }

        public RelayCommand BrowseCommand { get; }

        public RelayCommand StartImportCommand { get; }

        public RelayCommand CancelImportCommand { get; }

        public RelayCommand CloseImportCommand { get; }

        // ===== 体检 =====

        public bool IsLintOpen
        {
            get { return _isLintOpen; }
            private set
            {
                if (!SetProperty(ref _isLintOpen, value))
                {
                    return;
                }

                if (value)
                {
                    CloseImportPanel();
                    OnPropertyChanged(nameof(LintGeneratedText));
                }
            }
        }

        public ObservableCollection<KnowledgeLintGroupViewModel> LintGroups { get; } =
            new ObservableCollection<KnowledgeLintGroupViewModel>();

        public bool HasLintFindings
        {
            get { return LintGroups.Count > 0; }
        }

        public bool ShowLintEmpty
        {
            get { return _lintReport != null && LintGroups.Count == 0; }
        }

        public string LintSummary
        {
            get
            {
                if (_lintReport == null)
                {
                    return string.Empty;
                }

                int errors = 0;
                int warnings = 0;
                int infos = 0;
                for (int i = 0; i < _lintReport.Findings.Count; i++)
                {
                    KnowledgeLintFinding finding = _lintReport.Findings[i];
                    if (finding == null || _ignoredFindings.Contains(FindingKey(finding)))
                    {
                        continue;
                    }

                    switch (finding.Severity)
                    {
                        case KnowledgeLintSeverity.Error: errors++; break;
                        case KnowledgeLintSeverity.Warning: warnings++; break;
                        default: infos++; break;
                    }
                }

                string text = (errors + warnings + infos).ToString(CultureInfo.InvariantCulture) + " 条";
                if (errors > 0)
                {
                    text += " · " + errors.ToString(CultureInfo.InvariantCulture) + " 个错误";
                }

                if (warnings > 0)
                {
                    text += " · " + warnings.ToString(CultureInfo.InvariantCulture) + " 个警告";
                }

                if (infos > 0)
                {
                    text += " · " + infos.ToString(CultureInfo.InvariantCulture) + " 条提示";
                }

                return text;
            }
        }

        public string LintGeneratedText
        {
            get
            {
                if (_lintReport == null)
                {
                    return "还没有体检报告。";
                }

                return "生成于 " + _lintReport.GeneratedAt.ToLocalTime()
                    .ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                    + "；只做确定性检查，语义问题请点「语义检查」。";
            }
        }

        internal IKnowledgeService Service
        {
            get { return _service; }
        }

        internal IClipboardService Clipboard
        {
            get { return _clipboard; }
        }

        internal bool HasService
        {
            get { return _service != null; }
        }

        /// <summary>打开页面：补齐模板、读统计与首页列表；不自动选中任何页。</summary>
        public void Open()
        {
            if (_disposed)
            {
                return;
            }

            IsOpen = true;
            IsImportOpen = false;
            IsLintOpen = false;
            StatusTextReset();
            _searchResults = null;
            _searchQuery = null;
            _searchText = string.Empty;
            OnPropertyChanged(nameof(SearchText));
            _selected = null;
            OnPropertyChanged(nameof(Selected));
            SetDetail(null);
            CancelPendingSearch();

            EnsureTemplates();
            Reload();
        }

        public void Close()
        {
            IsOpen = false;
            CloseImportPanel();
            IsLintOpen = false;
            CancelPendingSearch();
            StatusTextReset();
        }

        /// <summary>Esc：先收导入面板，再收体检报告，再收详情，最后关闭页面。</summary>
        public void Escape()
        {
            if (!IsOpen)
            {
                return;
            }

            if (IsImportOpen)
            {
                CloseImportPanel();
                return;
            }

            if (IsLintOpen)
            {
                IsLintOpen = false;
                return;
            }

            if (_detail != null)
            {
                CollapseDetail();
                return;
            }

            Close();
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CancelPendingSearch();
            if (_searchTimer != null)
            {
                _searchTimer.Stop();
                _searchTimer.Tick -= OnSearchTimerTick;
                _searchTimer = null;
            }

            if (_importCts != null)
            {
                try
                {
                    _importCts.Cancel();
                }
                catch (Exception)
                {
                }

                _importCts.Dispose();
                _importCts = null;
            }
        }

        /// <summary>只刷新统计（启动时给左栏入口的琥珀点用），不读页面列表。</summary>
        public void RefreshStats()
        {
            if (_disposed || _service == null)
            {
                return;
            }

            try
            {
                _stats = _service.GetStats();
            }
            catch (Exception)
            {
                return;
            }

            OnPropertyChanged(nameof(StatsText));
            OnPropertyChanged(nameof(HasUnresolvedLint));
        }

        /// <summary>重新读取统计与页面列表；<paramref name="selectId"/> 指定刷新后仍选中哪一页。</summary>
        public void Reload(string selectId = null)
        {
            if (_disposed)
            {
                return;
            }

            LoadIgnoredLintKeys();
            _info = null;
            _stats = null;
            _all.Clear();
            _aliasLoaded.Clear();
            _aliases.Clear();

            if (_service != null)
            {
                try
                {
                    _info = _service.GetInfo();
                }
                catch (Exception ex)
                {
                    SetStatus("知识库信息读取失败：" + ex.Message);
                }

                try
                {
                    _stats = _service.GetStats();
                }
                catch (Exception)
                {
                    _stats = null;
                }

                if (_info != null && _info.Available && _info.Enabled)
                {
                    LoadPages();
                }
            }

            OnPropertyChanged(nameof(StatsText));
            OnPropertyChanged(nameof(HasUnresolvedLint));
            OnPropertyChanged(nameof(IsUnavailable));
            OnPropertyChanged(nameof(IsDisabled));
            OnPropertyChanged(nameof(CanUse));
            OnPropertyChanged(nameof(HasBanner));
            OnPropertyChanged(nameof(BannerText));

            ApplyFilter(selectId);
        }

        /// <summary>导入面板 / 空态拖拽接受的文件列表。</summary>
        public void AcceptDroppedFiles(IReadOnlyList<string> files)
        {
            if (files == null || files.Count == 0)
            {
                return;
            }

            var accepted = new List<string>();
            for (int i = 0; i < files.Count; i++)
            {
                string path = files[i];
                if (string.IsNullOrWhiteSpace(path))
                {
                    continue;
                }

                try
                {
                    if (File.Exists(path))
                    {
                        accepted.Add(path);
                    }
                    else if (Directory.Exists(path))
                    {
                        accepted.AddRange(EnumerateFolder(path));
                    }
                }
                catch (Exception)
                {
                }
            }

            if (accepted.Count == 0)
            {
                SetStatus("拖进来的文件不是可导入的 Markdown / 文本。");
                return;
            }

            SelectedImportMode = ImportModeOptions[0];
            ImportPath = accepted.Count == 1 ? accepted[0] : "已选择 " + accepted.Count + " 个文件";
            _pickedFiles = accepted;
            RaiseImportCommands();
            OpenImportPanel();
            ImportStatus = "已选择 " + accepted.Count.ToString(CultureInfo.InvariantCulture) + " 个文件，点「开始导入」。";
        }

        /// <summary>从来源页签打开 raw 原文。</summary>
        internal void OpenSource(KnowledgeSourceRowViewModel row)
        {
            if (row == null || string.IsNullOrWhiteSpace(row.RawPath))
            {
                return;
            }

            string root = _info == null ? null : _info.Root;
            if (string.IsNullOrWhiteSpace(root))
            {
                SetStatus("知识库根目录不可用，打不开来源。");
                return;
            }

            if (_openPath == null)
            {
                SetStatus("打不开来源文件：当前环境没有文件打开入口。");
                return;
            }

            string full = Path.Combine(root, row.RawPath.Replace('/', Path.DirectorySeparatorChar));
            try
            {
                if (!File.Exists(full))
                {
                    SetStatus("找不到来源文件：" + row.RawPath);
                    return;
                }

                _openPath(full);
            }
            catch (Exception ex)
            {
                SetStatus("打不开来源文件：" + ex.Message);
            }
        }

        /// <summary>来源页签「重新整理」：对单份 raw 重新编译并刷新列表。</summary>
        internal void RecompileSource(KnowledgeSourceRowViewModel row)
        {
            if (row == null || _service == null || !CanUse || row.IsCompiling)
            {
                return;
            }

            Task ignored = CompileSourceAsync(row);
        }

        internal void CopyPageId(string pageId)
        {
            if (_clipboard == null || string.IsNullOrWhiteSpace(pageId))
            {
                return;
            }

            if (_clipboard.SetText(pageId))
            {
                SetStatus("已复制页面 id：" + pageId);
            }
        }

        /// <summary>内链的 id → 标题；列表里没有时直接读页，读不到就退回 id。</summary>
        internal string ResolveTitle(string pageId)
        {
            if (string.IsNullOrWhiteSpace(pageId))
            {
                return string.Empty;
            }

            for (int i = 0; i < Items.Count; i++)
            {
                if (string.Equals(Items[i].Id, pageId, StringComparison.Ordinal))
                {
                    return Items[i].Title;
                }
            }

            if (_service != null)
            {
                try
                {
                    KnowledgePage page = _service.Read(pageId);
                    if (page != null && !string.IsNullOrWhiteSpace(page.Title))
                    {
                        return page.Title;
                    }
                }
                catch (Exception)
                {
                }
            }

            return pageId;
        }

        /// <summary>关系页签 / 体检报告里跳到另一页。</summary>
        internal void SelectById(string pageId)
        {
            if (string.IsNullOrWhiteSpace(pageId))
            {
                return;
            }

            for (int i = 0; i < Items.Count; i++)
            {
                if (string.Equals(Items[i].Id, pageId, StringComparison.Ordinal))
                {
                    Selected = Items[i];
                    return;
                }
            }

            OpenDetailById(pageId);
        }

        /// <summary>模板页「从模板生成」：启动/复用会话并把模板 id、变量与输出位置写进 prompt。</summary>
        internal void GenerateFromTemplate(KnowledgePage page)
        {
            if (page == null)
            {
                return;
            }

            string variables = page.Variables == null || page.Variables.Count == 0
                ? "（没有声明变量）"
                : string.Join("、", page.Variables);
            string prompt =
                "加载 miaowu 技能，用模板「" + (page.Title ?? page.Id) + "」（" + page.Id + "）生成内容。"
                + "先用 knowledge_read 读取模板的结构与写作要求；变量：" + variables + "。"
                + "缺的信息先问我，不要编造。正文写完后用 write 写到工作区的 reports/ 目录；"
                + "如果我说归档，再用 knowledge_write 存成 synthesis。不要直接改知识库文件。";
            StartSessionAndClose(prompt);
        }

        public override string ToString()
        {
            return "KnowledgeViewModel";
        }

        // ===== 内部：加载与筛选 =====

        private void LoadPages()
        {
            try
            {
                KnowledgeQuery query = new KnowledgeQuery { Limit = 200 };
                IReadOnlyList<KnowledgePageSummary> pages = _service.List(query);
                DateTimeOffset now = _now();
                if (pages != null)
                {
                    for (int i = 0; i < pages.Count; i++)
                    {
                        KnowledgePageSummary summary = pages[i];
                        if (summary == null || string.IsNullOrWhiteSpace(summary.Id))
                        {
                            continue;
                        }

                        KnowledgePageRowViewModel row = new KnowledgePageRowViewModel(summary, now);
                        if (row.IsTemplate)
                        {
                            LoadTemplateVariables(row);
                        }

                        _all.Add(row);
                    }
                }
            }
            catch (Exception ex)
            {
                SetStatus("知识库列表读取失败：" + ex.Message);
            }

            _all.Sort(CompareRows);
        }

        /// <summary>模板行要显示「模板 · 变量 N 个」；模板只有几页，这里补一次 Read。</summary>
        private void LoadTemplateVariables(KnowledgePageRowViewModel row)
        {
            try
            {
                KnowledgePage page = _service.Read(row.Id);
                if (page != null && page.Variables != null)
                {
                    row.SetVariableCount(page.Variables.Count);
                }
            }
            catch (Exception)
            {
            }
        }

        private static int CompareRows(KnowledgePageRowViewModel left, KnowledgePageRowViewModel right)
        {
            int template = (left.IsTemplate ? 1 : 0).CompareTo(right.IsTemplate ? 1 : 0);
            if (template != 0)
            {
                return template;
            }

            return right.Updated.CompareTo(left.Updated);
        }

        private void ApplyFilter(string selectId)
        {
            string query = (_searchText ?? string.Empty).Trim();
            List<KnowledgePageRowViewModel> source = _searchResults ?? _all;

            var visible = new List<KnowledgePageRowViewModel>();
            for (int i = 0; i < source.Count; i++)
            {
                KnowledgePageRowViewModel row = source[i];
                if (row == null || !MatchesFilter(row))
                {
                    continue;
                }

                // 全文检索的结果已经由服务筛过；本地输入只对加载过的列表做标题 / 摘要 / 别名过滤。
                if (_searchResults == null && !MatchesLocal(row, query))
                {
                    continue;
                }

                visible.Add(row);
            }

            string keepId = selectId ?? (_selected == null ? null : _selected.Id);

            _applyingFilter = true;
            try
            {
                _items.Clear();
                for (int i = 0; i < visible.Count; i++)
                {
                    _items.Add(visible[i]);
                }
            }
            finally
            {
                _applyingFilter = false;
            }

            OnPropertyChanged(nameof(ShowEmpty));
            OnPropertyChanged(nameof(EmptyTitle));
            OnPropertyChanged(nameof(EmptyText));
            OnPropertyChanged(nameof(ShowEmptyActions));

            if (keepId == null)
            {
                return;
            }

            KnowledgePageRowViewModel target = null;
            for (int i = 0; i < _items.Count; i++)
            {
                if (string.Equals(_items[i].Id, keepId, StringComparison.Ordinal))
                {
                    target = _items[i];
                    break;
                }
            }

            if (target == null)
            {
                Selected = null;
                return;
            }

            if (_selected != null && string.Equals(_selected.Id, target.Id, StringComparison.Ordinal))
            {
                // 同一页仍在列表里：只替换行对象，保留已打开的详情与页签。
                _selected = target;
                OnPropertyChanged(nameof(Selected));
                return;
            }

            Selected = target;
        }

        private bool MatchesFilter(KnowledgePageRowViewModel row)
        {
            return !_selectedFilter.Type.HasValue || row.Type == _selectedFilter.Type.Value;
        }

        private bool MatchesLocal(KnowledgePageRowViewModel row, string query)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return true;
            }

            string needle = query.ToLowerInvariant();
            if ((row.Title ?? string.Empty).ToLowerInvariant().Contains(needle))
            {
                return true;
            }

            if ((row.SummaryText ?? string.Empty).ToLowerInvariant().Contains(needle))
            {
                return true;
            }

            List<string> aliases = GetAliases(row);
            if (aliases == null)
            {
                return false;
            }

            for (int i = 0; i < aliases.Count; i++)
            {
                if ((aliases[i] ?? string.Empty).ToLowerInvariant().Contains(needle))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>别名不在列表快照里：每页只读一次，用来支撑本地过滤。</summary>
        private List<string> GetAliases(KnowledgePageRowViewModel row)
        {
            if (_service == null || row == null)
            {
                return null;
            }

            if (_aliasLoaded.Contains(row.Id))
            {
                List<string> cached;
                return _aliases.TryGetValue(row.Id, out cached) ? cached : null;
            }

            _aliasLoaded.Add(row.Id);
            try
            {
                KnowledgePage page = _service.Read(row.Id);
                if (page != null && page.Aliases != null && page.Aliases.Count > 0)
                {
                    var list = new List<string>(page.Aliases);
                    _aliases[row.Id] = list;
                    return list;
                }
            }
            catch (Exception)
            {
            }

            return null;
        }

        private void OnSearchTimerTick(object sender, EventArgs e)
        {
            if (_searchTimer != null)
            {
                _searchTimer.Stop();
            }

            OnSearchTextSettled();
        }

        private void OnSearchTextSettled()
        {
            string query = (_searchText ?? string.Empty).Trim();
            if (_searchResults != null
                && !string.Equals(query, _searchQuery, StringComparison.OrdinalIgnoreCase))
            {
                _searchResults = null;
                _searchQuery = null;
            }

            ApplyFilter(null);
        }

        private void CancelPendingSearch()
        {
            if (_searchTimer != null)
            {
                _searchTimer.Stop();
            }
        }

        /// <summary>回车走服务端全文索引；结果列表按服务返回的顺序展示。</summary>
        private void Search()
        {
            CancelPendingSearch();
            string query = (_searchText ?? string.Empty).Trim();
            if (query.Length == 0)
            {
                _searchResults = null;
                _searchQuery = null;
                ApplyFilter(null);
                return;
            }

            if (_service == null || !CanUse)
            {
                SetStatus("知识库不可用，无法搜索。");
                return;
            }

            try
            {
                KnowledgeSearchRequest request = new KnowledgeSearchRequest { Query = query, Limit = 200 };
                IReadOnlyList<KnowledgeSearchHit> hits = _service.Search(request);
                var rows = new List<KnowledgePageRowViewModel>();
                DateTimeOffset now = _now();
                if (hits != null)
                {
                    for (int i = 0; i < hits.Count; i++)
                    {
                        if (hits[i] != null && !string.IsNullOrWhiteSpace(hits[i].Id))
                        {
                            rows.Add(new KnowledgePageRowViewModel(hits[i], now));
                        }
                    }
                }

                _searchResults = rows;
                _searchQuery = query;
                ApplyFilter(null);
                SetStatus("全文检索「" + query + "」：" + rows.Count.ToString(CultureInfo.InvariantCulture) + " 条。");
            }
            catch (Exception ex)
            {
                SetStatus("搜索失败：" + ex.Message);
            }
        }

        private void ActivateDetail(KnowledgePageRowViewModel row)
        {
            if (_service == null)
            {
                SetDetail(null);
                return;
            }

            KnowledgePage page;
            try
            {
                page = _service.Read(row.Id);
            }
            catch (Exception ex)
            {
                SetStatus("页面读取失败：" + ex.Message);
                SetDetail(null);
                return;
            }

            if (page == null)
            {
                SetStatus("这一页读不出来：" + row.Id);
                SetDetail(null);
                return;
            }

            SetDetail(new KnowledgeDetailViewModel(this, page, row));
        }

        private void OpenDetailById(string pageId)
        {
            if (_service == null || string.IsNullOrWhiteSpace(pageId))
            {
                return;
            }

            KnowledgePage page;
            try
            {
                page = _service.Read(pageId);
            }
            catch (Exception ex)
            {
                SetStatus("页面读取失败：" + ex.Message);
                return;
            }

            if (page == null)
            {
                SetStatus("找不到这一页：" + pageId);
                return;
            }

            _selected = null;
            OnPropertyChanged(nameof(Selected));
            SetDetail(new KnowledgeDetailViewModel(this, page, null));
        }

        private void SetDetail(KnowledgeDetailViewModel detail)
        {
            _detail = detail;
            OnPropertyChanged(nameof(Detail));
            OnPropertyChanged(nameof(HasSelection));
            OnPropertyChanged(nameof(IsDetailCollapsed));
            CollapseCommand.RaiseCanExecuteChanged();
        }

        private void CollapseDetail()
        {
            _selected = null;
            OnPropertyChanged(nameof(Selected));
            SetDetail(null);
        }

        private void EnsureTemplates()
        {
            if (_service == null)
            {
                return;
            }

            bool repaired = false;
            try
            {
                repaired = _service.EnsureTemplates() > 0;
            }
            catch (Exception ex)
            {
                SetStatus("模板初始化失败：" + ex.Message);
                return;
            }

            try
            {
                repaired = _service.EnsurePageIndex() || repaired;
            }
            catch (Exception ex)
            {
                SetStatus("索引重建失败：" + ex.Message);
            }

            // 模板或索引刚被补齐时静默重跑一次体检：否则报告还停在旧状态，
            // 左栏提醒点会因为早已消失的「不在 index.md 里」一直亮着。
            if (repaired)
            {
                RefreshLintQuietly();
            }
        }

        /// <summary>打开页面时的一次静默体检：只刷新报告与统计，不写状态行、不弹面板。</summary>
        private void RefreshLintQuietly()
        {
            if (_service == null)
            {
                return;
            }

            try
            {
                _lintReport = _service.Lint("all");
            }
            catch (Exception)
            {
                return;
            }

            LoadIgnoredLintKeys();
            RebuildLintGroups();
            RefreshStats();
        }

        /// <summary>从服务读取持久化的忽略键；读取失败时保留当前集合。</summary>
        private void LoadIgnoredLintKeys()
        {
            if (_service == null)
            {
                return;
            }

            IReadOnlyList<string> keys;
            try
            {
                keys = _service.GetIgnoredLintKeys();
            }
            catch (Exception)
            {
                return;
            }

            _ignoredFindings.Clear();
            if (keys == null)
            {
                return;
            }

            for (int i = 0; i < keys.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(keys[i]))
                {
                    _ignoredFindings.Add(keys[i]);
                }
            }
        }

        private void SetStatus(string message)
        {
            _statusMessage = message ?? string.Empty;
            OnPropertyChanged(nameof(StatusText));
        }

        private void StatusTextReset()
        {
            _statusMessage = string.Empty;
            OnPropertyChanged(nameof(StatusText));
        }

        // ===== 内部：会话 =====

        private void Organize()
        {
            // 整理是一次普通会话轮次：先确认会写知识库，再投递 prompt。
            if (_confirm != null
                && !_confirm(
                    "整理个人知识",
                    "将启动一个会话，调用 knowledge_list 查看未编译来源，再用 knowledge_compile 处理。"
                    + "写页会按工具契约走审批，你随时可以停止、插话或拒绝。",
                    "开始整理",
                    "取消",
                    false))
            {
                return;
            }

            StartSessionAndClose(OrganizePrompt);
        }

        private void ArchiveConversation()
        {
            StartSessionAndClose(ArchivePrompt);
        }

        private void SemanticLint()
        {
            IsLintOpen = false;
            StartSessionAndClose(SemanticLintPrompt);
        }

        private void StartSessionAndClose(string prompt)
        {
            if (_startSession == null)
            {
                SetStatus("当前没有可用的会话服务，无法启动整理会话。");
                return;
            }

            try
            {
                Task ignored = _startSession(prompt);
            }
            catch (Exception ex)
            {
                SetStatus("启动会话失败：" + ex.Message);
                return;
            }

            if (_closeRequested != null)
            {
                _closeRequested();
            }
        }

        private void OpenKnowledgeSettings()
        {
            if (_openSettings == null)
            {
                SetStatus("设置页不可用。");
                return;
            }

            try
            {
                _openSettings();
            }
            catch (Exception ex)
            {
                SetStatus("打不开设置：" + ex.Message);
            }
        }

        private void OpenKnowledgeFolder()
        {
            string root = _info == null ? null : _info.Root;
            if (string.IsNullOrWhiteSpace(root))
            {
                SetStatus("还没有可打开的知识库目录。");
                return;
            }

            if (_openPath == null)
            {
                SetStatus("当前环境没有文件打开入口。");
                return;
            }

            try
            {
                Directory.CreateDirectory(root);
                _openPath(root);
            }
            catch (Exception ex)
            {
                SetStatus("打不开知识库目录：" + ex.Message);
            }
        }

        // ===== 内部：编译与导入 =====

        private async Task CompileSourceAsync(KnowledgeSourceRowViewModel row)
        {
            row.IsCompiling = true;
            row.StatusText = "正在重新整理…";
            SetStatus("正在重新整理 " + row.DisplayPath + "…");

            try
            {
                KnowledgeCompileResult result = await _service.CompileAsync(
                    new KnowledgeCompileRequest { RawPath = row.RawPath, Force = true },
                    CancellationToken.None);

                if (result == null)
                {
                    row.StatusText = "整理没有返回结果。";
                    SetStatus(row.StatusText);
                }
                else if (!result.Success && !result.Partial)
                {
                    row.StatusText = string.IsNullOrWhiteSpace(result.Message)
                        ? "整理失败。"
                        : result.Message;
                    SetStatus(row.StatusText);
                }
                else
                {
                    int created = result.PagesCreated == null ? 0 : result.PagesCreated.Count;
                    int updated = result.PagesUpdated == null ? 0 : result.PagesUpdated.Count;
                    int conflicts = result.Conflicts == null ? 0 : result.Conflicts.Count;
                    row.StatusText = "已整理："
                        + created.ToString(CultureInfo.InvariantCulture) + " 新建 · "
                        + updated.ToString(CultureInfo.InvariantCulture) + " 更新"
                        + (conflicts > 0
                            ? " · " + conflicts.ToString(CultureInfo.InvariantCulture) + " 个冲突"
                            : string.Empty);
                    SetStatus(row.StatusText);
                    Reload(_selected == null ? null : _selected.Id);
                }
            }
            catch (Exception ex)
            {
                row.StatusText = "整理失败：" + ex.Message;
                SetStatus(row.StatusText);
            }
            finally
            {
                row.IsCompiling = false;
            }
        }

        private void OpenImportPanel()
        {
            IsLintOpen = false;
            ImportStatus = string.Empty;
            IsImportOpen = true;
            RaiseImportCommands();
        }

        private void CloseImportPanel()
        {
            if (_importCts != null)
            {
                try
                {
                    _importCts.Cancel();
                }
                catch (Exception)
                {
                }
            }

            IsImportOpen = false;
        }

        private void CancelOrCloseImport()
        {
            if (_isImporting)
            {
                if (_importCts != null)
                {
                    _importCts.Cancel();
                }

                ImportStatus = "正在取消…";
                return;
            }

            IsImportOpen = false;
        }

        private void Browse()
        {
            if (IsFileImport)
            {
                if (_filePicker == null)
                {
                    ImportStatus = "当前环境没有文件选择器，请直接把路径填到输入框。";
                    return;
                }

                IReadOnlyList<string> files = _filePicker.PickFiles(
                    "选择要导入的文件",
                    null,
                    "Markdown 与文本|*.md;*.markdown;*.txt|所有文件|*.*");
                if (files == null || files.Count == 0)
                {
                    return;
                }

                ImportPath = files.Count == 1 ? files[0] : "已选择 " + files.Count + " 个文件";
                _pickedFiles = files;
                RaiseImportCommands();
                return;
            }

            if (IsFolderImport)
            {
                if (_folderPicker == null)
                {
                    ImportStatus = "当前环境没有文件夹选择器，请直接把路径填到输入框。";
                    return;
                }

                string folder = _folderPicker.PickFolder("选择要导入的文件夹", null);
                if (string.IsNullOrWhiteSpace(folder))
                {
                    return;
                }

                ImportPath = folder;
                return;
            }
        }

        private void StartImport()
        {
            if (!CanStartImport)
            {
                return;
            }

            Task ignored = RunImportAsync();
        }

        private async Task RunImportAsync()
        {
            if (_service == null || !CanUse)
            {
                ImportStatus = "个人知识不可用，无法导入。";
                return;
            }

            KnowledgeIngestRequest request;
            try
            {
                request = BuildIngestRequest();
            }
            catch (Exception ex)
            {
                ImportStatus = "导入参数不完整：" + ex.Message;
                return;
            }

            if (request == null)
            {
                return;
            }

            IsImporting = true;
            ImportStatus = "正在读取来源…";
            _importCts = new CancellationTokenSource();

            try
            {
                KnowledgeIngestResult result = await _service.IngestAsync(request, _importCts.Token);
                if (result == null)
                {
                    ImportStatus = "导入没有返回结果。";
                    return;
                }

                if (result.Status == KnowledgeIngestStatus.Failed)
                {
                    ImportStatus = string.IsNullOrWhiteSpace(result.Message)
                        ? "导入失败。"
                        : result.Message;
                    return;
                }

                int imported = 0;
                int duplicates = 0;
                var raws = new List<string>();
                if (result.Items != null)
                {
                    for (int i = 0; i < result.Items.Count; i++)
                    {
                        KnowledgeIngestItem item = result.Items[i];
                        if (item == null)
                        {
                            continue;
                        }

                        if (item.Duplicate)
                        {
                            duplicates++;
                            continue;
                        }

                        if (string.IsNullOrEmpty(item.ErrorCode) && !string.IsNullOrWhiteSpace(item.RawPath))
                        {
                            imported++;
                            raws.Add(item.RawPath);
                        }
                    }
                }

                string text = "已导入 " + imported.ToString(CultureInfo.InvariantCulture) + " 个来源";
                if (duplicates > 0)
                {
                    text += "，跳过 " + duplicates.ToString(CultureInfo.InvariantCulture) + " 个重复";
                }

                if (raws.Count > 0)
                {
                    int created = 0;
                    int updated = 0;
                    int conflicts = 0;
                    int failures = 0;

                    for (int i = 0; i < raws.Count; i++)
                    {
                        _importCts.Token.ThrowIfCancellationRequested();
                        ImportStatus = "正在编译 " + (i + 1).ToString(CultureInfo.InvariantCulture)
                            + "/" + raws.Count.ToString(CultureInfo.InvariantCulture) + "…";

                        KnowledgeCompileResult compiled = await _service.CompileAsync(
                            new KnowledgeCompileRequest { RawPath = raws[i], Force = false },
                            _importCts.Token);

                        if (compiled == null)
                        {
                            failures++;
                            continue;
                        }

                        if (compiled.PagesCreated != null)
                        {
                            created += compiled.PagesCreated.Count;
                        }

                        if (compiled.PagesUpdated != null)
                        {
                            updated += compiled.PagesUpdated.Count;
                        }

                        if (compiled.Conflicts != null)
                        {
                            conflicts += compiled.Conflicts.Count;
                        }

                        if (!compiled.Success && !compiled.Partial)
                        {
                            failures++;
                        }
                    }

                    text += " 编译完成：" + created.ToString(CultureInfo.InvariantCulture) + " 新建 · "
                        + updated.ToString(CultureInfo.InvariantCulture) + " 更新";
                    if (conflicts > 0)
                    {
                        text += " · " + conflicts.ToString(CultureInfo.InvariantCulture) + " 个冲突";
                    }

                    if (failures > 0)
                    {
                        text += " · " + failures.ToString(CultureInfo.InvariantCulture) + " 个失败";
                    }
                }

                ImportStatus = text + "。";
                SetStatus(ImportStatus);
                Reload();
            }
            catch (OperationCanceledException)
            {
                ImportStatus = "已取消导入。";
            }
            catch (Exception ex)
            {
                ImportStatus = "导入失败：" + ex.Message;
            }
            finally
            {
                IsImporting = false;
                if (_importCts != null)
                {
                    _importCts.Dispose();
                    _importCts = null;
                }
            }
        }

        private KnowledgeIngestRequest BuildIngestRequest()
        {
            var request = new KnowledgeIngestRequest
            {
                Tags = ParseTags(_importTags),
                Compile = false
            };

            string title = (_importTitle ?? string.Empty).Trim();
            if (title.Length > 0)
            {
                request.Title = title;
            }

            switch (_selectedImportMode.Mode)
            {
                case KnowledgeImportMode.File:
                    {
                        var files = new List<string>();
                        if (_pickedFiles != null && _pickedFiles.Count > 0)
                        {
                            files.AddRange(_pickedFiles);
                        }
                        else
                        {
                            string path = (_importPath ?? string.Empty).Trim();
                            if (File.Exists(path))
                            {
                                files.Add(path);
                            }
                            else if (Directory.Exists(path))
                            {
                                files.AddRange(EnumerateFolder(path));
                            }
                            else
                            {
                                ImportStatus = "路径不存在：" + path;
                                return null;
                            }
                        }

                        if (files.Count == 0)
                        {
                            ImportStatus = "没有可导入的 Markdown / 文本文件。";
                            return null;
                        }

                        request.ExternalFiles = files;
                        break;
                    }

                case KnowledgeImportMode.Folder:
                    {
                        string folder = (_importPath ?? string.Empty).Trim();
                        if (!Directory.Exists(folder))
                        {
                            ImportStatus = "文件夹不存在：" + folder;
                            return null;
                        }

                        List<string> files = EnumerateFolder(folder);
                        if (files.Count == 0)
                        {
                            ImportStatus = "这个文件夹里没有可导入的 Markdown / 文本文件。";
                            return null;
                        }

                        request.ExternalFiles = files;
                        break;
                    }

                case KnowledgeImportMode.Url:
                    {
                        string url = (_importUrl ?? string.Empty).Trim();
                        Uri parsed;
                        if (!Uri.TryCreate(url, UriKind.Absolute, out parsed)
                            || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
                        {
                            ImportStatus = "网页地址必须是 http 或 https。";
                            return null;
                        }

                        request.Url = url;
                        break;
                    }

                default:
                    {
                        string text = _importText ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(text))
                        {
                            ImportStatus = "先粘贴正文再导入。";
                            return null;
                        }

                        request.Text = text;
                        break;
                    }
            }

            return request;
        }

        /// <summary>文件夹导入只收 Markdown / 纯文本，单次上限 200 个文件（与契约一致）。</summary>
        private static List<string> EnumerateFolder(string folder)
        {
            var files = new List<string>();
            if (string.IsNullOrWhiteSpace(folder))
            {
                return files;
            }

            try
            {
                foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                {
                    string extension = Path.GetExtension(file).ToLowerInvariant();
                    if (extension == ".md" || extension == ".markdown" || extension == ".txt")
                    {
                        files.Add(file);
                    }

                    if (files.Count >= 200)
                    {
                        break;
                    }
                }
            }
            catch (Exception)
            {
            }

            return files;
        }

        private static List<string> ParseTags(string text)
        {
            var tags = new List<string>();
            if (string.IsNullOrWhiteSpace(text))
            {
                return tags;
            }

            string[] parts = text.Split(
                new[] { ',', '，', ';', '；', ' ', '\t' },
                StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                string tag = parts[i].Trim();
                if (tag.Length > 0 && !tags.Contains(tag))
                {
                    tags.Add(tag);
                }
            }

            return tags;
        }

        private void RaiseImportCommands()
        {
            BrowseCommand.RaiseCanExecuteChanged();
            StartImportCommand.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(CanBrowse));
            OnPropertyChanged(nameof(CanStartImport));
        }

        // ===== 内部：体检 =====

        private void OpenLint()
        {
            IsLintOpen = true;
            RunLint();
        }

        private void RunLint()
        {
            if (_service == null || !CanUse)
            {
                SetStatus("知识库不可用，无法体检。");
                return;
            }

            try
            {
                _lintReport = _service.Lint("all");
            }
            catch (Exception ex)
            {
                _lintReport = null;
                SetStatus("体检失败：" + ex.Message);
                RebuildLintGroups();
                return;
            }

            RebuildLintGroups();
            // 体检会刷新 .state/lint/latest.json；统计里的「待处理」与左栏琥珀点跟着更新。
            RefreshStats();
            SetStatus(_lintReport == null
                ? "体检没有返回报告。"
                : "体检完成：" + LintSummary);
        }

        private void RebuildLintGroups()
        {
            LintGroups.Clear();

            if (_lintReport != null && _lintReport.Findings != null)
            {
                var errors = new List<KnowledgeLintFindingViewModel>();
                var warnings = new List<KnowledgeLintFindingViewModel>();
                var infos = new List<KnowledgeLintFindingViewModel>();

                for (int i = 0; i < _lintReport.Findings.Count; i++)
                {
                    KnowledgeLintFinding finding = _lintReport.Findings[i];
                    if (finding == null || _ignoredFindings.Contains(FindingKey(finding)))
                    {
                        continue;
                    }

                    var row = new KnowledgeLintFindingViewModel(finding);
                    switch (finding.Severity)
                    {
                        case KnowledgeLintSeverity.Error:
                            errors.Add(row);
                            break;
                        case KnowledgeLintSeverity.Warning:
                            warnings.Add(row);
                            break;
                        default:
                            infos.Add(row);
                            break;
                    }
                }

                if (errors.Count > 0)
                {
                    LintGroups.Add(new KnowledgeLintGroupViewModel("错误", errors));
                }

                if (warnings.Count > 0)
                {
                    LintGroups.Add(new KnowledgeLintGroupViewModel("警告", warnings));
                }

                if (infos.Count > 0)
                {
                    LintGroups.Add(new KnowledgeLintGroupViewModel("提示", infos));
                }
            }

            OnPropertyChanged(nameof(LintSummary));
            OnPropertyChanged(nameof(LintGeneratedText));
            OnPropertyChanged(nameof(HasLintFindings));
            OnPropertyChanged(nameof(ShowLintEmpty));
        }

        private void OpenFinding(object parameter)
        {
            KnowledgeLintFindingViewModel row = parameter as KnowledgeLintFindingViewModel;
            if (row == null || !row.CanOpen)
            {
                return;
            }

            IsLintOpen = false;
            SelectById(row.Finding.PageId);
        }

        private void IgnoreFinding(object parameter)
        {
            KnowledgeLintFindingViewModel row = parameter as KnowledgeLintFindingViewModel;
            if (row == null || row.Finding == null || _service == null)
            {
                return;
            }

            try
            {
                _service.IgnoreLintFinding(row.Finding);
            }
            catch (Exception ex)
            {
                SetStatus("忽略失败：" + ex.Message);
                return;
            }

            _ignoredFindings.Add(FindingKey(row.Finding));
            RebuildLintGroups();
            OnPropertyChanged(nameof(LintSummary));
            // 忽略要立刻反映到「未处理」计数，左栏提醒点才会跟着灭。
            RefreshStats();
            SetStatus("已忽略这条发现，之后体检不再计入。");
        }

        private static string FindingKey(KnowledgeLintFinding finding)
        {
            return KnowledgeLintKeys.For(finding);
        }

        /// <summary>导出当前体检报告为 Markdown，落知识根的 wiki 目录。</summary>
        private void ExportLint()
        {
            if (_lintReport == null)
            {
                SetStatus("还没有体检报告，先点「重新体检」。");
                return;
            }

            string root = _info == null ? null : _info.Root;
            if (string.IsNullOrWhiteSpace(root))
            {
                SetStatus("知识库根目录不可用，无法导出报告。");
                return;
            }

            try
            {
                string folder = Path.Combine(root, "wiki");
                Directory.CreateDirectory(folder);
                string file = Path.Combine(
                    folder,
                    "lint-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".md");

                var text = new StringBuilder();
                text.AppendLine("# 知识体检报告");
                text.AppendLine();
                text.AppendLine("- 生成时间：" + _lintReport.GeneratedAt.ToLocalTime()
                    .ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
                text.AppendLine("- 页面数：" + _lintReport.PageCount.ToString(CultureInfo.InvariantCulture));
                text.AppendLine("- 摘要：" + LintSummary);
                text.AppendLine();

                for (int g = 0; g < LintGroups.Count; g++)
                {
                    KnowledgeLintGroupViewModel group = LintGroups[g];
                    text.AppendLine("## " + group.Title + "（" + group.CountText + "）");
                    text.AppendLine();
                    for (int i = 0; i < group.Findings.Count; i++)
                    {
                        KnowledgeLintFindingViewModel finding = group.Findings[i];
                        text.AppendLine("- **" + finding.Code + "** " + finding.Title);
                        if (!string.IsNullOrWhiteSpace(finding.Detail))
                        {
                            text.AppendLine("  " + finding.Detail);
                        }
                    }

                    text.AppendLine();
                }

                File.WriteAllText(file, text.ToString(), new UTF8Encoding(false));
                SetStatus("已导出体检报告：" + file);
            }
            catch (Exception ex)
            {
                SetStatus("导出体检报告失败：" + ex.Message);
            }
        }
    }
}
