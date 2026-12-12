using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Windows.Input;
using MiaoWu.App.Mvvm;
using MiaoWu.App.Resources;
using MiaoWu.Core.Knowledge;

namespace MiaoWu.App.ViewModels
{
    /// <summary>
    /// 右栏「知识图谱」页：把知识库页面与内链变成可交互的节点图。
    /// 只做取数、裁剪与布局，绘制与鼠标交互在 <see cref="Controls.KnowledgeGraphView"/>。
    /// </summary>
    public sealed class KnowledgeGraphDocumentViewModel : DocumentContentViewModel
    {
        /// <summary>画布最多画这么多节点；再多就把连接最少的页面收起来，避免力导向卡住。</summary>
        public const int MaxNodes = 300;

        private readonly Func<KnowledgeGraph> _graphProvider;
        private readonly Action<string, string> _openPage;

        private bool _isUnavailable;
        private string _trimmedText = string.Empty;
        private int _pageCount;
        private int _linkCount;
        private int _missingCount;
        private int _orphanCount;
        private bool _isLoaded;
        private KnowledgeGraphNodeViewModel _hoveredNode;

        public KnowledgeGraphDocumentViewModel(
            Func<KnowledgeGraph> graphProvider,
            Action<string, string> openPage)
        {
            _graphProvider = graphProvider;
            _openPage = openPage;

            Nodes = new ObservableCollection<KnowledgeGraphNodeViewModel>();
            Edges = new ObservableCollection<KnowledgeGraphEdgeViewModel>();
            Legend = new ObservableCollection<KnowledgeGraphLegendItemViewModel>();

            RefreshCommand = new RelayCommand(Reload);
            OpenNodeCommand = new RelayCommand(
                parameter => OpenNode(parameter as KnowledgeGraphNodeViewModel),
                parameter => IsOpenable(parameter as KnowledgeGraphNodeViewModel));

            Reload();
        }

        /// <summary>重新取数并重排；视图收到后回到 100% 缩放。</summary>
        public event EventHandler GraphChanged;

        public ObservableCollection<KnowledgeGraphNodeViewModel> Nodes { get; }

        public ObservableCollection<KnowledgeGraphEdgeViewModel> Edges { get; }

        /// <summary>图例：按页面类型统计当前画布上的节点，末尾附未解析目标。</summary>
        public ObservableCollection<KnowledgeGraphLegendItemViewModel> Legend { get; }

        public RelayCommand RefreshCommand { get; }

        public RelayCommand OpenNodeCommand { get; }

        public bool IsLoaded
        {
            get { return _isLoaded; }
        }

        public bool HasNodes
        {
            get { return Nodes.Count > 0; }
        }

        public bool IsEmpty
        {
            get { return !HasNodes && !IsUnavailable && !HasError; }
        }

        public bool IsUnavailable
        {
            get { return _isUnavailable; }
        }

        /// <summary>取数失败时的错误卡正文（继承自基类 <see cref="DocumentContentViewModel.ErrorMessage"/>）。</summary>
        public string ErrorText
        {
            get { return ErrorMessage ?? string.Empty; }
        }

        public string EmptyText
        {
            get { return IsUnavailable ? Strings.KnowledgeGraphUnavailable : Strings.KnowledgeGraphEmpty; }
        }

        public string TrimmedText
        {
            get { return _trimmedText; }
            private set
            {
                if (SetProperty(ref _trimmedText, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(IsTrimmed));
                }
            }
        }

        public bool IsTrimmed
        {
            get { return !string.IsNullOrEmpty(_trimmedText); }
        }

        public int PageCount
        {
            get { return _pageCount; }
        }

        public int LinkCount
        {
            get { return _linkCount; }
        }

        public int MissingCount
        {
            get { return _missingCount; }
        }

        public int OrphanCount
        {
            get { return _orphanCount; }
        }

        /// <summary>工具栏读数；和页签 MetaText 分开，避免遮住基类属性。</summary>
        public string GraphMetaText
        {
            get { return _isLoaded ? Strings.KnowledgeGraphMeta(_pageCount, _linkCount, _missingCount, _orphanCount) : Strings.KnowledgeGraphTitle; }
        }

        public string HintText
        {
            get { return Strings.KnowledgeGraphHint; }
        }

