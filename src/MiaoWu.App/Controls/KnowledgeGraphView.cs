using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media;
using MiaoWu.App.Resources;
using MiaoWu.App.ViewModels;
using MiaoWu.Core.Knowledge;

namespace MiaoWu.App.Controls
{
    /// <summary>
    /// 右栏知识图谱画布。用 <see cref="DrawingContext"/> 直接画节点与连接，
    /// 支持滚轮缩放、拖动空白平移、拖动节点、悬停高亮邻居、点击打开页面与方向键选点。
    /// 颜色取主题令牌，不引入图表 / 图形库。
    /// </summary>
    public sealed class KnowledgeGraphView : FrameworkElement
    {
        public static readonly DependencyProperty GraphProperty = DependencyProperty.Register(
            "Graph",
            typeof(KnowledgeGraphDocumentViewModel),
            typeof(KnowledgeGraphView),
            new FrameworkPropertyMetadata(
                null,
                FrameworkPropertyMetadataOptions.AffectsRender,
                OnGraphChanged));

        /// <summary>画布内边距（DIP）：节点不贴边，也给标签留空间。</summary>
        private const double NodePadding = 30;

        private const double MinZoom = 0.5;

        private const double MaxZoom = 3.5;

        private const double DragThreshold = 4;

        /// <summary>最多同时画多少个标签；再多会糊成一片。</summary>
        private const int MaxLabels = 28;

        private static readonly Dictionary<string, Color> FallbackColors =
            new Dictionary<string, Color>(StringComparer.Ordinal)
            {
                { "Brush.Ink", Color.FromRgb(0x17, 0x23, 0x38) },
                { "Brush.Text2", Color.FromRgb(0x4E, 0x5A, 0x6E) },
                { "Brush.Text3", Color.FromRgb(0x84, 0x91, 0xA5) },
                { "Brush.Accent", Color.FromRgb(0x20, 0xC9, 0x82) },
                { "Brush.Info", Color.FromRgb(0x2E, 0x6A, 0x8E) },
                { "Brush.Ai", Color.FromRgb(0x5A, 0x4B, 0xC4) },
                { "Brush.Warning", Color.FromRgb(0x8A, 0x5A, 0x1F) },
                { "Brush.Danger", Color.FromRgb(0xA3, 0x3A, 0x2B) },
                { "Brush.Paper", Color.FromRgb(0xFF, 0xFF, 0xFF) }
            };

        private readonly Dictionary<string, Brush> _brushCache =
            new Dictionary<string, Brush>(StringComparer.Ordinal);

        private KnowledgeGraphDocumentViewModel _graph;
        private KnowledgeGraphNodeViewModel _hoverNode;
        private KnowledgeGraphNodeViewModel _selectedNode;
        private KnowledgeGraphNodeViewModel _pressedNode;

        private readonly HashSet<string> _focusNeighbors =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private double _zoom = 1;
        private Vector _pan;
        private Point _dragStart;
        private Vector _panStart;
        private double _nodeStartX;
        private double _nodeStartY;
        private bool _dragMoved;
        private bool _panning;
        private Typeface _typeface;

        public KnowledgeGraphView()
        {
            Focusable = true;
            KeyboardNavigation.SetIsTabStop(this, true);
            ClipToBounds = true;
            SnapsToDevicePixels = true;
            Cursor = Cursors.Arrow;
            AutomationProperties.SetHelpText(this, Strings.KnowledgeGraphHint);
        }

        public KnowledgeGraphDocumentViewModel Graph
        {
            get { return (KnowledgeGraphDocumentViewModel)GetValue(GraphProperty); }
            set { SetValue(GraphProperty, value); }
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            double width = availableSize.Width;
            double height = availableSize.Height;
            if (double.IsInfinity(width) || double.IsNaN(width) || width <= 0)
            {
                width = 560;
            }

            if (double.IsInfinity(height) || double.IsNaN(height) || height <= 0)
            {
                height = 420;
            }

            return new Size(width, height);
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            base.OnRender(drawingContext);

            // 透明底让空白处也能接住拖动与双击。
            drawingContext.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));

            KnowledgeGraphDocumentViewModel graph = Graph;
            if (graph == null || RenderSize.Width < 120 || RenderSize.Height < 90)
            {
                return;
            }

            DropDetachedSelection(graph);

            KnowledgeGraphNodeViewModel focus = _hoverNode ?? (IsKeyboardFocusWithin ? _selectedNode : null);
            UpdateFocusNeighbors(graph, focus);
            HashSet<string> neighbors = _focusNeighbors;

