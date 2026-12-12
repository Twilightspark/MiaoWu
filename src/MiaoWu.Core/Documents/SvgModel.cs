using System;
using System.Collections.Generic;
using System.Globalization;

namespace MiaoWu.Core.Documents
{
    /// <summary>SVG 路径段类型。</summary>
    public enum SvgPathCommandKind
    {
        MoveTo,
        LineTo,
        CubicBezier,
        QuadraticBezier,
        Close
    }

    /// <summary>
    /// 归一化后的形状类型。矩形、圆、椭圆、直线、折线与多边形都会转成
    /// <see cref="SvgShape.Path"/> 命令列表，本枚举只用于诊断与统计。
    /// </summary>
    public enum SvgShapeKind
    {
        Rect,
        Circle,
        Ellipse,
        Line,
        Polyline,
        Polygon,
        Path
    }

    /// <summary>画刷类型。</summary>
    public enum SvgPaintKind
    {
        /// <summary>不绘制（<c>none</c>）。</summary>
        None,

        /// <summary>纯色，颜色分量见 <see cref="SvgPaint.R"/> 等。</summary>
        Color,

        /// <summary>暂不支持的画刷（如 <c>url(#gradient)</c>），渲染方可回退为中性灰。</summary>
        Unsupported
    }

    /// <summary>
    /// 平面坐标点。Core 不引用 WPF / WindowsBase，因此这里用自带的轻量结构体
    /// 替代 <c>System.Windows.Point</c>。
    /// </summary>
    public struct SvgPoint
    {
        /// <summary>创建一个坐标点。</summary>
        public SvgPoint(double x, double y)
        {
            X = x;
            Y = y;
        }

        /// <summary>横坐标。</summary>
        public readonly double X;

        /// <summary>纵坐标。</summary>
        public readonly double Y;

        /// <summary>返回便于日志阅读的坐标文本。</summary>
        public override string ToString()
        {
            return string.Format(CultureInfo.InvariantCulture, "({0}, {1})", X, Y);
        }
    }

    /// <summary>
    /// SVG 2D 仿射矩阵，对应 <c>matrix(a,b,c,d,e,f)</c>：
    /// <c>x' = a*x + c*y + e</c>，<c>y' = b*x + d*y + f</c>。
    /// 实例不可变，可安全地在多个节点间共享。
    /// </summary>
    public sealed class SvgMatrix
    {
        /// <summary>单位矩阵。</summary>
        public static readonly SvgMatrix Identity = new SvgMatrix(1, 0, 0, 1, 0, 0);

        private readonly double _a;
        private readonly double _b;
        private readonly double _c;
        private readonly double _d;
        private readonly double _e;
        private readonly double _f;

        /// <summary>按 SVG 的 a、b、c、d、e、f 六个分量创建矩阵。</summary>
        public SvgMatrix(double a, double b, double c, double d, double e, double f)
        {
            _a = a;
            _b = b;
            _c = c;
            _d = d;
            _e = e;
            _f = f;
        }

        /// <summary>矩阵分量 a（x 轴缩放）。</summary>
        public double A
        {
            get { return _a; }
        }

        /// <summary>矩阵分量 b（y 方向切变）。</summary>
        public double B
        {
            get { return _b; }
        }

        /// <summary>矩阵分量 c（x 方向切变）。</summary>
        public double C
        {
            get { return _c; }
        }

        /// <summary>矩阵分量 d（y 轴缩放）。</summary>
        public double D
        {
            get { return _d; }
        }

        /// <summary>矩阵分量 e（x 方向平移）。</summary>
        public double E
        {
            get { return _e; }
        }

        /// <summary>矩阵分量 f（y 方向平移）。</summary>
        public double F
        {
            get { return _f; }
        }

        /// <summary>是否为单位矩阵。</summary>
        public bool IsIdentity
        {
            get
            {
                return _a == 1 && _b == 0 && _c == 0 && _d == 1 && _e == 0 && _f == 0;
            }
        }

        /// <summary>
        /// 矩阵乘法（<c>this × other</c>）。返回结果先应用 <paramref name="other"/>，
        /// 再应用当前矩阵，与 SVG 变换列表“从左到右相乘”的写法一致。
        /// </summary>
        public SvgMatrix Multiply(SvgMatrix other)
        {
            if (other == null)
            {
                throw new ArgumentNullException("other");
            }

            return new SvgMatrix(
                _a * other._a + _c * other._b,
                _b * other._a + _d * other._b,
                _a * other._c + _c * other._d,
                _b * other._c + _d * other._d,
                _a * other._e + _c * other._f + _e,
                _b * other._e + _d * other._f + _f);
        }

        /// <summary>对坐标点应用当前矩阵。</summary>
        public SvgPoint Transform(SvgPoint point)
        {
            return new SvgPoint(
                _a * point.X + _c * point.Y + _e,
                _b * point.X + _d * point.Y + _f);
        }

