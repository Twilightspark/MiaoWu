using System;
using System.Windows;
using System.Windows.Media;
using MiaoWu.Core.Documents;

namespace MiaoWu.App.Controls
{
    /// <summary>
    /// SVG 矢量渲染：把 <see cref="SvgDocument"/> 的节点树画到 DrawingContext。
    /// 只画填充 / 描边 / 透明度 / 变换；渐变、文字、滤镜等不支持的部分由解析器标成降级色。
    /// 属性按“父节点 × 本节点变换”累积，因此形状坐标保持解析时的局部用户坐标。
    /// </summary>
    public sealed class SvgRenderView : FrameworkElement
    {
        public static readonly DependencyProperty DocumentProperty = DependencyProperty.Register(
            "Document",
            typeof(SvgDocument),
            typeof(SvgRenderView),
            new FrameworkPropertyMetadata(
                null,
                FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

        /// <summary>显示倍率：只影响绘制，不参与测量（宿主按缩放后的尺寸给宽高）。</summary>
        public static readonly DependencyProperty ZoomProperty = DependencyProperty.Register(
            "Zoom",
            typeof(double),
            typeof(SvgRenderView),
            new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsRender));

        private static readonly Brush FallbackFill = CreateBrush(0x9B, 0xA5, 0xB4, 0xB0);

        public SvgDocument Document
        {
            get { return (SvgDocument)GetValue(DocumentProperty); }
            set { SetValue(DocumentProperty, value); }
        }

        public double Zoom
        {
            get { return (double)GetValue(ZoomProperty); }
            set { SetValue(ZoomProperty, value); }
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            SvgDocument document = Document;
            if (document == null)
            {
                return new Size(0, 0);
            }

            return new Size(
                double.IsNaN(document.Width) || document.Width <= 0 ? 300 : document.Width,
                double.IsNaN(document.Height) || document.Height <= 0 ? 150 : document.Height);
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            base.OnRender(drawingContext);
            SvgDocument document = Document;
            if (drawingContext == null || document == null)
            {
                return;
            }

            double zoom = Zoom;
            if (double.IsNaN(zoom) || zoom <= 0)
            {
                zoom = 1.0;
            }

            if (Math.Abs(zoom - 1.0) > 0.0001)
            {
                drawingContext.PushTransform(new ScaleTransform(zoom, zoom));
            }

            foreach (SvgNode node in document.Nodes)
            {
                DrawNode(drawingContext, node, document.ViewBoxTransform);
            }

            if (Math.Abs(zoom - 1.0) > 0.0001)
            {
                drawingContext.Pop();
            }
        }

        private void DrawNode(DrawingContext context, SvgNode node, SvgMatrix parent)
        {
            if (node == null || !node.IsVisible)
            {
                return;
            }

            SvgMatrix matrix = parent.Multiply(node.Transform);
            if (node is SvgGroup)
            {
                var group = (SvgGroup)node;
                bool hasOpacity = node.Opacity < 0.999;
                if (hasOpacity)
                {
                    context.PushOpacity(node.Opacity);
                }

                foreach (SvgNode child in group.Children)
                {
                    DrawNode(context, child, matrix);
                }

                if (hasOpacity)
                {
                    context.Pop();
                }

                return;
            }

            var shape = node as SvgShape;
            if (shape == null)
            {
                return;
            }

            Geometry geometry = BuildGeometry(shape);
            if (geometry == null)
            {
                return;
            }

            Brush fill = CreateFill(node.Fill, node.FillOpacity);
            Pen pen = CreatePen(node.Stroke, node.StrokeWidth, node.StrokeOpacity);
            if (fill == null && pen == null)
            {
                return;
            }

            bool hasLayerOpacity = node.Opacity < 0.999;
            if (hasLayerOpacity)
            {
                context.PushOpacity(node.Opacity);
            }

            context.PushTransform(new MatrixTransform(matrix.A, matrix.B, matrix.C, matrix.D, matrix.E, matrix.F));
            context.DrawGeometry(fill, pen, geometry);
            context.Pop();

            if (hasLayerOpacity)
            {
                context.Pop();
            }
        }

        private static Geometry BuildGeometry(SvgShape shape)
        {
            var geometry = new StreamGeometry
            {
                FillRule = shape.FillRuleEvenOdd ? FillRule.EvenOdd : FillRule.Nonzero
            };

            using (StreamGeometryContext context = geometry.Open())
            {
                bool figureOpen = false;
                foreach (SvgPathCommand command in shape.Path)
                {
                    switch (command.Kind)
                    {
                        case SvgPathCommandKind.MoveTo:
                            if (command.Points.Count > 0)
                            {
                                if (figureOpen)
                                {
                                    context.Close();
                                }

                                context.BeginFigure(ToPoint(command.Points[0]), true, true);
                                figureOpen = true;
                            }

                            break;
                        case SvgPathCommandKind.LineTo:
                            if (figureOpen && command.Points.Count > 0)
                            {
                                context.LineTo(ToPoint(command.Points[0]), true, true);
                            }

                            break;
                        case SvgPathCommandKind.CubicBezier:
                            if (figureOpen && command.Points.Count >= 3)
                            {
                                context.BezierTo(
                                    ToPoint(command.Points[0]),
                                    ToPoint(command.Points[1]),
                                    ToPoint(command.Points[2]),
                                    true,
                                    true);
                            }

                            break;
                        case SvgPathCommandKind.QuadraticBezier:
                            if (figureOpen && command.Points.Count >= 2)
                            {
                                context.QuadraticBezierTo(
                                    ToPoint(command.Points[0]),
                                    ToPoint(command.Points[1]),
                                    true,
                                    true);
                            }

                            break;
                        case SvgPathCommandKind.Close:
                            if (figureOpen)
                            {
                                context.Close();
                                figureOpen = false;
                            }

                            break;
                    }
                }

                if (figureOpen)
                {
                    context.Close();
                }
            }

            geometry.Freeze();
            return geometry;
        }

        private static Point ToPoint(SvgPoint point)
        {
            return new Point(point.X, point.Y);
        }

        private static Brush CreateFill(SvgPaint paint, double opacity)
        {
            if (paint == null || paint.Kind == SvgPaintKind.None)
            {
                return null;
            }

            if (paint.Kind == SvgPaintKind.Unsupported)
            {
                return FallbackFill;
            }

            return CreateBrush(paint.R, paint.G, paint.B, (byte)Math.Round(255 * Clamp(opacity) * (paint.A / 255.0)));
        }

        private static Pen CreatePen(SvgPaint paint, double width, double opacity)
        {
            if (paint == null || paint.Kind == SvgPaintKind.None || width <= 0)
            {
                return null;
            }

            Brush brush = paint.Kind == SvgPaintKind.Unsupported
                ? FallbackFill
                : CreateBrush(paint.R, paint.G, paint.B, (byte)Math.Round(255 * Clamp(opacity) * (paint.A / 255.0)));
            var pen = new Pen(brush, width)
            {
                LineJoin = PenLineJoin.Round,
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            pen.Freeze();
            return pen;
        }

        private static Brush CreateBrush(int red, int green, int blue, byte alpha)
        {
            var brush = new SolidColorBrush(Color.FromArgb(alpha, (byte)red, (byte)green, (byte)blue));
            brush.Freeze();
            return brush;
        }

        private static double Clamp(double value)
        {
            if (double.IsNaN(value) || value < 0)
            {
                return 0;
            }

            return value > 1 ? 1 : value;
        }
    }
}
