using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Xml;

namespace MiaoWu.Core.Documents
{
    /// <summary>
    /// 容错的 SVG 读取器。使用 <see cref="XmlDocument"/> 解析 XML，再把
    /// <c>rect</c> / <c>circle</c> / <c>ellipse</c> / <c>line</c> / <c>polyline</c> /
    /// <c>polygon</c> / <c>path</c> 归一化为 <see cref="SvgShape.Path"/>。
    /// 任何解析失败都转成 <see cref="SvgDocument.Warnings"/>，不向调用方抛异常。
    /// </summary>
    public static class SvgReader
    {
        /// <summary>输入文本上限，8 MB 字符。</summary>
        public const int MaxInputLength = 8 * 1024 * 1024;

        /// <summary>节点上限（组 + 形状）。</summary>
        public const int MaxNodes = 20000;

        /// <summary>嵌套层级上限。</summary>
        public const int MaxDepth = 100;

        private const double DefaultWidth = 300;
        private const double DefaultHeight = 150;
        private const double Kappa = 0.5522847498307936;

        private static readonly Dictionary<string, int> NamedColors = CreateNamedColors();

        /// <summary>
        /// 解析一段 SVG XML。空输入、超限输入、非 SVG 根元素或破损 XML 都会返回
        /// 一个可以继续使用的空文档（带告警），不会抛异常。
        /// </summary>
        public static SvgDocument Load(string xml)
        {
            SvgDocument document = CreateEmptyDocument();
            if (xml == null)
            {
                document.AddWarning("SVG 输入为空。");
                return document;
            }

            if (xml.Length > 0 && xml[0] == '\uFEFF')
            {
                xml = xml.Substring(1);
            }

            if (xml.Length == 0)
            {
                document.AddWarning("SVG 输入为空。");
                return document;
            }

            if (xml.Length > MaxInputLength)
            {
                document.AddWarning("SVG 输入超过 8 MB 上限，已忽略。");
                return document;
            }

            XmlDocument parsed;
            try
            {
                parsed = ParseXml(xml);
            }
            catch (Exception exception)
            {
                document.AddWarning("SVG XML 解析失败：" + exception.Message);
                return document;
            }

            XmlElement root = parsed.DocumentElement;
            if (root == null)
            {
                document.AddWarning("SVG XML 没有根元素。");
                return document;
            }

            if (!string.Equals(root.LocalName, "svg", StringComparison.OrdinalIgnoreCase))
            {
                document.AddWarning("根元素不是 <svg>，已返回空文档。");
                return document;
            }

            ReadViewport(root, document);
            SvgParseContext context = new SvgParseContext(document);
            ParseChildren(root, null, SvgStyleState.CreateDefault(), 1, context);
            return document;
        }

        /// <summary>
        /// 读取 SVG 文件并解析。按 BOM 识别 UTF-8 / UTF-16，未带 BOM 时按 UTF-8
        /// 解码（非法字节替换为 U+FFFD）；读取或解析失败返回带告警的空文档。
        /// </summary>
        public static SvgDocument LoadFile(string path)
        {
            SvgDocument document = CreateEmptyDocument();
            if (string.IsNullOrEmpty(path))
            {
                document.AddWarning("SVG 文件路径为空。");
                return document;
            }

            try
            {
                FileInfo file = new FileInfo(path);
                if (!file.Exists)
                {
                    document.AddWarning("SVG 文件不存在：" + path);
                    return document;
                }

                if (file.Length > MaxInputLength + 4)
                {
                    document.AddWarning("SVG 文件超过 8 MB 上限，已忽略。");
                    return document;
                }

                byte[] bytes = File.ReadAllBytes(path);
                return Load(DecodeBytes(bytes));
            }
            catch (Exception exception)
            {
                document.AddWarning("读取 SVG 文件失败：" + exception.Message);
                return document;
            }
        }

        private static SvgDocument CreateEmptyDocument()
        {
            SvgDocument document = new SvgDocument();
            document.Width = DefaultWidth;
            document.Height = DefaultHeight;
            document.ViewBoxTransform = SvgMatrix.Identity;
            return document;
        }

        private static XmlDocument ParseXml(string xml)
        {
            XmlReaderSettings settings = new XmlReaderSettings();
            settings.DtdProcessing = DtdProcessing.Prohibit;
            settings.XmlResolver = null;
            settings.IgnoreComments = true;
            settings.IgnoreProcessingInstructions = true;
            settings.CheckCharacters = false;

            using (StringReader textReader = new StringReader(xml))
            using (XmlReader reader = XmlReader.Create(textReader, settings))
            {
                XmlDocument document = new XmlDocument();
                document.XmlResolver = null;
                document.PreserveWhitespace = false;
                document.Load(reader);
                return document;
            }
        }

        private static string DecodeBytes(byte[] bytes)
        {
            if (bytes.Length >= 3
                && bytes[0] == 0xEF
                && bytes[1] == 0xBB
                && bytes[2] == 0xBF)
            {
                return new UTF8Encoding(false, false).GetString(bytes, 3, bytes.Length - 3);
            }

            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            {
                return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            }

            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            {
                return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
            }

            return new UTF8Encoding(false, false).GetString(bytes);
        }

