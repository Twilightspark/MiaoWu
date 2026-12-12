using System;
using System.Collections.Generic;
using System.IO;

namespace MiaoWu.Core.Documents
{
    /// <summary>可预览的 OOXML 办公文档类型。旧版二进制格式（.doc/.xls/.ppt）不在此列。</summary>
    public enum OfficePreviewKind
    {
        /// <summary>Word 文档（.docx）。</summary>
        Word,

        /// <summary>Excel 工作簿（.xlsx）。</summary>
        Excel,

        /// <summary>PowerPoint 演示文稿（.pptx）。</summary>
        PowerPoint
    }

    /// <summary>
    /// 一次只读 Office 预览的结果。三种文档共用同一个外壳，只有与 <see cref="Kind"/>
    /// 对应的集合会被填充，其余集合保持为空。解析失败、格式不支持或内容被截断都不抛异常，
    /// 分别用 <see cref="Warning"/> 与 <see cref="IsTruncated"/> 表达。
    /// </summary>
    public sealed class OfficePreview
    {
        private IReadOnlyList<OfficeParagraph> _paragraphs;
        private IReadOnlyList<OfficeSheet> _sheets;
        private IReadOnlyList<OfficeSlide> _slides;

        public OfficePreview()
        {
            FilePath = string.Empty;
            FileName = string.Empty;
            _paragraphs = new List<OfficeParagraph>();
            _sheets = new List<OfficeSheet>();
            _slides = new List<OfficeSlide>();
        }

        public OfficePreview(OfficePreviewKind kind, string filePath, long byteLength)
            : this()
        {
            Kind = kind;
            FilePath = filePath ?? string.Empty;
            FileName = GetFileName(FilePath);
            ByteLength = byteLength;
        }

        /// <summary>预览所用的完整路径；路径无效时保留调用方传入的原文。</summary>
        public string FilePath { get; set; }

        /// <summary>文件名（含扩展名）。</summary>
        public string FileName { get; set; }

        /// <summary>文档类型。调用方应先经 <see cref="OfficeFileKinds.Detect"/> 路由。</summary>
        public OfficePreviewKind Kind { get; set; }

        /// <summary>文件字节数；文件不存在或不可访问时为 0。</summary>
        public long ByteLength { get; set; }

        /// <summary>是否因大小、条目数或行/列/页上限而只解析了一部分。</summary>
        public bool IsTruncated { get; set; }

        /// <summary>失败或不支持时的中文说明；没有问题时为 null。</summary>
        public string Warning { get; set; }

        /// <summary>Word 正文段落；其他类型为空集合。</summary>
        public IReadOnlyList<OfficeParagraph> Paragraphs
        {
            get { return _paragraphs; }
            set { _paragraphs = value ?? new List<OfficeParagraph>(); }
        }

        /// <summary>Excel 工作表；其他类型为空集合。</summary>
        public IReadOnlyList<OfficeSheet> Sheets
        {
            get { return _sheets; }
            set { _sheets = value ?? new List<OfficeSheet>(); }
        }

        /// <summary>PowerPoint 幻灯片；其他类型为空集合。</summary>
        public IReadOnlyList<OfficeSlide> Slides
        {
            get { return _slides; }
            set { _slides = value ?? new List<OfficeSlide>(); }
        }

        private static string GetFileName(string filePath)
        {
            if (string.IsNullOrEmpty(filePath))
            {
                return string.Empty;
            }

            try
            {
                return Path.GetFileName(filePath);
            }
            catch (Exception)
            {
                return filePath;
            }
        }
    }

    /// <summary>Word 正文里的一个段落。标题、列表与缩进都来自 WordprocessingML 的段落属性。</summary>
    public sealed class OfficeParagraph
    {
        public OfficeParagraph()
        {
            Text = string.Empty;
        }

        public OfficeParagraph(string text, int headingLevel, bool isListItem, int indentLevel)
        {
            Text = text ?? string.Empty;
            HeadingLevel = headingLevel;
            IsListItem = isListItem;
            IndentLevel = indentLevel;
        }

        /// <summary>段落文本；制表符保留为 <c>\t</c>，段内换行保留为 <c>\n</c>。</summary>
        public string Text { get; set; }

        /// <summary>标题级别：0 表示正文，1–6 表示 Heading 1–6。</summary>
        public int HeadingLevel { get; set; }

        /// <summary>段落在 Word 中带编号属性（w:numPr）时为 true。</summary>
        public bool IsListItem { get; set; }

        /// <summary>按 w:ind/@w:left 折算的缩进层级：720 缇为一层，夹在 0–6。</summary>
        public int IndentLevel { get; set; }
    }

    /// <summary>一张工作表。行按单元格地址补齐成矩形，行尾空单元格由 <see cref="Rows"/> 统一裁掉。</summary>
    public sealed class OfficeSheet
    {
        private IReadOnlyList<IReadOnlyList<string>> _rows;

        public OfficeSheet()
        {
            Name = string.Empty;
            _rows = new List<IReadOnlyList<string>>();
        }

        public OfficeSheet(string name, IReadOnlyList<IReadOnlyList<string>> rows)
        {
            Name = name ?? string.Empty;
            _rows = rows ?? new List<IReadOnlyList<string>>();
        }

        /// <summary>工作表名称，顺序与工作簿里一致。</summary>
        public string Name { get; set; }

        /// <summary>单元格文本矩阵；每行等宽，行尾空单元格不保留。</summary>
        public IReadOnlyList<IReadOnlyList<string>> Rows
        {
            get { return _rows; }
            set { _rows = value ?? new List<IReadOnlyList<string>>(); }
        }
    }

    /// <summary>一页幻灯片。</summary>
    public sealed class OfficeSlide
    {
        private IReadOnlyList<string> _lines;

        public OfficeSlide()
        {
            Title = string.Empty;
            _lines = new List<string>();
        }

        public OfficeSlide(int index, string title, IReadOnlyList<string> lines)
        {
            Index = index;
            Title = title ?? string.Empty;
            _lines = lines ?? new List<string>();
        }

        /// <summary>在演示文稿中的顺序号，从 1 开始。</summary>
        public int Index { get; set; }

        /// <summary>标题占位符文本；没有标题时取第一个有文字的普通形状。</summary>
        public string Title { get; set; }

        /// <summary>按阅读顺序收集的段落文本；连续空段落合并成一行，末尾空行裁掉。</summary>
        public IReadOnlyList<string> Lines
        {
            get { return _lines; }
            set { _lines = value ?? new List<string>(); }
        }
    }

    /// <summary>
    /// 按扩展名判断 Office 预览类型。只认 OOXML 的 .docx / .xlsx / .pptx，
    /// 旧版二进制 .doc / .xls / .ppt 返回 null（由调用方给出“不支持”提示）。
    /// </summary>
    public static class OfficeFileKinds
    {
        /// <summary>扩展名不区分大小写；路径为空或不是 Office OOXML 时返回 null。</summary>
        public static OfficePreviewKind? Detect(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            string extension;
            try
            {
                extension = Path.GetExtension(path);
            }
            catch (ArgumentException)
            {
                return null;
            }

            if (string.IsNullOrEmpty(extension))
            {
                return null;
            }

            switch (extension.ToLowerInvariant())
            {
                case ".docx":
                    return OfficePreviewKind.Word;
                case ".xlsx":
                    return OfficePreviewKind.Excel;
                case ".pptx":
                    return OfficePreviewKind.PowerPoint;
                default:
                    return null;
            }
        }
    }
}
