using System;
using System.Collections.Generic;
using System.Globalization;

namespace MiaoWu.Core.Documents
{
    /// <summary>
    /// SVG <c>d</c> 属性解析器。支持 M/m、L/l、H/h、V/v、C/c、S/s、Q/q、T/t、A/a、Z/z；
    /// H/V 归一化为 LineTo，S/T 按上一段控制点的镜像补齐，A/a 用不超过 90° 的若干段
    /// 三次贝塞尔近似。遇到残缺的尾部数据时保留已解析内容，不抛异常。
    /// </summary>
    public static class SvgPathParser
    {
        private const int MaxCommands = 200000;

        /// <summary>解析路径数据，返回归一化后的路径段；空输入或全部无效时返回空集合。</summary>
        public static IReadOnlyList<SvgPathCommand> Parse(string data)
        {
            List<SvgPathCommand> commands = new List<SvgPathCommand>();
            if (string.IsNullOrEmpty(data))
            {
                return commands;
            }

            try
            {
                new PathParserState(data, commands).Parse();
            }
            catch (Exception)
            {
                // 解析器是容错入口：保留已经成功解析的段，坏尾部直接丢弃。
            }

            return commands;
        }

        /// <summary>路径解析过程中的可变状态。</summary>
        private sealed class PathParserState
        {
            private readonly string _data;
            private readonly List<SvgPathCommand> _commands;
            private int _index;
            private double _currentX;
            private double _currentY;
            private double _startX;
            private double _startY;
            private double _lastCubicX;
            private double _lastCubicY;
            private double _lastQuadX;
            private double _lastQuadY;
            private bool _hasCubicControl;
            private bool _hasQuadControl;
            private int _commandCount;

            public PathParserState(string data, List<SvgPathCommand> commands)
            {
                _data = data;
                _commands = commands;
            }

            public void Parse()
            {
                char command = '\0';
                while (true)
                {
                    SvgNumberReader.SkipSeparators(_data, ref _index);
                    if (_index >= _data.Length)
                    {
                        break;
                    }

                    char current = _data[_index];
                    if (char.IsLetter(current))
                    {
                        if (!SvgNumberReader.IsPathCommand(current))
                        {
                            break;
                        }

                        command = current;
                        _index++;
                    }

                    if (command == '\0')
                    {
                        break;
                    }

                    if (!Execute(ref command))
                    {
                        break;
                    }

                    if (command == 'Z' || command == 'z')
                    {
                        // Z 没有参数；后面的裸数字没有意义，等下一个显式命令。
                        command = '\0';
                    }

                    _commandCount++;
                    if (_commandCount >= MaxCommands)
                    {
                        break;
                    }
                }
            }

            private bool Execute(ref char command)
            {
                bool relative = char.IsLower(command);
                switch (char.ToUpperInvariant(command))
                {
                    case 'M':
                        return ExecuteMoveTo(relative, ref command);
                    case 'L':
                        return ExecuteLineTo(relative);
                    case 'H':
                        return ExecuteHorizontal(relative);
                    case 'V':
                        return ExecuteVertical(relative);
                    case 'C':
                        return ExecuteCubic(relative);
                    case 'S':
                        return ExecuteSmoothCubic(relative);
                    case 'Q':
                        return ExecuteQuadratic(relative);
                    case 'T':
                        return ExecuteSmoothQuadratic(relative);
                    case 'A':
                        return ExecuteArc(relative);
                    case 'Z':
                        return ExecuteClose();
                    default:
                        return false;
                }
            }

            private bool ExecuteMoveTo(bool relative, ref char command)
            {
                double x;
                double y;
                if (!TryReadPair(out x, out y))
                {
                    return false;
                }

                if (relative)
                {
                    x += _currentX;
                    y += _currentY;
                }

                _currentX = x;
                _currentY = y;
                _startX = x;
                _startY = y;
                ResetControls();
                _commands.Add(new SvgPathCommand(SvgPathCommandKind.MoveTo, new SvgPoint(x, y)));

                // 后续成对的坐标按 LineTo 处理（SVG 规范要求）。
                command = relative ? 'l' : 'L';
                return true;
            }

