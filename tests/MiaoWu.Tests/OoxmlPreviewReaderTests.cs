using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using MiaoWu.Core.Documents;
using MiaoWu.Infrastructure.Documents;
using Xunit;

namespace MiaoWu.Tests.Documents
{
    /// <summary>
    /// 在临时目录里用 ZipArchive 现做 .docx / .xlsx / .pptx 夹具，避免把二进制样张提交进仓库。
    /// 每个测试类共用一份，测试结束后整目录删除。
    /// </summary>
    public sealed class OoxmlPreviewFixture : IDisposable
    {
        private const string WordNamespace = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        private const string SpreadsheetNamespace = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        private const string PresentationNamespace = "http://schemas.openxmlformats.org/presentationml/2006/main";
        private const string DrawingNamespace = "http://schemas.openxmlformats.org/drawingml/2006/main";
        private const string RelationshipNamespace = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        private const string PackageRelationshipNamespace = "http://schemas.openxmlformats.org/package/2006/relationships";

        public OoxmlPreviewFixture()
        {
            Root = Path.Combine(Path.GetTempPath(), "miaowu-ooxml-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);

            DocxPath = Path.Combine(Root, "sample.docx");
            XlsxPath = Path.Combine(Root, "sample.xlsx");
            PptxPath = Path.Combine(Root, "sample.pptx");
            FallbackPptxPath = Path.Combine(Root, "fallback.pptx");
            MissingPartDocxPath = Path.Combine(Root, "missing-part.docx");
            CorruptDocxPath = Path.Combine(Root, "corrupt.docx");
            LegacyDocPath = Path.Combine(Root, "legacy.doc");
            LegacyXlsPath = Path.Combine(Root, "legacy.xls");
            LegacyPptPath = Path.Combine(Root, "legacy.ppt");
            TextPath = Path.Combine(Root, "readme.txt");

            CreateWordSample();
            CreateExcelSample();
            CreatePowerPointSample();
            CreateFallbackPowerPointSample();
            CreateMissingPartSample();
            CreateLegacySamples();
        }

        public string Root { get; private set; }

        public string DocxPath { get; private set; }

        public string XlsxPath { get; private set; }

        public string PptxPath { get; private set; }

        public string FallbackPptxPath { get; private set; }

        public string MissingPartDocxPath { get; private set; }

        public string CorruptDocxPath { get; private set; }

        public string LegacyDocPath { get; private set; }

        public string LegacyXlsPath { get; private set; }

        public string LegacyPptPath { get; private set; }

        public string TextPath { get; private set; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, true);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        private void CreateWordSample()
        {
            string document =
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<w:document xmlns:w=\"" + WordNamespace + "\"><w:body>" +
                "<w:p><w:pPr><w:pStyle w:val=\"Heading1\"/></w:pPr><w:r><w:t>标题一</w:t></w:r></w:p>" +
                "<w:p><w:pPr><w:tabs><w:tab w:val=\"left\" w:pos=\"720\"/></w:tabs>" +
                "<w:numPr><w:ilvl w:val=\"0\"/><w:numId w:val=\"1\"/></w:numPr><w:ind w:left=\"1440\"/></w:pPr>" +
                "<w:r><w:t>列表项</w:t></w:r><w:r><w:tab/><w:t>后</w:t></w:r></w:p>" +
                "<w:p><w:pPr><w:pStyle w:val=\"heading 2\"/></w:pPr><w:r><w:t>二级标题</w:t></w:r></w:p>" +
                "<w:p><w:pPr><w:pStyle w:val=\"3\"/></w:pPr><w:r><w:t>三级标题</w:t></w:r></w:p>" +
                "<w:p><w:r><w:t>正文</w:t></w:r><w:r><w:br/><w:t>换行</w:t></w:r></w:p>" +
                "<w:p><w:r><w:t>   </w:t></w:r></w:p>" +
                "</w:body></w:document>";

            WriteZip(DocxPath, new Dictionary<string, string>
            {
                { "[Content_Types].xml", ContentTypes() },
                { "word/document.xml", document }
            });
        }

        private void CreateExcelSample()
        {
            string workbook =
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<workbook xmlns=\"" + SpreadsheetNamespace + "\" xmlns:r=\"" + RelationshipNamespace + "\"><sheets>" +
                "<sheet name=\"数据\" sheetId=\"1\" r:id=\"rId1\"/>" +
                "<sheet name=\"汇总\" sheetId=\"2\" r:id=\"rId2\"/>" +
                "</sheets></workbook>";

            string relationships =
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Relationships xmlns=\"" + PackageRelationshipNamespace + "\">" +
                "<Relationship Id=\"rId1\" Type=\"" + RelationshipNamespace + "/worksheet\" Target=\"worksheets/sheet1.xml\"/>" +
                "<Relationship Id=\"rId2\" Type=\"" + RelationshipNamespace + "/worksheet\" Target=\"worksheets/sheet2.xml\"/>" +
                "</Relationships>";

            string sharedStrings =
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<sst xmlns=\"" + SpreadsheetNamespace + "\">" +
                "<si><t>名称</t></si><si><t>值</t></si><si><t>苹果</t></si>" +
                "</sst>";

            string dataSheet =
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<worksheet xmlns=\"" + SpreadsheetNamespace + "\"><sheetData>" +
                "<row r=\"1\"><c r=\"A1\" t=\"s\"><v>0</v></c><c r=\"B1\" t=\"s\"><v>1</v></c></row>" +
                "<row r=\"2\"><c r=\"A2\" t=\"s\"><v>2</v></c><c r=\"B2\"><v>42</v></c></row>" +
                "</sheetData></worksheet>";

            string summarySheet =
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<worksheet xmlns=\"" + SpreadsheetNamespace + "\"><sheetData>" +
                "<row r=\"1\"><c r=\"A1\" t=\"inlineStr\"><is><t>内联</t></is></c><c r=\"C1\"><v>7</v></c></row>" +
                "<row r=\"2\"><c r=\"B2\"><v>3.5</v></c></row>" +
                "</sheetData></worksheet>";

            WriteZip(XlsxPath, new Dictionary<string, string>
            {
                { "[Content_Types].xml", ContentTypes() },
                { "xl/workbook.xml", workbook },
                { "xl/_rels/workbook.xml.rels", relationships },
                { "xl/sharedStrings.xml", sharedStrings },
                { "xl/worksheets/sheet1.xml", dataSheet },
                { "xl/worksheets/sheet2.xml", summarySheet }
            });
        }

        private void CreatePowerPointSample()
        {
            string presentation =
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<p:presentation xmlns:p=\"" + PresentationNamespace + "\" xmlns:r=\"" + RelationshipNamespace + "\">" +
                "<p:sldIdLst><p:sldId id=\"256\" r:id=\"rId2\"/><p:sldId id=\"257\" r:id=\"rId1\"/></p:sldIdLst>" +
                "</p:presentation>";

            string relationships =
                "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Relationships xmlns=\"" + PackageRelationshipNamespace + "\">" +
                "<Relationship Id=\"rId1\" Type=\"" + RelationshipNamespace + "/slide\" Target=\"slides/slide1.xml\"/>" +
                "<Relationship Id=\"rId2\" Type=\"" + RelationshipNamespace + "/slide\" Target=\"slides/slide2.xml\"/>" +
                "</Relationships>";

            WriteZip(PptxPath, new Dictionary<string, string>
            {
                { "[Content_Types].xml", ContentTypes() },
                { "ppt/presentation.xml", presentation },
                { "ppt/_rels/presentation.xml.rels", relationships },
                { "ppt/slides/slide1.xml", SlideXml("第一页标题", "第一页正文") },
                { "ppt/slides/slide2.xml", SlideXml("第二页标题", "第二页正文") }
            });
        }

        private void CreateFallbackPowerPointSample()
        {
            WriteZip(FallbackPptxPath, new Dictionary<string, string>
            {
                { "[Content_Types].xml", ContentTypes() },
                { "ppt/slides/slide10.xml", SlideXml("第十页", "后一页") },
                { "ppt/slides/slide2.xml", SlideXml("第二页", "前一页") }
            });
        }

        private void CreateMissingPartSample()
        {
            WriteZip(MissingPartDocxPath, new Dictionary<string, string>
            {
                { "[Content_Types].xml", ContentTypes() }
            });
        }

        private void CreateLegacySamples()
        {
            byte[] placeholder = Encoding.ASCII.GetBytes("legacy binary placeholder");
            File.WriteAllBytes(LegacyDocPath, placeholder);
            File.WriteAllBytes(LegacyXlsPath, placeholder);
            File.WriteAllBytes(LegacyPptPath, placeholder);
            File.WriteAllText(TextPath, "不是 Office 文件。", new UTF8Encoding(false));
            File.WriteAllBytes(CorruptDocxPath, Encoding.ASCII.GetBytes("PK\u0003\u0004 not a real zip"));
        }

        private static string SlideXml(string title, string body)
        {
            return "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<p:sld xmlns:p=\"" + PresentationNamespace + "\" xmlns:a=\"" + DrawingNamespace + "\"><p:cSld><p:spTree>" +
                "<p:sp><p:nvSpPr><p:cNvPr id=\"2\" name=\"Title\"/><p:cNvSpPr/><p:nvPr><p:ph type=\"title\"/></p:nvPr></p:nvSpPr>" +
                "<p:txBody><a:bodyPr/><a:p><a:r><a:t>" + title + "</a:t></a:r></a:p></p:txBody></p:sp>" +
                "<p:sp><p:nvSpPr><p:cNvPr id=\"3\" name=\"Body\"/><p:cNvSpPr/><p:nvPr><p:ph type=\"body\" idx=\"1\"/></p:nvPr></p:nvSpPr>" +
                "<p:txBody><a:bodyPr/><a:p><a:r><a:t>" + body + "</a:t></a:r></a:p><a:p/><a:p><a:r><a:t></a:t></a:r></a:p>" +
                "<a:p><a:r><a:t>结尾</a:t></a:r></a:p></p:txBody></p:sp>" +
                "</p:spTree></p:cSld></p:sld>";
        }

        private static string ContentTypes()
        {
            return "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
                "<Default Extension=\"xml\" ContentType=\"application/xml\"/></Types>";
        }

        private static void WriteZip(string path, Dictionary<string, string> entries)
        {
            using (FileStream stream = new FileStream(path, FileMode.Create, FileAccess.Write))
            using (ZipArchive archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                foreach (KeyValuePair<string, string> pair in entries)
                {
                    ZipArchiveEntry entry = archive.CreateEntry(pair.Key, CompressionLevel.Fastest);
                    using (Stream output = entry.Open())
                    using (StreamWriter writer = new StreamWriter(output, new UTF8Encoding(false)))
                    {
                        writer.Write(pair.Value);
                    }
                }
            }
        }
    }