        private static void ReadViewport(XmlElement root, SvgDocument document)
        {
            double viewBoxMinX;
            double viewBoxMinY;
            double viewBoxWidth;
            double viewBoxHeight;
            bool hasViewBox = TryParseViewBox(
                root.GetAttribute("viewBox"),
                out viewBoxMinX,
                out viewBoxMinY,
                out viewBoxWidth,
                out viewBoxHeight);

            if (!hasViewBox && root.HasAttribute("viewBox"))
            {
                document.AddWarning("viewBox 解析失败，已忽略。");
            }

            if (hasViewBox
                && (!IsPositiveFinite(viewBoxWidth) || !IsPositiveFinite(viewBoxHeight)))
            {
                document.AddWarning("viewBox 宽高无效，已忽略。");
                hasViewBox = false;
            }

            double width;
            double height;
            bool widthIsPercentage;
            bool heightIsPercentage;
            bool hasWidth = TryParseLength(
                root.GetAttribute("width"),
                out width,
                out widthIsPercentage);
            bool hasHeight = TryParseLength(
                root.GetAttribute("height"),
                out height,
                out heightIsPercentage);

            if (!hasWidth)
            {
                if (root.HasAttribute("width"))
                {
                    document.AddWarning("width 属性无效，已使用默认宽度。");
                }

                width = hasViewBox ? viewBoxWidth : DefaultWidth;
                widthIsPercentage = false;
            }

            if (!hasHeight)
            {
                if (root.HasAttribute("height"))
                {
                    document.AddWarning("height 属性无效，已使用默认高度。");
                }

                height = hasViewBox ? viewBoxHeight : DefaultHeight;
                heightIsPercentage = false;
            }

            if (widthIsPercentage)
            {
                width = (hasViewBox ? viewBoxWidth : DefaultWidth) * width / 100.0;
            }

            if (heightIsPercentage)
            {
                height = (hasViewBox ? viewBoxHeight : DefaultHeight) * height / 100.0;
            }

            if (!IsPositiveFinite(width))
            {
                width = hasViewBox ? viewBoxWidth : DefaultWidth;
            }

            if (!IsPositiveFinite(height))
            {
                height = hasViewBox ? viewBoxHeight : DefaultHeight;
            }

            document.Width = width;
            document.Height = height;

            if (!hasViewBox)
            {
                document.ViewBoxTransform = SvgMatrix.Identity;
                return;
            }

            AspectRatio ratio;
            if (!TryParseAspectRatio(root.GetAttribute("preserveAspectRatio"), out ratio))
            {
                document.AddWarning("preserveAspectRatio 无法识别，已按 xMidYMid meet 处理。");
                ratio = AspectRatio.Default;
            }

            document.ViewBoxTransform = BuildViewBoxTransform(
                width,
                height,
                viewBoxMinX,
                viewBoxMinY,
                viewBoxWidth,
                viewBoxHeight,
                ratio);
        }

        private static SvgMatrix BuildViewBoxTransform(
            double width,
            double height,
            double viewBoxMinX,
            double viewBoxMinY,
            double viewBoxWidth,
            double viewBoxHeight,
            AspectRatio ratio)
        {
            double scaleX = width / viewBoxWidth;
            double scaleY = height / viewBoxHeight;
            if (ratio.None)
            {
                return new SvgMatrix(
                    scaleX,
                    0,
                    0,
                    scaleY,
                    -viewBoxMinX * scaleX,
                    -viewBoxMinY * scaleY);
            }

            double scale = ratio.Slice
                ? Math.Max(scaleX, scaleY)
                : Math.Min(scaleX, scaleY);
            double translateX = (width - viewBoxWidth * scale) * ratio.AlignX
                - viewBoxMinX * scale;
            double translateY = (height - viewBoxHeight * scale) * ratio.AlignY
                - viewBoxMinY * scale;
            return new SvgMatrix(scale, 0, 0, scale, translateX, translateY);
        }

        private static bool TryParseAspectRatio(string raw, out AspectRatio ratio)
        {
            ratio = AspectRatio.Default;
            if (string.IsNullOrEmpty(raw))
            {
                return true;
            }

            string[] tokens = raw.Trim().Split(
                new[] { ' ', '\t', '\r', '\n' },
                StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0)
            {
                return true;
            }

            if (string.Equals(tokens[0], "none", StringComparison.OrdinalIgnoreCase))
            {
                ratio.None = true;
                return true;
            }

            double alignX;
            double alignY;
            if (!TryParseAlign(tokens[0], out alignX, out alignY))
            {
                ratio = AspectRatio.Default;
                return false;
            }

            ratio.AlignX = alignX;
            ratio.AlignY = alignY;
            if (tokens.Length > 1)
            {
                if (string.Equals(tokens[1], "slice", StringComparison.OrdinalIgnoreCase))
                {
                    ratio.Slice = true;
                }
                else if (!string.Equals(tokens[1], "meet", StringComparison.OrdinalIgnoreCase))
                {
                    ratio = AspectRatio.Default;
                    return false;
                }
            }

            return true;
        }

        private static bool TryParseAlign(string value, out double alignX, out double alignY)
        {
            alignX = 0.5;
            alignY = 0.5;
            switch (value)
            {
                case "xMinYMin":
                    alignX = 0;
                    alignY = 0;
                    return true;
                case "xMidYMin":
                    alignX = 0.5;
                    alignY = 0;
                    return true;
                case "xMaxYMin":
                    alignX = 1;
                    alignY = 0;
                    return true;
                case "xMinYMid":
                    alignX = 0;
                    alignY = 0.5;
                    return true;
                case "xMidYMid":
                    alignX = 0.5;
                    alignY = 0.5;
                    return true;
                case "xMaxYMid":
                    alignX = 1;
                    alignY = 0.5;
                    return true;
                case "xMinYMax":
                    alignX = 0;
                    alignY = 1;
                    return true;
                case "xMidYMax":
                    alignX = 0.5;
                    alignY = 1;
                    return true;
                case "xMaxYMax":
                    alignX = 1;
                    alignY = 1;
                    return true;
                default:
                    return false;
            }
        }

