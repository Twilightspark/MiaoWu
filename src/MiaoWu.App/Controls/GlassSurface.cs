using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MiaoWu.App.Services;
using MiaoWu.Core.Layout;

namespace MiaoWu.App.Controls
{
    /// <summary>
    /// 雾光材质的表面层级（docs/01 §7）。层级越高越实、越靠前；
    /// 内容层（消息、文档、diff、终端）永远不用玻璃。
    /// </summary>
    public enum GlassLevel
    {
        /// <summary>不画材质，只做透明容器。</summary>
        None = 0,

        /// <summary>导航层薄雾（55% 暖纸白），用于标签行等贴边控制条。</summary>
        Veil = 1,

        /// <summary>输入卡 / 浮起工具条（65%）。</summary>
        Glass = 2,

        /// <summary>菜单 / 审批 / 提问（85%）。</summary>
        Frost = 3,

        /// <summary>设置 / 引导（85% + 更大的圆角与更高层级）。</summary>
        Sheet = 4
    }

    /// <summary>
    /// 「功能主题色 v3」的基础表面控件：冷白 tint、顶部 1px 高光、1px 发丝边与可选层级边。
    /// </summary>
    /// <remarks>
    /// <para>只用 Border / 画刷，不使用 <c>DropShadowEffect</c> / <c>BlurEffect</c>：
    /// Win7 软件渲染下这类 Effect 会拖慢滚动与窗口缩放。</para>
    /// <para>tint 由 <see cref="MaterialModeService"/> 的当前档位决定：纸感档自动变成不透明纸面，
    /// 高对比 / 远程 / Tier 0 也会被服务降到纸感，控件本身不再判断系统能力。</para>
    /// </remarks>
    public sealed class GlassSurface : ContentControl
    {
        /// <summary>材质层级，默认 <see cref="GlassLevel.Glass"/>。</summary>
        public static readonly DependencyProperty LevelProperty = DependencyProperty.Register(
            nameof(Level),
            typeof(GlassLevel),
            typeof(GlassSurface),
            new FrameworkPropertyMetadata(GlassLevel.Glass, OnVisualPropertyChanged));

        /// <summary>tint 不透明度；负值表示按层级自动（见 <see cref="MaterialModes.TintOpacity"/>）。</summary>
        public static readonly DependencyProperty TintOpacityProperty = DependencyProperty.Register(
            nameof(TintOpacity),
            typeof(double),
            typeof(GlassSurface),
            new FrameworkPropertyMetadata(-1.0, OnVisualPropertyChanged));

        /// <summary>顶部 1px 高光的不透明度，默认 0.7。</summary>
        public static readonly DependencyProperty HighlightOpacityProperty = DependencyProperty.Register(
            nameof(HighlightOpacity),
            typeof(double),
            typeof(GlassSurface),
            new FrameworkPropertyMetadata(0.7, OnVisualPropertyChanged));

        /// <summary>表面圆角，默认 12。</summary>
        public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.Register(
            nameof(CornerRadius),
            typeof(CornerRadius),
            typeof(GlassSurface),
            new FrameworkPropertyMetadata(new CornerRadius(12), OnVisualPropertyChanged));

        /// <summary>层级 0 无外圈，1 发丝线，2 / 3 更深的外圈。只用 1px，不做投影。</summary>
        public static readonly DependencyProperty ElevationProperty = DependencyProperty.Register(
            nameof(Elevation),
            typeof(int),
            typeof(GlassSurface),
            new FrameworkPropertyMetadata(0, OnVisualPropertyChanged));

        /// <summary>
        /// 平地模式：内部只铺一层不透明纸面，不再画顶部高光、渐变、底部微暗或外圈。
        /// 用于输入卡这类“内容要绝对干净”的表面；<see cref="GlassLevel.None"/> 仍然是全透明。
        /// </summary>
        public static readonly DependencyProperty FlatProperty = DependencyProperty.Register(
            nameof(Flat),
            typeof(bool),
            typeof(GlassSurface),
            new FrameworkPropertyMetadata(false, OnVisualPropertyChanged));

        private Border _tint;
        private Border _shade;
        private Border _highlight;
        private Border _hairline;
        private Border _outer;

        static GlassSurface()
        {
            DefaultStyleKeyProperty.OverrideMetadata(
                typeof(GlassSurface),
                new FrameworkPropertyMetadata(typeof(GlassSurface)));
        }

