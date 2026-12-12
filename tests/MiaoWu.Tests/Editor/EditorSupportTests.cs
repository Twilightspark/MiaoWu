using System;
using System.IO;
using System.Text;
using System.Threading;
using MiaoWu.Core.Documents;
using MiaoWu.Core.Settings;
using MiaoWu.Core.Text;
using MiaoWu.Infrastructure.Files;
using MiaoWu.Infrastructure.Storage;
using Xunit;

namespace MiaoWu.Tests.Editor
{
    public sealed class TextEncodingCatalogTests
    {
        [Fact]
        public void StrictUtf8IsDetectedWithoutBom()
        {
            byte[] bytes = new UTF8Encoding(false).GetBytes("标题：右栏编辑器\n");
            DetectedTextEncoding detected = TextEncodingCatalog.Detect(bytes, bytes.Length);

            Assert.Equal("utf-8", detected.Option.Id);
            Assert.False(detected.HasBom);
        }

        [Fact]
        public void Utf8BomIsDetectedAndStripped()
        {
            byte[] body = Encoding.UTF8.GetBytes("abc");
            byte[] bytes = new byte[body.Length + 3];
            bytes[0] = 0xEF;
            bytes[1] = 0xBB;
            bytes[2] = 0xBF;
            Array.Copy(body, 0, bytes, 3, body.Length);

            DetectedTextEncoding detected = TextEncodingCatalog.Detect(bytes, bytes.Length);

            Assert.Equal("utf-8-bom", detected.Option.Id);
            Assert.True(detected.HasBom);
            Assert.Equal(3, detected.BomLength);
        }

        [Fact]
        public void Utf16LittleEndianBomIsDetected()
        {
            var encoding = new UnicodeEncoding(false, true);
            byte[] body = encoding.GetBytes("hello");
            byte[] preamble = encoding.GetPreamble();
            byte[] bytes = new byte[preamble.Length + body.Length];
            Array.Copy(preamble, bytes, preamble.Length);
            Array.Copy(body, 0, bytes, preamble.Length, body.Length);
            DetectedTextEncoding detected = TextEncodingCatalog.Detect(bytes, bytes.Length);

            Assert.Equal("utf-16le", detected.Option.Id);
            Assert.True(detected.HasBom);
        }

        [Fact]
        public void BomlessUtf16IsDetectedByZeroPattern()
        {
            byte[] bytes = new UnicodeEncoding(false, false).GetBytes("plain ascii text");
            DetectedTextEncoding detected = TextEncodingCatalog.Detect(bytes, bytes.Length);

            Assert.Equal("utf-16le", detected.Option.Id);
            Assert.False(detected.HasBom);
        }

        [Fact]
        public void Gb18030TextIsDetectedWithoutBom()
        {
            byte[] bytes = Encoding.GetEncoding(936).GetBytes("中文目录，右栏编辑器。");
            DetectedTextEncoding detected = TextEncodingCatalog.Detect(bytes, bytes.Length);

            Assert.Equal("gb18030", detected.Option.Id);
        }

        [Fact]
        public void ApplyNewLineNormalizesAllStyles()
        {
            Assert.Equal("a\r\nb", TextEncodingCatalog.ApplyNewLine("a\nb", TextNewLineStyle.CrLf));
            Assert.Equal("a\nb", TextEncodingCatalog.ApplyNewLine("a\r\nb", TextNewLineStyle.Lf));
            Assert.Equal("a\rb", TextEncodingCatalog.ApplyNewLine("a\nb", TextNewLineStyle.Cr));
            Assert.Equal("a\r\nb", TextEncodingCatalog.ApplyNewLine("a\nb", TextNewLineStyle.None));
        }

        [Fact]
        public void UnknownEncodingFallsBackToUtf8()
        {
            Assert.Same(TextEncodingCatalog.Utf8, TextEncodingCatalog.Find("no-such-encoding"));
            Assert.Same(TextEncodingCatalog.Gbk, TextEncodingCatalog.Find("GBK"));
        }
    }

    public sealed class TextFileServiceTests : IDisposable
    {
        private readonly string _directory;

