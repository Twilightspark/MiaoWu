using System;
using System.IO;
using System.Linq;
using System.Text;
using MiaoWu.Core.Documents;
using Xunit;

namespace MiaoWu.Tests
{
    public sealed class SvgReaderTests
    {
        [Fact]
        public void RectWithViewBoxAndFillIsParsed()
        {
            const string svg =
                "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"200\" height=\"100\" " +
                "viewBox=\"0 0 100 100\">" +
                "<rect x=\"10\" y=\"20\" width=\"30\" height=\"40\" fill=\"#ff0000\"/>" +
                "</svg>";

            SvgDocument document = SvgReader.Load(svg);

            Assert.Equal(200, document.Width);
            Assert.Equal(100, document.Height);
            Assert.Empty(document.Warnings);

            SvgShape rect = Assert.IsType<SvgShape>(Assert.Single(document.Nodes));
            Assert.Equal(SvgShapeKind.Rect, rect.Kind);
            Assert.Equal(10, rect.X);
            Assert.Equal(20, rect.Y);
            Assert.Equal(30, rect.Width);
            Assert.Equal(40, rect.Height);
            Assert.Equal(SvgPaintKind.Color, rect.Fill.Kind);
            Assert.Equal(255, rect.Fill.R);
            Assert.Equal(0, rect.Fill.G);
            Assert.Equal(0, rect.Fill.B);
            Assert.Equal(255, rect.Fill.A);
            Assert.Equal(5, rect.Path.Count);

            // 默认 xMidYMid meet：100x100 viewBox 放进 200x100 视口，水平居中。
            SvgPoint topLeft = document.ViewBoxTransform.Transform(new SvgPoint(0, 0));
            SvgPoint bottomRight = document.ViewBoxTransform.Transform(new SvgPoint(100, 100));
            Assert.Equal(50, topLeft.X, 6);
            Assert.Equal(0, topLeft.Y, 6);
            Assert.Equal(150, bottomRight.X, 6);
            Assert.Equal(100, bottomRight.Y, 6);
        }

        [Fact]
        public void NestedGroupTransformsComposeInListedOrder()
        {
            const string nested =
                "<svg width=\"200\" height=\"200\">" +
                "<g transform=\"translate(10,20)\">" +
                "<g transform=\"scale(2)\">" +
                "<rect width=\"5\" height=\"5\"/>" +
                "</g>" +
                "</g>" +
                "</svg>";

            SvgDocument document = SvgReader.Load(nested);
            SvgGroup outer = Assert.IsType<SvgGroup>(Assert.Single(document.Nodes));
            SvgGroup inner = Assert.IsType<SvgGroup>(Assert.Single(outer.Children));
            Assert.IsType<SvgShape>(Assert.Single(inner.Children));

            SvgPoint nestedPoint = outer.Transform
                .Multiply(inner.Transform)
                .Transform(new SvgPoint(1, 1));
            Assert.Equal(12, nestedPoint.X, 6);
            Assert.Equal(22, nestedPoint.Y, 6);

            const string listed =
                "<svg width=\"200\" height=\"200\">" +
                "<g transform=\"translate(10,20) scale(2)\">" +
                "<rect width=\"5\" height=\"5\"/>" +
                "</g>" +
                "</svg>";

            SvgDocument listedDocument = SvgReader.Load(listed);
            SvgGroup group = Assert.IsType<SvgGroup>(Assert.Single(listedDocument.Nodes));
            SvgPoint listedPoint = group.Transform.Transform(new SvgPoint(1, 1));
            Assert.Equal(12, listedPoint.X, 6);
            Assert.Equal(22, listedPoint.Y, 6);
        }

        [Fact]
        public void PathCommandsAndArcProduceSegments()
        {
            const string svg =
                "<svg width=\"100\" height=\"100\">" +
                "<path d=\"M 10 10 L 20 10 C 30 10 40 20 50 20 Z\"/>" +
                "</svg>";

            SvgDocument document = SvgReader.Load(svg);
            SvgShape path = Assert.IsType<SvgShape>(Assert.Single(document.Nodes));
            Assert.Equal(SvgShapeKind.Path, path.Kind);
            Assert.Equal(SvgPathCommandKind.MoveTo, path.Path[0].Kind);
            Assert.Equal(SvgPathCommandKind.LineTo, path.Path[1].Kind);
            Assert.Equal(SvgPathCommandKind.CubicBezier, path.Path[2].Kind);
            Assert.Equal(3, path.Path[2].Points.Count);
            Assert.Equal(SvgPathCommandKind.Close, path.Path[path.Path.Count - 1].Kind);

            System.Collections.Generic.IReadOnlyList<SvgPathCommand> arc =
                SvgPathParser.Parse("M 10 50 A 40 40 0 0 1 90 50");
            Assert.Equal(SvgPathCommandKind.MoveTo, arc[0].Kind);
            Assert.True(arc.Count > 1);
            Assert.All(
                arc.Skip(1),
                command => Assert.Equal(SvgPathCommandKind.CubicBezier, command.Kind));
            SvgPoint arcEnd = arc[arc.Count - 1].Points[2];
            Assert.Equal(90, arcEnd.X, 3);
            Assert.Equal(50, arcEnd.Y, 3);
        }

