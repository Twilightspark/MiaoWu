using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MiaoWu.App.ViewModels;
using MiaoWu.Core.Documents;
using MiaoWu.Core.Text;

namespace MiaoWu.App.Views
{
    /// <summary>
    /// 右栏文本编辑器：行号 + 语法着色 + 编码下拉 + 保存。
    ///
    /// 着色结构与编辑结构分开：编辑用的 RichTextBox 前景透明，只负责光标 / 选区 / 输入法 / 撤销；
    /// 下层一个只读 RichTextBox 画同一份正文的彩色副本。两者字体、行高、页宽、内衬完全一致，
    /// 滚动位置由编辑层同步给只读层，因此文字位置逐像素重合。这样做的好处是：
    /// 着色不会往编辑层的撤销栈里塞格式化单元（Ctrl+Z 只撤销文字），输入法组合串也不会被着色打散。
    /// </summary>
    public partial class CodeEditorView : UserControl
    {
        public static readonly DependencyProperty ShowToolbarProperty = DependencyProperty.Register(
            "ShowToolbar",
            typeof(bool),
            typeof(CodeEditorView),
            new PropertyMetadata(true));

        private const double CharacterWidthSample = 10.0;

        private readonly DispatcherTimer _syncTimer;
        private readonly DispatcherTimer _compositionTimer;
        private readonly Dictionary<SyntaxTokenKind, Brush> _syntaxBrushes =
            new Dictionary<SyntaxTokenKind, Brush>();

        private RichTextBox _overlay;
        private ScrollViewer _editorScroll;
        private ScrollViewer _overlayScroll;
        private CodeEditorViewModel _viewModel;
        private Brush _visibleTextBrush;
        private Typeface _typeface;
        private double _lineHeight = 20;
        private double _charWidth = 7;
        private List<string> _lines = new List<string>();
        private List<Paragraph> _overlayParagraphs = new List<Paragraph>();
        private List<SyntaxToken[]> _tokenLines = new List<SyntaxToken[]>();
        private List<SyntaxState> _states = new List<SyntaxState>();
        private bool _suppressEditorEvents;
        private bool _suppressScrollSync;
        private bool _compositionActive;
        private bool _documentReady;

        public CodeEditorView()
        {
            InitializeComponent();
            _syncTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(140)
            };
            _syncTimer.Tick += OnSyncTick;

            _compositionTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(400)
            };
            _compositionTimer.Tick += OnCompositionTick;

            object lineHeightToken = TryFindResource("Font.Editor.Line");
            if (lineHeightToken is double)
            {
                _lineHeight = (double)lineHeightToken;
            }

            _visibleTextBrush = Brushes.Transparent;
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            DataContextChanged += OnDataContextChanged;
            SizeChanged += OnSizeChanged;

