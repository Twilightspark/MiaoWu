using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using MiaoWu.Core.RichContent;
using MiaoWu.Core.Text;
using MiaoWu.Infrastructure.Json;

namespace MiaoWu.Infrastructure.RichContent
{
    /// <summary>
    /// 从数据文件读出的图表数据（已按上限等距抽样）。
    /// <see cref="TotalRows"/> 是文件里的数据行数，<see cref="UsedRows"/> 是实际画进图里的行数。
    /// </summary>
    public sealed class ChartData
    {
        public ChartData(
            IReadOnlyList<string> labels,
            IReadOnlyList<ChartSeries> series,
            int totalRows,
            int usedRows)
        {
            Labels = labels ?? Array.Empty<string>();
            Series = series ?? Array.Empty<ChartSeries>();
            TotalRows = totalRows;
            UsedRows = usedRows;
        }

        public IReadOnlyList<string> Labels { get; }

        public IReadOnlyList<ChartSeries> Series { get; }

        public int TotalRows { get; }

        public int UsedRows { get; }

        public bool Sampled
        {
            get { return UsedRows < TotalRows; }
        }
    }

    /// <summary>
    /// 图表数据文件加载：CSV / TSV（首行表头）与 JSON（对象数组），严格 UTF-8，最多 2 MB。
    /// 超过 <see cref="MaxPoints"/> 行时按等距抽样（保留首尾），避免把整张大表塞进消息流。
    /// 失败一律返回中文原因，不抛异常。
    /// </summary>
    public static class ChartDataLoader
    {
        /// <summary>数据文件字节上限；超过就拒绝，避免一次读进几十 MB。</summary>
        public const int MaxFileBytes = 2 * 1024 * 1024;

        /// <summary>单张图最多画多少个数据点；超过按等距抽样。</summary>
        public const int MaxPoints = 240;

        /// <summary>折线 / 柱状图最多几条系列（与内联规格一致）。</summary>
        public const int MaxSeries = 6;

        public static bool TryLoad(
            string fullPath,
            ChartDataReference reference,
            out ChartData data,
            out string error)
        {
            return TryLoad(fullPath, reference, MaxPoints, out data, out error);
        }

        public static bool TryLoad(
            string fullPath,
            ChartDataReference reference,
            int maxPoints,
            out ChartData data,
            out string error)
        {
            data = null;
            error = null;

            if (reference == null)
            {
                error = "缺少数据文件引用。";
                return false;
            }

            if (string.IsNullOrWhiteSpace(fullPath))
            {
                error = "数据文件路径为空。";
                return false;
            }

            byte[] bytes;
            try
            {
                var info = new FileInfo(fullPath);
                if (!info.Exists)
                {
                    error = "数据文件不存在或已被移动：" + reference.Path;
                    return false;
                }

                if (info.Length <= 0)
                {
                    error = "数据文件是空文件：" + reference.Path;
                    return false;
                }

                if (info.Length > MaxFileBytes)
                {
                    error = "数据文件超过 2 MB，请先汇总或截断：" + reference.Path;
                    return false;
                }

                bytes = File.ReadAllBytes(fullPath);
            }
            catch (Exception exception)
            {
                error = "读取数据文件失败：" + exception.Message;
                return false;
            }

            Utf8TextInfo text = Utf8Text.Read(bytes);
            if (!text.IsValid)
            {
                error = "数据文件不是 UTF-8 文本：" + reference.Path;
                return false;
            }

            Table table;
            string extension = Path.GetExtension(fullPath) ?? string.Empty;
            string head = text.Text.TrimStart();
            bool json = string.Equals(extension, ".json", StringComparison.OrdinalIgnoreCase)
                || head.StartsWith("[", StringComparison.Ordinal)
                || head.StartsWith("{", StringComparison.Ordinal);
            if (json)
            {
                if (!TryParseJsonTable(text.Text, out table, out error))
                {
                    return false;
                }
            }
            else
            {
                if (!TryParseDelimitedTable(text.Text, extension, out table, out error))
                {
                    return false;
                }
            }

            if (table.Headers.Count < 2)
            {
                error = "数据文件至少需要两列（分类列 + 数值列）。";
                return false;
            }

            int labelIndex = ResolveLabelColumn(table, reference, out error);
            if (labelIndex < 0)
            {
                return false;
            }

            var valueIndexes = new List<int>();
            if (!ResolveValueColumns(table, reference, labelIndex, valueIndexes, out error))
            {
                return false;
            }

            if (valueIndexes.Count == 0)
            {
                error = "数据文件里没有可用的数值列。";
                return false;
            }

            int totalRows = table.Rows.Count;
            if (totalRows == 0)
            {
                error = "数据文件只有表头，没有数据行。";
                return false;
            }

            int limit = Math.Max(2, maxPoints);
            List<int> indexes = SampleIndexes(totalRows, limit);
            var labels = new List<string>(indexes.Count);
            var columns = new List<double[]>(valueIndexes.Count);
            for (int column = 0; column < valueIndexes.Count; column++)
            {
                columns.Add(new double[indexes.Count]);
            }

            for (int sample = 0; sample < indexes.Count; sample++)
            {
                int rowIndex = indexes[sample];
                string[] row = table.Rows[rowIndex];
                string label = Cell(row, labelIndex);
                labels.Add(label.Length == 0 ? "—" : label);

                for (int column = 0; column < valueIndexes.Count; column++)
                {
                    int valueIndex = valueIndexes[column];
                    string raw = Cell(row, valueIndex);
                    if (raw.Length == 0)
                    {
                        columns[column][sample] = 0;
                        continue;
                    }

                    double number;
                    if (!double.TryParse(
                            raw,
                            NumberStyles.Float | NumberStyles.AllowThousands,
                            CultureInfo.InvariantCulture,
                            out number)
                        || double.IsNaN(number)
                        || double.IsInfinity(number))
                    {
                        error = "第 " + (rowIndex + 2) + " 行的「" + table.Headers[valueIndex]
                            + "」不是数字：" + raw;
                        return false;
                    }

                    columns[column][sample] = number;
                }
            }

            var series = new List<ChartSeries>(valueIndexes.Count);
            for (int column = 0; column < valueIndexes.Count; column++)
            {
                series.Add(new ChartSeries(table.Headers[valueIndexes[column]], columns[column]));
            }

            data = new ChartData(labels, series, totalRows, indexes.Count);
            return true;
        }