        private static void ParseChildren(
            XmlElement parent,
            SvgGroup target,
            SvgStyleState inherited,
            int depth,
            SvgParseContext context)
        {
            if (depth > MaxDepth)
            {
                context.ReportDepthLimit();
                return;
            }

            foreach (XmlNode child in parent.ChildNodes)
            {
                XmlElement element = child as XmlElement;
                if (element == null)
                {
                    continue;
                }

                string name = element.LocalName.ToLowerInvariant();
                if (IsIgnoredElement(name))
                {
                    context.Document.AddWarning("已忽略 <" + name + "> 元素。");
                    continue;
                }

                if (name == "g")
                {
                    if (!context.CanAddNode())
                    {
                        return;
                    }

                    double groupOpacity;
                    SvgStyleState groupStyle = ComputeStyle(
                        element,
                        inherited,
                        out groupOpacity);
                    SvgGroup group = new SvgGroup();
                    ApplyStyle(
                        group,
                        element,
                        groupStyle,
                        groupOpacity,
                        context.Document);
                    AddNode(target, group, context);
                    ParseChildren(element, group, groupStyle, depth + 1, context);
                    continue;
                }

                if (IsShapeElement(name))
                {
                    SvgShape shape = BuildShape(name, element);
                    if (shape == null)
                    {
                        continue;
                    }

                    if (!context.CanAddNode())
                    {
                        return;
                    }

                    double opacity;
                    SvgStyleState shapeStyle = ComputeStyle(
                        element,
                        inherited,
                        out opacity);
                    ApplyStyle(
                        shape,
                        element,
                        shapeStyle,
                        opacity,
                        context.Document);
                    AddNode(target, shape, context);
                    continue;
                }

                context.Document.AddWarning("未知的 SVG 元素 <" + name + ">，已跳过。");
            }
        }

        private static void AddNode(
            SvgGroup target,
            SvgNode node,
            SvgParseContext context)
        {
            if (target == null)
            {
                context.Document.AddNode(node);
            }
            else
            {
                target.Add(node);
            }

            context.CountNode();
        }