            Editor.TextChanged += OnEditorTextChanged;
            Editor.SelectionChanged += OnEditorSelectionChanged;
            Editor.CommandBindings.Add(new CommandBinding(ApplicationCommands.Paste, OnPaste, CanPaste));
            TextCompositionManager.AddPreviewTextInputStartHandler(Editor, OnCompositionStart);
            TextCompositionManager.AddPreviewTextInputUpdateHandler(Editor, OnCompositionUpdate);
            Editor.AddHandler(TextCompositionManager.TextInputEvent, new TextCompositionEventHandler(OnTextInputCommit), true);
        }

        public bool ShowToolbar
        {
            get { return (bool)GetValue(ShowToolbarProperty); }
            set { SetValue(ShowToolbarProperty, value); }
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            EnsureOverlay();
            EnsureScrollViewers();
            if (!_documentReady)
            {
                LoadDocumentFromViewModel();
            }
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _syncTimer.Stop();
            _compositionTimer.Stop();
        }

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            BindViewModel(e.NewValue as CodeEditorViewModel);
        }

        private void BindViewModel(CodeEditorViewModel viewModel)
        {
            if (_viewModel != null)
            {
                _viewModel.DocumentLoaded -= OnDocumentLoaded;
                _viewModel.FindMatchRequested -= OnFindMatchRequested;
                _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
                _viewModel.TextProvider = null;
            }

            _viewModel = viewModel;
            _documentReady = false;
            if (_viewModel == null)
            {
                return;
            }

            _viewModel.DocumentLoaded += OnDocumentLoaded;
            _viewModel.FindMatchRequested += OnFindMatchRequested;
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            _viewModel.TextProvider = GetEditorText;

            if (IsLoaded)
            {
                LoadDocumentFromViewModel();
            }
            else
            {
                // 离屏渲染（快照工具 / 探针）没有 Loaded 信号：在布局之后补一次装载。
                Dispatcher.BeginInvoke(
                    new Action(() =>
                    {
                        if (ReferenceEquals(_viewModel, viewModel) && !_documentReady)
                        {
                            LoadDocumentFromViewModel();
                        }
                    }),
                    DispatcherPriority.Loaded);
            }
        }

        private void OnViewModelPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == "IsReadOnly")
            {
                SyncOverlayTextColor();
            }
        }

        private void OnDocumentLoaded(object sender, EventArgs e)
        {
            LoadDocumentFromViewModel();
        }

        // ---- 文档装载 ----

        private void LoadDocumentFromViewModel()
        {
            if (_viewModel == null)
            {
                return;
            }

            EnsureOverlay();
            EnsureScrollViewers();

            string text = _viewModel.LoadedText ?? string.Empty;
            LoadEditorDocument(text);
            _documentReady = true;
            UpdateCaretStatus();
        }

        private void LoadEditorDocument(string text)
        {
            _suppressEditorEvents = true;
            try
            {
                var document = CreateDocument();
                var range = new TextRange(document.ContentStart, document.ContentEnd);
                range.Text = text ?? string.Empty;

                // TextRange.Text 会吃掉末尾那一个换行：显式补一个空段落，
                // 让“文件末尾有换行”在编辑器里也是可见、可编辑的最后一行。
                List<string> loadedLines = SplitLines(text);
                while (document.Blocks.Count < loadedLines.Count)
                {
                    document.Blocks.Add(new Paragraph());
                }

                ApplyParagraphStyle(document);

                Editor.Document = document;
                Editor.CaretPosition = document.ContentStart;
                Editor.ScrollToHome();

                List<string> lines = loadedLines;
                BuildOverlay(lines);
                UpdatePageWidth(lines);
                Gutter.LineCount = Math.Max(1, lines.Count);
                Gutter.VerticalOffset = 0;
            }
            finally
            {
                _suppressEditorEvents = false;
            }

            SyncOverlayScroll();
        }

        private FlowDocument CreateDocument()
        {
            var document = new FlowDocument
            {
                FontFamily = Editor.FontFamily,
                FontSize = Editor.FontSize,
                PagePadding = (Thickness)FindResource("Pad.Editor"),
                TextAlignment = TextAlignment.Left
            };
            return document;
        }

        private void ApplyParagraphStyle(FlowDocument document)
        {
            // TextContainer 的任何改动都会让 Blocks 的枚举器失效，先快照再改。
            var blocks = new List<Block>();
            foreach (Block block in document.Blocks)
            {
                blocks.Add(block);
            }

            foreach (Block block in blocks)
            {
                ApplyParagraphStyle(block as Paragraph);
            }
        }

        private void ApplyParagraphStyle(Paragraph paragraph)
        {
            if (paragraph == null)
            {
                return;
            }

            paragraph.Margin = new Thickness(0);
            paragraph.LineHeight = _lineHeight;
            paragraph.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            paragraph.TextIndent = 0;
            paragraph.TextAlignment = TextAlignment.Left;
            paragraph.KeepTogether = false;
        }

        // ---- 着色副本 ----

        private void EnsureOverlay()
        {
            if (_overlay != null)
            {
                return;
            }

            _overlay = new RichTextBox
            {
                IsReadOnly = true,
                IsHitTestVisible = false,
                Focusable = false,
                IsTabStop = false,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                Background = Brushes.Transparent,
                Foreground = TextBrush(),
                VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                FontFamily = Editor.FontFamily,
                FontSize = Editor.FontSize,
                SelectionOpacity = 0,
                IsUndoEnabled = false
            };

            EditorHost.Children.Insert(0, _overlay);
            SyncOverlayTextColor();
        }

        private void SyncOverlayTextColor()
        {
            if (_overlay == null || Editor == null)
            {
                return;
            }

            _visibleTextBrush = _compositionActive ? TextBrush() : Brushes.Transparent;
            Editor.Foreground = _visibleTextBrush;

            _overlay.Visibility = _compositionActive ? Visibility.Collapsed : Visibility.Visible;
        }

        private Brush TextBrush()
        {
            return TryFindResource("Brush.Text") as Brush ?? Brushes.Black;
        }

        private Brush SyntaxBrush(SyntaxTokenKind kind)
        {
            Brush brush;
            if (_syntaxBrushes.TryGetValue(kind, out brush))
            {
                return brush;
            }

            string key;
            switch (kind)
            {
                case SyntaxTokenKind.Keyword:
                    key = "Brush.Syntax.Keyword";
                    break;
                case SyntaxTokenKind.String:
                    key = "Brush.Syntax.String";
                    break;
                case SyntaxTokenKind.Comment:
                    key = "Brush.Syntax.Comment";
                    break;
                case SyntaxTokenKind.Number:
                    key = "Brush.Syntax.Number";
                    break;
                case SyntaxTokenKind.Type:
                    key = "Brush.Syntax.Type";
                    break;
                case SyntaxTokenKind.Tag:
                    key = "Brush.Syntax.Tag";
                    break;
                case SyntaxTokenKind.Attribute:
                    key = "Brush.Syntax.Attribute";
                    break;
                case SyntaxTokenKind.Property:
                    key = "Brush.Syntax.Property";
                    break;
                case SyntaxTokenKind.Meta:
                    key = "Brush.Syntax.Meta";
                    break;
                case SyntaxTokenKind.Link:
                    key = "Brush.Syntax.Link";
                    break;
                default:
                    brush = TextBrush();
                    _syntaxBrushes[kind] = brush;
                    return brush;
            }

            brush = TryFindResource(key) as Brush ?? TextBrush();
            _syntaxBrushes[kind] = brush;
            return brush;
        }

        private CodeLanguage CurrentLanguage
        {
            get { return _viewModel == null ? CodeLanguage.Plain : _viewModel.Language; }
        }

        private void BuildOverlay(IReadOnlyList<string> lines)
        {
            EnsureOverlay();

            _lines = new List<string>(lines);
            _tokenLines = new List<SyntaxToken[]>(lines.Count);
            _states = new List<SyntaxState>(lines.Count + 1);

            var state = new SyntaxState();
            _states.Add(state.Clone());
            var tokensPerLine = new List<SyntaxToken[]>(lines.Count);
            foreach (string line in lines)
            {
                IReadOnlyList<SyntaxToken> tokens = SyntaxHighlighter.Tokenize(line, CurrentLanguage, state);
                var array = new SyntaxToken[tokens.Count];
                for (int index = 0; index < tokens.Count; index++)
                {
                    array[index] = tokens[index];
                }

                tokensPerLine.Add(array);
                _states.Add(state.Clone());
            }

            FlowDocument document = CreateDocument();
            foreach (string line in lines)
            {
                document.Blocks.Add(new Paragraph());
            }

            var paragraphs = new List<Paragraph>(lines.Count);
            foreach (Block block in document.Blocks)
            {
                paragraphs.Add((Paragraph)block);
            }

            for (int paragraphIndex = 0; paragraphIndex < paragraphs.Count; paragraphIndex++)
            {
                Paragraph paragraph = paragraphs[paragraphIndex];
                ApplyParagraphStyle(paragraph);
                FillParagraph(paragraph, lines[paragraphIndex], tokensPerLine[paragraphIndex]);
            }

            _overlay.Document = document;
            _overlayParagraphs = paragraphs;
            _tokenLines = tokensPerLine;
            _charWidth = MeasureCharacterWidth();
            UpdatePageWidth(lines);
            SyncOverlayScroll();
        }

        private void UpdateOverlayParagraph(int index, string text, SyntaxToken[] tokens)
        {
            if (index < 0 || index >= _overlayParagraphs.Count)
            {
                return;
            }

            Paragraph paragraph = _overlayParagraphs[index];
            FillParagraph(paragraph, text, tokens);
        }

        private void FillParagraph(Paragraph paragraph, string text, SyntaxToken[] tokens)
        {
            paragraph.Inlines.Clear();
            if (string.IsNullOrEmpty(text))
            {
                paragraph.Inlines.Add(new Run(string.Empty));
                return;
            }

            int cursor = 0;
            if (tokens != null)
            {
                foreach (SyntaxToken token in tokens)
                {
                    int start = token.Start;
                    if (start < cursor || start >= text.Length)
                    {
                        continue;
                    }

                    if (start > cursor)
                    {
                        paragraph.Inlines.Add(new Run(text.Substring(cursor, start - cursor)));
                    }

                    int length = Math.Min(token.Length, text.Length - start);
                    if (length > 0)
                    {
                        paragraph.Inlines.Add(CreateRun(text.Substring(start, length), token.Kind));
                    }

                    cursor = start + length;
                }
            }

            if (cursor < text.Length)
            {
                paragraph.Inlines.Add(new Run(text.Substring(cursor)));
            }
        }

        private Run CreateRun(string text, SyntaxTokenKind kind)
        {
            var run = new Run(text);
            if (kind != SyntaxTokenKind.Plain)
            {
                run.Foreground = SyntaxBrush(kind);
            }

            if (kind == SyntaxTokenKind.Comment)
            {
                run.FontStyle = FontStyles.Italic;
            }
            else if (kind == SyntaxTokenKind.Heading)
            {
                run.FontWeight = FontWeights.SemiBold;
            }
            else if (kind == SyntaxTokenKind.Emphasis)
            {
                run.FontStyle = FontStyles.Italic;
            }

            return run;
        }

        // ---- 文本变化 ----

        private void OnEditorTextChanged(object sender, TextChangedEventArgs e)
        {
            if (_suppressEditorEvents || !_documentReady)
            {
                return;
            }

            _viewModel?.MarkDirty();

            List<string> lines = ReadEditorLines();
            Gutter.LineCount = Math.Max(1, lines.Count);

            if (lines.Count != _lines.Count)
            {
                BuildOverlay(lines);
            }
            else
            {
                int caretLine = GetCaretLineIndex();
                SyncOverlayFrom(lines, caretLine);
                EnsureCaretParagraphStyle();
            }

            UpdatePageWidth(lines);
            UpdateCaretStatus();

            _syncTimer.Stop();
            _syncTimer.Start();
        }

        private void OnSyncTick(object sender, EventArgs e)
        {
            _syncTimer.Stop();
            if (_viewModel == null || !_documentReady)
            {
                return;
            }

            List<string> lines = ReadEditorLines();
            if (lines.Count != _lines.Count)
            {
                BuildOverlay(lines);
            }
            else
            {
                SyncOverlayFrom(lines, 0);
            }

            string text = GetEditorText();
            _viewModel.NotifyTextChanged(text);
            UpdatePageWidth(lines);
        }

        private void SyncOverlayFrom(IReadOnlyList<string> lines, int startHint)
        {
            int first = -1;
            int last = -1;
            for (int index = startHint < 0 ? 0 : startHint; index < lines.Count; index++)
            {
                if (!string.Equals(_lines[index], lines[index], StringComparison.Ordinal))
                {
                    first = index;
                    break;
                }
            }

            if (first < 0)
            {
                return;
            }

            for (int index = lines.Count - 1; index >= first; index--)
            {
                if (!string.Equals(_lines[index], lines[index], StringComparison.Ordinal))
                {
                    last = index;
                    break;
                }
            }

            int stop = Math.Max(first, last);
            for (int index = first; index <= stop && index < lines.Count; index++)
            {
                SyntaxState state = _states[index].Clone();
                IReadOnlyList<SyntaxToken> tokens = SyntaxHighlighter.Tokenize(lines[index], CurrentLanguage, state);
                var array = new SyntaxToken[tokens.Count];
                for (int tokenIndex = 0; tokenIndex < tokens.Count; tokenIndex++)
                {
                    array[tokenIndex] = tokens[tokenIndex];
                }

                _lines[index] = lines[index];
                _tokenLines[index] = array;
                if (index + 1 < _states.Count)
                {
                    _states[index + 1] = state;
                }

                UpdateOverlayParagraph(index, lines[index], array);
            }

            SyncOverlayScroll();
        }

        private void EnsureCaretParagraphStyle()
        {
            Paragraph paragraph = Editor.CaretPosition == null ? null : Editor.CaretPosition.Paragraph;
            if (paragraph != null)
            {
                ApplyParagraphStyle(paragraph);
            }
        }

        private void OnEditorSelectionChanged(object sender, RoutedEventArgs e)
        {
            UpdateCaretStatus();
        }

        private void UpdateCaretStatus()
        {
            if (_viewModel == null || Editor == null)
            {
                return;
            }

            int line = GetCaretLineIndex();
            int column = 1;
            Paragraph paragraph = Editor.CaretPosition == null ? null : Editor.CaretPosition.Paragraph;
            if (paragraph != null)
            {
                try
                {
                    var range = new TextRange(paragraph.ContentStart, Editor.CaretPosition);
                    column = Math.Max(1, range.Text.Length + 1);
                }
                catch (Exception)
                {
                    column = 1;
                }
            }

            _viewModel.UpdateCaret(line + 1, column);
        }

        // ---- 滚动 / 尺寸 ----

        private void EnsureScrollViewers()
        {
            if (Editor != null)
            {
                Editor.ApplyTemplate();
            }

            if (_editorScroll == null)
            {
                _editorScroll = FindScrollViewer(Editor);
                if (_editorScroll != null)
                {
                    _editorScroll.ScrollChanged += OnEditorScrollChanged;
                }
            }

            if (_overlayScroll == null && _overlay != null)
            {
                _overlay.ApplyTemplate();
                _overlayScroll = FindScrollViewer(_overlay);
            }
        }

        private void OnEditorScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            Gutter.VerticalOffset = e.VerticalOffset;
            Gutter.LineCount = Math.Max(1, _lines.Count);
            SyncOverlayScroll();
        }

        private void SyncOverlayScroll()
        {
            if (_suppressScrollSync)
            {
                return;
            }

            EnsureScrollViewers();
            if (_editorScroll == null || _overlayScroll == null)
            {
                return;
            }

            _suppressScrollSync = true;
            try
            {
                _overlayScroll.ScrollToVerticalOffset(_editorScroll.VerticalOffset);
                _overlayScroll.ScrollToHorizontalOffset(_editorScroll.HorizontalOffset);
            }
            finally
            {
                _suppressScrollSync = false;
            }
        }

        private void OnSizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdatePageWidth(_lines);
        }

        private void UpdatePageWidth(IReadOnlyList<string> lines)
        {
            if (_overlay == null || Editor == null)
            {
                return;
            }

            double viewport = EditorHost.ActualWidth > 0 ? EditorHost.ActualWidth : ActualWidth;
            if (viewport <= 0)
            {
                return;
            }

            double padding = 24;
            double textWidth = 0;
            if (lines != null)
            {
                if (_charWidth <= 0)
                {
                    _charWidth = MeasureCharacterWidth();
                }

                int maxLength = 0;
                foreach (string line in lines)
                {
                    int length = 0;
                    foreach (char value in line)
                    {
                        length += value == '\t' ? 4 : 1;
                    }

                    if (length > maxLength)
                    {
                        maxLength = length;
                    }
                }

                textWidth = maxLength * _charWidth + padding;
            }

            double pageWidth = Math.Max(viewport, textWidth);
            if (Math.Abs(Editor.Document.PageWidth - pageWidth) > 0.5)
            {
                Editor.Document.PageWidth = pageWidth;
            }

            FlowDocument overlayDocument = _overlay.Document;
            if (overlayDocument != null && Math.Abs(overlayDocument.PageWidth - pageWidth) > 0.5)
            {
                overlayDocument.PageWidth = pageWidth;
            }
        }

        private double MeasureCharacterWidth()
        {
            try
            {
                _typeface = new Typeface(
                    Editor.FontFamily,
                    FontStyles.Normal,
                    FontWeights.Normal,
                    FontStretches.Normal);
                double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
                var text = new FormattedText(
                    new string('0', (int)CharacterWidthSample),
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    _typeface,
                    Editor.FontSize,
                    Brushes.Black,
                    pixelsPerDip);
                return text.WidthIncludingTrailingWhitespace / CharacterWidthSample;
            }
            catch (Exception)
            {
                return 7;
            }
        }

        // ---- 查找 ----

        private void OnFindMatchRequested(object sender, int offset)
        {
            if (offset < 0)
            {
                Editor.Selection.Select(Editor.CaretPosition, Editor.CaretPosition);
                return;
            }

            string query = _viewModel == null ? string.Empty : _viewModel.LastFindQuery;
            int line;
            int column;
            if (!MapOffsetToLineColumn(offset, out line, out column))
            {
                return;
            }

            Paragraph paragraph = GetParagraphAt(line);
            if (paragraph == null)
            {
                return;
            }

            TextPointer start = MoveToColumn(paragraph, column);
            TextPointer end = MoveForward(start, Math.Max(1, query == null ? 1 : query.Length));
            if (start == null || end == null)
            {
                return;
            }

            Editor.Focus();
            Editor.Selection.Select(start, end);
            Editor.CaretPosition = end;
            ScrollLineIntoView(line);
        }

        private bool MapOffsetToLineColumn(int offset, out int line, out int column)
        {
            line = 0;
            column = 0;
            int start = 0;
            for (int index = 0; index < _lines.Count; index++)
            {
                int length = _lines[index].Length;
                if (offset <= start + length)
                {
                    line = index;
                    column = offset - start;
                    return true;
                }

                start += length + 2;
            }

            return false;
        }

        private Paragraph GetParagraphAt(int index)
        {
            int current = 0;
            foreach (Block block in Editor.Document.Blocks)
            {
                if (current == index)
                {
                    return block as Paragraph;
                }

                current++;
            }

            return null;
        }

        private static TextPointer MoveToColumn(Paragraph paragraph, int column)
        {
            TextPointer position = paragraph.ContentStart;
            TextPointer insertion = position.GetInsertionPosition(LogicalDirection.Forward);
            if (insertion != null)
            {
                position = insertion;
            }

            for (int index = 0; index < column && position != null; index++)
            {
                position = position.GetNextInsertionPosition(LogicalDirection.Forward);
            }

            return position;
        }

        private static TextPointer MoveForward(TextPointer position, int count)
        {
            TextPointer current = position;
            for (int index = 0; index < count && current != null; index++)
            {
                current = current.GetNextInsertionPosition(LogicalDirection.Forward);
            }

            return current ?? position;
        }

        private void ScrollLineIntoView(int line)
        {
            if (_editorScroll == null)
            {
                return;
            }

            double target = 8 + line * _lineHeight - _editorScroll.ViewportHeight / 3;
            if (target < 0)
            {
                target = 0;
            }

            _editorScroll.ScrollToVerticalOffset(target);
        }

        // ---- 文本读取 / 工具 ----

        private string GetEditorText()
        {
            if (Editor == null || Editor.Document == null)
            {
                return string.Empty;
            }

            // 逐段拼接：TextRange 的整段 Text 会在末尾多带一个换行，回写会把文件改胖。
            var builder = new StringBuilder();
            bool first = true;
            foreach (string line in ReadEditorLines())
            {
                if (!first)
                {
                    builder.Append("\r\n");
                }

                builder.Append(line);
                first = false;
            }

            return builder.ToString();
        }

        private List<string> ReadEditorLines()
        {
            var lines = new List<string>();
            foreach (Block block in Editor.Document.Blocks)
            {
                var paragraph = block as Paragraph;
                if (paragraph == null)
                {
                    continue;
                }

                lines.Add(new TextRange(paragraph.ContentStart, paragraph.ContentEnd).Text);
            }

            return lines;
        }

        private int GetCaretLineIndex()
        {
            Paragraph caretParagraph = Editor.CaretPosition == null ? null : Editor.CaretPosition.Paragraph;
            if (caretParagraph == null)
            {
                return 0;
            }

            int index = 0;
            foreach (Block block in Editor.Document.Blocks)
            {
                if (ReferenceEquals(block, caretParagraph))
                {
                    return index;
                }

                index++;
            }

            return Math.Max(0, index - 1);
        }

        private static List<string> SplitLines(string text)
        {
            string normalized = (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
            return new List<string>(normalized.Split('\n'));
        }

        private static ScrollViewer FindScrollViewer(DependencyObject root)
        {
            if (root == null)
            {
                return null;
            }

            var viewer = root as ScrollViewer;
            if (viewer != null)
            {
                return viewer;
            }

            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int index = 0; index < count; index++)
            {
                ScrollViewer found = FindScrollViewer(VisualTreeHelper.GetChild(root, index));
                if (found != null)
                {
                    return found;
                }
            }

            return null;
        }

        // ---- 输入法 / 粘贴 ----

        private void OnCompositionStart(object sender, TextCompositionEventArgs e)
        {
            SetCompositionMode(true);
        }

        private void OnCompositionUpdate(object sender, TextCompositionEventArgs e)
        {
            SetCompositionMode(true);
        }

        private void OnTextInputCommit(object sender, TextCompositionEventArgs e)
        {
            if (_compositionActive)
            {
                _compositionTimer.Stop();
                _compositionTimer.Start();
            }
        }

        private void SetCompositionMode(bool active)
        {
            if (active)
            {
                _compositionTimer.Stop();
                _compositionTimer.Start();
            }

            if (_compositionActive == active)
            {
                return;
            }

            _compositionActive = active;
            SyncOverlayTextColor();
        }

        private void OnCompositionTick(object sender, EventArgs e)
        {
            _compositionTimer.Stop();
            if (!_compositionActive)
            {
                return;
            }

            _compositionActive = false;
            SyncOverlayTextColor();

            if (_viewModel != null && !_viewModel.IsReadOnly && _overlay != null)
            {
                List<string> lines = ReadEditorLines();
                if (lines.Count == _lines.Count)
                {
                    SyncOverlayFrom(lines, 0);
                }
                else
                {
                    BuildOverlay(lines);
                }
            }
        }

        private void CanPaste(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = Clipboard.ContainsText();
            e.Handled = true;
        }

        private void OnPaste(object sender, ExecutedRoutedEventArgs e)
        {
            if (!Clipboard.ContainsText())
            {
                e.Handled = true;
                return;
            }

            string text = Clipboard.GetText();
            Editor.Selection.Text = text;
            Editor.CaretPosition = Editor.Selection.End;
            e.Handled = true;
        }

    }
}