        /// <summary>返回便于日志阅读的矩阵文本。</summary>
        public override string ToString()
        {
            return string.Format(
                CultureInfo.InvariantCulture,
                "matrix({0},{1},{2},{3},{4},{5})",
                _a,
                _b,
                _c,
                _d,
                _e,
                _f);
        }
    }

    /// <summary>
    /// 一段归一化路径。各类型的 <see cref="Points"/> 含义：
    /// MoveTo / LineTo 为终点 1 个点；CubicBezier 为控制点 1、控制点 2、终点；
    /// QuadraticBezier 为控制点、终点；Close 没有点。
    /// </summary>
    public sealed class SvgPathCommand
    {
        private static readonly SvgPoint[] NoPoints = new SvgPoint[0];
        private readonly SvgPoint[] _points;

        /// <summary>创建一段路径。</summary>
        public SvgPathCommand(SvgPathCommandKind kind, params SvgPoint[] points)
        {
            Kind = kind;
            if (points == null || points.Length == 0)
            {
                _points = NoPoints;
            }
            else
            {
                _points = new SvgPoint[points.Length];
                Array.Copy(points, _points, points.Length);
            }
        }

        /// <summary>路径段类型。</summary>
        public SvgPathCommandKind Kind { get; private set; }

        /// <summary>本段携带的坐标点（按类型不同数量不同，见类型说明）。</summary>
        public IReadOnlyList<SvgPoint> Points
        {
            get { return _points; }
        }
    }

    /// <summary>
    /// 画刷。纯色用 <see cref="Kind"/> = <see cref="SvgPaintKind.Color"/> 加 RGBA 分量表示；
    /// <c>none</c> 与暂不支持的 <c>url(...)</c> 用另外两个枚举值表示。
    /// </summary>
    public sealed class SvgPaint
    {
        private static readonly SvgPaint NoneValue = new SvgPaint(SvgPaintKind.None, 0, 0, 0, 0, "none");

        private SvgPaint(SvgPaintKind kind, int r, int g, int b, int a, string raw)
        {
            Kind = kind;
            R = r;
            G = g;
            B = b;
            A = a;
            Raw = raw ?? string.Empty;
        }

        /// <summary>不绘制。</summary>
        public static SvgPaint None
        {
            get { return NoneValue; }
        }

        /// <summary>画刷类型。</summary>
        public SvgPaintKind Kind { get; private set; }

        /// <summary>红色分量，0–255。</summary>
        public int R { get; private set; }

        /// <summary>绿色分量，0–255。</summary>
        public int G { get; private set; }

        /// <summary>蓝色分量，0–255。</summary>
        public int B { get; private set; }

        /// <summary>透明度分量，0–255。</summary>
        public int A { get; private set; }

        /// <summary>原始属性文本，便于诊断与日志。</summary>
        public string Raw { get; private set; }

        /// <summary>创建一个纯色画刷。</summary>
        public static SvgPaint FromColor(int r, int g, int b, int a, string raw)
        {
            return new SvgPaint(
                SvgPaintKind.Color,
                ClampComponent(r),
                ClampComponent(g),
                ClampComponent(b),
                ClampComponent(a),
                raw);
        }

        /// <summary>创建一个暂不支持的画刷，保留原始文本供渲染方回退。</summary>
        public static SvgPaint Unsupported(string raw)
        {
            return new SvgPaint(SvgPaintKind.Unsupported, 0, 0, 0, 0, raw);
        }

        /// <summary>返回便于日志阅读的画刷文本。</summary>
        public override string ToString()
        {
            if (Kind == SvgPaintKind.None)
            {
                return "none";
            }

            if (Kind == SvgPaintKind.Unsupported)
            {
                return Raw;
            }

            return string.Format(
                CultureInfo.InvariantCulture,
                "rgba({0},{1},{2},{3})",
                R,
                G,
                B,
                A);
        }

        private static int ClampComponent(int value)
        {
            if (value < 0)
            {
                return 0;
            }

            if (value > 255)
            {
                return 255;
            }

            return value;
        }
    }

    /// <summary>
    /// SVG 节点基类。<see cref="Transform"/> 是相对父节点的局部变换，
    /// 渲染时按“根 → 组 → 形状”的顺序依次相乘，最后再乘
    /// <see cref="SvgDocument.ViewBoxTransform"/>。
    /// </summary>
    public abstract class SvgNode
    {
        /// <summary>初始化节点的默认绘制属性。</summary>
        protected SvgNode()
        {
            Transform = SvgMatrix.Identity;
            Fill = SvgPaint.None;
            Stroke = SvgPaint.None;
            StrokeWidth = 1;
            Opacity = 1;
            FillOpacity = 1;
            StrokeOpacity = 1;
            IsVisible = true;
        }

        /// <summary>相对父节点的局部变换。</summary>
        public SvgMatrix Transform { get; internal set; }

        /// <summary>填充画刷（继承自父组，默认黑色）。</summary>
        public SvgPaint Fill { get; internal set; }

        /// <summary>描边画刷（继承自父组，默认 none）。</summary>
        public SvgPaint Stroke { get; internal set; }