        [Fact]
        public void SmoothCommandsReflectControlsAndHvBecomeLineTo()
        {
            System.Collections.Generic.IReadOnlyList<SvgPathCommand> cubic =
                SvgPathParser.Parse("M 0 0 C 0 10 10 10 10 0 S 20 -10 20 0");
            Assert.Equal(SvgPathCommandKind.CubicBezier, cubic[2].Kind);
            SvgPoint reflectedCubic = cubic[2].Points[0];
            Assert.Equal(10, reflectedCubic.X, 6);
            Assert.Equal(-10, reflectedCubic.Y, 6);

            System.Collections.Generic.IReadOnlyList<SvgPathCommand> quadratic =
                SvgPathParser.Parse("M 0 0 Q 5 10 10 0 T 20 0");
            Assert.Equal(SvgPathCommandKind.QuadraticBezier, quadratic[2].Kind);
            SvgPoint reflectedQuad = quadratic[2].Points[0];
            Assert.Equal(15, reflectedQuad.X, 6);
            Assert.Equal(-10, reflectedQuad.Y, 6);

            System.Collections.Generic.IReadOnlyList<SvgPathCommand> lines =
                SvgPathParser.Parse("M 0 0 H 10 V 20");
            Assert.Equal(3, lines.Count);
            Assert.Equal(SvgPathCommandKind.LineTo, lines[1].Kind);
            Assert.Equal(10, lines[1].Points[0].X, 6);
            Assert.Equal(0, lines[1].Points[0].Y, 6);
            Assert.Equal(10, lines[2].Points[0].X, 6);
            Assert.Equal(20, lines[2].Points[0].Y, 6);

            Assert.Single(SvgPathParser.Parse("M 0 0 L 10"));
        }

        [Fact]
        public void StyleAttributeOverridesPresentationAndInheritsFromGroup()
        {
            const string svg =
                "<svg width=\"100\" height=\"100\">" +
                "<g fill=\"red\" stroke-width=\"3\" fill-opacity=\"0.25\" " +
                "stroke-opacity=\"0.4\">" +
                "<rect x=\"1\" y=\"2\" width=\"3\" height=\"4\" " +
                "style=\"fill:#00ff00;stroke:rgb(1,2,3);stroke-width:2;" +
                "fill-opacity:50%;opacity:0.5\"/>" +
                "<rect x=\"5\" y=\"6\" width=\"1\" height=\"1\"/>" +
                "</g>" +
                "</svg>";

            SvgDocument document = SvgReader.Load(svg);
            SvgGroup group = Assert.IsType<SvgGroup>(Assert.Single(document.Nodes));
            Assert.Equal(2, group.Children.Count);

            SvgShape styled = Assert.IsType<SvgShape>(group.Children[0]);
            Assert.Equal(SvgPaintKind.Color, styled.Fill.Kind);
            Assert.Equal(0, styled.Fill.R);
            Assert.Equal(255, styled.Fill.G);
            Assert.Equal(0, styled.Fill.B);
            Assert.Equal(1, styled.Stroke.R);
            Assert.Equal(2, styled.Stroke.G);
            Assert.Equal(3, styled.Stroke.B);
            Assert.Equal(2, styled.StrokeWidth);
            Assert.Equal(0.5, styled.FillOpacity, 6);
            Assert.Equal(0.5, styled.Opacity, 6);

            SvgShape inherited = Assert.IsType<SvgShape>(group.Children[1]);
            Assert.Equal(255, inherited.Fill.R);
            Assert.Equal(0, inherited.Fill.G);
            Assert.Equal(0, inherited.Fill.B);
            Assert.Equal(3, inherited.StrokeWidth);
            Assert.Equal(0.25, inherited.FillOpacity, 6);
            Assert.Equal(0.4, inherited.StrokeOpacity, 6);
        }