            private bool ExecuteLineTo(bool relative)
            {
                double x;
                double y;
                if (!TryReadPair(out x, out y))
                {
                    return false;
                }

                if (relative)
                {
                    x += _currentX;
                    y += _currentY;
                }

                _currentX = x;
                _currentY = y;
                ResetControls();
                _commands.Add(new SvgPathCommand(SvgPathCommandKind.LineTo, new SvgPoint(x, y)));
                return true;
            }

            private bool ExecuteHorizontal(bool relative)
            {
                double x;
                if (!SvgNumberReader.TryReadNumber(_data, ref _index, out x))
                {
                    return false;
                }

                if (relative)
                {
                    x += _currentX;
                }

                _currentX = x;
                ResetControls();
                _commands.Add(new SvgPathCommand(
                    SvgPathCommandKind.LineTo,
                    new SvgPoint(_currentX, _currentY)));
                return true;
            }

            private bool ExecuteVertical(bool relative)
            {
                double y;
                if (!SvgNumberReader.TryReadNumber(_data, ref _index, out y))
                {
                    return false;
                }

                if (relative)
                {
                    y += _currentY;
                }

                _currentY = y;
                ResetControls();
                _commands.Add(new SvgPathCommand(
                    SvgPathCommandKind.LineTo,
                    new SvgPoint(_currentX, _currentY)));
                return true;
            }

            private bool ExecuteCubic(bool relative)
            {
                double[] values;
                if (!TryReadNumbers(6, out values))
                {
                    return false;
                }

                double c1x = values[0];
                double c1y = values[1];
                double c2x = values[2];
                double c2y = values[3];
                double x = values[4];
                double y = values[5];
                if (relative)
                {
                    c1x += _currentX;
                    c1y += _currentY;
                    c2x += _currentX;
                    c2y += _currentY;
                    x += _currentX;
                    y += _currentY;
                }

                _currentX = x;
                _currentY = y;
                _lastCubicX = c2x;
                _lastCubicY = c2y;
                _hasCubicControl = true;
                _hasQuadControl = false;
                _commands.Add(new SvgPathCommand(
                    SvgPathCommandKind.CubicBezier,
                    new SvgPoint(c1x, c1y),
                    new SvgPoint(c2x, c2y),
                    new SvgPoint(x, y)));
                return true;
            }

            private bool ExecuteSmoothCubic(bool relative)
            {
                double[] values;
                if (!TryReadNumbers(4, out values))
                {
                    return false;
                }

                double c2x = values[0];
                double c2y = values[1];
                double x = values[2];
                double y = values[3];
                if (relative)
                {
                    c2x += _currentX;
                    c2y += _currentY;
                    x += _currentX;
                    y += _currentY;
                }

                double c1x = _hasCubicControl ? 2 * _currentX - _lastCubicX : _currentX;
                double c1y = _hasCubicControl ? 2 * _currentY - _lastCubicY : _currentY;
                _currentX = x;
                _currentY = y;
                _lastCubicX = c2x;
                _lastCubicY = c2y;
                _hasCubicControl = true;
                _hasQuadControl = false;
                _commands.Add(new SvgPathCommand(
                    SvgPathCommandKind.CubicBezier,
                    new SvgPoint(c1x, c1y),
                    new SvgPoint(c2x, c2y),
                    new SvgPoint(x, y)));
                return true;
            }

            private bool ExecuteQuadratic(bool relative)
            {
                double[] values;
                if (!TryReadNumbers(4, out values))
                {
                    return false;
                }

                double controlX = values[0];
                double controlY = values[1];
                double x = values[2];
                double y = values[3];
                if (relative)
                {
                    controlX += _currentX;
                    controlY += _currentY;
                    x += _currentX;
                    y += _currentY;
                }

                _currentX = x;
                _currentY = y;
                _lastQuadX = controlX;
                _lastQuadY = controlY;
                _hasQuadControl = true;
                _hasCubicControl = false;
                _commands.Add(new SvgPathCommand(
                    SvgPathCommandKind.QuadraticBezier,
                    new SvgPoint(controlX, controlY),
                    new SvgPoint(x, y)));
                return true;
            }

