using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Xml;
using MiaoWu.Core.Abstractions;
using MiaoWu.Core.Documents;

namespace MiaoWu.Infrastructure.Documents
{
    /// <summary>
    /// 只读 OOXML 预览：把 .docx / .xlsx / .pptx 解成纯文本结构，供中栏文档视图显示。
    /// 只依赖 BCL 的 <see cref="ZipArchive"/> 与 <see cref="XmlReader"/>，不把整份 XML 读成字符串。
    /// 安全边界：文件 32 MB、检查 500 个部件、单部件解压后 8 MB、全部文本合计 2 MB；
    /// Word 最多 5000 段，Excel 最多 20 表 / 500 行 / 60 列，PowerPoint 最多 60 页 / 每页 200 行。
    /// 任何异常都转成 <see cref="OfficePreview.Warning"/>，绝不向调用方抛出。
    /// </summary>
    public sealed class OoxmlPreviewReader : IOfficePreviewService
    {
        private const long MaxFileBytes = 32L * 1024 * 1024;
        private const int MaxEntriesInspected = 500;
        private const long MaxEntryBytes = 8L * 1024 * 1024;
        private const long MaxTotalTextBytes = 2L * 1024 * 1024;

        private const int MaxWordParagraphs = 5000;
        private const int MaxExcelSheets = 20;
        private const int MaxExcelRows = 500;
        private const int MaxExcelColumns = 60;
        private const int MaxSlides = 60;
        private const int MaxSlideLines = 200;
        private const int MaxSharedStrings = 200000;

        private const string LegacyFormatWarning = "旧版二进制 Office 格式暂不支持预览。";
        private const string UnsupportedFormatWarning = "不是可预览的 Office 文件。";
        private const string RelationshipsNamespace = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

        /// <summary>
        /// 读取并解析一个 Office 文件。扩展名决定解析器；非 OOXML 与旧版二进制格式
        /// 返回带警告的空结果，文件损坏时保留已经解析出来的部分。
        /// </summary>
        public OfficePreview Load(string filePath)
        {
            string originalPath = filePath ?? string.Empty;
            try
            {
                if (string.IsNullOrWhiteSpace(originalPath))
                {
                    return CreateEmpty(OfficePreviewKind.Word, originalPath, 0, "文件路径为空。");
                }

                string fullPath;
                try
                {
                    fullPath = Path.GetFullPath(originalPath);
                }
                catch (Exception)
                {
                    return CreateEmpty(OfficePreviewKind.Word, originalPath, 0, "文件路径无效。");
                }

                string extension = GetExtension(fullPath);
                if (extension == ".doc" || extension == ".xls" || extension == ".ppt")
                {
                    return CreateEmpty(GetLegacyKind(extension), fullPath, GetFileLength(fullPath), LegacyFormatWarning);
                }

                OfficePreviewKind? detected = OfficeFileKinds.Detect(fullPath);
                if (!detected.HasValue)
                {
                    return CreateEmpty(OfficePreviewKind.Word, fullPath, GetFileLength(fullPath), UnsupportedFormatWarning);
                }

                OfficePreviewKind kind = detected.Value;
                long byteLength;
                try
                {
                    FileInfo info = new FileInfo(fullPath);
                    if (!info.Exists)
                    {
                        return CreateEmpty(kind, fullPath, 0, "文件不存在或已被移动。");
                    }

                    byteLength = info.Length;
                }
                catch (Exception ex)
                {
                    return CreateEmpty(kind, fullPath, 0, "无法访问文件：" + Describe(ex));
                }

                OfficePreview preview = new OfficePreview(kind, fullPath, byteLength);
                if (byteLength > MaxFileBytes)
                {
                    preview.IsTruncated = true;
                    preview.Warning = "文件超过 32 MB，已停止预览。";
                    return preview;
                }

                if (byteLength == 0)
                {
                    preview.Warning = "文件为空。";
                    return preview;
                }

                PreviewContext context = new PreviewContext();
                try
                {
                    using (FileStream stream = new FileStream(
                        fullPath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete))
                    using (ZipArchive archive = new ZipArchive(stream, ZipArchiveMode.Read, false, Encoding.UTF8))
                    {
                        switch (kind)
                        {
                            case OfficePreviewKind.Word:
                                List<OfficeParagraph> paragraphs = new List<OfficeParagraph>();
                                ReadWord(archive, context, paragraphs);
                                preview.Paragraphs = paragraphs;
                                break;

                            case OfficePreviewKind.Excel:
                                List<OfficeSheet> sheets = new List<OfficeSheet>();
                                ReadExcel(archive, context, sheets);
                                preview.Sheets = sheets;
                                break;

                            case OfficePreviewKind.PowerPoint:
                                List<OfficeSlide> slides = new List<OfficeSlide>();
                                ReadPowerPoint(archive, context, slides);
                                preview.Slides = slides;
                                break;
                        }
                    }
                }
                catch (Exception ex)
                {
                    context.Warn("无法读取 Office 文件：" + Describe(ex));
                }

                preview.IsTruncated = preview.IsTruncated || context.IsTruncated;
                preview.Warning = context.Warning;
                return preview;
            }
            catch (Exception ex)
            {
                return CreateEmpty(OfficePreviewKind.Word, originalPath, 0, "预览失败：" + Describe(ex));
            }
        }

