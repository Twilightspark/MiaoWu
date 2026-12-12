using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace MiaoWu.App.Controls
{
    /// <summary>
    /// 编辑器的行号槽：按“每段固定行高、不做软换行”的约定直接绘制可见行号，
    /// 不建控件树。滚动位置与内衬由 <c>CodeEditorView</c> 回写。
    /// </summary>
    public sealed class LineNumberGutter : FrameworkElement
    {
        public static readonly DependencyProperty LineCountProperty = DependencyProperty.Register(
            "LineCount",
            typeof(int),
            typeof(LineNumberGutter),
            new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty LineHeightProperty = DependencyProperty.Register(
            "LineHeight",
            typeof(double),
            typeof(LineNumberGutter),
            new FrameworkPropertyMetadata(20.0, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty VerticalOffsetProperty = DependencyProperty.Register(
            "VerticalOffset",
            typeof(double),
            typeof(LineNumberGutter),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty TopPaddingProperty = DependencyProperty.Register(
            "TopPadding",
            typeof(double),
            typeof(LineNumberGutter),
            new FrameworkPropertyMetadata(8.0, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty TextBrushProperty = DependencyProperty.Register(
            "TextBrush",
            typeof(Brush),
            typeof(LineNumberGutter),
            new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty FontFamilyProperty = DependencyProperty.Register(
            "FontFamily",
            typeof(FontFamily),
            typeof(LineNumberGutter),
            new FrameworkPropertyMetadata(
                new FontFamily("Consolas"),
                FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.Inherits));

        public static readonly DependencyProperty FontSizeProperty = DependencyProperty.Register(
            "FontSize",
            typeof(double),
            typeof(LineNumberGutter),
            new FrameworkPropertyMetadata(
                12.0,
                FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.Inherits));

        private const double TextMargin = 8;

        public int LineCount
        {
            get { return (int)GetValue(LineCountProperty); }
            set { SetValue(LineCountProperty, value); }
        }

        public double LineHeight
        {
            get { return (double)GetValue(LineHeightProperty); }
            set { SetValue(LineHeightProperty, value); }
        }

        public double VerticalOffset
        {
            get { return (double)GetValue(VerticalOffsetProperty); }
            set { SetValue(VerticalOffsetProperty, value); }
        }

        public double TopPadding
        {
            get { return (double)GetValue(TopPaddingProperty); }
            set { SetValue(TopPaddingProperty, value); }
        }

        public Brush TextBrush
        {
            get { return (Brush)GetValue(TextBrushProperty); }
            set { SetValue(TextBrushProperty, value); }
        }

        public FontFamily FontFamily
        {
            get { return (FontFamily)GetValue(FontFamilyProperty); }
            set { SetValue(FontFamilyProperty, value); }
        }

        public double FontSize
        {
            get { return (double)GetValue(FontSizeProperty); }
            set { SetValue(FontSizeProperty, value); }
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            base.OnRender(drawingContext);

            double lineHeight = LineHeight;
            if (drawingContext == null || lineHeight <= 0 || ActualHeight <= 0 || ActualWidth <= 0)
            {
                return;
            }

            int count = Math.Max(LineCount, 1);
            double offset = VerticalOffset < 0 ? 0 : VerticalOffset;
            int first = (int)Math.Floor(Math.Max(0, offset - TopPadding) / lineHeight);
            int last = (int)Math.Ceiling((offset + ActualHeight - TopPadding) / lineHeight) + 1;
            if (first < 0)
            {
                first = 0;
            }

            if (last > count - 1)
            {
                last = count - 1;
            }

            double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var typeface = new Typeface(
                FontFamily,
                FontStyles.Normal,
                FontWeights.Normal,
                FontStretches.Normal);
            Brush brush = TextBrush;
            for (int index = first; index <= last; index++)
            {
                double top = TopPadding + index * lineHeight - offset;
                if (top > ActualHeight)
                {
                    break;
                }

                if (top + lineHeight < 0)
                {
                    continue;
                }

                var text = new FormattedText(
                    (index + 1).ToString(CultureInfo.InvariantCulture),
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    typeface,
                    FontSize,
                    brush,
                    pixelsPerDip);
                drawingContext.DrawText(
                    text,
                    new Point(ActualWidth - TextMargin - text.Width, top + (lineHeight - text.Height) / 2));
            }
        }
    }
}
