using System;
using System.Collections.Generic;
using MiaoWu.Core.RichContent;
using MiaoWu.Infrastructure.Json;

namespace MiaoWu.Infrastructure.RichContent
{
    /// <summary>
    /// 回答里三种围栏富内容块（<c>chart</c> / <c>files</c> / <c>image</c>）的 JSON 解析与校验。
    /// 解析失败返回中文原因，由渲染层退回显示原始围栏，不在这里抛异常。
    /// </summary>
    public static class RichContentParser
    {
        /// <summary>折线 / 柱状图最多 12 个分类标签。</summary>
        public const int MaxChartLabels = 12;

        /// <summary>一张图最多 6 条系列。</summary>
        public const int MaxChartSeries = 6;

        /// <summary>饼图最多 12 个切片。</summary>
        public const int MaxPieSlices = 12;

        /// <summary>文件索引最多 50 行。</summary>
        public const int MaxFileItems = 50;

        /// <summary>数值绝对值上限，避免渲染刻度溢出。</summary>
        private const double MaxMagnitude = 1e12;

        private const int MaxTitleLength = 80;
        private const int MaxUnitLength = 16;
        private const int MaxLabelLength = 24;
        private const int MaxNoteLength = 120;
        private const int MaxCaptionLength = 200;
        private const int MaxPathLength = 400;

        /// <summary>解析 chart 围栏：折线 / 柱状（labels + series）或饼图（items）。</summary>
        public static bool TryParseChart(string payload, out ChartSpec spec, out string error)
        {
            spec = null;
            error = null;

            JsonValue root;
            if (!TryReadObject(payload, out root, out error))
            {
                return false;
            }

            string type = Clip(ReadString(root, "type"), 16);
            if (string.IsNullOrEmpty(type))
            {
                type = "line";
            }

            ChartKind kind;
            if (string.Equals(type, "line", StringComparison.OrdinalIgnoreCase))
            {
                kind = ChartKind.Line;
            }
            else if (string.Equals(type, "bar", StringComparison.OrdinalIgnoreCase)
                || string.Equals(type, "column", StringComparison.OrdinalIgnoreCase))
            {
                kind = ChartKind.Bar;
            }
            else if (string.Equals(type, "pie", StringComparison.OrdinalIgnoreCase))
            {
                kind = ChartKind.Pie;
            }
            else
            {
                error = "不支持的图表类型“" + type + "”，可用 line / bar / pie。";
                return false;
            }

            string title = Clip(ReadString(root, "title"), MaxTitleLength);
            string unit = Clip(ReadString(root, "unit"), MaxUnitLength);

            string dataPath = ReadString(root, "data");
            if (!string.IsNullOrWhiteSpace(dataPath))
            {
                return TryParseDataChart(root, kind, title, unit, dataPath.Trim(), out spec, out error);
            }

            if (kind == ChartKind.Pie)
            {
                return TryParsePie(root, title, unit, out spec, out error);
            }

            return TryParseSeriesChart(root, kind, title, unit, out spec, out error);
        }

        /// <summary>
        /// 解析“指向数据文件”的图表：只校验列名，不读文件（读取与抽样在渲染层按工作区沙箱做）。
        /// </summary>
        private static bool TryParseDataChart(
            JsonValue root,
            ChartKind kind,
            string title,
            string unit,
            string dataPath,
            out ChartSpec spec,
            out string error)
        {
            spec = null;
            error = null;

            if (dataPath.Length > MaxPathLength)
            {
                error = "数据文件路径过长。";
                return false;
            }

            if (root.ContainsKey("labels") || root.ContainsKey("series") || root.ContainsKey("items"))
            {
                error = "data 与内联的 labels / series / items 只能二选一。";
                return false;
            }

            string labelColumn = Clean(ReadString(root, kind == ChartKind.Pie ? "label" : "x"));
            if (labelColumn.Length == 0)
            {
                // 两种写法都认：饼图也可用 x，折线 / 柱状也可用 label。
                labelColumn = Clean(ReadString(root, kind == ChartKind.Pie ? "x" : "label"));
            }

            var valueColumns = new List<string>();
            JsonValue value = root.Get("y");
            if (value != null)
            {
                if (value.Kind == JsonKind.String)
                {
                    string single = Clean(value.AsString(null));
                    if (single.Length > 0)
                    {
                        valueColumns.Add(single);
                    }
                }
                else if (value.Kind == JsonKind.Array)
                {
                    foreach (JsonValue item in value.Items)
                    {
                        if (item == null || item.Kind != JsonKind.String)
                        {
                            error = "y 里的每一项都必须是列名。";
                            return false;
                        }

                        string column = Clean(item.AsString(null));
                        if (column.Length > 0)
                        {
                            valueColumns.Add(column);
                        }
                    }
                }
                else
                {
                    error = "y 必须是列名或列名数组。";
                    return false;
                }
            }

            if (valueColumns.Count == 0 && kind == ChartKind.Pie)
            {
                string singleValue = Clean(ReadString(root, "value"));
                if (singleValue.Length > 0)
                {
                    valueColumns.Add(singleValue);
                }
            }

            if (valueColumns.Count > MaxChartSeries)
            {
                error = "数据文件最多指定 " + MaxChartSeries + " 个数值列。";
                return false;
            }

            spec = new ChartSpec(
                kind,
                title,
                unit,
                null,
                null,
                null,
                new ChartDataReference(dataPath, labelColumn, valueColumns));
            return true;
        }