    public sealed class OoxmlPreviewReaderTests : IClassFixture<OoxmlPreviewFixture>
    {
        private readonly OoxmlPreviewFixture _fixture;
        private readonly OoxmlPreviewReader _reader;

        public OoxmlPreviewReaderTests(OoxmlPreviewFixture fixture)
        {
            _fixture = fixture;
            _reader = new OoxmlPreviewReader();
        }

        [Fact]
        public void DetectAcceptsOnlyOoxmlExtensions()
        {
            Assert.Equal(OfficePreviewKind.Word, OfficeFileKinds.Detect(@"C:\docs\Report.DOCX"));
            Assert.Equal(OfficePreviewKind.Excel, OfficeFileKinds.Detect("Book.Xlsx"));
            Assert.Equal(OfficePreviewKind.PowerPoint, OfficeFileKinds.Detect("Deck.PPTX"));

            Assert.Null(OfficeFileKinds.Detect("legacy.doc"));
            Assert.Null(OfficeFileKinds.Detect("legacy.xls"));
            Assert.Null(OfficeFileKinds.Detect("legacy.ppt"));
            Assert.Null(OfficeFileKinds.Detect("notes.txt"));
            Assert.Null(OfficeFileKinds.Detect(null));
            Assert.Null(OfficeFileKinds.Detect("   "));
        }