            Brush edgeBrush = ResolveBrush("Brush.Line3");
            Brush highlightBrush = ResolveBrush("Brush.AccentText");
            var dimEdgePen = MakePen(WithAlpha(edgeBrush, 0x2E), 1);
            var edgePen = MakePen(WithAlpha(edgeBrush, 0x88), 1.1);
            var highlightPen = MakePen(WithAlpha(highlightBrush, 0xB0), 1.7);

            foreach (KnowledgeGraphEdgeViewModel edge in graph.Edges)
            {
                Point from = ScreenOf(edge.Source);
                Point to = ScreenOf(edge.Target);
                bool active = focus != null
                    && (ReferenceEquals(edge.Source, focus) || ReferenceEquals(edge.Target, focus));
                if (focus != null && !active)
                {
                    drawingContext.DrawLine(dimEdgePen, from, to);
                    continue;
                }

                drawingContext.DrawLine(
                    active ? highlightPen : edgePen,
                    from,
                    to);
            }

            var drawOrder = graph.Nodes
                .OrderBy(n => n.Radius)
                .ToList();
            var labelled = new List<KnowledgeGraphNodeViewModel>();
            bool showAllLabels = graph.Nodes.Count <= 40 && _zoom >= 0.75;

            foreach (KnowledgeGraphNodeViewModel node in drawOrder)
            {
                Point center = ScreenOf(node);
                bool focused = ReferenceEquals(node, focus);
                bool neighbor = focus != null && neighbors.Contains(node.Id);
                double radius = node.Radius * (0.82 + (0.18 * _zoom));
                double opacity = focus == null || focused || neighbor ? 1 : 0.18;

                drawingContext.PushOpacity(opacity);

                Brush fill = PaletteBrush(node);
                if (node.IsMissing)
                {
                    var dashed = new Pen(ResolveBrush("Brush.Text3"), 1.3)
                    {
                        DashStyle = new DashStyle(new double[] { 2, 2 }, 0)
                    };
                    drawingContext.DrawEllipse(ResolveBrush("Brush.Paper"), dashed, center, radius, radius);
                }
                else
                {
                    drawingContext.DrawEllipse(fill, null, center, radius, radius);
                }

                if (focused || ReferenceEquals(node, _selectedNode))
                {
                    var ring = new Pen(WithAlpha(ResolveBrush("Brush.AccentText"), 0x66), 5);
                    drawingContext.DrawEllipse(null, ring, center, radius + 2.4, radius + 2.4);
                    drawingContext.DrawEllipse(null, MakePen(ResolveBrush("Brush.AccentText"), 1.4), center, radius + 2.4, radius + 2.4);
                }

                drawingContext.Pop();

                if (showAllLabels
                    || focused || neighbor
                    || ReferenceEquals(node, _selectedNode)
                    || node.Type == KnowledgePageType.Overview
                    || (_zoom >= 0.95 && node.Degree >= 2))
                {
                    labelled.Add(node);
                }
            }