        /// <summary>底部读数：默认提示手势，悬停 / 键盘选中节点时换成节点信息。</summary>
        public string HoveredText
        {
            get
            {
                if (_hoveredNode == null)
                {
                    return string.Empty;
                }

                return _hoveredNode.Title
                    + " · " + _hoveredNode.TypeText
                    + " · " + _hoveredNode.Degree + " 条连接"
                    + (_hoveredNode.IsMissing ? " · 还没有页面" : string.Empty);
            }
        }

        /// <summary>视图的悬停 / 键盘定位回调；只更新底部文字。</summary>
        public void SetHoveredNode(KnowledgeGraphNodeViewModel node)
        {
            if (ReferenceEquals(_hoveredNode, node))
            {
                return;
            }

            _hoveredNode = node;
            OnPropertyChanged(nameof(HoveredText));
        }

        public string MissingLegend
        {
            get { return Strings.KnowledgeGraphMissingLegend; }
        }

        public string AutomationName
        {
            get
            {
                if (IsUnavailable)
                {
                    return Strings.KnowledgeGraphUnavailable;
                }

                return Strings.KnowledgeGraphAutomation
                    + "：" + Strings.KnowledgeGraphMeta(_pageCount, _linkCount, _missingCount, _orphanCount);
            }
        }

        /// <summary>取数、裁剪、布局，并重建节点与边集合。可重复调用。</summary>
        public void Reload()
        {
            _isLoaded = false;
            _isUnavailable = false;
            ErrorMessage = string.Empty;
            TrimmedText = string.Empty;
            SetHoveredNode(null);

            KnowledgeGraph graph;
            try
            {
                graph = _graphProvider == null ? null : _graphProvider();
            }
            catch (KnowledgeException exception)
            {
                if (string.Equals(exception.Code, "knowledge_unavailable", StringComparison.OrdinalIgnoreCase))
                {
                    ApplyUnavailable();
                    return;
                }

                ApplyError(exception.Message);
                return;
            }
            catch (Exception exception)
            {
                ApplyError(exception.Message);
                return;
            }

            if (graph == null)
            {
                ApplyUnavailable();
                return;
            }

            _pageCount = graph.PageCount;
            _linkCount = graph.LinkCount;
            _missingCount = graph.MissingCount;
            _orphanCount = graph.OrphanCount;

            List<KnowledgeGraphNode> kept = SelectNodes(graph);
            int hidden = graph.Nodes.Count - kept.Count;
            if (hidden > 0)
            {
                TrimmedText = Strings.KnowledgeGraphTrimmed(kept.Count, hidden);
            }

            var keptIds = new HashSet<string>(kept.Select(n => n.Id), StringComparer.OrdinalIgnoreCase);
            var keptEdges = graph.Edges
                .Where(e => keptIds.Contains(e.SourceId) && keptIds.Contains(e.TargetId))
                .ToList();
            var display = new KnowledgeGraph
            {
                Nodes = kept,
                Edges = keptEdges,
                PageCount = graph.PageCount,
                MissingCount = graph.MissingCount,
                OrphanCount = graph.OrphanCount
            };

            IReadOnlyDictionary<string, KnowledgeGraphPoint> points = KnowledgeGraphLayout.Compute(display);

            Nodes.Clear();
            Edges.Clear();
            var nodeById = new Dictionary<string, KnowledgeGraphNodeViewModel>(StringComparer.OrdinalIgnoreCase);
            foreach (KnowledgeGraphNode node in kept)
            {
                var viewModel = new KnowledgeGraphNodeViewModel(node);
                KnowledgeGraphPoint point;
                if (points.TryGetValue(node.Id, out point))
                {
                    viewModel.UnitX = point.X;
                    viewModel.UnitY = point.Y;
                }

                nodeById[node.Id] = viewModel;
                Nodes.Add(viewModel);
            }

            foreach (KnowledgeGraphEdge edge in keptEdges)
            {
                KnowledgeGraphNodeViewModel source;
                KnowledgeGraphNodeViewModel target;
                if (nodeById.TryGetValue(edge.SourceId, out source)
                    && nodeById.TryGetValue(edge.TargetId, out target))
                {
                    Edges.Add(new KnowledgeGraphEdgeViewModel(edge, source, target));
                }
            }

            RebuildLegend();
            _isLoaded = true;
            NotifyGraphState();
        }