        public GlassSurface()
        {
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        public GlassLevel Level
        {
            get { return (GlassLevel)GetValue(LevelProperty); }
            set { SetValue(LevelProperty, value); }
        }

        public double TintOpacity
        {
            get { return (double)GetValue(TintOpacityProperty); }
            set { SetValue(TintOpacityProperty, value); }
        }

        public double HighlightOpacity
        {
            get { return (double)GetValue(HighlightOpacityProperty); }
            set { SetValue(HighlightOpacityProperty, value); }
        }

        public CornerRadius CornerRadius
        {
            get { return (CornerRadius)GetValue(CornerRadiusProperty); }
            set { SetValue(CornerRadiusProperty, value); }
        }

        public int Elevation
        {
            get { return (int)GetValue(ElevationProperty); }
            set { SetValue(ElevationProperty, value); }
        }

        /// <summary>平地模式：不透明纸面 + 1px 发丝边，不画渐变与底部微暗。</summary>
        public bool Flat
        {
            get { return (bool)GetValue(FlatProperty); }
            set { SetValue(FlatProperty, value); }
        }

        /// <summary>当前实际 tint 不透明度（读屏 / 探针可用）。</summary>
        public double EffectiveTintOpacity
        {
            get
            {
                double requested = TintOpacity;
                return requested >= 0
                    ? Math.Max(0, Math.Min(1, requested))
                    : MaterialModeService.TintOpacity((int)Level);
            }
        }

        public override void OnApplyTemplate()
        {
            base.OnApplyTemplate();
            _tint = GetTemplateChild("PART_Tint") as Border;
            _shade = GetTemplateChild("PART_Shade") as Border;
            _highlight = GetTemplateChild("PART_Highlight") as Border;
            _hairline = GetTemplateChild("PART_Hairline") as Border;
            _outer = GetTemplateChild("PART_Outer") as Border;
            UpdateVisual();
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            MaterialModeService.Changed -= OnMaterialChanged;
            MaterialModeService.Changed += OnMaterialChanged;
            UpdateVisual();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            MaterialModeService.Changed -= OnMaterialChanged;
        }

        private void OnMaterialChanged(object sender, EventArgs e)
        {
            UpdateVisual();
        }

        private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            ((GlassSurface)d).UpdateVisual();
        }

        private void UpdateVisual()
        {
            if (_tint == null)
            {
                return;
            }

            if (Level == GlassLevel.None)
            {
                _tint.Background = Brushes.Transparent;
                if (_shade != null)
                {
                    _shade.Background = Brushes.Transparent;
                }
            }
            else if (Flat)
            {
                // 平地：不透明纸面。玻璃的渐变 / 底部微暗一律不画，避免下半截出现一条灰带。
                _tint.Background = (Brush)FindResource("Brush.Paper");
                if (_shade != null)
                {
                    _shade.Background = Brushes.Transparent;
                }
            }
            else
            {
                double opacity = EffectiveTintOpacity;
                Color tint = MaterialModeService.TintColor(opacity);
                _tint.Background = CreateSurfaceBrush(tint, MaterialModeService.IsTranslucent);
                if (_shade != null)
                {
                    _shade.Background = MaterialModeService.IsTranslucent
                        ? CreateShadeBrush()
                        : Brushes.Transparent;
                }
            }

            if (_highlight != null)
            {
                var edge = new SolidColorBrush(Color.FromArgb(
                    (byte)Math.Round(Math.Max(0, Math.Min(1, HighlightOpacity)) * 255),
                    0xFF,
                    0xFF,
                    0xFF));
                edge.Freeze();
                _highlight.Background = edge;
                _highlight.Visibility = Level == GlassLevel.None || Flat
                    ? Visibility.Collapsed
                    : Visibility.Visible;
            }

            if (_hairline != null)
            {
                _hairline.BorderBrush = MaterialModeService.IsTranslucent
                    ? (Brush)FindResource("Brush.HairlineStrong")
                    : (Brush)FindResource("Brush.Line2");
            }

            if (_outer != null)
            {
                _outer.BorderThickness = new Thickness(Flat ? 0 : (Elevation >= 1 ? 1 : 0));
                _outer.BorderBrush = Elevation >= 2
                    ? (Brush)FindResource("Brush.HairlineStrong")
                    : (Brush)FindResource("Brush.Hairline");
                _outer.CornerRadius = new CornerRadius(
                    CornerRadius.TopLeft + (Elevation >= 1 ? 1 : 0),
                    CornerRadius.TopRight + (Elevation >= 1 ? 1 : 0),
                    CornerRadius.BottomRight + (Elevation >= 1 ? 1 : 0),
                    CornerRadius.BottomLeft + (Elevation >= 1 ? 1 : 0));
            }
        }

        private static Brush CreateSurfaceBrush(Color tint, bool translucent)
        {
            if (!translucent)
            {
                var solid = new SolidColorBrush(tint);
                solid.Freeze();
                return solid;
            }

            var brush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1)
            };
            brush.GradientStops.Add(new GradientStop(tint, 0));
            brush.GradientStops.Add(new GradientStop(tint, 0.72));
            // 底部 6% 冷墨压一层，让玻璃有“厚”的感觉，但不动文字对比度。
            brush.GradientStops.Add(new GradientStop(
                Color.FromArgb(tint.A, (byte)(tint.R * 0.965), (byte)(tint.G * 0.965), (byte)(tint.B * 0.955)),
                1));
            brush.Freeze();
            return brush;
        }

        private static Brush CreateShadeBrush()
        {
            var brush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1)
            };
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0x17, 0x23, 0x38), 0));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0x17, 0x23, 0x38), 0.75));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0x0A, 0x17, 0x23, 0x38), 1));
            brush.Freeze();
            return brush;
        }
    }
}