            Brush labelBrush = ResolveBrush("Brush.Text");
            foreach (KnowledgeGraphNodeViewModel node in labelled
                .OrderByDescending(n => ReferenceEquals(n, focus))
                .ThenByDescending(n => ReferenceEquals(n, _selectedNode))
                .ThenByDescending(n => n.Degree)
                .Take(MaxLabels))
            {
                double radius = node.Radius * (0.82 + (0.18 * _zoom));
                DrawLabel(drawingContext, node, ScreenOf(node), radius, labelBrush);
            }
        }

        private void DrawLabel(
            DrawingContext dc,
            KnowledgeGraphNodeViewModel node,
            Point center,
            double radius,
            Brush brush)
        {
            FormattedText text = MakeText(
                node.Title,
                11,
                brush,
                148);
            double x = center.X + radius + 5;
            double y = center.Y - (text.Height / 2);
            if (x + text.Width > RenderSize.Width - 8)
            {
                x = center.X - radius - 5 - text.Width;
            }

            if (y < 2)
            {
                y = 2;
            }
            else if (y + text.Height > RenderSize.Height - 2)
            {
                y = RenderSize.Height - text.Height - 2;
            }

            var pad = new Rect(x - 3, y - 1, text.Width + 6, text.Height + 2);
            Brush paper = ResolveBrush("Brush.Paper");
            dc.DrawRoundedRectangle(paper, null, pad, 3, 3);
            dc.DrawText(text, new Point(x, y));
        }

        private void UpdateFocusNeighbors(KnowledgeGraphDocumentViewModel graph, KnowledgeGraphNodeViewModel focus)
        {
            _focusNeighbors.Clear();
            if (focus == null || graph == null)
            {
                return;
            }

            foreach (KnowledgeGraphEdgeViewModel edge in graph.Edges)
            {
                if (ReferenceEquals(edge.Source, focus))
                {
                    _focusNeighbors.Add(edge.Target.Id);
                }
                else if (ReferenceEquals(edge.Target, focus))
                {
                    _focusNeighbors.Add(edge.Source.Id);
                }
            }
        }

        private void DropDetachedSelection(KnowledgeGraphDocumentViewModel graph)
        {
            if (_hoverNode != null && !graph.Nodes.Contains(_hoverNode))
            {
                _hoverNode = null;
                graph.SetHoveredNode(null);
            }

            if (_selectedNode != null && !graph.Nodes.Contains(_selectedNode))
            {
                _selectedNode = null;
            }

            if (_pressedNode != null && !graph.Nodes.Contains(_pressedNode))
            {
                _pressedNode = null;
            }
        }

        private Point BasePoint(KnowledgeGraphNodeViewModel node)
        {
            double width = Math.Max(1, RenderSize.Width - (2 * NodePadding));
            double height = Math.Max(1, RenderSize.Height - (2 * NodePadding));
            return new Point(
                NodePadding + (Clamp01(node.UnitX) * width),
                NodePadding + (Clamp01(node.UnitY) * height));
        }

        private Point ScreenOf(KnowledgeGraphNodeViewModel node)
        {
            Point basePoint = BasePoint(node);
            double centerX = RenderSize.Width / 2;
            double centerY = RenderSize.Height / 2;
            return new Point(
                centerX + ((basePoint.X - centerX) * _zoom) + _pan.X,
                centerY + ((basePoint.Y - centerY) * _zoom) + _pan.Y);
        }

        private KnowledgeGraphNodeViewModel HitTestNode(Point position)
        {
            KnowledgeGraphDocumentViewModel graph = Graph;
            if (graph == null)
            {
                return null;
            }

            KnowledgeGraphNodeViewModel best = null;
            double bestDistance = double.MaxValue;
            foreach (KnowledgeGraphNodeViewModel node in graph.Nodes)
            {
                Point center = ScreenOf(node);
                double radius = Math.Max(6, node.Radius + 4);
                double deltaX = position.X - center.X;
                double deltaY = position.Y - center.Y;
                double distance = Math.Sqrt((deltaX * deltaX) + (deltaY * deltaY));
                if (distance <= radius && distance < bestDistance)
                {
                    best = node;
                    bestDistance = distance;
                }
            }

            return best;
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            KnowledgeGraphDocumentViewModel graph = Graph;
            if (graph == null)
            {
                return;
            }

            Focus();
            Point position = e.GetPosition(this);
            KnowledgeGraphNodeViewModel node = HitTestNode(position);

            if (e.ClickCount == 2 && node == null)
            {
                ResetView();
                e.Handled = true;
                return;
            }

            _pressedNode = node;
            _dragMoved = false;
            _panning = node == null;
            _dragStart = position;
            _panStart = _pan;
            if (node != null)
            {
                _selectedNode = node;
                _nodeStartX = node.UnitX;
                _nodeStartY = node.UnitY;
                graph.SetHoveredNode(node);
            }

            CaptureMouse();
            Cursor = node == null ? Cursors.SizeAll : Cursors.Hand;
            InvalidateVisual();
            e.Handled = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            KnowledgeGraphDocumentViewModel graph = Graph;
            if (graph == null)
            {
                return;
            }

            Point position = e.GetPosition(this);

            if (IsMouseCaptured)
            {
                Vector delta = position - _dragStart;
                if (!_dragMoved && delta.Length > DragThreshold)
                {
                    _dragMoved = true;
                }

                if (_dragMoved)
                {
                    if (_pressedNode != null)
                    {
                        MoveNode(_pressedNode, position);
                    }
                    else if (_panning)
                    {
                        _pan = _panStart + delta;
                        ClampPan();
                    }

                    InvalidateVisual();
                }

                return;
            }

            KnowledgeGraphNodeViewModel hover = HitTestNode(position);
            Cursor = hover == null ? Cursors.Arrow : Cursors.Hand;
            if (!ReferenceEquals(hover, _hoverNode))
            {
                _hoverNode = hover;
                graph.SetHoveredNode(hover ?? _selectedNode);
                InvalidateVisual();
            }
        }

        private void MoveNode(KnowledgeGraphNodeViewModel node, Point position)
        {
            double centerX = RenderSize.Width / 2;
            double centerY = RenderSize.Height / 2;
            double width = Math.Max(1, RenderSize.Width - (2 * NodePadding));
            double height = Math.Max(1, RenderSize.Height - (2 * NodePadding));
            double baseX = centerX + ((position.X - centerX - _pan.X) / _zoom);
            double baseY = centerY + ((position.Y - centerY - _pan.Y) / _zoom);
            node.UnitX = Clamp01((baseX - NodePadding) / width);
            node.UnitY = Clamp01((baseY - NodePadding) / height);
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            KnowledgeGraphDocumentViewModel graph = Graph;
            bool open = !_dragMoved && _pressedNode != null;
            KnowledgeGraphNodeViewModel node = _pressedNode;

            _pressedNode = null;
            _panning = false;
            if (IsMouseCaptured)
            {
                ReleaseMouseCapture();
            }

            Cursor = Cursors.Arrow;

            if (open && graph != null && node != null)
            {
                _selectedNode = node;
                graph.OpenNode(node);
            }

            InvalidateVisual();
            e.Handled = true;
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            if (IsMouseCaptured || Graph == null)
            {
                return;
            }

            if (_hoverNode != null)
            {
                _hoverNode = null;
                Graph.SetHoveredNode(_selectedNode);
                InvalidateVisual();
            }
        }

        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            base.OnMouseWheel(e);
            if (Graph == null || e.Delta == 0)
            {
                return;
            }

            double factor = e.Delta > 0 ? 1.12 : 1 / 1.12;
            double next = Math.Min(MaxZoom, Math.Max(MinZoom, _zoom * factor));
            if (Math.Abs(next - _zoom) < 0.0001)
            {
                return;
            }

            Point position = e.GetPosition(this);
            double centerX = RenderSize.Width / 2;
            double centerY = RenderSize.Height / 2;
            _pan = new Vector(
                position.X - centerX - ((position.X - centerX - _pan.X) * (next / _zoom)),
                position.Y - centerY - ((position.Y - centerY - _pan.Y) * (next / _zoom)));
            _zoom = next;
            ClampPan();
            InvalidateVisual();
            e.Handled = true;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            KnowledgeGraphDocumentViewModel graph = Graph;
            if (graph == null || graph.Nodes.Count == 0)
            {
                return;
            }

            if (e.Key == Key.Enter || e.Key == Key.Space)
            {
                if (_selectedNode != null)
                {
                    graph.OpenNode(_selectedNode);
                    e.Handled = true;
                }

                return;
            }

            if (e.Key == Key.Escape)
            {
                _selectedNode = null;
                InvalidateVisual();
                e.Handled = true;
                return;
            }

            int dx = 0;
            int dy = 0;
            if (e.Key == Key.Left)
            {
                dx = -1;
            }
            else if (e.Key == Key.Right)
            {
                dx = 1;
            }
            else if (e.Key == Key.Up)
            {
                dy = -1;
            }
            else if (e.Key == Key.Down)
            {
                dy = 1;
            }
            else
            {
                return;
            }

            MoveSelection(graph, dx, dy);
            e.Handled = true;
        }

        private void MoveSelection(KnowledgeGraphDocumentViewModel graph, int dx, int dy)
        {
            KnowledgeGraphNodeViewModel current = _selectedNode;
            Point origin = current == null ? new Point(RenderSize.Width / 2, RenderSize.Height / 2) : ScreenOf(current);
            KnowledgeGraphNodeViewModel best = null;
            double bestScore = double.MaxValue;
            foreach (KnowledgeGraphNodeViewModel node in graph.Nodes)
            {
                if (ReferenceEquals(node, current))
                {
                    continue;
                }

                Point point = ScreenOf(node);
                double primary = ((point.X - origin.X) * dx) + ((point.Y - origin.Y) * dy);
                if (primary <= 2)
                {
                    continue;
                }

                double perpendicular = dx != 0
                    ? Math.Abs(point.Y - origin.Y)
                    : Math.Abs(point.X - origin.X);
                double score = primary + (perpendicular * 1.6);
                if (score < bestScore)
                {
                    bestScore = score;
                    best = node;
                }
            }

            if (best == null)
            {
                return;
            }

            _selectedNode = best;
            graph.SetHoveredNode(best);
            InvalidateVisual();
        }

        protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
        {
            base.OnGotKeyboardFocus(e);
            if (_selectedNode == null && Graph != null && Graph.Nodes.Count > 0)
            {
                _selectedNode = Graph.Nodes
                    .OrderByDescending(n => n.Degree)
                    .FirstOrDefault();
                Graph.SetHoveredNode(_selectedNode);
            }

            InvalidateVisual();
        }

        protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
        {
            base.OnLostKeyboardFocus(e);
            InvalidateVisual();
        }

        protected override void OnLostMouseCapture(MouseEventArgs e)
        {
            base.OnLostMouseCapture(e);
            _pressedNode = null;
            _panning = false;
            Cursor = Cursors.Arrow;
            InvalidateVisual();
        }

        private void ResetView()
        {
            _zoom = 1;
            _pan = new Vector(0, 0);
            InvalidateVisual();
        }

        private void ClampPan()
        {
            double limitX = Math.Max(RenderSize.Width, 320) * _zoom;
            double limitY = Math.Max(RenderSize.Height, 240) * _zoom;
            _pan = new Vector(
                Math.Max(-limitX, Math.Min(limitX, _pan.X)),
                Math.Max(-limitY, Math.Min(limitY, _pan.Y)));
        }

        private static void OnGraphChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var view = d as KnowledgeGraphView;
            if (view == null)
            {
                return;
            }

            if (view._graph != null)
            {
                view._graph.GraphChanged -= view.OnGraphReloaded;
            }

            view._graph = e.NewValue as KnowledgeGraphDocumentViewModel;
            if (view._graph != null)
            {
                view._graph.GraphChanged += view.OnGraphReloaded;
            }

            view._hoverNode = null;
            view._selectedNode = null;
            view._pressedNode = null;
            view.ResetView();
        }

        private void OnGraphReloaded(object sender, EventArgs e)
        {
            _hoverNode = null;
            _selectedNode = null;
            _pressedNode = null;
            ResetView();
        }

        protected override void OnVisualParentChanged(DependencyObject oldParent)
        {
            base.OnVisualParentChanged(oldParent);
            if (VisualParent == null && _graph != null)
            {
                _graph.GraphChanged -= OnGraphReloaded;
            }
        }

        private Brush PaletteBrush(KnowledgeGraphNodeViewModel node)
        {
            return ResolveBrush(PaletteKey(node));
        }

        private static string PaletteKey(KnowledgeGraphNodeViewModel node)
        {
            if (node.IsMissing)
            {
                return "Brush.Text3";
            }

            switch (node.Type)
            {
                case KnowledgePageType.Source: return "Brush.Info";
                case KnowledgePageType.Entity: return "Brush.Accent";
                case KnowledgePageType.Concept: return "Brush.Ai";
                case KnowledgePageType.Comparison: return "Brush.Warning";
                case KnowledgePageType.Synthesis: return "Brush.Text2";
                case KnowledgePageType.Query: return "Brush.Danger";
                case KnowledgePageType.Overview: return "Brush.Ink";
                default: return "Brush.Text3";
            }
        }

        private Brush ResolveBrush(string key)
        {
            Brush cached;
            if (_brushCache.TryGetValue(key, out cached))
            {
                return cached;
            }

            Brush found = TryFindResource(key) as Brush;
            if (found == null)
            {
                Color color;
                if (!FallbackColors.TryGetValue(key, out color))
                {
                    color = Colors.Gray;
                }

                found = new SolidColorBrush(color);
                found.Freeze();
            }

            _brushCache[key] = found;
            return found;
        }

        private static Pen MakePen(Brush brush, double thickness)
        {
            var pen = new Pen(brush, thickness);
            pen.Freeze();
            return pen;
        }

        private static Brush WithAlpha(Brush brush, byte alpha)
        {
            var solid = brush as SolidColorBrush;
            Color color = solid == null ? Colors.Gray : solid.Color;
            var faded = new SolidColorBrush(Color.FromArgb(alpha, color.R, color.G, color.B));
            faded.Freeze();
            return faded;
        }

        private FormattedText MakeText(string text, double size, Brush brush, double maxWidth)
        {
            if (_typeface == null)
            {
                var family = TryFindResource("Font.Family") as FontFamily;
                _typeface = new Typeface(
                    family ?? new FontFamily("Microsoft YaHei"),
                    FontStyles.Normal,
                    FontWeights.Normal,
                    FontStretches.Normal);
            }

            var formatted = new FormattedText(
                text ?? string.Empty,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                _typeface,
                size,
                brush,
                VisualTreeHelper.GetDpi(this).PixelsPerDip);
            formatted.MaxTextWidth = Math.Max(24, maxWidth);
            formatted.MaxLineCount = 1;
            formatted.Trimming = TextTrimming.CharacterEllipsis;
            return formatted;
        }

        private static double Clamp01(double value)
        {
            return value < 0 ? 0 : value > 1 ? 1 : value;
        }
    }
}