            private bool ExecuteSmoothQuadratic(bool relative)
            {
                double x;
                double y;
                if (!TryReadPair(out x, out y))
                {
                    return false;
                }

                if (relative)
                {
                    x += _currentX;
                    y += _currentY;
                }

                double controlX = _hasQuadControl ? 2 * _currentX - _lastQuadX : _currentX;
                double controlY = _hasQuadControl ? 2 * _currentY - _lastQuadY : _currentY;
                _currentX = x;
                _currentY = y;
                _lastQuadX = controlX;
                _lastQuadY = controlY;
                _hasQuadControl = true;
                _hasCubicControl = false;
                _commands.Add(new SvgPathCommand(
                    SvgPathCommandKind.QuadraticBezier,
                    new SvgPoint(controlX, controlY),
                    new SvgPoint(x, y)));
                return true;
            }

            private bool ExecuteArc(bool relative)
            {
                double rx;
                double ry;
                double rotation;
                bool largeArc;
                bool sweep;
                double x;
                double y;
                if (!SvgNumberReader.TryReadNumber(_data, ref _index, out rx)
                    || !SvgNumberReader.TryReadNumber(_data, ref _index, out ry)
                    || !SvgNumberReader.TryReadNumber(_data, ref _index, out rotation)
                    || !SvgNumberReader.TryReadFlag(_data, ref _index, out largeArc)
                    || !SvgNumberReader.TryReadFlag(_data, ref _index, out sweep)
                    || !SvgNumberReader.TryReadNumber(_data, ref _index, out x)
                    || !SvgNumberReader.TryReadNumber(_data, ref _index, out y))
                {
                    return false;
                }

                if (relative)
                {
                    x += _currentX;
                    y += _currentY;
                }

                if (rx == 0 || ry == 0)
                {
                    _commands.Add(new SvgPathCommand(
                        SvgPathCommandKind.LineTo,
                        new SvgPoint(x, y)));
                }
                else if (Math.Abs(x - _currentX) > 0.0000001 || Math.Abs(y - _currentY) > 0.0000001)
                {
                    AppendArc(rx, ry, rotation, largeArc, sweep, x, y);
                }

                _currentX = x;
                _currentY = y;
                ResetControls();
                return true;
            }

            private bool ExecuteClose()
            {
                _commands.Add(new SvgPathCommand(SvgPathCommandKind.Close));
                _currentX = _startX;
                _currentY = _startY;
                ResetControls();
                return true;
            }