        [Fact]
        public void WordPreviewReadsParagraphsHeadingsListsAndIndent()
        {
            OfficePreview preview = _reader.Load(_fixture.DocxPath);

            Assert.Equal(OfficePreviewKind.Word, preview.Kind);
            Assert.Equal("sample.docx", preview.FileName);
            Assert.True(preview.ByteLength > 0);
            Assert.Null(preview.Warning);
            Assert.False(preview.IsTruncated);
            Assert.Empty(preview.Sheets);
            Assert.Empty(preview.Slides);
            Assert.Equal(5, preview.Paragraphs.Count);

            OfficeParagraph heading = preview.Paragraphs[0];
            Assert.Equal("标题一", heading.Text);
            Assert.Equal(1, heading.HeadingLevel);
            Assert.False(heading.IsListItem);
            Assert.Equal(0, heading.IndentLevel);

            OfficeParagraph listItem = preview.Paragraphs[1];
            Assert.Equal("列表项\t后", listItem.Text);
            Assert.True(listItem.IsListItem);
            Assert.Equal(2, listItem.IndentLevel);
            Assert.Equal(0, listItem.HeadingLevel);

            Assert.Equal(2, preview.Paragraphs[2].HeadingLevel);
            Assert.Equal(3, preview.Paragraphs[3].HeadingLevel);

            OfficeParagraph body = preview.Paragraphs[4];
            Assert.Equal("正文\n换行", body.Text);
            Assert.Equal(0, body.HeadingLevel);
        }