        /// <summary>等距抽样：行数超过上限时取均匀分布的下标，首行与末行一定保留。</summary>
        public static List<int> SampleIndexes(int totalRows, int maxPoints)
        {
            var indexes = new List<int>();
            if (totalRows <= 0)
            {
                return indexes;
            }

            int limit = Math.Max(2, maxPoints);
            if (totalRows <= limit)
            {
                for (int index = 0; index < totalRows; index++)
                {
                    indexes.Add(index);
                }

                return indexes;
            }

            int previous = -1;
            for (int sample = 0; sample < limit; sample++)
            {
                int index = (int)Math.Round(sample * (totalRows - 1.0) / (limit - 1), MidpointRounding.AwayFromZero);
                if (index != previous)
                {
                    indexes.Add(index);
                    previous = index;
                }
            }

            return indexes;
        }

        private static int ResolveLabelColumn(Table table, ChartDataReference reference, out string error)
        {
            error = null;
            if (string.IsNullOrEmpty(reference.LabelColumn))
            {
                return 0;
            }

            int index = FindColumn(table.Headers, reference.LabelColumn);
            if (index < 0)
            {
                error = "数据文件没有分类列「" + reference.LabelColumn + "」，可用列："
                    + string.Join("、", table.Headers);
                return -1;
            }

            return index;
        }

        private static bool ResolveValueColumns(
            Table table,
            ChartDataReference reference,
            int labelIndex,
            List<int> indexes,
            out string error)
        {
            error = null;
            if (reference.ValueColumns.Count > 0)
            {
                foreach (string column in reference.ValueColumns)
                {
                    int index = FindColumn(table.Headers, column);
                    if (index < 0)
                    {
                        error = "数据文件没有数值列「" + column + "」，可用列："
                            + string.Join("、", table.Headers);
                        return false;
                    }

                    if (index == labelIndex)
                    {
                        error = "分类列「" + column + "」不能同时作为数值列。";
                        return false;
                    }

                    indexes.Add(index);
                }

                return true;
            }

            // 未指定 y：取除分类列外、第一行能解析成数字的所有列。
            string[] firstRow = table.Rows.Count > 0 ? table.Rows[0] : null;
            for (int index = 0; index < table.Headers.Count; index++)
            {
                if (index == labelIndex)
                {
                    continue;
                }

                string raw = firstRow == null ? string.Empty : Cell(firstRow, index);
                double number;
                bool numeric = raw.Length > 0
                    && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out number);
                if (numeric)
                {
                    indexes.Add(index);
                }
            }

            if (indexes.Count > MaxSeries)
            {
                error = "数据文件有 " + indexes.Count + " 个数值列，请用 y 指定最多 "
                    + MaxSeries + " 个。";
                indexes.Clear();
                return false;
            }

            return true;
        }

        private static int FindColumn(IReadOnlyList<string> headers, string name)
        {
            for (int index = 0; index < headers.Count; index++)
            {
                if (string.Equals(headers[index], name, StringComparison.Ordinal))
                {
                    return index;
                }
            }

            for (int index = 0; index < headers.Count; index++)
            {
                if (string.Equals(headers[index], name, StringComparison.OrdinalIgnoreCase))
                {
                    return index;
                }
            }

            return -1;
        }

        private static string Cell(string[] row, int index)
        {
            return row != null && index >= 0 && index < row.Length
                ? (row[index] ?? string.Empty).Trim()
                : string.Empty;
        }