        public TextFileServiceTests()
        {
            _directory = Path.Combine(Path.GetTempPath(), "miaowu-editor-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
        }

        public void Dispose()
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, true);
            }
        }

        [Fact]
        public void LoadsWholeFileBeyondPreviewLimits()
        {
            string path = Path.Combine(_directory, "long.txt");
            var builder = new StringBuilder();
            for (int index = 0; index < 6000; index++)
            {
                builder.Append("line ").Append(index).Append('\n');
            }

            File.WriteAllText(path, builder.ToString(), new UTF8Encoding(false));

            TextFileContent content = new TextFileService().Load(path, null, CancellationToken.None);

            Assert.False(content.HasError);
            Assert.False(content.IsBinary);
            Assert.False(content.IsTooLarge);
            Assert.Equal("utf-8", content.Encoding.Id);
            Assert.Equal(6000, content.LineCount);
            Assert.Contains("line 5999", content.Text);
        }

        [Fact]
        public void LoadsGb18030FileAndKeepsOriginalEncoding()
        {
            string path = Path.Combine(_directory, "legacy.txt");
            Encoding gbk = Encoding.GetEncoding(936);
            File.WriteAllBytes(path, gbk.GetBytes("旧文件\n第二行\n"));

            TextFileContent content = new TextFileService().Load(path, null, CancellationToken.None);

            Assert.Equal("gb18030", content.Encoding.Id);
            Assert.Contains("旧文件", content.Text);
            Assert.Equal(2, content.LineCount);
        }

        [Fact]
        public void SaveUsesSelectedEncodingAndOriginalLineEnding()
        {
            string path = Path.Combine(_directory, "save.txt");
            File.WriteAllText(path, "a\r\nb\r\n", new UTF8Encoding(false));
            var service = new TextFileService();
            TextFileContent content = service.Load(path, null, CancellationToken.None);

            service.Save(path, "x\n中文", content.Encoding, content.NewLine, CancellationToken.None);

            byte[] written = File.ReadAllBytes(path);
            Assert.Equal("x\r\n中文", new UTF8Encoding(false).GetString(written));
            Assert.NotEqual(0xEF, written[0]);
        }

        [Fact]
        public void SaveWithBomEncodingWritesPreamble()
        {
            string path = Path.Combine(_directory, "bom.txt");
            File.WriteAllText(path, "abc", new UTF8Encoding(false));
            var service = new TextFileService();
            TextFileContent content = service.Load(path, null, CancellationToken.None);

            service.Save(path, "abc", TextEncodingCatalog.Utf8Bom, content.NewLine, CancellationToken.None);

            byte[] written = File.ReadAllBytes(path);
            Assert.Equal(0xEF, written[0]);
            Assert.Equal(0xBB, written[1]);
            Assert.Equal(0xBF, written[2]);
        }

        [Fact]
        public void BinaryFileIsReportedAsBinary()
        {
            string path = Path.Combine(_directory, "raw.bin");
            File.WriteAllBytes(path, new byte[] { 0x50, 0x4B, 0x00, 0x01, 0x02 });

            TextFileContent content = new TextFileService().Load(path, null, CancellationToken.None);

            Assert.True(content.IsBinary);
            Assert.Equal(string.Empty, content.Text);
        }

        [Fact]
        public void MissingFileReturnsError()
        {
            TextFileContent content = new TextFileService().Load(
                Path.Combine(_directory, "missing.txt"),
                null,
                CancellationToken.None);

            Assert.True(content.HasError);
        }
    }

    public sealed class SyntaxHighlighterTests
    {
        [Fact]
        public void JsonColorsKeysStringsAndLiterals()
        {
            var state = new SyntaxState();
            System.Collections.Generic.IReadOnlyList<SyntaxToken> tokens =
                SyntaxHighlighter.Tokenize("  \"name\": \"MiaoWu\", \"ok\": true", CodeLanguage.Json, state);

            Assert.Contains(tokens, token => token.Kind == SyntaxTokenKind.Property);
            Assert.Contains(tokens, token => token.Kind == SyntaxTokenKind.String);
            Assert.Contains(tokens, token => token.Kind == SyntaxTokenKind.Keyword);
        }

        [Fact]
        public void PythonTripleQuoteCarriesStateAcrossLines()
        {
            var state = new SyntaxState();
            SyntaxHighlighter.Tokenize("text = \"\"\"start", CodeLanguage.Python, state);
            Assert.Equal(SyntaxState.ModeMultilineString, state.Mode);

            System.Collections.Generic.IReadOnlyList<SyntaxToken> second =
                SyntaxHighlighter.Tokenize("still inside\"\"\" + tail", CodeLanguage.Python, state);

            Assert.Equal(SyntaxState.ModeNormal, state.Mode);
            Assert.Contains(second, token => token.Kind == SyntaxTokenKind.String);
        }

        [Fact]
        public void CSharpBlockCommentCarriesStateAcrossLines()
        {
            var state = new SyntaxState();
            SyntaxHighlighter.Tokenize("/* comment", CodeLanguage.CSharp, state);
            Assert.Equal(SyntaxState.ModeBlockComment, state.Mode);

            System.Collections.Generic.IReadOnlyList<SyntaxToken> second =
                SyntaxHighlighter.Tokenize("still comment */ int x = 1;", CodeLanguage.CSharp, state);

            Assert.Equal(SyntaxState.ModeNormal, state.Mode);
            Assert.Contains(second, token => token.Kind == SyntaxTokenKind.Comment);
            Assert.Contains(second, token => token.Kind == SyntaxTokenKind.Keyword);
        }

        [Fact]
        public void MarkupSelfClosingTagTerminatesAndColorsAttributes()
        {
            var state = new SyntaxState();
            System.Collections.Generic.IReadOnlyList<SyntaxToken> tokens =
                SyntaxHighlighter.Tokenize("<rect width=\"80\" height=\"26\" />", CodeLanguage.Xml, state);

            Assert.Contains(tokens, token => token.Kind == SyntaxTokenKind.Tag);
            Assert.Contains(tokens, token => token.Kind == SyntaxTokenKind.Attribute);
            Assert.Contains(tokens, token => token.Kind == SyntaxTokenKind.String);
            Assert.Equal(SyntaxState.ModeNormal, state.Mode);
        }

        [Fact]
        public void MarkdownFenceCarriesStateAcrossLines()
        {
            var state = new SyntaxState();
            SyntaxHighlighter.Tokenize("```python", CodeLanguage.Markdown, state);
            Assert.Equal(SyntaxState.ModeMarkdownFence, state.Mode);

            System.Collections.Generic.IReadOnlyList<SyntaxToken> code =
                SyntaxHighlighter.Tokenize("print(1)", CodeLanguage.Markdown, state);
            Assert.Contains(code, token => token.Kind == SyntaxTokenKind.String);

            SyntaxHighlighter.Tokenize("```", CodeLanguage.Markdown, state);
            Assert.Equal(SyntaxState.ModeNormal, state.Mode);
        }

        [Fact]
        public void TokensStayInsideTheLine()
        {
            string line = "string s = \"a\\\"b\"; // tail";
            System.Collections.Generic.IReadOnlyList<SyntaxToken> tokens =
                SyntaxHighlighter.Tokenize(line, CodeLanguage.CSharp, new SyntaxState());

            foreach (SyntaxToken token in tokens)
            {
                Assert.InRange(token.Start, 0, line.Length);
                Assert.InRange(token.Length, 1, line.Length - token.Start);
            }
        }

        [Fact]
        public void DetectUsesExtension()
        {
            Assert.Equal(CodeLanguage.Python, CodeLanguageDetector.Detect("a.py"));
            Assert.Equal(CodeLanguage.Json, CodeLanguageDetector.Detect("b.JSON"));
            Assert.Equal(CodeLanguage.Xml, CodeLanguageDetector.Detect("c.svg"));
            Assert.Equal(CodeLanguage.Markdown, CodeLanguageDetector.Detect("d.md"));
            Assert.Equal(CodeLanguage.Plain, CodeLanguageDetector.Detect("e.unknown"));
        }
    }

    public sealed class EditorSettingsTests : IDisposable
    {
        private readonly string _directory;
        private readonly string _path;

        public EditorSettingsTests()
        {
            _directory = Path.Combine(Path.GetTempPath(), "miaowu-editor-settings-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
            _path = Path.Combine(_directory, "config.json");
        }

        public void Dispose()
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, true);
            }
        }

        [Fact]
        public void AutoSaveDefaultsToOff()
        {
            var settings = new AppSettings();

            Assert.NotNull(settings.Ui.Editor);
            Assert.False(settings.Ui.Editor.AutoSave);
        }

        [Fact]
        public void AutoSaveRoundTripsThroughSettingsStore()
        {
            var store = new SettingsStore(_path);
            AppSettings settings = store.Load();
            settings.FirstLaunch = false;
            settings.Ui.Editor.AutoSave = true;
            store.Save(settings);

            AppSettings reloaded = new SettingsStore(_path).Load();

            Assert.True(reloaded.Ui.Editor.AutoSave);
        }

        [Fact]
        public void MissingEditorNodeKeepsAutoSaveOff()
        {
            File.WriteAllText(_path, "{\"schemaVersion\":1,\"ui\":{\"windowWidth\":1280}}");

            AppSettings settings = new SettingsStore(_path).Load();

            Assert.NotNull(settings.Ui.Editor);
            Assert.False(settings.Ui.Editor.AutoSave);
        }
    }
}