        private static void ReadWord(ZipArchive archive, PreviewContext context, List<OfficeParagraph> paragraphs)
        {
            ZipArchiveEntry entry = FindEntry(archive, "word/document.xml");
            if (entry == null)
            {
                context.Warn("缺少 word/document.xml，无法预览 Word 正文。");
                return;
            }

            if (!TryBeginEntry(entry, context, "word/document.xml"))
            {
                return;
            }

            try
            {
                using (Stream stream = OpenBounded(entry))
                using (XmlReader reader = CreateXmlReader(stream))
                {
                    ParagraphState state = null;
                    while (reader.Read())
                    {
                        if (context.Budget.Exhausted)
                        {
                            context.IsTruncated = true;
                            break;
                        }

                        if (reader.NodeType == XmlNodeType.Element)
                        {
                            if (IsWordElement(reader, "p"))
                            {
                                state = new ParagraphState();
                                continue;
                            }

                            if (state == null)
                            {
                                continue;
                            }

                            if (IsWordElement(reader, "r"))
                            {
                                state.InRun = true;
                                continue;
                            }

                            switch (reader.LocalName)
                            {
                                case "pStyle":
                                    if (state.HeadingLevel == 0)
                                    {
                                        state.HeadingLevel = ParseHeadingLevel(GetAttribute(reader, "val"));
                                    }

                                    break;

                                case "outlineLvl":
                                    if (state.OutlineLevel == 0)
                                    {
                                        state.OutlineLevel = ParseOutlineLevel(GetAttribute(reader, "val"));
                                    }

                                    break;

                                case "numPr":
                                    state.IsListItem = true;
                                    break;

                                case "ind":
                                    state.IndentLevel = ParseIndentLevel(
                                        GetAttribute(reader, "left"),
                                        GetAttribute(reader, "start"));
                                    break;

                                case "tab":
                                    if (state.InRun)
                                    {
                                        state.Text.Append('\t');
                                    }

                                    break;

                                case "br":
                                case "cr":
                                    if (state.InRun)
                                    {
                                        state.Text.Append('\n');
                                    }

                                    break;

                                case "t":
                                    if (IsWordNamespace(reader.NamespaceURI))
                                    {
                                        string text = ReadElementText(reader, context.Budget);
                                        context.Budget.Append(state.Text, text);
                                    }

                                    break;
                            }
                        }
                        else if (reader.NodeType == XmlNodeType.EndElement && state != null)
                        {
                            if (IsWordElement(reader, "r"))
                            {
                                state.InRun = false;
                                continue;
                            }

                            if (!IsWordElement(reader, "p"))
                            {
                                continue;
                            }

                            string text = state.Text.ToString();
                            int headingLevel = state.HeadingLevel;
                            if (headingLevel == 0 && state.OutlineLevel > 0)
                            {
                                headingLevel = state.OutlineLevel;
                            }

                            if (text.Trim().Length > 0)
                            {
                                paragraphs.Add(new OfficeParagraph(
                                    text,
                                    headingLevel,
                                    state.IsListItem,
                                    state.IndentLevel));
                            }

                            state = null;
                            if (paragraphs.Count >= MaxWordParagraphs)
                            {
                                context.IsTruncated = true;
                                break;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                context.Warn("Word 正文解析失败：" + Describe(ex));
            }
        }

        private static void ReadExcel(ZipArchive archive, PreviewContext context, List<OfficeSheet> sheets)
        {
            Dictionary<string, string> relationships = ReadRelationships(
                archive,
                "xl/_rels/workbook.xml.rels",
                "xl",
                context,
                "/worksheet");

            List<SheetPart> parts = ReadWorkbookSheets(archive, context, relationships);
            if (parts.Count == 0)
            {
                return;
            }

            List<string> sharedStrings = ReadSharedStrings(archive, context);
            int index = 0;
            foreach (SheetPart part in parts)
            {
                if (index >= MaxExcelSheets)
                {
                    context.IsTruncated = true;
                    break;
                }

                index++;
                OfficeSheet sheet = ReadWorksheet(archive, part, sharedStrings, context);
                if (sheet != null)
                {
                    sheets.Add(sheet);
                }
            }
        }

        private static List<SheetPart> ReadWorkbookSheets(
            ZipArchive archive,
            PreviewContext context,
            Dictionary<string, string> relationships)
        {
            List<SheetPart> parts = new List<SheetPart>();
            ZipArchiveEntry entry = FindEntry(archive, "xl/workbook.xml");
            if (entry == null)
            {
                context.Warn("缺少 xl/workbook.xml，无法预览工作表。");
                return parts;
            }

            if (!TryBeginEntry(entry, context, "xl/workbook.xml"))
            {
                return parts;
            }

            List<SheetPart> declared = new List<SheetPart>();
            try
            {
                using (Stream stream = OpenBounded(entry))
                using (XmlReader reader = CreateXmlReader(stream))
                {
                    while (reader.Read())
                    {
                        if (reader.NodeType == XmlNodeType.Element && IsSpreadsheetElement(reader, "sheet"))
                        {
                            declared.Add(new SheetPart
                            {
                                Name = GetAttribute(reader, "name"),
                                RelationshipId = GetRelationshipId(reader)
                            });
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                context.Warn("工作簿清单解析失败：" + Describe(ex));
            }

            if (declared.Count == 0)
            {
                context.Warn("工作簿里没有工作表。");
                return parts;
            }

            List<string> fallbackParts = FindParts(archive, "xl/worksheets/", ".xml");
            fallbackParts.Sort(PartNameComparer.Instance);

            int ordinal = 0;
            foreach (SheetPart sheet in declared)
            {
                if (parts.Count >= MaxExcelSheets)
                {
                    context.IsTruncated = true;
                    break;
                }

                string partName = null;
                if (!string.IsNullOrEmpty(sheet.RelationshipId))
                {
                    relationships.TryGetValue(sheet.RelationshipId, out partName);
                }

                if (string.IsNullOrEmpty(partName) && ordinal < fallbackParts.Count)
                {
                    partName = fallbackParts[ordinal];
                }

                ordinal++;
                if (string.IsNullOrEmpty(partName))
                {
                    context.Warn("工作表“" + DisplayName(sheet.Name, parts.Count) + "”缺少对应部件。");
                    continue;
                }

                partName = NormalizePartName(partName);
                if (FindEntry(archive, partName) == null)
                {
                    context.Warn("工作表“" + DisplayName(sheet.Name, parts.Count) + "”的部件缺失。");
                    continue;
                }

                parts.Add(new SheetPart
                {
                    Name = DisplayName(sheet.Name, parts.Count),
                    PartName = partName
                });
            }

            return parts;
        }

        private static List<string> ReadSharedStrings(ZipArchive archive, PreviewContext context)
        {
            List<string> values = new List<string>();
            ZipArchiveEntry entry = FindEntry(archive, "xl/sharedStrings.xml");
            if (entry == null)
            {
                return values;
            }

            if (!TryBeginEntry(entry, context, "xl/sharedStrings.xml"))
            {
                return values;
            }

            try
            {
                using (Stream stream = OpenBounded(entry))
                using (XmlReader reader = CreateXmlReader(stream))
                {
                    while (reader.Read())
                    {
                        if (context.Budget.Exhausted)
                        {
                            context.IsTruncated = true;
                            break;
                        }

                        if (reader.NodeType != XmlNodeType.Element || !IsSpreadsheetElement(reader, "si"))
                        {
                            continue;
                        }

                        StringBuilder builder = new StringBuilder();
                        if (!reader.IsEmptyElement)
                        {
                            int depth = reader.Depth;
                            while (reader.Read())
                            {
                                if (reader.NodeType == XmlNodeType.EndElement
                                    && reader.Depth == depth
                                    && reader.LocalName == "si")
                                {
                                    break;
                                }

                                if (reader.NodeType == XmlNodeType.Element && IsSpreadsheetElement(reader, "t"))
                                {
                                    context.Budget.Append(builder, ReadElementText(reader, context.Budget));
                                    if (context.Budget.Exhausted)
                                    {
                                        context.IsTruncated = true;
                                        break;
                                    }
                                }
                            }
                        }

                        values.Add(builder.ToString());
                        if (values.Count >= MaxSharedStrings)
                        {
                            context.IsTruncated = true;
                            break;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                context.Warn("共享字符串解析失败：" + Describe(ex));
            }

            return values;
        }

        private static OfficeSheet ReadWorksheet(
            ZipArchive archive,
            SheetPart part,
            List<string> sharedStrings,
            PreviewContext context)
        {
            ZipArchiveEntry entry = FindEntry(archive, part.PartName);
            if (entry == null)
            {
                context.Warn("工作表“" + part.Name + "”的部件缺失。");
                return null;
            }

            if (!TryBeginEntry(entry, context, part.PartName))
            {
                return null;
            }

            Dictionary<int, Dictionary<int, string>> cells = new Dictionary<int, Dictionary<int, string>>();
            int maxRow = -1;
            try
            {
                using (Stream stream = OpenBounded(entry))
                using (XmlReader reader = CreateXmlReader(stream))
                {
                    int currentRow = -1;
                    int implicitColumn = 0;
                    while (reader.Read())
                    {
                        if (context.Budget.Exhausted)
                        {
                            context.IsTruncated = true;
                            break;
                        }

                        if (reader.NodeType != XmlNodeType.Element)
                        {
                            continue;
                        }

                        if (IsSpreadsheetElement(reader, "row"))
                        {
                            currentRow = ParseRowIndex(GetAttribute(reader, "r"), currentRow + 1);
                            implicitColumn = 0;
                            if (currentRow >= MaxExcelRows)
                            {
                                context.IsTruncated = true;
                            }

                            continue;
                        }

                        if (!IsSpreadsheetElement(reader, "c"))
                        {
                            continue;
                        }

                        if (currentRow < 0)
                        {
                            currentRow = 0;
                        }

                        OfficeCell cell = ReadCell(reader, sharedStrings, context);
                        if (cell == null)
                        {
                            continue;
                        }

                        int column = cell.ColumnIndex >= 0 ? cell.ColumnIndex : implicitColumn;
                        implicitColumn = column + 1;
                        if (column >= MaxExcelColumns)
                        {
                            context.IsTruncated = true;
                            continue;
                        }

                        if (currentRow >= MaxExcelRows || string.IsNullOrEmpty(cell.Value))
                        {
                            continue;
                        }

                        Dictionary<int, string> rowCells;
                        if (!cells.TryGetValue(currentRow, out rowCells))
                        {
                            rowCells = new Dictionary<int, string>();
                            cells[currentRow] = rowCells;
                        }

                        rowCells[column] = cell.Value;
                        if (currentRow > maxRow)
                        {
                            maxRow = currentRow;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                context.Warn("工作表“" + part.Name + "”解析失败：" + Describe(ex));
            }

            List<IReadOnlyList<string>> rows = BuildRows(cells, maxRow, context);
            return new OfficeSheet(part.Name, rows);
        }

        private static OfficeCell ReadCell(
            XmlReader reader,
            List<string> sharedStrings,
            PreviewContext context)
        {
            string reference = GetAttribute(reader, "r");
            string type = GetAttribute(reader, "t");
            int column = ParseColumnIndex(reference);
            StringBuilder valueBuilder = new StringBuilder();
            StringBuilder inlineBuilder = new StringBuilder();

            if (!reader.IsEmptyElement)
            {
                int depth = reader.Depth;
                while (reader.Read())
                {
                    if (reader.NodeType == XmlNodeType.EndElement
                        && reader.Depth == depth
                        && reader.LocalName == "c")
                    {
                        break;
                    }

                    if (reader.NodeType != XmlNodeType.Element)
                    {
                        continue;
                    }

                    if (IsSpreadsheetElement(reader, "v"))
                    {
                        valueBuilder.Append(ReadElementText(reader, context.Budget));
                    }
                    else if (IsSpreadsheetElement(reader, "t"))
                    {
                        context.Budget.Append(inlineBuilder, ReadElementText(reader, context.Budget));
                    }
                }
            }

            string rawValue = valueBuilder.ToString();
            string resolved = null;
            if (string.Equals(type, "s", StringComparison.OrdinalIgnoreCase))
            {
                int index;
                if (int.TryParse(rawValue.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out index)
                    && index >= 0
                    && index < sharedStrings.Count)
                {
                    resolved = sharedStrings[index];
                }
                else
                {
                    resolved = string.Empty;
                }
            }
            else if (string.Equals(type, "inlineStr", StringComparison.OrdinalIgnoreCase))
            {
                resolved = inlineBuilder.ToString();
            }
            else if (rawValue.Length > 0)
            {
                resolved = rawValue;
            }
            else if (inlineBuilder.Length > 0)
            {
                resolved = inlineBuilder.ToString();
            }

            if (resolved == null)
            {
                return null;
            }

            return new OfficeCell { ColumnIndex = column, Value = resolved };
        }

        private static List<IReadOnlyList<string>> BuildRows(
            Dictionary<int, Dictionary<int, string>> cells,
            int maxRow,
            PreviewContext context)
        {
            List<IReadOnlyList<string>> rows = new List<IReadOnlyList<string>>();
            if (cells.Count == 0 || maxRow < 0)
            {
                return rows;
            }

            int width = 0;
            foreach (Dictionary<int, string> rowCells in cells.Values)
            {
                foreach (KeyValuePair<int, string> cell in rowCells)
                {
                    if (!string.IsNullOrEmpty(cell.Value) && cell.Key + 1 > width)
                    {
                        width = cell.Key + 1;
                    }
                }
            }

            if (width == 0)
            {
                return rows;
            }

            for (int rowIndex = 0; rowIndex <= maxRow; rowIndex++)
            {
                string[] values = new string[width];
                for (int column = 0; column < width; column++)
                {
                    values[column] = string.Empty;
                }

                Dictionary<int, string> rowCells;
                if (cells.TryGetValue(rowIndex, out rowCells))
                {
                    foreach (KeyValuePair<int, string> cell in rowCells)
                    {
                        if (cell.Key < width)
                        {
                            values[cell.Key] = cell.Value ?? string.Empty;
                        }
                    }
                }

                rows.Add(values);
                if (rows.Count >= MaxExcelRows)
                {
                    context.IsTruncated = true;
                    break;
                }
            }

            return rows;
        }

        private static void ReadPowerPoint(ZipArchive archive, PreviewContext context, List<OfficeSlide> slides)
        {
            List<string> partNames = ResolveSlideParts(archive, context);
            if (partNames.Count == 0)
            {
                context.Warn("演示文稿里没有可预览的幻灯片。");
                return;
            }

            int index = 0;
            foreach (string partName in partNames)
            {
                if (index >= MaxSlides)
                {
                    context.IsTruncated = true;
                    break;
                }

                index++;
                OfficeSlide slide = ReadSlide(archive, partName, index, context);
                if (slide != null)
                {
                    slides.Add(slide);
                }
            }
        }

        private static List<string> ResolveSlideParts(ZipArchive archive, PreviewContext context)
        {
            List<string> result = new List<string>();
            Dictionary<string, string> relationships = ReadRelationships(
                archive,
                "ppt/_rels/presentation.xml.rels",
                "ppt",
                context,
                "/slide");

            ZipArchiveEntry presentation = FindEntry(archive, "ppt/presentation.xml");
            if (presentation != null && TryBeginEntry(presentation, context, "ppt/presentation.xml"))
            {
                try
                {
                    using (Stream stream = OpenBounded(presentation))
                    using (XmlReader reader = CreateXmlReader(stream))
                    {
                        while (reader.Read())
                        {
                            if (reader.NodeType != XmlNodeType.Element
                                || !IsPresentationElement(reader, "sldId"))
                            {
                                continue;
                            }

                            string relationshipId = GetRelationshipId(reader);
                            string partName;
                            if (!string.IsNullOrEmpty(relationshipId)
                                && relationships.TryGetValue(relationshipId, out partName))
                            {
                                result.Add(partName);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    context.Warn("演示文稿清单解析失败：" + Describe(ex));
                }
            }
            else if (presentation == null)
            {
                context.Warn("缺少 ppt/presentation.xml，按文件名顺序预览幻灯片。");
            }

            List<string> fallback = FindParts(archive, "ppt/slides/", ".xml");
            fallback.Sort(PartNameComparer.Instance);
            if (result.Count == 0)
            {
                result.AddRange(fallback);
            }
            else
            {
                HashSet<string> known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string partName in result)
                {
                    known.Add(NormalizePartName(partName));
                }

                foreach (string partName in fallback)
                {
                    if (known.Add(NormalizePartName(partName)))
                    {
                        result.Add(partName);
                    }
                }
            }

            List<string> existing = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string partName in result)
            {
                string normalized = NormalizePartName(partName);
                if (seen.Add(normalized) && FindEntry(archive, normalized) != null)
                {
                    existing.Add(normalized);
                }
            }

            return existing;
        }

        private static OfficeSlide ReadSlide(
            ZipArchive archive,
            string partName,
            int index,
            PreviewContext context)
        {
            ZipArchiveEntry entry = FindEntry(archive, partName);
            if (entry == null)
            {
                context.Warn("幻灯片 " + index.ToString(CultureInfo.InvariantCulture) + " 的部件缺失。");
                return null;
            }

            if (!TryBeginEntry(entry, context, partName))
            {
                return null;
            }

            List<string> lines = new List<string>();
            string title = null;
            string firstShapeText = null;
            bool inShape = false;
            bool shapeIsTitle = false;
            List<string> shapeParagraphs = new List<string>();
            StringBuilder paragraph = null;
            bool lastLineEmpty = true;

            try
            {
                using (Stream stream = OpenBounded(entry))
                using (XmlReader reader = CreateXmlReader(stream))
                {
                    while (reader.Read())
                    {
                        if (context.Budget.Exhausted)
                        {
                            context.IsTruncated = true;
                            break;
                        }

                        if (reader.NodeType == XmlNodeType.Element)
                        {
                            if (IsPresentationElement(reader, "sp"))
                            {
                                if (!reader.IsEmptyElement)
                                {
                                    inShape = true;
                                    shapeIsTitle = false;
                                    shapeParagraphs = new List<string>();
                                }

                                continue;
                            }

                            if (inShape && IsPresentationElement(reader, "ph"))
                            {
                                string placeholderType = GetAttribute(reader, "type");
                                if (string.Equals(placeholderType, "title", StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(placeholderType, "ctrTitle", StringComparison.OrdinalIgnoreCase))
                                {
                                    shapeIsTitle = true;
                                }

                                continue;
                            }

                            if (IsDrawingElement(reader, "p"))
                            {
                                paragraph = new StringBuilder();
                                continue;
                            }

                            if (paragraph == null)
                            {
                                continue;
                            }

                            if (IsDrawingElement(reader, "t"))
                            {
                                context.Budget.Append(paragraph, ReadElementText(reader, context.Budget));
                            }
                            else if (IsDrawingElement(reader, "br"))
                            {
                                paragraph.Append('\n');
                            }
                        }
                        else if (reader.NodeType == XmlNodeType.EndElement)
                        {
                            if (paragraph != null && IsDrawingElement(reader, "p"))
                            {
                                string text = paragraph.ToString();
                                paragraph = null;
                                if (lines.Count < MaxSlideLines)
                                {
                                    AppendLine(lines, text, ref lastLineEmpty);
                                }
                                else
                                {
                                    context.IsTruncated = true;
                                }

                                if (inShape)
                                {
                                    shapeParagraphs.Add(text);
                                }
                            }
                            else if (inShape && IsPresentationElement(reader, "sp"))
                            {
                                string shapeText = JoinNonEmpty(shapeParagraphs);
                                if (shapeIsTitle && string.IsNullOrEmpty(title))
                                {
                                    title = shapeText;
                                }

                                if (string.IsNullOrEmpty(firstShapeText) && shapeText.Length > 0)
                                {
                                    firstShapeText = shapeText;
                                }

                                inShape = false;
                                shapeIsTitle = false;
                                shapeParagraphs = new List<string>();
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                context.Warn("幻灯片 " + index.ToString(CultureInfo.InvariantCulture) + " 解析失败：" + Describe(ex));
            }

            while (lines.Count > 0 && lines[lines.Count - 1].Trim().Length == 0)
            {
                lines.RemoveAt(lines.Count - 1);
            }

            if (string.IsNullOrEmpty(title))
            {
                title = firstShapeText;
            }

            return new OfficeSlide(index, (title ?? string.Empty).Trim(), lines);
        }

        private static void AppendLine(List<string> lines, string text, ref bool lastLineEmpty)
        {
            bool empty = text.Trim().Length == 0;
            if (empty)
            {
                if (!lastLineEmpty && lines.Count > 0)
                {
                    lines.Add(text);
                }

                lastLineEmpty = true;
                return;
            }

            lines.Add(text);
            lastLineEmpty = false;
        }

        private static string JoinNonEmpty(List<string> values)
        {
            StringBuilder builder = new StringBuilder();
            foreach (string value in values)
            {
                if (string.IsNullOrEmpty(value) || value.Trim().Length == 0)
                {
                    continue;
                }

                if (builder.Length > 0)
                {
                    builder.Append('\n');
                }

                builder.Append(value);
            }

            return builder.ToString();
        }

        private static Dictionary<string, string> ReadRelationships(
            ZipArchive archive,
            string entryName,
            string baseDirectory,
            PreviewContext context,
            string typeSuffix)
        {
            Dictionary<string, string> relationships = new Dictionary<string, string>(StringComparer.Ordinal);
            ZipArchiveEntry entry = FindEntry(archive, entryName);
            if (entry == null)
            {
                return relationships;
            }

            if (!TryBeginEntry(entry, context, entryName))
            {
                return relationships;
            }

            try
            {
                using (Stream stream = OpenBounded(entry))
                using (XmlReader reader = CreateXmlReader(stream))
                {
                    while (reader.Read())
                    {
                        if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "Relationship")
                        {
                            continue;
                        }

                        string id = GetAttribute(reader, "Id");
                        string target = GetAttribute(reader, "Target");
                        string type = GetAttribute(reader, "Type");
                        string targetMode = GetAttribute(reader, "TargetMode");
                        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(target))
                        {
                            continue;
                        }

                        if (!string.IsNullOrEmpty(targetMode)
                            && string.Equals(targetMode, "External", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (!string.IsNullOrEmpty(typeSuffix)
                            && !string.IsNullOrEmpty(type)
                            && !type.EndsWith(typeSuffix, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        string partName = ResolvePartName(baseDirectory, target);
                        if (partName.Length > 0 && !relationships.ContainsKey(id))
                        {
                            relationships[id] = partName;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                context.Warn("关系部件解析失败：" + Describe(ex));
            }

            return relationships;
        }

        private static string ReadElementText(XmlReader reader, TextBudget budget)
        {
            if (reader.IsEmptyElement)
            {
                return string.Empty;
            }

            int depth = reader.Depth;
            string localName = reader.LocalName;
            StringBuilder builder = new StringBuilder();
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.EndElement
                    && reader.Depth == depth
                    && reader.LocalName == localName)
                {
                    break;
                }

                if (reader.NodeType == XmlNodeType.Text
                    || reader.NodeType == XmlNodeType.CDATA
                    || reader.NodeType == XmlNodeType.Whitespace
                    || reader.NodeType == XmlNodeType.SignificantWhitespace)
                {
                    budget.Append(builder, reader.Value);
                    if (budget.Exhausted)
                    {
                        break;
                    }
                }
            }

            return builder.ToString();
        }

        private static int ParseHeadingLevel(string styleValue)
        {
            if (string.IsNullOrWhiteSpace(styleValue))
            {
                return 0;
            }

            StringBuilder compact = new StringBuilder(styleValue.Length);
            foreach (char character in styleValue.Trim())
            {
                if (!char.IsWhiteSpace(character))
                {
                    compact.Append(character);
                }
            }

            string value = compact.ToString();
            if (value.Length == 0)
            {
                return 0;
            }

            if (value.Length == 1 && value[0] >= '1' && value[0] <= '6')
            {
                return value[0] - '0';
            }

            int level;
            if (value.StartsWith("Heading", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(
                    value.Substring("Heading".Length),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out level)
                && level >= 1
                && level <= 6)
            {
                return level;
            }

            if (value.StartsWith("标题", StringComparison.Ordinal)
                && int.TryParse(value.Substring(2), NumberStyles.Integer, CultureInfo.InvariantCulture, out level)
                && level >= 1
                && level <= 6)
            {
                return level;
            }

            return 0;
        }

        private static int ParseOutlineLevel(string value)
        {
            int level;
            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out level))
            {
                return 0;
            }

            level++;
            return level < 1 ? 0 : (level > 6 ? 6 : level);
        }

        private static int ParseIndentLevel(string left, string start)
        {
            string value = string.IsNullOrEmpty(left) ? start : left;
            int twips;
            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out twips) || twips <= 0)
            {
                return 0;
            }

            int level = twips / 720;
            return level > 6 ? 6 : level;
        }

        private static int ParseRowIndex(string value, int fallback)
        {
            int row;
            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out row) || row < 1)
            {
                return fallback < 0 ? 0 : fallback;
            }

            return row - 1;
        }

        private static int ParseColumnIndex(string reference)
        {
            if (string.IsNullOrEmpty(reference))
            {
                return -1;
            }

            int index = 0;
            bool any = false;
            foreach (char character in reference)
            {
                if (character == '$')
                {
                    continue;
                }

                char upper = char.ToUpperInvariant(character);
                if (upper < 'A' || upper > 'Z')
                {
                    break;
                }

                index = index * 26 + (upper - 'A' + 1);
                any = true;
                if (index > 100000)
                {
                    return -1;
                }
            }

            return any ? index - 1 : -1;
        }

        private static List<string> FindParts(ZipArchive archive, string directoryPrefix, string extension)
        {
            List<string> parts = new List<string>();
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                string name = entry.FullName.Replace('\\', '/');
                if (!name.StartsWith(directoryPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (name.IndexOf("/_rels/", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    continue;
                }

                if (!name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                parts.Add(name);
            }

            return parts;
        }

        private static string NormalizePartName(string partName)
        {
            return ResolvePartName(string.Empty, partName ?? string.Empty);
        }

        private static string ResolvePartName(string baseDirectory, string target)
        {
            if (string.IsNullOrEmpty(target))
            {
                return string.Empty;
            }

            string normalizedTarget = target.Replace('\\', '/');
            string combined;
            if (normalizedTarget.StartsWith("/", StringComparison.Ordinal))
            {
                combined = normalizedTarget.TrimStart('/');
            }
            else if (string.IsNullOrEmpty(baseDirectory))
            {
                combined = normalizedTarget;
            }
            else
            {
                combined = baseDirectory.TrimEnd('/') + "/" + normalizedTarget;
            }

            List<string> segments = new List<string>();
            foreach (string segment in combined.Split('/'))
            {
                if (segment.Length == 0 || segment == ".")
                {
                    continue;
                }

                if (segment == "..")
                {
                    if (segments.Count > 0)
                    {
                        segments.RemoveAt(segments.Count - 1);
                    }

                    continue;
                }

                segments.Add(segment);
            }

            return string.Join("/", segments.ToArray());
        }

        private static string DisplayName(string name, int index)
        {
            if (!string.IsNullOrEmpty(name))
            {
                return name;
            }

            return "Sheet" + (index + 1).ToString(CultureInfo.InvariantCulture);
        }

        private static ZipArchiveEntry FindEntry(ZipArchive archive, string entryName)
        {
            if (string.IsNullOrEmpty(entryName))
            {
                return null;
            }

            string normalized = entryName.Replace('\\', '/');
            ZipArchiveEntry entry = archive.GetEntry(normalized);
            if (entry != null)
            {
                return entry;
            }

            foreach (ZipArchiveEntry candidate in archive.Entries)
            {
                if (string.Equals(candidate.FullName, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }

            return null;
        }

        private static bool TryBeginEntry(ZipArchiveEntry entry, PreviewContext context, string displayName)
        {
            if (entry == null)
            {
                return false;
            }

            if (!context.TryBeginEntry())
            {
                return false;
            }

            if (entry.Length > MaxEntryBytes)
            {
                context.IsTruncated = true;
                context.Warn("部件 " + displayName + " 超过 8 MB，已跳过。");
                return false;
            }

            return true;
        }

        private static Stream OpenBounded(ZipArchiveEntry entry)
        {
            return new BoundedReadStream(entry.Open(), MaxEntryBytes);
        }

        private static XmlReader CreateXmlReader(Stream stream)
        {
            XmlReaderSettings settings = new XmlReaderSettings();
            settings.DtdProcessing = DtdProcessing.Prohibit;
            settings.XmlResolver = null;
            settings.IgnoreComments = true;
            settings.IgnoreProcessingInstructions = true;
            settings.IgnoreWhitespace = false;
            settings.CheckCharacters = false;
            settings.CloseInput = false;
            return XmlReader.Create(stream, settings);
        }

        private static string GetAttribute(XmlReader reader, string localName)
        {
            if (reader == null || !reader.HasAttributes)
            {
                return null;
            }

            if (!reader.MoveToFirstAttribute())
            {
                return null;
            }

            do
            {
                if (string.Equals(reader.LocalName, localName, StringComparison.Ordinal))
                {
                    string value = reader.Value;
                    reader.MoveToElement();
                    return value;
                }
            }
            while (reader.MoveToNextAttribute());

            reader.MoveToElement();
            return null;
        }

        /// <summary>
        /// 读取关系 id（<c>r:id</c>）。<c>p:sldId</c> 同时带无命名空间的 <c>id</c>，
        /// 只按本地名取会误拿幻灯片编号；这里优先认关系命名空间，缺失时才退回普通 <c>id</c>。
        /// </summary>
        private static string GetRelationshipId(XmlReader reader)
        {
            if (reader == null || !reader.HasAttributes || !reader.MoveToFirstAttribute())
            {
                return null;
            }

            do
            {
                if (string.Equals(reader.LocalName, "id", StringComparison.Ordinal)
                    && !string.IsNullOrEmpty(reader.NamespaceURI)
                    && (string.Equals(reader.NamespaceURI, RelationshipsNamespace, StringComparison.OrdinalIgnoreCase)
                        || reader.NamespaceURI.IndexOf("relationships", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    string relationshipId = reader.Value;
                    reader.MoveToElement();
                    return relationshipId;
                }
            }
            while (reader.MoveToNextAttribute());

            reader.MoveToElement();
            return GetAttribute(reader, "id");
        }

        private static bool IsWordElement(XmlReader reader, string localName)
        {
            return reader.LocalName == localName && IsWordNamespace(reader.NamespaceURI);
        }

        private static bool IsWordNamespace(string namespaceUri)
        {
            return string.IsNullOrEmpty(namespaceUri)
                || namespaceUri.IndexOf("wordprocessingml", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsSpreadsheetElement(XmlReader reader, string localName)
        {
            return reader.LocalName == localName
                && (string.IsNullOrEmpty(reader.NamespaceURI)
                    || reader.NamespaceURI.IndexOf("spreadsheetml", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static bool IsPresentationElement(XmlReader reader, string localName)
        {
            return reader.LocalName == localName
                && (string.IsNullOrEmpty(reader.NamespaceURI)
                    || reader.NamespaceURI.IndexOf("presentationml", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static bool IsDrawingElement(XmlReader reader, string localName)
        {
            return reader.LocalName == localName
                && (string.IsNullOrEmpty(reader.NamespaceURI)
                    || reader.NamespaceURI.IndexOf("drawingml", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static string GetExtension(string path)
        {
            try
            {
                return (Path.GetExtension(path) ?? string.Empty).ToLowerInvariant();
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        private static OfficePreviewKind GetLegacyKind(string extension)
        {
            if (extension == ".xls")
            {
                return OfficePreviewKind.Excel;
            }

            if (extension == ".ppt")
            {
                return OfficePreviewKind.PowerPoint;
            }

            return OfficePreviewKind.Word;
        }

        private static long GetFileLength(string path)
        {
            try
            {
                FileInfo info = new FileInfo(path);
                return info.Exists ? info.Length : 0;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static OfficePreview CreateEmpty(OfficePreviewKind kind, string filePath, long byteLength, string warning)
        {
            OfficePreview preview = new OfficePreview(kind, filePath, byteLength);
            preview.Warning = warning;
            return preview;
        }

        private static string Describe(Exception exception)
        {
            if (exception == null)
            {
                return "未知错误";
            }

            return string.IsNullOrEmpty(exception.Message)
                ? exception.GetType().Name
                : exception.Message;
        }

        private sealed class SheetPart
        {
            public string Name { get; set; }

            public string RelationshipId { get; set; }

            public string PartName { get; set; }
        }

        private sealed class OfficeCell
        {
            public int ColumnIndex { get; set; }

            public string Value { get; set; }
        }

        private sealed class ParagraphState
        {
            public ParagraphState()
            {
                Text = new StringBuilder();
            }

            public StringBuilder Text { get; private set; }

            public int HeadingLevel { get; set; }

            public int OutlineLevel { get; set; }

            public bool IsListItem { get; set; }

            public int IndentLevel { get; set; }

            public bool InRun { get; set; }
        }

        private sealed class PreviewContext
        {
            private readonly List<string> _warnings = new List<string>();

            public PreviewContext()
            {
                Budget = new TextBudget(MaxTotalTextBytes);
            }

            public TextBudget Budget { get; private set; }

            public bool IsTruncated { get; set; }

            public int EntryCount { get; private set; }

            public string Warning
            {
                get
                {
                    if (_warnings.Count == 0)
                    {
                        return null;
                    }

                    return string.Join(" ", _warnings.ToArray());
                }
            }

            public void Warn(string message)
            {
                if (string.IsNullOrEmpty(message) || _warnings.Count >= 6 || _warnings.Contains(message))
                {
                    return;
                }

                _warnings.Add(message);
            }

            public bool TryBeginEntry()
            {
                if (EntryCount >= MaxEntriesInspected)
                {
                    IsTruncated = true;
                    Warn("部件过多，仅检查前 500 个。");
                    return false;
                }

                EntryCount++;
                return true;
            }
        }

        private sealed class TextBudget
        {
            private long _remaining;

            public TextBudget(long limit)
            {
                _remaining = limit < 0 ? 0 : limit;
            }

            public bool Exhausted { get; private set; }

            public bool Append(StringBuilder builder, string text)
            {
                if (builder == null || string.IsNullOrEmpty(text) || Exhausted)
                {
                    return !Exhausted;
                }

                int bytes = Encoding.UTF8.GetByteCount(text);
                if (bytes <= _remaining)
                {
                    _remaining -= bytes;
                    builder.Append(text);
                    return true;
                }

                int characters = (int)Math.Min(text.Length, Math.Max(0, _remaining / 3));
                if (characters > 0)
                {
                    builder.Append(text, 0, characters);
                }

                _remaining = 0;
                Exhausted = true;
                return false;
            }
        }

        private sealed class BoundedReadStream : Stream
        {
            private readonly Stream _inner;
            private readonly long _limit;
            private long _read;

            public BoundedReadStream(Stream inner, long limit)
            {
                _inner = inner;
                _limit = limit;
            }

            public override bool CanRead
            {
                get { return true; }
            }

            public override bool CanSeek
            {
                get { return false; }
            }

            public override bool CanWrite
            {
                get { return false; }
            }

            public override long Length
            {
                get { throw new NotSupportedException(); }
            }

            public override long Position
            {
                get { return _read; }
                set { throw new NotSupportedException(); }
            }

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                int read = _inner.Read(buffer, offset, count);
                _read += read;
                if (_read > _limit)
                {
                    throw new InvalidDataException("部件解压后超过 8 MB，已停止解析。");
                }

                return read;
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                throw new NotSupportedException();
            }

            public override void SetLength(long value)
            {
                throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException();
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _inner.Dispose();
                }

                base.Dispose(disposing);
            }
        }

        private sealed class PartNameComparer : IComparer<string>
        {
            public static readonly PartNameComparer Instance = new PartNameComparer();

            public int Compare(string x, string y)
            {
                int left = TrailingNumber(x);
                int right = TrailingNumber(y);
                if (left >= 0 && right >= 0 && left != right)
                {
                    return left.CompareTo(right);
                }

                return string.Compare(x, y, StringComparison.OrdinalIgnoreCase);
            }

            private static int TrailingNumber(string path)
            {
                if (string.IsNullOrEmpty(path))
                {
                    return -1;
                }

                int index = path.LastIndexOf('/') + 1;
                while (index < path.Length && !char.IsDigit(path[index]))
                {
                    index++;
                }

                int start = index;
                while (index < path.Length && char.IsDigit(path[index]))
                {
                    index++;
                }

                if (start == index)
                {
                    return -1;
                }

                int value;
                return int.TryParse(
                    path.Substring(start, index - start),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out value)
                    ? value
                    : -1;
            }
        }
    }
}
