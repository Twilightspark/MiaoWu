using System;

namespace MiaoWu.Core.Layout
{
    /// <summary>
    /// 三栏布局的尺寸约束。数值来自 docs/02-ui-design.md 第 4 节。
    /// </summary>
    public sealed class PaneMetrics
    {
        /// <summary>
        /// 左栏固定 280：会话标题、状态点与工作区名仍要能在一行里放下，但不再提供
        /// 分隔条拖动；窗口缩放时也不压缩左栏，省出的宽度全部给中栏。
        /// </summary>
        public double LeftWidth { get; set; } = 280;

        public double RightMin { get; set; } = 384;

        public double RightMax { get; set; } = 640;

        public double RightDefault { get; set; } = 580;

        public double MiddleMin { get; set; } = 480;

        public double Splitter { get; set; } = 4;

        /// <summary>三栏内容设计的最小高度，窗口高度不得低于该值。</summary>
        public double MinimumHeight { get; set; } = 760;

        /// <summary>
        /// 设计基准窗口宽度：1440 时左栏 280、右栏 580、中栏 572；
        /// 扣除卡片留白后中/右实际各约 580。
        /// </summary>
        public double ReferenceWidth { get; set; } = 1440;
    }

    /// <summary>
    /// 一次布局计算的结果，单位为设备无关像素（DIP）。
    /// </summary>
    public struct PaneLayout
    {
        public PaneLayout(double left, double middle, double right, bool degraded)
        {
            Left = left;
            Middle = middle;
            Right = right;
            Degraded = degraded;
        }

        public double Left { get; }

        public double Middle { get; }

        public double Right { get; }

        /// <summary>窗口窄于该布局能支持的最小宽度时为 true。</summary>
        public bool Degraded { get; }
    }

    /// <summary>
    /// 三栏宽度策略：
    /// 1. 以 1440 为设计基准；
    /// 2. 左栏固定 280，不参与拖动，也不随窗口缩放变化；
    /// 3. 窗口变窄时只压缩右栏（到 384），中栏保底 480；
    /// 4. 折叠右栏时右栏为 0，省出的宽度全部给中栏；
    /// 5. 右栏仍可由用户拖动，以新的 preferred 宽度为准。
    /// </summary>
    public sealed class PaneLayoutPolicy
    {
        private readonly PaneMetrics _metrics;

        public PaneLayoutPolicy(PaneMetrics metrics)
        {
            _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
            RightPreferred = metrics.RightDefault;
        }

        /// <summary>左栏宽度恒为固定值；保留该属性用于设置落盘与快照。</summary>
        public double LeftPreferred
        {
            get { return _metrics.LeftWidth; }
        }

        public double RightPreferred { get; private set; }

        /// <summary>中 / 右之间的分隔条宽度。</summary>
        public double SplitterWidth
        {
            get { return _metrics.Splitter; }
        }

        /// <summary>
        /// 三栏展开时内容区的最小宽度：固定左栏、中栏、右栏的最小宽度加两条分隔条。
        /// 窗口最小宽度由这个值决定，不再单独写死。
        /// </summary>
        public double MinimumWindowWidth
        {
            get
            {
                return _metrics.LeftWidth
                    + _metrics.MiddleMin
                    + _metrics.RightMin
                    + (_metrics.Splitter * 2);
            }
        }

        /// <summary>三栏内容设计的最小高度。</summary>
        public double MinimumWindowHeight
        {
            get { return _metrics.MinimumHeight; }
        }

        public PaneLayout Compute(double windowWidth, bool rightCollapsed)
        {
            if (windowWidth <= 0)
            {
                windowWidth = _metrics.ReferenceWidth;
            }

            double left = _metrics.LeftWidth;
            double right = rightCollapsed
                ? 0
                : Clamp(RightPreferred, _metrics.RightMin, _metrics.RightMax);

            double middle = windowWidth - left - right - (_metrics.Splitter * 2);

            // 中栏保底 480：只有中栏真的不够宽时才继续压右栏；左栏固定，不再参与让位。
            if (!rightCollapsed && middle < _metrics.MiddleMin)
            {
                double needed = _metrics.MiddleMin - middle;
                double rightRoom = Math.Max(0, right - _metrics.RightMin);
                right -= Math.Min(needed, rightRoom);
                middle = windowWidth - left - right - (_metrics.Splitter * 2);
            }

            if (middle < 0)
            {
                middle = 0;
            }

            return new PaneLayout(
                left,
                middle,
                right,
                middle < _metrics.MiddleMin);
        }

        /// <summary>右栏宽度偏好；左栏固定，不接受宽度参数。</summary>
        public void SetPreferred(double right)
        {
            RightPreferred = Clamp(right, _metrics.RightMin, _metrics.RightMax);
        }

        /// <summary>当前窗口宽度下右栏允许的最大值（保证中栏不低于 480）。</summary>
        public double GetRightMaximum(double windowWidth)
        {
            double available = windowWidth
                - _metrics.LeftWidth
                - (_metrics.Splitter * 2)
                - _metrics.MiddleMin;
            return Math.Max(_metrics.RightMin, Math.Min(_metrics.RightMax, available));
        }

        private static double Clamp(double value, double minimum, double maximum)
        {
            if (value < minimum)
            {
                return minimum;
            }

            if (value > maximum)
            {
                return maximum;
            }

            return value;
        }
    }
}