        [Fact]
        public void GradientPaintFallsBackToUnsupported()
        {
            const string svg =
                "<svg width=\"50\" height=\"50\">" +
                "<rect width=\"10\" height=\"10\" fill=\"url(#grad)\" stroke=\"url(#line)\"/>" +
                "</svg>";

            SvgDocument document = SvgReader.Load(svg);
            SvgShape rect = Assert.IsType<SvgShape>(Assert.Single(document.Nodes));
            Assert.Equal(SvgPaintKind.Unsupported, rect.Fill.Kind);
            Assert.Contains("url(#grad)", rect.Fill.Raw);
            Assert.Equal(SvgPaintKind.Unsupported, rect.Stroke.Kind);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("<svg><rect")]
        [InlineData("<html><body/></html>")]
        [InlineData("<svg><unknown/></svg>")]
        public void MalformedInputReturnsWarningsInsteadOfThrowing(string xml)
        {
            SvgDocument document = SvgReader.Load(xml);

            Assert.NotNull(document);
            Assert.NotNull(document.Nodes);
            Assert.NotEmpty(document.Warnings);
        }

        [Fact]
        public void NullAndIncompleteInputDoNotThrow()
        {
            SvgDocument empty = SvgReader.Load(null);
            Assert.NotNull(empty);
            Assert.NotEmpty(empty.Warnings);
            Assert.Empty(empty.Nodes);

            SvgDocument incomplete = SvgReader.Load(
                "<svg width=\"10\" height=\"10\"><path d=\"M 10\"/></svg>");
            Assert.NotNull(incomplete);
            Assert.Empty(incomplete.Nodes);
        }

        [Theory]
        [InlineData("green", 0, 128, 0)]
        [InlineData("grey", 128, 128, 128)]
        [InlineData("silver", 192, 192, 192)]
        [InlineData("rgb(10, 20, 30)", 10, 20, 30)]
        [InlineData("rgb(100%, 0%, 0%)", 255, 0, 0)]
        [InlineData("#fff", 255, 255, 255)]
        [InlineData("#123456", 18, 52, 86)]
        public void NamedAndRgbColorsAreParsed(string paint, int red, int green, int blue)
        {
            string svg =
                "<svg width=\"10\" height=\"10\"><rect width=\"5\" height=\"5\" fill=\"" +
                paint +
                "\"/></svg>";

            SvgShape rect = Assert.IsType<SvgShape>(
                Assert.Single(SvgReader.Load(svg).Nodes));
            Assert.Equal(SvgPaintKind.Color, rect.Fill.Kind);
            Assert.Equal(red, rect.Fill.R);
            Assert.Equal(green, rect.Fill.G);
            Assert.Equal(blue, rect.Fill.B);
            Assert.Equal(255, rect.Fill.A);
        }

        [Fact]
        public void TransparentNamedColorHasZeroAlpha()
        {
            SvgShape rect = Assert.IsType<SvgShape>(Assert.Single(
                SvgReader.Load(
                    "<svg width=\"10\" height=\"10\">" +
                    "<rect width=\"5\" height=\"5\" fill=\"transparent\"/>" +
                    "</svg>").Nodes));

            Assert.Equal(SvgPaintKind.Color, rect.Fill.Kind);
            Assert.Equal(0, rect.Fill.A);
        }

        [Fact]
        public void WidthAndHeightWithoutViewBoxProduceIdentityTransform()
        {
            const string svg =
                "<svg width=\"320\" height=\"240\">" +
                "<line x1=\"10\" y1=\"20\" x2=\"30\" y2=\"40\" stroke=\"black\"/>" +
                "</svg>";

            SvgDocument document = SvgReader.Load(svg);
            Assert.Equal(320, document.Width);
            Assert.Equal(240, document.Height);
            Assert.True(document.ViewBoxTransform.IsIdentity);

            SvgShape line = Assert.IsType<SvgShape>(Assert.Single(document.Nodes));
            Assert.Equal(SvgShapeKind.Line, line.Kind);
            Assert.Equal(2, line.Path.Count);
        }

        [Fact]
        public void PreserveAspectRatioNoneStretchesViewBox()
        {
            const string svg =
                "<svg width=\"200\" height=\"100\" viewBox=\"0 0 100 100\" " +
                "preserveAspectRatio=\"none\">" +
                "<rect width=\"10\" height=\"10\"/>" +
                "</svg>";

            SvgDocument document = SvgReader.Load(svg);
            SvgPoint corner = document.ViewBoxTransform.Transform(new SvgPoint(100, 100));
            Assert.Equal(200, corner.X, 6);
            Assert.Equal(100, corner.Y, 6);
        }

        [Fact]
        public void LoadFileDetectsUtf8Bom()
        {
            string path = Path.Combine(
                Path.GetTempPath(),
                "miaowu-svg-" + Guid.NewGuid().ToString("N") + ".svg");
            try
            {
                File.WriteAllText(
                    path,
                    "<svg width=\"40\" height=\"30\"><rect width=\"4\" height=\"3\"/></svg>",
                    new UTF8Encoding(true));

                SvgDocument document = SvgReader.LoadFile(path);

                Assert.Equal(40, document.Width);
                Assert.Equal(30, document.Height);
                Assert.IsType<SvgShape>(Assert.Single(document.Nodes));
            }
            finally
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
        }
    }
}