            /// <summary>
            /// 用端点参数（SVG 规范 F.6.5）求椭圆弧中心，再把弧按不超过 90° 切成
            /// 三次贝塞尔段。每段控制点长度取 4/3·tan(Δθ/4)。
            /// </summary>
            private void AppendArc(
                double rx,
                double ry,
                double rotationDegrees,
                bool largeArc,
                bool sweep,
                double endX,
                double endY)
            {
                double startX = _currentX;
                double startY = _currentY;
                rx = Math.Abs(rx);
                ry = Math.Abs(ry);

                double phi = rotationDegrees * Math.PI / 180.0;
                double cosPhi = Math.Cos(phi);
                double sinPhi = Math.Sin(phi);

                double halfDx = (startX - endX) / 2.0;
                double halfDy = (startY - endY) / 2.0;
                double x1p = cosPhi * halfDx + sinPhi * halfDy;
                double y1p = -sinPhi * halfDx + cosPhi * halfDy;

                double rxSq = rx * rx;
                double rySq = ry * ry;
                double x1pSq = x1p * x1p;
                double y1pSq = y1p * y1p;
                double lambda = x1pSq / rxSq + y1pSq / rySq;
                if (lambda > 1)
                {
                    double scale = Math.Sqrt(lambda);
                    rx *= scale;
                    ry *= scale;
                    rxSq = rx * rx;
                    rySq = ry * ry;
                }

                double numerator = rxSq * rySq - rxSq * y1pSq - rySq * x1pSq;
                double denominator = rxSq * y1pSq + rySq * x1pSq;
                double coefficient = 0;
                if (denominator > 0 && numerator > 0)
                {
                    double sign = largeArc == sweep ? -1.0 : 1.0;
                    coefficient = sign * Math.Sqrt(numerator / denominator);
                }

                double cxp = coefficient * rx * y1p / ry;
                double cyp = -coefficient * ry * x1p / rx;
                double centerX = cosPhi * cxp - sinPhi * cyp + (startX + endX) / 2.0;
                double centerY = sinPhi * cxp + cosPhi * cyp + (startY + endY) / 2.0;

                double ux = (x1p - cxp) / rx;
                double uy = (y1p - cyp) / ry;
                double vx = (-x1p - cxp) / rx;
                double vy = (-y1p - cyp) / ry;
                double theta1 = VectorAngle(1.0, 0.0, ux, uy);
                double deltaTheta = VectorAngle(ux, uy, vx, vy);
                if (!sweep && deltaTheta > 0)
                {
                    deltaTheta -= 2.0 * Math.PI;
                }
                else if (sweep && deltaTheta < 0)
                {
                    deltaTheta += 2.0 * Math.PI;
                }

                int segments = (int)Math.Ceiling(Math.Abs(deltaTheta) / (Math.PI / 2.0));
                if (segments < 1)
                {
                    segments = 1;
                }

                if (segments > 4)
                {
                    segments = 4;
                }

                double segmentAngle = deltaTheta / segments;
                double alpha = (4.0 / 3.0) * Math.Tan(segmentAngle / 4.0);

                for (int i = 0; i < segments; i++)
                {
                    double thetaA = theta1 + segmentAngle * i;
                    double thetaB = thetaA + segmentAngle;
                    SvgPoint first = PointOnEllipse(
                        centerX,
                        centerY,
                        rx,
                        ry,
                        cosPhi,
                        sinPhi,
                        thetaA);
                    SvgPoint last = i == segments - 1
                        ? new SvgPoint(endX, endY)
                        : PointOnEllipse(centerX, centerY, rx, ry, cosPhi, sinPhi, thetaB);
                    SvgPoint firstDerivative = DerivativeOnEllipse(
                        rx,
                        ry,
                        cosPhi,
                        sinPhi,
                        thetaA);
                    SvgPoint lastDerivative = DerivativeOnEllipse(
                        rx,
                        ry,
                        cosPhi,
                        sinPhi,
                        thetaB);

                    _commands.Add(new SvgPathCommand(
                        SvgPathCommandKind.CubicBezier,
                        new SvgPoint(
                            first.X + alpha * firstDerivative.X,
                            first.Y + alpha * firstDerivative.Y),
                        new SvgPoint(
                            last.X - alpha * lastDerivative.X,
                            last.Y - alpha * lastDerivative.Y),
                        last));
                }
            }

            private static SvgPoint PointOnEllipse(
                double centerX,
                double centerY,
                double rx,
                double ry,
                double cosPhi,
                double sinPhi,
                double theta)
            {
                double cosTheta = Math.Cos(theta);
                double sinTheta = Math.Sin(theta);
                return new SvgPoint(
                    centerX + rx * cosTheta * cosPhi - ry * sinTheta * sinPhi,
                    centerY + rx * cosTheta * sinPhi + ry * sinTheta * cosPhi);
            }

            private static SvgPoint DerivativeOnEllipse(
                double rx,
                double ry,
                double cosPhi,
                double sinPhi,
                double theta)
            {
                double cosTheta = Math.Cos(theta);
                double sinTheta = Math.Sin(theta);
                return new SvgPoint(
                    -rx * sinTheta * cosPhi - ry * cosTheta * sinPhi,
                    -rx * sinTheta * sinPhi + ry * cosTheta * cosPhi);
            }

            private static double VectorAngle(
                double ux,
                double uy,
                double vx,
                double vy)
            {
                double lengths = Math.Sqrt((ux * ux + uy * uy) * (vx * vx + vy * vy));
                if (lengths == 0)
                {
                    return 0;
                }

                double cosine = (ux * vx + uy * vy) / lengths;
                if (cosine > 1)
                {
                    cosine = 1;
                }
                else if (cosine < -1)
                {
                    cosine = -1;
                }

                double sign = ux * vy - uy * vx < 0 ? -1.0 : 1.0;
                return sign * Math.Acos(cosine);
            }