        private static bool TryParseDelimitedTable(string text, string extension, out Table table, out string error)
        {
            table = null;
            error = null;

            string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var content = new List<string>(lines.Length);
            foreach (string line in lines)
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    content.Add(line);
                }
            }

            if (content.Count == 0)
            {
                error = "数据文件是空的。";
                return false;
            }

            char delimiter = string.Equals(extension, ".tsv", StringComparison.OrdinalIgnoreCase)
                ? '\t'
                : DetectDelimiter(content[0]);

            List<string> headers = SplitLine(content[0], delimiter);
            for (int index = 0; index < headers.Count; index++)
            {
                headers[index] = headers[index].Trim();
            }

            if (headers.Count < 2)
            {
                error = "数据文件至少需要两列（分类列 + 数值列）。";
                return false;
            }

            var rows = new List<string[]>(content.Count - 1);
            for (int lineIndex = 1; lineIndex < content.Count; lineIndex++)
            {
                List<string> cells = SplitLine(content[lineIndex], delimiter);
                var row = new string[headers.Count];
                for (int column = 0; column < row.Length; column++)
                {
                    row[column] = column < cells.Count ? cells[column].Trim() : string.Empty;
                }

                rows.Add(row);
            }

            table = new Table(headers, rows);
            return true;
        }

        private static bool TryParseJsonTable(string text, out Table table, out string error)
        {
            table = null;
            error = null;

            JsonValue root;
            try
            {
                root = JsonParser.Parse(text);
            }
            catch (JsonParseException exception)
            {
                error = "JSON 数据文件解析失败：" + exception.Message;
                return false;
            }

            if (root == null || root.Kind != JsonKind.Array || root.Items.Count == 0)
            {
                error = "JSON 数据文件需要对象数组（每个对象的字段名就是列名）。";
                return false;
            }

            var headers = new List<string>();
            foreach (JsonValue item in root.Items)
            {
                if (item == null || item.Kind != JsonKind.Object)
                {
                    error = "JSON 数据文件里每一项都必须是对象。";
                    return false;
                }

                foreach (KeyValuePair<string, JsonValue> member in item.Members)
                {
                    if (FindColumn(headers, member.Key) < 0)
                    {
                        headers.Add(member.Key);
                    }
                }
            }

            if (headers.Count < 2)
            {
                error = "JSON 数据文件至少需要两个字段（分类字段 + 数值字段）。";
                return false;
            }

            var rows = new List<string[]>(root.Items.Count);
            foreach (JsonValue item in root.Items)
            {
                var row = new string[headers.Count];
                for (int column = 0; column < headers.Count; column++)
                {
                    JsonValue value = item.Get(headers[column]);
                    row[column] = FormatJsonCell(value);
                }

                rows.Add(row);
            }

            table = new Table(headers, rows);
            return true;
        }

        private static string FormatJsonCell(JsonValue value)
        {
            if (value == null || value.IsNull)
            {
                return string.Empty;
            }

            switch (value.Kind)
            {
                case JsonKind.String:
                    return value.AsString(string.Empty);
                case JsonKind.Number:
                    return value.AsDouble(0).ToString("R", CultureInfo.InvariantCulture);
                case JsonKind.Boolean:
                    return value.AsBoolean() ? "true" : "false";
                default:
                    return string.Empty;
            }
        }

        private static char DetectDelimiter(string headerLine)
        {
            int commas = CountOutsideQuotes(headerLine, ',');
            int tabs = CountOutsideQuotes(headerLine, '\t');
            int semicolons = CountOutsideQuotes(headerLine, ';');
            if (tabs > commas && tabs >= semicolons)
            {
                return '\t';
            }

            if (semicolons > commas)
            {
                return ';';
            }

            return ',';
        }

        private static int CountOutsideQuotes(string line, char candidate)
        {
            bool inQuotes = false;
            int count = 0;
            for (int index = 0; index < line.Length; index++)
            {
                char current = line[index];
                if (current == '"')
                {
                    inQuotes = !inQuotes;
                    continue;
                }

                if (!inQuotes && current == candidate)
                {
                    count++;
                }
            }

            return count;
        }

        private static List<string> SplitLine(string line, char delimiter)
        {
            var fields = new List<string>();
            var field = new StringBuilder();
            bool inQuotes = false;
            for (int index = 0; index < line.Length; index++)
            {
                char current = line[index];
                if (inQuotes)
                {
                    if (current == '"')
                    {
                        if (index + 1 < line.Length && line[index + 1] == '"')
                        {
                            field.Append('"');
                            index++;
                        }
                        else
                        {
                            inQuotes = false;
                        }
                    }
                    else
                    {
                        field.Append(current);
                    }

                    continue;
                }

                if (current == '"' && field.Length == 0)
                {
                    inQuotes = true;
                    continue;
                }

                if (current == delimiter)
                {
                    fields.Add(field.ToString());
                    field.Clear();
                    continue;
                }

                field.Append(current);
            }

            fields.Add(field.ToString());
            return fields;
        }

        /// <summary>解析后的二维表：表头 + 数据行（每行补齐到表头列数）。</summary>
        private sealed class Table
        {
            public Table(List<string> headers, List<string[]> rows)
            {
                Headers = headers;
                Rows = rows;
            }

            public List<string> Headers { get; }

            public List<string[]> Rows { get; }
        }
    }
}