        [Fact]
        public void ExcelPreviewReadsSheetNamesSharedStringsAndNumbers()
        {
            OfficePreview preview = _reader.Load(_fixture.XlsxPath);

            Assert.Equal(OfficePreviewKind.Excel, preview.Kind);
            Assert.Null(preview.Warning);
            Assert.False(preview.IsTruncated);
            Assert.Empty(preview.Paragraphs);
            Assert.Empty(preview.Slides);
            Assert.Equal(2, preview.Sheets.Count);

            OfficeSheet data = preview.Sheets[0];
            Assert.Equal("数据", data.Name);
            Assert.Equal(2, data.Rows.Count);
            Assert.Equal(new[] { "名称", "值" }, data.Rows[0]);
            Assert.Equal(new[] { "苹果", "42" }, data.Rows[1]);

            OfficeSheet summary = preview.Sheets[1];
            Assert.Equal("汇总", summary.Name);
            Assert.Equal(2, summary.Rows.Count);
            Assert.Equal(new[] { "内联", string.Empty, "7" }, summary.Rows[0]);
            Assert.Equal(new[] { string.Empty, "3.5", string.Empty }, summary.Rows[1]);
        }

        [Fact]
        public void PowerPointPreviewReadsSlideOrderTitleAndLines()
        {
            OfficePreview preview = _reader.Load(_fixture.PptxPath);

            Assert.Equal(OfficePreviewKind.PowerPoint, preview.Kind);
            Assert.Null(preview.Warning);
            Assert.False(preview.IsTruncated);
            Assert.Empty(preview.Paragraphs);
            Assert.Empty(preview.Sheets);
            Assert.Equal(2, preview.Slides.Count);

            OfficeSlide first = preview.Slides[0];
            Assert.Equal(1, first.Index);
            Assert.Equal("第二页标题", first.Title);
            Assert.Contains("第二页正文", first.Lines);
            Assert.Contains("结尾", first.Lines);
            for (int index = 1; index < first.Lines.Count; index++)
            {
                Assert.False(
                    string.IsNullOrWhiteSpace(first.Lines[index])
                    && string.IsNullOrWhiteSpace(first.Lines[index - 1]));
            }

            OfficeSlide second = preview.Slides[1];
            Assert.Equal(2, second.Index);
            Assert.Equal("第一页标题", second.Title);
        }

        [Fact]
        public void PowerPointFallsBackToSortedSlidePartsWhenPresentationPartIsMissing()
        {
            OfficePreview preview = _reader.Load(_fixture.FallbackPptxPath);

            Assert.Equal(OfficePreviewKind.PowerPoint, preview.Kind);
            Assert.False(string.IsNullOrEmpty(preview.Warning));
            Assert.Equal(2, preview.Slides.Count);
            Assert.Equal("第二页", preview.Slides[0].Title);
            Assert.Equal("第十页", preview.Slides[1].Title);
        }

        [Fact]
        public void CorruptZipReturnsWarningWithoutThrowing()
        {
            OfficePreview preview = _reader.Load(_fixture.CorruptDocxPath);

            Assert.Equal(OfficePreviewKind.Word, preview.Kind);
            Assert.False(string.IsNullOrEmpty(preview.Warning));
            Assert.Empty(preview.Paragraphs);
            Assert.Empty(preview.Sheets);
            Assert.Empty(preview.Slides);
        }

        [Theory]
        [InlineData("doc")]
        [InlineData("xls")]
        [InlineData("ppt")]
        public void LegacyBinaryFormatsReturnExactWarning(string extension)
        {
            string path;
            if (extension == "doc")
            {
                path = _fixture.LegacyDocPath;
            }
            else if (extension == "xls")
            {
                path = _fixture.LegacyXlsPath;
            }
            else
            {
                path = _fixture.LegacyPptPath;
            }

            OfficePreview preview = _reader.Load(path);

            Assert.Equal("旧版二进制 Office 格式暂不支持预览。", preview.Warning);
            Assert.Empty(preview.Paragraphs);
            Assert.Empty(preview.Sheets);
            Assert.Empty(preview.Slides);
        }

        [Fact]
        public void NonOfficeExtensionReturnsWarningAndEmptyCollections()
        {
            OfficePreview preview = _reader.Load(_fixture.TextPath);

            Assert.False(string.IsNullOrEmpty(preview.Warning));
            Assert.True(preview.ByteLength > 0);
            Assert.Empty(preview.Paragraphs);
            Assert.Empty(preview.Sheets);
            Assert.Empty(preview.Slides);
        }

        [Fact]
        public void MissingRequiredPartReturnsWarningWithEmptyCollections()
        {
            OfficePreview preview = _reader.Load(_fixture.MissingPartDocxPath);

            Assert.Equal(OfficePreviewKind.Word, preview.Kind);
            Assert.Contains("word/document.xml", preview.Warning);
            Assert.Empty(preview.Paragraphs);
            Assert.Empty(preview.Sheets);
            Assert.Empty(preview.Slides);
        }
    }
}