        private void RebuildLegend()
        {
            Legend.Clear();
            foreach (KnowledgePageType type in KnowledgePageTypes.All)
            {
                int count = Nodes.Count(n => !n.IsMissing && n.Type == type);
                if (count > 0)
                {
                    Legend.Add(new KnowledgeGraphLegendItemViewModel(type, count));
                }
            }

            int missing = Nodes.Count(n => n.IsMissing);
            if (missing > 0)
            {
                Legend.Add(new KnowledgeGraphLegendItemViewModel(KnowledgePageType.Template, missing)
                {
                    IsMissing = true
                });
            }
        }

        /// <summary>点节点（或键盘回车）：在右栏打开对应 Markdown 页面。</summary>
        public void OpenNode(KnowledgeGraphNodeViewModel node)
        {
            if (!IsOpenable(node) || _openPage == null)
            {
                return;
            }

            _openPage(node.AbsolutePath, string.IsNullOrWhiteSpace(node.Title) ? node.Id : node.Title);
        }

        public bool IsOpenable(KnowledgeGraphNodeViewModel node)
        {
            return node != null
                && !node.IsMissing
                && !string.IsNullOrWhiteSpace(node.AbsolutePath);
        }

        private void ApplyUnavailable()
        {
            _isUnavailable = true;
            _isLoaded = false;
            _pageCount = 0;
            _linkCount = 0;
            _missingCount = 0;
            _orphanCount = 0;
            Nodes.Clear();
            Edges.Clear();
            Legend.Clear();
            SetHoveredNode(null);
            NotifyGraphState();
        }

        private void ApplyError(string message)
        {
            _isLoaded = false;
            ErrorMessage = Strings.KnowledgeGraphError(message);
            Nodes.Clear();
            Edges.Clear();
            Legend.Clear();
            SetHoveredNode(null);
            NotifyGraphState();
        }