        /// <summary>解析 files 围栏：{title?, items:[{path, note?}]}。</summary>
        public static bool TryParseFiles(string payload, out FileIndexSpec spec, out string error)
        {
            spec = null;
            error = null;

            JsonValue root;
            if (!TryReadObject(payload, out root, out error))
            {
                return false;
            }

            IReadOnlyList<JsonValue> items = ReadArray(root, "items");
            if (items == null || items.Count == 0)
            {
                error = "文件索引需要非空的 items 数组。";
                return false;
            }

            if (items.Count > MaxFileItems)
            {
                error = "文件索引最多 " + MaxFileItems + " 行。";
                return false;
            }

            var parsed = new List<FileIndexItem>(items.Count);
            foreach (JsonValue item in items)
            {
                if (item == null || item.Kind != JsonKind.Object)
                {
                    error = "items 里每一项都必须是对象（path + 可选 note）。";
                    return false;
                }

                string path = Clip(ReadString(item, "path"), MaxPathLength);
                if (string.IsNullOrEmpty(path))
                {
                    error = "文件索引的每一项都要有 path。";
                    return false;
                }

                parsed.Add(new FileIndexItem(path, Clip(ReadString(item, "note"), MaxNoteLength)));
            }

            spec = new FileIndexSpec(Clip(ReadString(root, "title"), MaxTitleLength), parsed);
            return true;
        }

        /// <summary>解析 image 围栏：{path, caption?}。</summary>
        public static bool TryParseImage(string payload, out ImageSpec spec, out string error)
        {
            spec = null;
            error = null;

            JsonValue root;
            if (!TryReadObject(payload, out root, out error))
            {
                return false;
            }

            string path = Clip(ReadString(root, "path"), MaxPathLength);
            if (string.IsNullOrEmpty(path))
            {
                error = "图片块需要工作区内的 path。";
                return false;
            }

            spec = new ImageSpec(path, Clip(ReadString(root, "caption"), MaxCaptionLength));
            return true;
        }

        private static bool TryParseSeriesChart(
            JsonValue root,
            ChartKind kind,
            string title,
            string unit,
            out ChartSpec spec,
            out string error)
        {
            spec = null;
            error = null;

            JsonValue labelsValue = root.Get("labels");
            IReadOnlyList<JsonValue> labelItems = labelsValue == null ? null : labelsValue.Items;
            if (labelsValue != null && labelsValue.Kind != JsonKind.Array)
            {
                error = "labels 必须是数组。";
                return false;
            }

            if (labelItems == null || labelItems.Count == 0)
            {
                error = "图表需要 labels 数组（至少 1 个分类）。";
                return false;
            }

            if (labelItems.Count > MaxChartLabels)
            {
                error = "图表最多 " + MaxChartLabels + " 个分类。";
                return false;
            }

            var labels = new List<string>(labelItems.Count);
            foreach (JsonValue label in labelItems)
            {
                if (label == null || label.Kind != JsonKind.String)
                {
                    error = "labels 里每一项都必须是字符串。";
                    return false;
                }

                labels.Add(Clip(label.AsString(string.Empty), MaxLabelLength));
            }

            IReadOnlyList<JsonValue> seriesItems = ReadArray(root, "series");
            if (seriesItems == null || seriesItems.Count == 0)
            {
                error = "图表需要 series 数组（每项 name + values）。";
                return false;
            }

            if (seriesItems.Count > MaxChartSeries)
            {
                error = "一张图最多 " + MaxChartSeries + " 条系列。";
                return false;
            }

            var series = new List<ChartSeries>(seriesItems.Count);
            for (int seriesIndex = 0; seriesIndex < seriesItems.Count; seriesIndex++)
            {
                JsonValue item = seriesItems[seriesIndex];
                if (item == null || item.Kind != JsonKind.Object)
                {
                    error = "第 " + (seriesIndex + 1) + " 条系列必须是对象（name + values）。";
                    return false;
                }

                IReadOnlyList<JsonValue> values = ReadArray(item, "values");
                if (values == null)
                {
                    error = "第 " + (seriesIndex + 1) + " 条系列缺少 values 数组。";
                    return false;
                }

                if (values.Count != labels.Count)
                {
                    error = "第 " + (seriesIndex + 1) + " 条系列有 "
                        + values.Count
                        + " 个数值，与 labels 的 " + labels.Count + " 个不一致。";
                    return false;
                }

                var numbers = new double[values.Count];
                for (int valueIndex = 0; valueIndex < values.Count; valueIndex++)
                {
                    double number;
                    if (!TryReadNumber(values[valueIndex], out number, out error))
                    {
                        error = "第 " + (seriesIndex + 1) + " 条系列的第 " + (valueIndex + 1) + " 个数值无效：" + error;
                        return false;
                    }

                    numbers[valueIndex] = number;
                }

                series.Add(new ChartSeries(Clip(ReadString(item, "name"), MaxLabelLength), numbers));
            }

            spec = new ChartSpec(kind, title, unit, labels, series, null);
            return true;
        }

