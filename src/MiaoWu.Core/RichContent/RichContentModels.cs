using System;
using System.Collections.Generic;

namespace MiaoWu.Core.RichContent
{
    /// <summary>回答里可渲染的图表类型。</summary>
    public enum ChartKind
    {
        Line,
        Bar,
        Pie
    }

    /// <summary>一条数据系列：在 <see cref="ChartSpec.Labels"/> 同一组标签上的取值；饼图不使用。</summary>
    public sealed class ChartSeries
    {
        public ChartSeries(string name, IReadOnlyList<double> values)
        {
            Name = name ?? string.Empty;
            Values = RichContentCollections.Copy(values);
        }

        /// <summary>系列名，图例显示；可能为空（单系列时退化为“数值”）。</summary>
        public string Name { get; }

        /// <summary>与 <see cref="ChartSpec.Labels"/> 等长的数值。</summary>
        public IReadOnlyList<double> Values { get; }
    }

    /// <summary>饼图的一个切片。</summary>
    public sealed class ChartSlice
    {
        public ChartSlice(string label, double value)
        {
            Label = label ?? string.Empty;
            Value = value;
        }

        public string Label { get; }

        /// <summary>切片数值；必须为非负数，且所有切片之和大于 0。</summary>
        public double Value { get; }
    }

    /// <summary>
    /// 图表数据指向工作区里的一个数据文件：CSV / TSV / JSON，避免把成百上千个数值写进回答。
    /// 列名留空时按“第一列是分类、其余数值列是系列”推断。
    /// </summary>
    public sealed class ChartDataReference
    {
        public ChartDataReference(string path, string labelColumn, IReadOnlyList<string> valueColumns)
        {
            Path = path ?? string.Empty;
            LabelColumn = labelColumn ?? string.Empty;
            ValueColumns = RichContentCollections.Copy(valueColumns);
        }

        /// <summary>工作区相对路径。</summary>
        public string Path { get; }

        /// <summary>分类列名；空串表示第一列。</summary>
        public string LabelColumn { get; }

        /// <summary>数值列名；为空时取除分类列外的全部数值列。</summary>
        public IReadOnlyList<string> ValueColumns { get; }
    }

    /// <summary>
    /// 一张图表的只读规格：折线 / 柱状用 labels + series，饼图用 slices。
    /// 也可以只带一个 <see cref="DataReference"/>，由渲染层从数据文件补齐后再画。
    /// </summary>
    public sealed class ChartSpec
    {
        public ChartSpec(
            ChartKind kind,
            string title,
            string unit,
            IReadOnlyList<string> labels,
            IReadOnlyList<ChartSeries> series,
            IReadOnlyList<ChartSlice> slices)
            : this(kind, title, unit, labels, series, slices, null)
        {
        }

        public ChartSpec(
            ChartKind kind,
            string title,
            string unit,
            IReadOnlyList<string> labels,
            IReadOnlyList<ChartSeries> series,
            IReadOnlyList<ChartSlice> slices,
            ChartDataReference dataReference)
        {
            Kind = kind;
            Title = title ?? string.Empty;
            Unit = unit ?? string.Empty;
            Labels = RichContentCollections.Copy(labels);
            Series = RichContentCollections.Copy(series);
            Slices = RichContentCollections.Copy(slices);
            DataReference = dataReference;
        }

        public ChartKind Kind { get; }

        /// <summary>图表标题；为空时渲染层用“图表”。</summary>
        public string Title { get; }

        /// <summary>单位（例如“次”“MB”）；为空时不显示。</summary>
        public string Unit { get; }

        public IReadOnlyList<string> Labels { get; }

        public IReadOnlyList<ChartSeries> Series { get; }

        public IReadOnlyList<ChartSlice> Slices { get; }

        /// <summary>数据文件引用；内联数据时为 null。</summary>
        public ChartDataReference DataReference { get; }

        public bool HasDataReference
        {
            get { return DataReference != null; }
        }

        public bool IsPie
        {
            get { return Kind == ChartKind.Pie; }
        }

        /// <summary>数据文件读完后生成最终规格：保留类型 / 标题 / 单位，换成文件里的数据。</summary>
        public ChartSpec WithData(IReadOnlyList<string> labels, IReadOnlyList<ChartSeries> series)
        {
            // 保留 DataReference：卡片来源说明与“这是文件数据”的判断都靠它，
            // 补完数据后不该退化成一张来源不明的内联图。
            return new ChartSpec(Kind, Title, Unit, labels, series, null, DataReference);
        }

        /// <summary>数据文件读完后生成最终饼图规格。</summary>
        public ChartSpec WithSlices(IReadOnlyList<ChartSlice> slices)
        {
            return new ChartSpec(Kind, Title, Unit, null, null, slices, DataReference);
        }
    }

    /// <summary>文件索引里的一行。</summary>
    public sealed class FileIndexItem
    {
        public FileIndexItem(string path, string note)
        {
            Path = path ?? string.Empty;
            Note = note ?? string.Empty;
        }

        /// <summary>工作区相对路径（正斜杠或反斜杠都接受）。</summary>
        public string Path { get; }

        /// <summary>一句说明；可为空。</summary>
        public string Note { get; }
    }

    /// <summary>文件索引块：把一批工作区文件列成可点开的行。</summary>
    public sealed class FileIndexSpec
    {
        public FileIndexSpec(string title, IReadOnlyList<FileIndexItem> items)
        {
            Title = title ?? string.Empty;
            Items = RichContentCollections.Copy(items);
        }

        public string Title { get; }

        public IReadOnlyList<FileIndexItem> Items { get; }
    }

    /// <summary>回答里嵌入的一张工作区图片。</summary>
    public sealed class ImageSpec
    {
        public ImageSpec(string path, string caption)
        {
            Path = path ?? string.Empty;
            Caption = caption ?? string.Empty;
        }

        /// <summary>工作区相对路径。</summary>
        public string Path { get; }

        /// <summary>图注；可为空。</summary>
        public string Caption { get; }
    }

    /// <summary>把外部列表复制为只读快照，保证模型构造后不可变。</summary>
    internal static class RichContentCollections
    {
        internal static IReadOnlyList<T> Copy<T>(IReadOnlyList<T> items)
        {
            if (items == null || items.Count == 0)
            {
                return Array.Empty<T>();
            }

            List<T> copy = new List<T>(items.Count);
            for (int index = 0; index < items.Count; index++)
            {
                copy.Add(items[index]);
            }

            return copy.AsReadOnly();
        }
    }
}