        /// <summary>描边宽度，默认 1。</summary>
        public double StrokeWidth { get; internal set; }

        /// <summary>整体不透明度，0–1。组的不透明度作用于整组合成结果。</summary>
        public double Opacity { get; internal set; }

        /// <summary>填充不透明度，0–1。</summary>
        public double FillOpacity { get; internal set; }

        /// <summary>描边不透明度，0–1。</summary>
        public double StrokeOpacity { get; internal set; }

        /// <summary>是否应绘制。由 <c>display</c> / <c>visibility</c> 及祖先状态共同决定。</summary>
        public bool IsVisible { get; internal set; }
    }

    /// <summary>容器组。<see cref="Children"/> 顺序与文档顺序一致。</summary>
    public sealed class SvgGroup : SvgNode
    {
        private readonly List<SvgNode> _children = new List<SvgNode>();

        /// <summary>子节点集合，只读。</summary>
        public IReadOnlyList<SvgNode> Children
        {
            get { return _children; }
        }

        internal void Add(SvgNode child)
        {
            if (child != null)
            {
                _children.Add(child);
            }
        }
    }

    /// <summary>
    /// 归一化形状。<see cref="Path"/> 是渲染的唯一权威数据；<see cref="X"/>、
    /// <see cref="Y"/>、<see cref="Width"/>、<see cref="Height"/> 是局部坐标下的
    /// 轴对齐包围盒（Path 含控制点，属于近似诊断值），<see cref="RX"/> /
    /// <see cref="RY"/> 保留原始圆角或半径。
    /// </summary>
    public sealed class SvgShape : SvgNode
    {
        private readonly List<SvgPathCommand> _path = new List<SvgPathCommand>();
        private readonly List<SvgPoint> _points = new List<SvgPoint>();

        /// <summary>创建一个指定类型的形状。</summary>
        public SvgShape(SvgShapeKind kind)
        {
            Kind = kind;
        }

        /// <summary>原始形状类型，仅用于诊断；渲染请使用 <see cref="Path"/>。</summary>
        public SvgShapeKind Kind { get; private set; }

        /// <summary>归一化后的路径命令。</summary>
        public IReadOnlyList<SvgPathCommand> Path
        {
            get { return _path; }
        }

        /// <summary>局部坐标包围盒左边界（Path 形状含控制点，为近似值）。</summary>
        public double X { get; internal set; }

        /// <summary>局部坐标包围盒上边界。</summary>
        public double Y { get; internal set; }

        /// <summary>局部坐标包围盒宽度。</summary>
        public double Width { get; internal set; }

        /// <summary>局部坐标包围盒高度。</summary>
        public double Height { get; internal set; }

        /// <summary>矩形圆角或圆 / 椭圆的 x 半径。</summary>
        public double RX { get; internal set; }

        /// <summary>矩形圆角或圆 / 椭圆的 y 半径。</summary>
        public double RY { get; internal set; }

        /// <summary>折线 / 多边形 / 直线解析出的原始顶点（其他形状为空）。</summary>
        public IReadOnlyList<SvgPoint> Points
        {
            get { return _points; }
        }

        /// <summary>是否使用 even-odd 填充规则。</summary>
        public bool FillRuleEvenOdd { get; internal set; }

        internal void AddCommand(SvgPathCommand command)
        {
            if (command != null)
            {
                _path.Add(command);
            }
        }

        internal void AddPoint(SvgPoint point)
        {
            _points.Add(point);
        }
    }

    /// <summary>
    /// 解析后的 SVG 文档。<see cref="Width"/> / <see cref="Height"/> 是视口尺寸，
    /// <see cref="ViewBoxTransform"/> 把用户坐标映射到视口坐标，
    /// <see cref="Warnings"/> 记录所有“能继续解析但已降级”的情况。
    /// </summary>
    public sealed class SvgDocument
    {
        private readonly List<SvgNode> _nodes = new List<SvgNode>();
        private readonly List<string> _warnings = new List<string>();

        /// <summary>创建一个空文档。</summary>
        public SvgDocument()
        {
            ViewBoxTransform = SvgMatrix.Identity;
        }

        /// <summary>视口宽度（像素）。</summary>
        public double Width { get; internal set; }

        /// <summary>视口高度（像素）。</summary>
        public double Height { get; internal set; }

        /// <summary>viewBox 到视口的变换；没有 viewBox 时为单位矩阵。</summary>
        public SvgMatrix ViewBoxTransform { get; internal set; }

        /// <summary>根级节点。</summary>
        public IReadOnlyList<SvgNode> Nodes
        {
            get { return _nodes; }
        }

        /// <summary>解析过程中产生的告警，按出现顺序排列。</summary>
        public IReadOnlyList<string> Warnings
        {
            get { return _warnings; }
        }

        internal void AddNode(SvgNode node)
        {
            if (node != null)
            {
                _nodes.Add(node);
            }
        }

        internal void AddWarning(string warning)
        {
            if (!string.IsNullOrEmpty(warning))
            {
                _warnings.Add(warning);
            }
        }
    }
}
