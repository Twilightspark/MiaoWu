using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using MiaoWu.Core.RichContent;

namespace MiaoWu.App.Controls
{
    /// <summary>
    /// 回答里的图表：折线 / 柱状 / 饼图。用 <see cref="DrawingContext"/> 直接画，
    /// 宽度跟随消息内容列、高度固定，不依赖图表库；颜色取主题令牌，缺令牌时退回固定色。
    /// </summary>
    public sealed class ChartView : FrameworkElement
    {
        public static readonly DependencyProperty SpecProperty = DependencyProperty.Register(
            "Spec",
            typeof(ChartSpec),
            typeof(ChartView),
            new FrameworkPropertyMetadata(
                null,
                FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

        /// <summary>图例条高度（折线 / 柱状图的系列名）。</summary>
        private const double LegendHeight = 18;

        /// <summary>绘图区高度。</summary>
        private const double PlotHeight = 158;

        /// <summary>横轴标签区高度。</summary>
        private const double XLabelHeight = 22;

        private const double TopPadding = 2;

        /// <summary>左侧纵轴刻度文字的留白。</summary>
        private const double LeftGutter = 46;

        private const double RightGutter = 12;

        private const double TotalHeight = TopPadding + LegendHeight + PlotHeight + XLabelHeight;

        /// <summary>系列配色：品牌绿 / 钢蓝 / 辅助紫 / 琥珀 / 砖红 / 深绿。</summary>
        private static readonly string[] PaletteKeys =
        {
            "Brush.Accent",
            "Brush.Info",
            "Brush.Ai",
            "Brush.Warning",
            "Brush.Danger",
            "Brush.Success"
        };

        private static readonly Color[] FallbackColors =
        {
            Color.FromRgb(0x20, 0xC9, 0x82),
            Color.FromRgb(0x2E, 0x6A, 0x8E),
            Color.FromRgb(0x5A, 0x4B, 0xC4),
            Color.FromRgb(0x8A, 0x5A, 0x1F),
            Color.FromRgb(0xA3, 0x3A, 0x2B),
            Color.FromRgb(0x0B, 0x7A, 0x4D)
        };

        private static readonly Typeface TextTypeface = new Typeface(
            new FontFamily("Microsoft YaHei"),
            FontStyles.Normal,
            FontWeights.Normal,
            FontStretches.Normal);

        public ChartSpec Spec
        {
            get { return (ChartSpec)GetValue(SpecProperty); }
            set { SetValue(SpecProperty, value); }
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            double width = availableSize.Width;
            if (double.IsInfinity(width) || double.IsNaN(width) || width <= 0)
            {
                width = 560;
            }

            return new Size(width, TotalHeight);
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            base.OnRender(drawingContext);
            ChartSpec spec = Spec;
            if (spec == null || RenderSize.Width < 180 || RenderSize.Height < 60)
            {
                return;
            }

            if (spec.IsPie)
            {
                DrawPie(drawingContext, spec);
            }
            else
            {
                DrawSeriesChart(drawingContext, spec);
            }
        }

        private void DrawSeriesChart(DrawingContext dc, ChartSpec spec)
        {
            double left = LeftGutter;
            double right = Math.Max(left + 40, RenderSize.Width - RightGutter);
            double plotTop = TopPadding + LegendHeight;
            double plotBottom = plotTop + PlotHeight;
            double plotWidth = right - left;
            double slot = plotWidth / Math.Max(1, spec.Labels.Count);

            DrawLegend(dc, spec, left, TopPadding, right);

            double minValue = 0;
            double maxValue = 0;
            foreach (ChartSeries series in spec.Series)
            {
                foreach (double value in series.Values)
                {
                    if (value < minValue)
                    {
                        minValue = value;
                    }

                    if (value > maxValue)
                    {
                        maxValue = value;
                    }
                }
            }

            if (minValue == 0 && maxValue == 0)
            {
                maxValue = 1;
            }

            double niceMax = maxValue > 0 ? NiceCeil(maxValue) : 0;
            double niceMin = minValue < 0 ? -NiceCeil(-minValue) : 0;
            double span = Math.Max(1e-9, niceMax - niceMin);

            var zeroY = plotBottom;
            if (niceMin < 0 && niceMax > 0)
            {
                zeroY = plotBottom - ((0 - niceMin) / span) * PlotHeight;
            }

            Brush gridBrush = ResolveBrush("Brush.Line3", Color.FromArgb(0x33, 0x17, 0x22, 0x38));
            var gridPen = new Pen(gridBrush, 1);
            Brush labelBrush = ResolveBrush("Brush.Text3", Color.FromRgb(0x84, 0x91, 0xA5));

            const int TickCount = 4;
            for (int tick = 0; tick <= TickCount; tick++)
            {
                double value = niceMin + (span * tick / TickCount);
                double y = plotBottom - ((value - niceMin) / span) * PlotHeight;
                dc.DrawLine(gridPen, new Point(left, y), new Point(right, y));

                FormattedText label = MakeText(FormatTick(value, span / TickCount), 10.5, labelBrush);
                dc.DrawText(label, new Point(left - 6 - label.Width, y - (label.Height / 2)));
            }

            if (niceMin < 0)
            {
                var zeroPen = new Pen(ResolveBrush("Brush.Line2", Color.FromArgb(0x1F, 0x17, 0x22, 0x38)), 1);
                dc.DrawLine(zeroPen, new Point(left, zeroY), new Point(right, zeroY));
            }

            DrawCategoryLabels(dc, spec, left, plotBottom + 4, slot, labelBrush);

            double groupWidth = slot * 0.62;
            double barWidth = Math.Max(2, (groupWidth / Math.Max(1, spec.Series.Count)) - 2);

            for (int seriesIndex = 0; seriesIndex < spec.Series.Count; seriesIndex++)
            {
                ChartSeries series = spec.Series[seriesIndex];
                Brush brush = PaletteBrush(seriesIndex);

                if (spec.Kind == ChartKind.Bar)
                {
                    for (int index = 0; index < series.Values.Count; index++)
                    {
                        double value = series.Values[index];
                        double top = ValueToY(value, niceMin, span, plotBottom);
                        double baseline = ValueToY(Math.Max(niceMin, 0), niceMin, span, plotBottom);
                        double height = Math.Abs(baseline - top);
                        if (height < 1)
                        {
                            height = 1;
                        }

                        double x = left + (slot * index) + ((slot - groupWidth) / 2)
                            + (seriesIndex * (groupWidth / spec.Series.Count))
                            + 1;
                        dc.DrawRoundedRectangle(
                            brush,
                            null,
                            new Rect(x, Math.Min(top, baseline), barWidth, height),
                            2,
                            2);
                    }

                    continue;
                }

                var geometry = new StreamGeometry();
                using (StreamGeometryContext context = geometry.Open())
                {
                    for (int index = 0; index < series.Values.Count; index++)
                    {
                        double x = left + (slot * (index + 0.5));
                        double y = ValueToY(series.Values[index], niceMin, span, plotBottom);
                        var point = new Point(x, y);
                        if (index == 0)
                        {
                            context.BeginFigure(point, false, false);
                        }
                        else
                        {
                            context.LineTo(point, true, true);
                        }
                    }
                }

                geometry.Freeze();
                var pen = new Pen(brush, 1.6)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round,
                    LineJoin = PenLineJoin.Round
                };
                dc.DrawGeometry(null, pen, geometry);

                Brush paper = ResolveBrush("Brush.PaperSunken", Color.FromRgb(0xF2, 0xF4, 0xF7));
                var dotRing = new Pen(paper, 1);
                for (int index = 0; index < series.Values.Count; index++)
                {
                    double x = left + (slot * (index + 0.5));
                    double y = ValueToY(series.Values[index], niceMin, span, plotBottom);
                    dc.DrawEllipse(brush, null, new Point(x, y), 2.4, 2.4);
                    dc.DrawEllipse(null, dotRing, new Point(x, y), 3.6, 3.6);
                }
            }
        }

        private void DrawPie(DrawingContext dc, ChartSpec spec)
        {
            if (spec.Slices.Count == 0)
            {
                return;
            }

            double total = 0;
            foreach (ChartSlice slice in spec.Slices)
            {
                total += slice.Value;
            }

            if (total <= 0)
            {
                return;
            }

            double radius = Math.Min(74, Math.Min(RenderSize.Width * 0.3, (RenderSize.Height - 24) / 2));
            var center = new Point(LeftGutter + radius + 2, RenderSize.Height / 2);
            Brush paper = ResolveBrush("Brush.PaperSunken", Color.FromRgb(0xF2, 0xF4, 0xF7));
            var slicePen = new Pen(paper, 1);

            double angle = -90;
            for (int index = 0; index < spec.Slices.Count; index++)
            {
                ChartSlice slice = spec.Slices[index];
                double sweep = (slice.Value / total) * 360;
                if (sweep <= 0)
                {
                    continue;
                }

                Brush brush = PaletteBrush(index);
                if (spec.Slices.Count == 1)
                {
                    dc.DrawEllipse(brush, slicePen, center, radius, radius);
                    angle += sweep;
                    continue;
                }

                Point start = PointOnCircle(center, radius, angle);
                Point end = PointOnCircle(center, radius, angle + sweep);
                var geometry = new StreamGeometry();
                using (StreamGeometryContext context = geometry.Open())
                {
                    context.BeginFigure(center, true, true);
                    context.LineTo(start, true, false);
                    context.ArcTo(
                        end,
                        new Size(radius, radius),
                        0,
                        sweep > 180,
                        SweepDirection.Clockwise,
                        true,
                        false);
                }

                geometry.Freeze();
                dc.DrawGeometry(brush, slicePen, geometry);
                angle += sweep;
            }

            DrawPieLegend(dc, spec, total, center.X + radius + 26, center.Y);
        }

        private void DrawPieLegend(DrawingContext dc, ChartSpec spec, double total, double left, double centerY)
        {
            const double ItemHeight = 18;
            const double MinColumnWidth = 110;
            double available = Math.Max(MinColumnWidth, RenderSize.Width - left - 6);
            int columns = spec.Slices.Count > 10 && available >= (2 * MinColumnWidth) ? 2 : 1;
            int perColumn = (int)Math.Ceiling(spec.Slices.Count / (double)columns);
            double columnWidth = Math.Max(MinColumnWidth, Math.Min(168, available / columns));
            double top = centerY - ((perColumn * ItemHeight) / 2);
            Brush labelBrush = ResolveBrush("Brush.Text2", Color.FromRgb(0x4E, 0x5A, 0x6E));
            Brush percentBrush = ResolveBrush("Brush.Text3", Color.FromRgb(0x84, 0x91, 0xA5));

            for (int index = 0; index < spec.Slices.Count; index++)
            {
                ChartSlice slice = spec.Slices[index];
                int column = index / perColumn;
                int row = index % perColumn;
                double x = left + (column * columnWidth);
                double y = top + (row * ItemHeight);

                dc.DrawRoundedRectangle(
                    PaletteBrush(index),
                    null,
                    new Rect(x, y + 5, 8, 8),
                    2,
                    2);

                double percent = (slice.Value / total) * 100;
                string label = string.IsNullOrEmpty(slice.Label) ? "未命名" : slice.Label;
                FormattedText percentText = MakeText(
                    percent.ToString("0.#", CultureInfo.CurrentCulture) + "%",
                    10.5,
                    percentBrush);
                double percentX = x + columnWidth - 8 - percentText.Width;
                FormattedText text = MakeText(
                    label,
                    11.5,
                    labelBrush,
                    Math.Max(24, percentX - (x + 14) - 6));
                dc.DrawText(text, new Point(x + 14, y + 2));
                dc.DrawText(percentText, new Point(percentX, y + 3));
            }
        }

        private void DrawLegend(DrawingContext dc, ChartSpec spec, double left, double top, double right)
        {
            Brush labelBrush = ResolveBrush("Brush.Text2", Color.FromRgb(0x4E, 0x5A, 0x6E));
            double x = left;
            for (int index = 0; index < spec.Series.Count; index++)
            {
                ChartSeries series = spec.Series[index];
                string name = string.IsNullOrEmpty(series.Name) ? "系列 " + (index + 1) : series.Name;
                FormattedText text = MakeText(name, 11.5, labelBrush);
                if (x + 10 + text.Width > right)
                {
                    break;
                }

                dc.DrawRoundedRectangle(
                    PaletteBrush(index),
                    null,
                    new Rect(x, top + ((LegendHeight - 8) / 2), 8, 8),
                    2,
                    2);
                dc.DrawText(text, new Point(x + 12, top + ((LegendHeight - text.Height) / 2)));
                x += 12 + text.Width + 16;
            }
        }

        private void DrawCategoryLabels(
            DrawingContext dc,
            ChartSpec spec,
            double left,
            double top,
            double slot,
            Brush brush)
        {
            if (spec.Labels.Count == 0)
            {
                return;
            }

            int maxLabels = Math.Max(2, (int)((RenderSize.Width - LeftGutter - RightGutter) / 44));
            int stride = Math.Max(1, (int)Math.Ceiling(spec.Labels.Count / (double)Math.Max(1, maxLabels)));
            double maxWidth = Math.Max(24, (slot * stride) - 6);

            for (int index = 0; index < spec.Labels.Count; index += stride)
            {
                string label = spec.Labels[index];
                if (string.IsNullOrEmpty(label))
                {
                    continue;
                }

                FormattedText text = MakeText(label, 10.5, brush, maxWidth);
                double center = left + (slot * (index + 0.5));
                dc.DrawText(text, new Point(center - (text.Width / 2), top));
            }
        }

        private static double ValueToY(double value, double niceMin, double span, double plotBottom)
        {
            return plotBottom - ((value - niceMin) / span) * PlotHeight;
        }

        private static Point PointOnCircle(Point center, double radius, double angleDegrees)
        {
            double radians = angleDegrees * Math.PI / 180;
            return new Point(
                center.X + (radius * Math.Cos(radians)),
                center.Y + (radius * Math.Sin(radians)));
        }

        /// <summary>把最大值抬到 1 / 2 / 2.5 / 5 / 10 的整十倍，让刻度读起来是整数。</summary>
        private static double NiceCeil(double value)
        {
            if (value <= 0)
            {
                return 1;
            }

            double exponent = Math.Floor(Math.Log10(value));
            double scale = Math.Pow(10, exponent);
            double fraction = value / scale;
            double nice;
            if (fraction <= 1)
            {
                nice = 1;
            }
            else if (fraction <= 2)
            {
                nice = 2;
            }
            else if (fraction <= 2.5)
            {
                nice = 2.5;
            }
            else if (fraction <= 5)
            {
                nice = 5;
            }
            else
            {
                nice = 10;
            }

            return nice * scale;
        }

        private static string FormatTick(double value, double step)
        {
            if (Math.Abs(value) < 1e-9)
            {
                return "0";
            }

            // 大数压缩成“万 / 亿”，左侧刻度留白只有 46，避免长数字压到绘图区。
            double magnitude = Math.Abs(value);
            if (magnitude >= 1e8)
            {
                return (value / 1e8).ToString("0.#", CultureInfo.CurrentCulture) + "亿";
            }

            if (magnitude >= 1e4)
            {
                return (value / 1e4).ToString("0.#", CultureInfo.CurrentCulture) + "万";
            }

            if (step >= 1)
            {
                return value.ToString("N0", CultureInfo.CurrentCulture);
            }

            return value.ToString("0.##", CultureInfo.CurrentCulture);
        }

        private FormattedText MakeText(string text, double size, Brush brush, double maxWidth = 0)
        {
            var formatted = new FormattedText(
                text ?? string.Empty,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                TextTypeface,
                size,
                brush,
                VisualTreeHelper.GetDpi(this).PixelsPerDip);

            if (maxWidth > 0)
            {
                formatted.MaxTextWidth = maxWidth;
                formatted.MaxLineCount = 1;
                formatted.Trimming = TextTrimming.CharacterEllipsis;
            }

            return formatted;
        }

        private Brush PaletteBrush(int index)
        {
            int slot = ((index % FallbackColors.Length) + FallbackColors.Length) % FallbackColors.Length;
            Color fallback = FallbackColors[slot];
            if (index >= FallbackColors.Length)
            {
                // 超过 6 条时同色循环：后半段压到 65% 不透明度，仍能分辨相邻系列。
                return new SolidColorBrush(Color.FromArgb(0xB0, fallback.R, fallback.G, fallback.B));
            }

            return ResolveBrush(PaletteKeys[slot], fallback);
        }

        private Brush ResolveBrush(string key, Color fallback)
        {
            Brush found = key == null ? null : TryFindResource(key) as Brush;
            return found ?? new SolidColorBrush(fallback);
        }
    }
}