        private static bool IsIgnoredElement(string name)
        {
            switch (name)
            {
                case "defs":
                case "title":
                case "desc":
                case "metadata":
                case "style":
                case "clippath":
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsShapeElement(string name)
        {
            switch (name)
            {
                case "rect":
                case "circle":
                case "ellipse":
                case "line":
                case "polyline":
                case "polygon":
                case "path":
                    return true;
                default:
                    return false;
            }
        }

        private static SvgShape BuildShape(string name, XmlElement element)
        {
            switch (name)
            {
                case "rect":
                    return BuildRect(element);
                case "circle":
                    return BuildCircle(element);
                case "ellipse":
                    return BuildEllipse(element);
                case "line":
                    return BuildLine(element);
                case "polyline":
                    return BuildPoly(element, false);
                case "polygon":
                    return BuildPoly(element, true);
                case "path":
                    return BuildPath(element);
                default:
                    return null;
            }
        }

        private static SvgShape BuildRect(XmlElement element)
        {
            double x = ReadLength(element, "x", 0);
            double y = ReadLength(element, "y", 0);
            double width;
            double height;
            if (!TryReadLengthAttribute(element, "width", out width)
                || !TryReadLengthAttribute(element, "height", out height)
                || !IsPositiveFinite(width)
                || !IsPositiveFinite(height))
            {
                return null;
            }

            double rx;
            double ry;
            bool hasRx = TryReadLengthAttribute(element, "rx", out rx);
            bool hasRy = TryReadLengthAttribute(element, "ry", out ry);
            if (hasRx && !hasRy)
            {
                ry = rx;
            }
            else if (hasRy && !hasRx)
            {
                rx = ry;
            }
            else if (!hasRx && !hasRy)
            {
                rx = 0;
                ry = 0;
            }

            rx = Math.Max(0, rx);
            ry = Math.Max(0, ry);
            if (rx <= 0 || ry <= 0)
            {
                rx = 0;
                ry = 0;
            }
            else
            {
                rx = Math.Min(rx, width / 2.0);
                ry = Math.Min(ry, height / 2.0);
            }

            SvgShape shape = new SvgShape(SvgShapeKind.Rect);
            shape.X = x;
            shape.Y = y;
            shape.Width = width;
            shape.Height = height;
            shape.RX = rx;
            shape.RY = ry;

            if (rx > 0 && ry > 0)
            {
                AddRoundedRectPath(shape, x, y, width, height, rx, ry);
            }
            else
            {
                AddRectPath(shape, x, y, width, height);
            }

            return shape;
        }

        private static SvgShape BuildCircle(XmlElement element)
        {
            double cx = ReadLength(element, "cx", 0);
            double cy = ReadLength(element, "cy", 0);
            double radius;
            if (!TryReadLengthAttribute(element, "r", out radius)
                || !IsPositiveFinite(radius))
            {
                return null;
            }

            SvgShape shape = new SvgShape(SvgShapeKind.Circle);
            shape.X = cx - radius;
            shape.Y = cy - radius;
            shape.Width = radius * 2.0;
            shape.Height = radius * 2.0;
            shape.RX = radius;
            shape.RY = radius;
            AddEllipsePath(shape, cx, cy, radius, radius);
            return shape;
        }

        private static SvgShape BuildEllipse(XmlElement element)
        {
            double cx = ReadLength(element, "cx", 0);
            double cy = ReadLength(element, "cy", 0);
            double rx;
            double ry;
            if (!TryReadLengthAttribute(element, "rx", out rx)
                || !TryReadLengthAttribute(element, "ry", out ry)
                || !IsPositiveFinite(rx)
                || !IsPositiveFinite(ry))
            {
                return null;
            }

            SvgShape shape = new SvgShape(SvgShapeKind.Ellipse);
            shape.X = cx - rx;
            shape.Y = cy - ry;
            shape.Width = rx * 2.0;
            shape.Height = ry * 2.0;
            shape.RX = rx;
            shape.RY = ry;
            AddEllipsePath(shape, cx, cy, rx, ry);
            return shape;
        }

        private static SvgShape BuildLine(XmlElement element)
        {
            double x1 = ReadLength(element, "x1", 0);
            double y1 = ReadLength(element, "y1", 0);
            double x2 = ReadLength(element, "x2", 0);
            double y2 = ReadLength(element, "y2", 0);

            SvgShape shape = new SvgShape(SvgShapeKind.Line);
            AddMoveTo(shape, x1, y1);
            AddLineTo(shape, x2, y2);
            shape.AddPoint(new SvgPoint(x1, y1));
            shape.AddPoint(new SvgPoint(x2, y2));
            SetBoundsFromPoints(shape, shape.Points);
            return shape;
        }

        private static SvgShape BuildPoly(XmlElement element, bool close)
        {
            List<SvgPoint> points = ParsePoints(element.GetAttribute("points"));
            if (points.Count == 0)
            {
                return null;
            }

            SvgShape shape = new SvgShape(
                close ? SvgShapeKind.Polygon : SvgShapeKind.Polyline);
            AddMoveTo(shape, points[0].X, points[0].Y);
            for (int i = 1; i < points.Count; i++)
            {
                AddLineTo(shape, points[i].X, points[i].Y);
            }

            if (close)
            {
                shape.AddCommand(new SvgPathCommand(SvgPathCommandKind.Close));
            }

            for (int i = 0; i < points.Count; i++)
            {
                shape.AddPoint(points[i]);
            }

            SetBoundsFromPoints(shape, points);
            return shape;
        }

        private static SvgShape BuildPath(XmlElement element)
        {
            IReadOnlyList<SvgPathCommand> commands = SvgPathParser.Parse(
                element.GetAttribute("d"));
            if (commands.Count == 0)
            {
                return null;
            }

            SvgShape shape = new SvgShape(SvgShapeKind.Path);
            for (int i = 0; i < commands.Count; i++)
            {
                shape.AddCommand(commands[i]);
            }

            SetBoundsFromPath(shape);
            return shape;
        }

        private static void AddRectPath(
            SvgShape shape,
            double x,
            double y,
            double width,
            double height)
        {
            AddMoveTo(shape, x, y);
            AddLineTo(shape, x + width, y);
            AddLineTo(shape, x + width, y + height);
            AddLineTo(shape, x, y + height);
            shape.AddCommand(new SvgPathCommand(SvgPathCommandKind.Close));
        }

        private static void AddRoundedRectPath(
            SvgShape shape,
            double x,
            double y,
            double width,
            double height,
            double rx,
            double ry)
        {
            double kx = rx * Kappa;
            double ky = ry * Kappa;
            double right = x + width;
            double bottom = y + height;

            AddMoveTo(shape, x + rx, y);
            AddLineTo(shape, right - rx, y);
            AddCubicTo(
                shape,
                right - rx + kx,
                y,
                right,
                y + ry - ky,
                right,
                y + ry);
            AddLineTo(shape, right, bottom - ry);
            AddCubicTo(
                shape,
                right,
                bottom - ry + ky,
                right - rx + kx,
                bottom,
                right - rx,
                bottom);
            AddLineTo(shape, x + rx, bottom);
            AddCubicTo(
                shape,
                x + rx - kx,
                bottom,
                x,
                bottom - ry + ky,
                x,
                bottom - ry);
            AddLineTo(shape, x, y + ry);
            AddCubicTo(
                shape,
                x,
                y + ry - ky,
                x + rx - kx,
                y,
                x + rx,
                y);
            shape.AddCommand(new SvgPathCommand(SvgPathCommandKind.Close));
        }

        private static void AddEllipsePath(
            SvgShape shape,
            double centerX,
            double centerY,
            double rx,
            double ry)
        {
            double kx = rx * Kappa;
            double ky = ry * Kappa;
            AddMoveTo(shape, centerX + rx, centerY);
            AddCubicTo(
                shape,
                centerX + rx,
                centerY + ky,
                centerX + kx,
                centerY + ry,
                centerX,
                centerY + ry);
            AddCubicTo(
                shape,
                centerX - kx,
                centerY + ry,
                centerX - rx,
                centerY + ky,
                centerX - rx,
                centerY);
            AddCubicTo(
                shape,
                centerX - rx,
                centerY - ky,
                centerX - kx,
                centerY - ry,
                centerX,
                centerY - ry);
            AddCubicTo(
                shape,
                centerX + kx,
                centerY - ry,
                centerX + rx,
                centerY - ky,
                centerX + rx,
                centerY);
            shape.AddCommand(new SvgPathCommand(SvgPathCommandKind.Close));
        }

        private static void AddMoveTo(SvgShape shape, double x, double y)
        {
            shape.AddCommand(new SvgPathCommand(
                SvgPathCommandKind.MoveTo,
                new SvgPoint(x, y)));
        }

        private static void AddLineTo(SvgShape shape, double x, double y)
        {
            shape.AddCommand(new SvgPathCommand(
                SvgPathCommandKind.LineTo,
                new SvgPoint(x, y)));
        }

        private static void AddCubicTo(
            SvgShape shape,
            double c1x,
            double c1y,
            double c2x,
            double c2y,
            double x,
            double y)
        {
            shape.AddCommand(new SvgPathCommand(
                SvgPathCommandKind.CubicBezier,
                new SvgPoint(c1x, c1y),
                new SvgPoint(c2x, c2y),
                new SvgPoint(x, y)));
        }

        private static List<SvgPoint> ParsePoints(string text)
        {
            List<SvgPoint> points = new List<SvgPoint>();
            if (string.IsNullOrEmpty(text))
            {
                return points;
            }

            int index = 0;
            while (true)
            {
                double x;
                double y;
                if (!SvgNumberReader.TryReadNumber(text, ref index, out x)
                    || !SvgNumberReader.TryReadNumber(text, ref index, out y))
                {
                    break;
                }

                if (IsFinite(x) && IsFinite(y))
                {
                    points.Add(new SvgPoint(x, y));
                }
            }

            return points;
        }

        private static void SetBoundsFromPoints(
            SvgShape shape,
            IReadOnlyList<SvgPoint> points)
        {
            double minX = double.MaxValue;
            double minY = double.MaxValue;
            double maxX = double.MinValue;
            double maxY = double.MinValue;
            bool any = false;
            for (int i = 0; i < points.Count; i++)
            {
                SvgPoint point = points[i];
                if (!IsFinite(point.X) || !IsFinite(point.Y))
                {
                    continue;
                }

                any = true;
                if (point.X < minX)
                {
                    minX = point.X;
                }

                if (point.Y < minY)
                {
                    minY = point.Y;
                }

                if (point.X > maxX)
                {
                    maxX = point.X;
                }

                if (point.Y > maxY)
                {
                    maxY = point.Y;
                }
            }

            if (!any)
            {
                shape.X = 0;
                shape.Y = 0;
                shape.Width = 0;
                shape.Height = 0;
                return;
            }

            shape.X = minX;
            shape.Y = minY;
            shape.Width = maxX - minX;
            shape.Height = maxY - minY;
        }

        private static void SetBoundsFromPath(SvgShape shape)
        {
            double minX = double.MaxValue;
            double minY = double.MaxValue;
            double maxX = double.MinValue;
            double maxY = double.MinValue;
            bool any = false;
            for (int i = 0; i < shape.Path.Count; i++)
            {
                IReadOnlyList<SvgPoint> points = shape.Path[i].Points;
                for (int j = 0; j < points.Count; j++)
                {
                    SvgPoint point = points[j];
                    if (!IsFinite(point.X) || !IsFinite(point.Y))
                    {
                        continue;
                    }

                    any = true;
                    if (point.X < minX)
                    {
                        minX = point.X;
                    }

                    if (point.Y < minY)
                    {
                        minY = point.Y;
                    }

                    if (point.X > maxX)
                    {
                        maxX = point.X;
                    }

                    if (point.Y > maxY)
                    {
                        maxY = point.Y;
                    }
                }
            }

            if (!any)
            {
                shape.X = 0;
                shape.Y = 0;
                shape.Width = 0;
                shape.Height = 0;
                return;
            }

            shape.X = minX;
            shape.Y = minY;
            shape.Width = maxX - minX;
            shape.Height = maxY - minY;
        }

        private static SvgStyleState ComputeStyle(
            XmlElement element,
            SvgStyleState inherited,
            out double opacity)
        {
            Dictionary<string, string> css = ParseStyleAttribute(
                element.GetAttribute("style"));
            SvgStyleState style = new SvgStyleState();
            style.Fill = ParsePaint(GetValue(element, css, "fill"), inherited.Fill);
            style.Stroke = ParsePaint(GetValue(element, css, "stroke"), inherited.Stroke);
            style.StrokeWidth = ParseStrokeWidth(
                GetValue(element, css, "stroke-width"),
                inherited.StrokeWidth);

            string fillRule = GetValue(element, css, "fill-rule");
            if (fillRule == null)
            {
                style.FillRuleEvenOdd = inherited.FillRuleEvenOdd;
            }
            else
            {
                string value = fillRule.Trim();
                style.FillRuleEvenOdd = string.Equals(
                    value,
                    "evenodd",
                    StringComparison.OrdinalIgnoreCase)
                    || string.Equals(value, "even-odd", StringComparison.OrdinalIgnoreCase);
            }

            string display = GetValue(element, css, "display");
            style.DisplayNone = inherited.DisplayNone
                || (display != null
                    && string.Equals(display.Trim(), "none", StringComparison.OrdinalIgnoreCase));

            string visibility = GetValue(element, css, "visibility");
            if (visibility == null)
            {
                style.VisibilityVisible = inherited.VisibilityVisible;
            }
            else
            {
                string value = visibility.Trim();
                style.VisibilityVisible = !string.Equals(
                    value,
                    "hidden",
                    StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(value, "collapse", StringComparison.OrdinalIgnoreCase);
            }

            opacity = ParseOpacity(GetValue(element, css, "opacity"), 1);
            style.FillOpacity = ParseOpacity(
                GetValue(element, css, "fill-opacity"),
                inherited.FillOpacity);
            style.StrokeOpacity = ParseOpacity(
                GetValue(element, css, "stroke-opacity"),
                inherited.StrokeOpacity);
            return style;
        }

        private static void ApplyStyle(
            SvgNode node,
            XmlElement element,
            SvgStyleState style,
            double opacity,
            SvgDocument document)
        {
            node.Transform = ParseTransform(element.GetAttribute("transform"), document);
            node.Fill = style.Fill;
            node.Stroke = style.Stroke;
            node.StrokeWidth = style.StrokeWidth;
            node.Opacity = opacity;
            node.FillOpacity = style.FillOpacity;
            node.StrokeOpacity = style.StrokeOpacity;
            node.IsVisible = !style.DisplayNone && style.VisibilityVisible;

            SvgShape shape = node as SvgShape;
            if (shape != null)
            {
                shape.FillRuleEvenOdd = style.FillRuleEvenOdd;
            }
        }

        private static Dictionary<string, string> ParseStyleAttribute(string text)
        {
            Dictionary<string, string> values = new Dictionary<string, string>(
                StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(text))
            {
                return values;
            }

            string[] declarations = text.Split(';');
            for (int i = 0; i < declarations.Length; i++)
            {
                string declaration = declarations[i];
                int colon = declaration.IndexOf(':');
                if (colon <= 0)
                {
                    continue;
                }

                string name = declaration.Substring(0, colon).Trim();
                string value = declaration.Substring(colon + 1).Trim();
                if (name.Length == 0 || value.Length == 0)
                {
                    continue;
                }

                values[name] = value;
            }

            return values;
        }

        private static string GetValue(
            XmlElement element,
            Dictionary<string, string> css,
            string name)
        {
            string value;
            if (css.TryGetValue(name, out value))
            {
                return value;
            }

            if (element.HasAttribute(name))
            {
                return element.GetAttribute(name);
            }

            return null;
        }

        private static SvgPaint ParsePaint(string raw, SvgPaint inherited)
        {
            if (raw == null)
            {
                return inherited;
            }

            string value = raw.Trim();
            if (value.Length == 0)
            {
                return inherited;
            }

            if (string.Equals(value, "inherit", StringComparison.OrdinalIgnoreCase))
            {
                return inherited;
            }

            if (string.Equals(value, "none", StringComparison.OrdinalIgnoreCase))
            {
                return SvgPaint.None;
            }

            if (value.StartsWith("url(", StringComparison.OrdinalIgnoreCase))
            {
                return SvgPaint.Unsupported(value);
            }

            if (value[0] == '#')
            {
                int red;
                int green;
                int blue;
                if (TryParseHexColor(value.Substring(1), out red, out green, out blue))
                {
                    return SvgPaint.FromColor(red, green, blue, 255, value);
                }

                return SvgPaint.Unsupported(value);
            }

            if (value.StartsWith("rgb(", StringComparison.OrdinalIgnoreCase)
                && value.EndsWith(")", StringComparison.OrdinalIgnoreCase))
            {
                int red;
                int green;
                int blue;
                if (TryParseRgb(value.Substring(4, value.Length - 5), out red, out green, out blue))
                {
                    return SvgPaint.FromColor(red, green, blue, 255, value);
                }

                return SvgPaint.Unsupported(value);
            }

            int packed;
            if (NamedColors.TryGetValue(value, out packed))
            {
                if (string.Equals(value, "transparent", StringComparison.OrdinalIgnoreCase))
                {
                    return SvgPaint.FromColor(0, 0, 0, 0, value);
                }

                return SvgPaint.FromColor(
                    (packed >> 16) & 0xFF,
                    (packed >> 8) & 0xFF,
                    packed & 0xFF,
                    255,
                    value);
            }

            return SvgPaint.Unsupported(value);
        }

        private static bool TryParseHexColor(
            string hex,
            out int red,
            out int green,
            out int blue)
        {
            red = 0;
            green = 0;
            blue = 0;
            if (hex.Length == 3)
            {
                int r;
                int g;
                int b;
                if (!TryParseHexNibble(hex[0], out r)
                    || !TryParseHexNibble(hex[1], out g)
                    || !TryParseHexNibble(hex[2], out b))
                {
                    return false;
                }

                red = r * 17;
                green = g * 17;
                blue = b * 17;
                return true;
            }

            if (hex.Length == 6)
            {
                int packed;
                if (!int.TryParse(
                    hex,
                    NumberStyles.HexNumber,
                    CultureInfo.InvariantCulture,
                    out packed))
                {
                    return false;
                }

                red = (packed >> 16) & 0xFF;
                green = (packed >> 8) & 0xFF;
                blue = packed & 0xFF;
                return true;
            }

            return false;
        }

        private static bool TryParseHexNibble(char value, out int result)
        {
            result = 0;
            if (value >= '0' && value <= '9')
            {
                result = value - '0';
                return true;
            }

            if (value >= 'a' && value <= 'f')
            {
                result = value - 'a' + 10;
                return true;
            }

            if (value >= 'A' && value <= 'F')
            {
                result = value - 'A' + 10;
                return true;
            }

            return false;
        }

        private static bool TryParseRgb(
            string inner,
            out int red,
            out int green,
            out int blue)
        {
            red = 0;
            green = 0;
            blue = 0;
            string[] parts = inner.Split(
                new[] { ',', ' ', '\t', '\r', '\n' },
                StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3)
            {
                return false;
            }

            int[] components = new int[3];
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i].Trim();
                if (part.EndsWith("%", StringComparison.Ordinal))
                {
                    double percentage;
                    if (!double.TryParse(
                        part.Substring(0, part.Length - 1),
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out percentage))
                    {
                        return false;
                    }

                    components[i] = ClampByte((int)Math.Round(percentage * 255.0 / 100.0));
                }
                else
                {
                    double component;
                    if (!double.TryParse(
                        part,
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out component))
                    {
                        return false;
                    }

                    components[i] = ClampByte((int)Math.Round(component));
                }
            }

            red = components[0];
            green = components[1];
            blue = components[2];
            return true;
        }

        private static double ParseStrokeWidth(string raw, double fallback)
        {
            if (string.IsNullOrEmpty(raw))
            {
                return fallback;
            }

            if (string.Equals(raw.Trim(), "inherit", StringComparison.OrdinalIgnoreCase))
            {
                return fallback;
            }

            double value;
            bool percentage;
            if (!TryParseLength(raw, out value, out percentage)
                || percentage
                || !IsFinite(value)
                || value < 0)
            {
                return fallback;
            }

            return value;
        }

        private static double ParseOpacity(string raw, double fallback)
        {
            if (string.IsNullOrEmpty(raw))
            {
                return fallback;
            }

            string value = raw.Trim();
            double parsed;
            if (value.EndsWith("%", StringComparison.Ordinal))
            {
                if (!double.TryParse(
                    value.Substring(0, value.Length - 1),
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out parsed))
                {
                    return fallback;
                }

                parsed /= 100.0;
            }
            else if (!double.TryParse(
                value,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out parsed))
            {
                return fallback;
            }

            if (!IsFinite(parsed))
            {
                return fallback;
            }

            if (parsed < 0)
            {
                return 0;
            }

            if (parsed > 1)
            {
                return 1;
            }

            return parsed;
        }

        private static SvgMatrix ParseTransform(string value, SvgDocument document)
        {
            if (string.IsNullOrEmpty(value))
            {
                return SvgMatrix.Identity;
            }

            SvgMatrix matrix = SvgMatrix.Identity;
            int index = 0;
            while (true)
            {
                SvgNumberReader.SkipSeparators(value, ref index);
                if (index >= value.Length)
                {
                    break;
                }

                int nameStart = index;
                while (index < value.Length && char.IsLetter(value[index]))
                {
                    index++;
                }

                string name = value.Substring(nameStart, index - nameStart);
                if (name.Length == 0)
                {
                    document.AddWarning("transform 表达式无效，已忽略。");
                    break;
                }

                SvgNumberReader.SkipSeparators(value, ref index);
                if (index >= value.Length || value[index] != '(')
                {
                    document.AddWarning("transform 表达式缺少括号，已忽略。");
                    break;
                }

                index++;
                List<double> arguments = new List<double>();
                bool closed = false;
                while (index < value.Length)
                {
                    SvgNumberReader.SkipSeparators(value, ref index);
                    if (index < value.Length && value[index] == ')')
                    {
                        index++;
                        closed = true;
                        break;
                    }

                    double argument;
                    if (!SvgNumberReader.TryReadNumber(value, ref index, out argument))
                    {
                        break;
                    }

                    arguments.Add(argument);
                }

                if (!closed)
                {
                    document.AddWarning("transform 表达式参数不完整，已忽略。");
                    break;
                }

                SvgMatrix piece;
                if (!TryBuildTransform(name, arguments, out piece))
                {
                    document.AddWarning("transform 函数 " + name + " 的参数无效，已忽略。");
                    continue;
                }

                matrix = matrix.Multiply(piece);
            }

            return matrix;
        }

        private static bool TryBuildTransform(
            string name,
            List<double> arguments,
            out SvgMatrix matrix)
        {
            matrix = SvgMatrix.Identity;
            switch (name.ToLowerInvariant())
            {
                case "translate":
                    if (arguments.Count == 1)
                    {
                        matrix = new SvgMatrix(1, 0, 0, 1, arguments[0], 0);
                        return true;
                    }

                    if (arguments.Count == 2)
                    {
                        matrix = new SvgMatrix(1, 0, 0, 1, arguments[0], arguments[1]);
                        return true;
                    }

                    return false;
                case "scale":
                    if (arguments.Count == 1)
                    {
                        matrix = new SvgMatrix(arguments[0], 0, 0, arguments[0], 0, 0);
                        return true;
                    }

                    if (arguments.Count == 2)
                    {
                        matrix = new SvgMatrix(
                            arguments[0],
                            0,
                            0,
                            arguments[1],
                            0,
                            0);
                        return true;
                    }

                    return false;
                case "rotate":
                    if (arguments.Count == 1)
                    {
                        matrix = CreateRotation(arguments[0], 0, 0);
                        return true;
                    }

                    if (arguments.Count == 3)
                    {
                        matrix = CreateRotation(arguments[0], arguments[1], arguments[2]);
                        return true;
                    }

                    return false;
                case "matrix":
                    if (arguments.Count == 6)
                    {
                        matrix = new SvgMatrix(
                            arguments[0],
                            arguments[1],
                            arguments[2],
                            arguments[3],
                            arguments[4],
                            arguments[5]);
                        return true;
                    }

                    return false;
                case "skewx":
                    if (arguments.Count == 1)
                    {
                        matrix = new SvgMatrix(
                            1,
                            0,
                            Math.Tan(arguments[0] * Math.PI / 180.0),
                            1,
                            0,
                            0);
                        return true;
                    }

                    return false;
                case "skewy":
                    if (arguments.Count == 1)
                    {
                        matrix = new SvgMatrix(
                            1,
                            Math.Tan(arguments[0] * Math.PI / 180.0),
                            0,
                            1,
                            0,
                            0);
                        return true;
                    }

                    return false;
                default:
                    return false;
            }
        }

        private static SvgMatrix CreateRotation(double degrees, double centerX, double centerY)
        {
            double radians = degrees * Math.PI / 180.0;
            double cos = Math.Cos(radians);
            double sin = Math.Sin(radians);
            double translateX = centerX - centerX * cos + centerY * sin;
            double translateY = centerY - centerX * sin - centerY * cos;
            return new SvgMatrix(cos, sin, -sin, cos, translateX, translateY);
        }

        private static bool TryParseViewBox(
            string raw,
            out double minX,
            out double minY,
            out double width,
            out double height)
        {
            minX = 0;
            minY = 0;
            width = 0;
            height = 0;
            if (string.IsNullOrEmpty(raw))
            {
                return false;
            }

            int index = 0;
            if (!SvgNumberReader.TryReadNumber(raw, ref index, out minX)
                || !SvgNumberReader.TryReadNumber(raw, ref index, out minY)
                || !SvgNumberReader.TryReadNumber(raw, ref index, out width)
                || !SvgNumberReader.TryReadNumber(raw, ref index, out height))
            {
                return false;
            }

            SvgNumberReader.SkipSeparators(raw, ref index);
            if (index != raw.Length)
            {
                return false;
            }

            return IsFinite(minX)
                && IsFinite(minY)
                && IsFinite(width)
                && IsFinite(height);
        }

        private static bool TryParseLength(
            string raw,
            out double value,
            out bool isPercentage)
        {
            value = 0;
            isPercentage = false;
            if (string.IsNullOrEmpty(raw))
            {
                return false;
            }

            string text = raw.Trim();
            if (text.Length == 0)
            {
                return false;
            }

            if (text.EndsWith("%", StringComparison.Ordinal))
            {
                isPercentage = true;
                text = text.Substring(0, text.Length - 1).Trim();
            }

            int suffixStart = text.Length;
            while (suffixStart > 0 && char.IsLetter(text[suffixStart - 1]))
            {
                suffixStart--;
            }

            string unit = text.Substring(suffixStart);
            string number = text.Substring(0, suffixStart).Trim();
            if (number.Length == 0)
            {
                return false;
            }

            double factor = 1;
            if (unit.Length > 0)
            {
                switch (unit.ToLowerInvariant())
                {
                    case "px":
                        factor = 1;
                        break;
                    case "pt":
                        factor = 96.0 / 72.0;
                        break;
                    case "pc":
                        factor = 16;
                        break;
                    case "mm":
                        factor = 96.0 / 25.4;
                        break;
                    case "cm":
                        factor = 96.0 / 2.54;
                        break;
                    case "in":
                        factor = 96;
                        break;
                    default:
                        return false;
                }
            }

            double parsed;
            if (!double.TryParse(
                number,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out parsed)
                || !IsFinite(parsed))
            {
                return false;
            }

            value = parsed * factor;
            return true;
        }

        private static double ReadLength(XmlElement element, string name, double fallback)
        {
            string raw = element.GetAttribute(name);
            if (string.IsNullOrEmpty(raw))
            {
                return fallback;
            }

            double value;
            bool percentage;
            if (!TryParseLength(raw, out value, out percentage)
                || percentage
                || !IsFinite(value))
            {
                return fallback;
            }

            return value;
        }

        private static bool TryReadLengthAttribute(
            XmlElement element,
            string name,
            out double value)
        {
            value = 0;
            string raw = element.GetAttribute(name);
            if (string.IsNullOrEmpty(raw))
            {
                return false;
            }

            bool percentage;
            if (!TryParseLength(raw, out value, out percentage) || percentage)
            {
                return false;
            }

            return IsFinite(value);
        }

        private static bool IsFinite(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }

        private static bool IsPositiveFinite(double value)
        {
            return IsFinite(value) && value > 0;
        }

        private static int ClampByte(int value)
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

        private static Dictionary<string, int> CreateNamedColors()
        {
            Dictionary<string, int> colors = new Dictionary<string, int>(
                StringComparer.OrdinalIgnoreCase);
            colors["black"] = 0x000000;
            colors["white"] = 0xFFFFFF;
            colors["red"] = 0xFF0000;
            colors["green"] = 0x008000;
            colors["blue"] = 0x0000FF;
            colors["gray"] = 0x808080;
            colors["grey"] = 0x808080;
            colors["silver"] = 0xC0C0C0;
            colors["yellow"] = 0xFFFF00;
            colors["orange"] = 0xFFA500;
            colors["purple"] = 0x800080;
            colors["transparent"] = 0x000000;
            return colors;
        }

        private struct AspectRatio
        {
            public static AspectRatio Default
            {
                get
                {
                    return new AspectRatio
                    {
                        AlignX = 0.5,
                        AlignY = 0.5
                    };
                }
            }

            public bool None;
            public bool Slice;
            public double AlignX;
            public double AlignY;
        }

        private sealed class SvgStyleState
        {
            public SvgPaint Fill;
            public SvgPaint Stroke;
            public double StrokeWidth;
            public bool FillRuleEvenOdd;
            public bool DisplayNone;
            public bool VisibilityVisible;
            public double FillOpacity;
            public double StrokeOpacity;

            public static SvgStyleState CreateDefault()
            {
                return new SvgStyleState
                {
                    Fill = SvgPaint.FromColor(0, 0, 0, 255, "black"),
                    Stroke = SvgPaint.None,
                    StrokeWidth = 1,
                    FillOpacity = 1,
                    StrokeOpacity = 1,
                    VisibilityVisible = true
                };
            }
        }

        private sealed class SvgParseContext
        {
            private int _nodeCount;
            private bool _nodeLimitReported;
            private bool _depthLimitReported;

            public SvgParseContext(SvgDocument document)
            {
                Document = document;
            }

            public SvgDocument Document { get; private set; }

            public bool CanAddNode()
            {
                if (_nodeCount < MaxNodes)
                {
                    return true;
                }

                if (!_nodeLimitReported)
                {
                    _nodeLimitReported = true;
                    Document.AddWarning("节点数量超过 " + MaxNodes + " 上限，其余内容已忽略。");
                }

                return false;
            }

            public void CountNode()
            {
                _nodeCount++;
            }

            public void ReportDepthLimit()
            {
                if (_depthLimitReported)
                {
                    return;
                }

                _depthLimitReported = true;
                Document.AddWarning("嵌套层级超过 " + MaxDepth + " 上限，更深的内容已忽略。");
            }
        }
    }
}