        private void NotifyGraphState()
        {
            OnPropertyChanged(nameof(IsLoaded));
            OnPropertyChanged(nameof(HasNodes));
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(IsUnavailable));
            OnPropertyChanged(nameof(EmptyText));
            OnPropertyChanged(nameof(GraphMetaText));
            OnPropertyChanged(nameof(ErrorText));
            OnPropertyChanged(nameof(HasError));
            OnPropertyChanged(nameof(AutomationName));
            MetaText = GraphMetaText;
            OnPropertyChanged(nameof(PageCount));
            OnPropertyChanged(nameof(LinkCount));
            OnPropertyChanged(nameof(MissingCount));
            OnPropertyChanged(nameof(OrphanCount));
            CommandManager.InvalidateRequerySuggested();
            GraphChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// 超过上限时保留：概览页、未解析目标（它们解释连接缺口），其余按连接数降序。
        /// 孤立页连接数为 0，最先被收起，并在底部说明里报出数量。
        /// </summary>
        private static List<KnowledgeGraphNode> SelectNodes(KnowledgeGraph graph)
        {
            if (graph.Nodes.Count <= MaxNodes)
            {
                return graph.Nodes.ToList();
            }

            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (KnowledgeGraphNode node in graph.Nodes)
            {
                if (!node.IsMissing && node.Type == KnowledgePageType.Overview)
                {
                    keep.Add(node.Id);
                }
            }

            foreach (KnowledgeGraphNode node in graph.Nodes
                .Where(n => n.IsMissing)
                .Take(40))
            {
                keep.Add(node.Id);
            }

            foreach (KnowledgeGraphNode node in graph.Nodes
                .OrderByDescending(n => n.Degree)
                .ThenBy(n => n.Id, StringComparer.OrdinalIgnoreCase))
            {
                if (keep.Count >= MaxNodes)
                {
                    break;
                }

                keep.Add(node.Id);
            }

            return graph.Nodes
                .Where(n => keep.Contains(n.Id))
                .OrderBy(n => n.Id, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    /// <summary>图谱节点：半径按连接数，标题为空时退回 id。</summary>
    public sealed class KnowledgeGraphNodeViewModel : ObservableObject
    {
        private double _unitX;
        private double _unitY;

        public KnowledgeGraphNodeViewModel(KnowledgeGraphNode node)
        {
            if (node == null)
            {
                throw new ArgumentNullException(nameof(node));
            }

            Id = node.Id;
            Title = string.IsNullOrWhiteSpace(node.Title) ? node.Id : node.Title;
            Type = node.Type;
            Status = node.Status;
            Summary = node.Summary ?? string.Empty;
            TagsText = node.Tags == null ? string.Empty : string.Join(" · ", node.Tags);
            RelativePath = node.RelativePath;
            AbsolutePath = node.AbsolutePath;
            IsMissing = node.IsMissing;
            IsOrphan = node.IsOrphan;
            InboundCount = node.InboundCount;
            OutboundCount = node.OutboundCount;
            Degree = node.Degree;

            double radius = 4.2 + (Math.Sqrt(Math.Max(0, Degree)) * 1.35);
            if (!IsMissing && Type == KnowledgePageType.Overview)
            {
                radius += 1.2;
            }

            Radius = IsMissing ? 3.4 : Math.Min(12, Math.Max(4.2, radius));
        }

        public string Id { get; }

        public string Title { get; }

        public KnowledgePageType Type { get; }

        public KnowledgePageStatus Status { get; }

        public string Summary { get; }

        public string TagsText { get; }

        public string RelativePath { get; }

        public string AbsolutePath { get; }

        public bool IsMissing { get; }

        public bool IsOrphan { get; }

        public int InboundCount { get; }

        public int OutboundCount { get; }

        public int Degree { get; }

        /// <summary>100% 缩放下的半径（DIP）。</summary>
        public double Radius { get; }

        /// <summary>0–1 画布坐标；拖动节点时直接改这里。</summary>
        public double UnitX
        {
            get { return _unitX; }
            set { SetProperty(ref _unitX, value); }
        }

        public double UnitY
        {
            get { return _unitY; }
            set { SetProperty(ref _unitY, value); }
        }

        public string TypeText
        {
            get { return IsMissing ? Strings.KnowledgeGraphMissingType : KnowledgePageTypes.DisplayName(Type); }
        }

        public string StatusText
        {
            get { return IsMissing ? "尚未建页面" : KnowledgePageTypes.ToText(Status); }
        }

        public string ToolTipText
        {
            get
            {
                if (IsMissing)
                {
                    return Title + "\n未解析的内链目标（还没有对应页面）";
                }

                string summary = string.IsNullOrWhiteSpace(Summary) ? string.Empty : "\n" + Summary;
                return Title + "\n" + TypeText + " · " + Degree + " 条连接" + summary;
            }
        }

        public string AutomationName
        {
            get
            {
                return IsMissing
                    ? "未解析链接 " + Title
                    : "打开页面 " + Title + "，" + Degree + " 条连接";
            }
        }
    }

    /// <summary>图例的一行；颜色在模板里按 <see cref="Type"/> 取主题令牌。</summary>
    public sealed class KnowledgeGraphLegendItemViewModel
    {
        public KnowledgeGraphLegendItemViewModel(KnowledgePageType type, int count)
        {
            Type = type;
            Count = Math.Max(0, count);
        }

        public KnowledgePageType Type { get; }

        public int Count { get; }

        public bool IsMissing { get; set; }

        public string Label
        {
            get { return IsMissing ? Strings.KnowledgeGraphMissingType : KnowledgePageTypes.DisplayName(Type); }
        }

        public string CountText
        {
            get { return Count.ToString(System.Globalization.CultureInfo.CurrentCulture); }
        }

        public string AutomationName
        {
            get { return Label + " " + CountText + " 个"; }
        }
    }

    /// <summary>图谱边：两端都指向已显示节点。</summary>
    public sealed class KnowledgeGraphEdgeViewModel
    {
        public KnowledgeGraphEdgeViewModel(
            KnowledgeGraphEdge edge,
            KnowledgeGraphNodeViewModel source,
            KnowledgeGraphNodeViewModel target)
        {
            Source = source;
            Target = target;
            Weight = edge == null ? 1 : Math.Max(1, edge.Weight);
            IsRelated = edge != null
                && string.Equals(edge.Kind, KnowledgeGraphEdge.RelatedKind, StringComparison.Ordinal);
        }

        public KnowledgeGraphNodeViewModel Source { get; }

        public KnowledgeGraphNodeViewModel Target { get; }

        public int Weight { get; }

        public bool IsRelated { get; }
    }
}