        private static bool TryParsePie(
            JsonValue root,
            string title,
            string unit,
            out ChartSpec spec,
            out string error)
        {
            spec = null;
            error = null;

            IReadOnlyList<JsonValue> items = ReadArray(root, "items");
            if (items == null || items.Count == 0)
            {
                error = "饼图需要非空的 items 数组（label + value）。";
                return false;
            }

            if (items.Count > MaxPieSlices)
            {
                error = "饼图最多 " + MaxPieSlices + " 个切片。";
                return false;
            }

            var slices = new List<ChartSlice>(items.Count);
            double total = 0;
            foreach (JsonValue item in items)
            {
                if (item == null || item.Kind != JsonKind.Object)
                {
                    error = "饼图的每一项必须是对象（label + value）。";
                    return false;
                }

                string label = Clip(ReadString(item, "label"), MaxLabelLength);
                if (string.IsNullOrEmpty(label))
                {
                    label = Clip(ReadString(item, "name"), MaxLabelLength);
                }

                double value;
                if (!TryReadNumber(item.Get("value"), out value, out error))
                {
                    return false;
                }

                if (value < 0)
                {
                    error = "饼图的数值不能为负：" + label + "。";
                    return false;
                }

                total += value;
                slices.Add(new ChartSlice(label, value));
            }

            if (total <= 0)
            {
                error = "饼图所有切片之和必须大于 0。";
                return false;
            }

            spec = new ChartSpec(ChartKind.Pie, title, unit, null, null, slices);
            return true;
        }

        private static bool TryReadNumber(JsonValue value, out double number, out string error)
        {
            number = 0;
            error = null;
            if (value == null || value.Kind != JsonKind.Number)
            {
                error = "不是数字。";
                return false;
            }

            number = value.AsDouble(0);
            if (double.IsNaN(number) || double.IsInfinity(number))
            {
                error = "数字无效。";
                return false;
            }

            if (Math.Abs(number) > MaxMagnitude)
            {
                error = "数字超出可渲染范围。";
                return false;
            }

            return true;
        }

        private static bool TryReadObject(string payload, out JsonValue root, out string error)
        {
            root = null;
            error = null;
            if (string.IsNullOrWhiteSpace(payload))
            {
                error = "块内容是空的，需要一段 JSON。";
                return false;
            }

            try
            {
                root = JsonParser.Parse(payload);
            }
            catch (JsonParseException exception)
            {
                error = "JSON 解析失败：" + exception.Message;
                return false;
            }

            if (root == null || root.Kind != JsonKind.Object)
            {
                error = "块内容必须是一个 JSON 对象。";
                return false;
            }

            return true;
        }

        private static string ReadString(JsonValue value, string name)
        {
            if (value == null)
            {
                return null;
            }

            JsonValue member = value.Get(name);
            return member == null || member.Kind != JsonKind.String ? null : member.AsString(null);
        }

        /// <summary>读取一个必需的数组字段；缺失或类型不对时返回 null。</summary>
        private static IReadOnlyList<JsonValue> ReadArray(JsonValue value, string name)
        {
            if (value == null)
            {
                return null;
            }

            JsonValue member = value.Get(name);
            return member == null || member.Kind != JsonKind.Array ? null : member.Items;
        }

        /// <summary>去掉首尾空白并按字符数截断（补省略号），用于标题 / 标签这类展示字段。</summary>
        private static string Clip(string text, int max)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return string.Empty;
            }

            string trimmed = text.Trim();
            return trimmed.Length <= max ? trimmed : trimmed.Substring(0, max) + "…";
        }

        /// <summary>列名这类要原样拿去匹配的字段：只去首尾空白，不截断。</summary>
        private static string Clean(string text)
        {
            return string.IsNullOrWhiteSpace(text) ? string.Empty : text.Trim();
        }
    }
}