            private bool TryReadPair(out double x, out double y)
            {
                x = 0;
                y = 0;
                if (!SvgNumberReader.TryReadNumber(_data, ref _index, out x))
                {
                    return false;
                }

                return SvgNumberReader.TryReadNumber(_data, ref _index, out y);
            }

            private bool TryReadNumbers(int count, out double[] values)
            {
                values = new double[count];
                for (int i = 0; i < count; i++)
                {
                    if (!SvgNumberReader.TryReadNumber(_data, ref _index, out values[i]))
                    {
                        return false;
                    }
                }

                return true;
            }

            private void ResetControls()
            {
                _hasCubicControl = false;
                _hasQuadControl = false;
            }
        }
    }

    /// <summary>SVG 数字扫描器；路径、viewBox 与 transform 共用。</summary>
    internal static class SvgNumberReader
    {
        /// <summary>跳过空白与逗号。</summary>
        public static void SkipSeparators(string text, ref int index)
        {
            if (text == null)
            {
                return;
            }

            while (index < text.Length)
            {
                char current = text[index];
                if (current == ',' || char.IsWhiteSpace(current))
                {
                    index++;
                }
                else
                {
                    break;
                }
            }
        }

        /// <summary>读取一个 SVG 数字（支持符号、小数与指数），失败时不移动读取位置。</summary>
        public static bool TryReadNumber(string text, ref int index, out double value)
        {
            value = 0;
            if (text == null)
            {
                return false;
            }

            SkipSeparators(text, ref index);
            int start = index;
            int cursor = index;
            if (cursor < text.Length && (text[cursor] == '+' || text[cursor] == '-'))
            {
                cursor++;
            }

            int digits = 0;
            while (cursor < text.Length && IsDigit(text[cursor]))
            {
                cursor++;
                digits++;
            }

            if (cursor < text.Length && text[cursor] == '.')
            {
                cursor++;
                while (cursor < text.Length && IsDigit(text[cursor]))
                {
                    cursor++;
                    digits++;
                }
            }

            if (digits == 0)
            {
                index = start;
                return false;
            }

            if (cursor < text.Length && (text[cursor] == 'e' || text[cursor] == 'E'))
            {
                int exponentStart = cursor;
                int exponentCursor = cursor + 1;
                if (exponentCursor < text.Length
                    && (text[exponentCursor] == '+' || text[exponentCursor] == '-'))
                {
                    exponentCursor++;
                }

                int exponentDigits = 0;
                while (exponentCursor < text.Length && IsDigit(text[exponentCursor]))
                {
                    exponentCursor++;
                    exponentDigits++;
                }

                if (exponentDigits > 0)
                {
                    cursor = exponentCursor;
                }
                else
                {
                    cursor = exponentStart;
                }
            }

            double parsed;
            if (!double.TryParse(
                text.Substring(start, cursor - start),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out parsed))
            {
                index = start;
                return false;
            }

            value = parsed;
            index = cursor;
            return true;
        }

        /// <summary>读取圆弧标志位（单个 0 或 1）。</summary>
        public static bool TryReadFlag(string text, ref int index, out bool value)
        {
            value = false;
            if (text == null)
            {
                return false;
            }

            SkipSeparators(text, ref index);
            if (index >= text.Length)
            {
                return false;
            }

            char current = text[index];
            if (current == '0' || current == '1')
            {
                value = current == '1';
                index++;
                return true;
            }

            return false;
        }

        /// <summary>是否为路径命令字母。</summary>
        public static bool IsPathCommand(char value)
        {
            switch (value)
            {
                case 'M':
                case 'm':
                case 'L':
                case 'l':
                case 'H':
                case 'h':
                case 'V':
                case 'v':
                case 'C':
                case 'c':
                case 'S':
                case 's':
                case 'Q':
                case 'q':
                case 'T':
                case 't':
                case 'A':
                case 'a':
                case 'Z':
                case 'z':
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsDigit(char value)
        {
            return value >= '0' && value <= '9';
        }
    }
}
