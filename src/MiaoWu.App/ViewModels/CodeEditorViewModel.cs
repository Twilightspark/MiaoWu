using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Threading;
using MiaoWu.App.Mvvm;
using MiaoWu.Core.Abstractions;
using MiaoWu.Core.Documents;
using MiaoWu.Core.Text;

namespace MiaoWu.App.ViewModels
{
    /// <summary>
    /// 右栏文本编辑器：完整正文、行号、语法着色、编码下拉与保存。
    /// 视图（<c>CodeEditorView</c>）持有 RichTextBox 的正文作为唯一事实来源，
    /// 通过 <see cref="TextProvider"/> 回读；模型只记脏标记、状态与编码。
    /// </summary>
    public sealed class CodeEditorViewModel : DocumentContentViewModel, ISavableDocument
    {
        /// <summary>自动保存的安静期：最后一次输入后这么久没有新输入才落盘。</summary>
        private static readonly TimeSpan AutoSaveDelay = TimeSpan.FromMilliseconds(900);

        private readonly ITextFileService _service;
        private readonly Func<bool> _autoSaveProvider;
        private readonly DispatcherTimer _autoSaveTimer;
        private readonly DispatcherTimer _statusTimer;

        private TextFileContent _document;
        private string _text = string.Empty;
        private bool _isDirty;
        private bool _isReadOnly;
        private bool _isSaving;
        private bool _isStatusError;
        private string _statusText = string.Empty;
        private string _caretText = string.Empty;
        private int _lineCount;
        private TextEncodingOption _selectedEncoding = TextEncodingCatalog.Utf8;
        private CancellationTokenSource _loadCancellation;
        private List<int> _matchOffsets = new List<int>();
        private DateTime _diskStampUtc;
        private long _diskLength;

        public CodeEditorViewModel(
            ITextFileService service,
            TextFileContent document,
            CodeLanguage language,
            Func<bool> autoSaveProvider)
        {
            _service = service ?? throw new ArgumentNullException(nameof(service));
            _document = document ?? throw new ArgumentNullException(nameof(document));

            FilePath = document.FilePath ?? string.Empty;
            FileName = string.IsNullOrEmpty(FilePath) ? string.Empty : Path.GetFileName(FilePath);
            Language = language;
            LanguageName = CodeLanguageDetector.GetDisplayName(language);
            _autoSaveProvider = autoSaveProvider;
            _selectedEncoding = document.Encoding ?? TextEncodingCatalog.Utf8;
            _text = document.Text ?? string.Empty;
            _lineCount = document.LineCount > 0 ? document.LineCount : TextLineCounter.Count(_text);
            _isReadOnly = document.IsTooLarge || document.IsBinary;
            _diskStampUtc = document.FileStampUtc;
            _diskLength = document.ByteLength;

            _autoSaveTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = AutoSaveDelay
            };
            _autoSaveTimer.Tick += OnAutoSaveTick;

            _statusTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromSeconds(4)
            };
            _statusTimer.Tick += OnStatusTick;

            SaveCommand = new RelayCommand(RequestSave, () => CanSave && IsDirty);
            MetaText = BuildMeta();
            UpdateCaret(1, 1);
        }

        /// <summary>正文被（重新）装载：视图据此重建 RichTextBox 文档。</summary>
        public event EventHandler DocumentLoaded;

        /// <summary>查找命中位置变化（0 起的字符偏移），视图负责滚动并选中。</summary>
        public event EventHandler<int> FindMatchRequested;

        /// <summary>保存成功后触发（SVG 源码编辑用它重新渲染）。</summary>
        public event EventHandler Saved;

        public string FilePath { get; }

        public string FileName { get; }

        public CodeLanguage Language { get; }

        public string LanguageName { get; }

        /// <summary>视图回写的正文读取器；保存时用它拿最新内容。</summary>
        public Func<string> TextProvider { get; set; }

        public IReadOnlyList<TextEncodingOption> EncodingOptions
        {
            get { return TextEncodingCatalog.All; }
        }

        public TextEncodingOption SelectedEncoding
        {
            get { return _selectedEncoding; }
            private set
            {
                if (SetProperty(ref _selectedEncoding, value))
                {
                    OnPropertyChanged(nameof(EncodingLabel));
                    OnPropertyChanged(nameof(MetaText));
                }
            }
        }

        public string EncodingLabel
        {
            get { return _selectedEncoding == null ? TextEncodingCatalog.Utf8.DisplayName : _selectedEncoding.DisplayName; }
        }

        /// <summary>只读模式：Markdown 原始视图、超过上限的大文件。</summary>
        public bool IsReadOnly
        {
            get { return _isReadOnly; }
            set
            {
                if (SetProperty(ref _isReadOnly, value))
                {
                    OnPropertyChanged(nameof(CanSave));
                    OnPropertyChanged(nameof(IsEditable));
                    OnPropertyChanged(nameof(ReadOnlyLabel));
                    CommandManager.InvalidateRequerySuggested();
                }
            }
        }

        public bool IsEditable
        {
            get { return !_isReadOnly; }
        }

        public string ReadOnlyLabel
        {
            get
            {
                if (_document != null && _document.IsTooLarge)
                {
                    return "文件超过 4 MB，只读查看";
                }

                return _isReadOnly ? "只读" : string.Empty;
            }
        }

        public int LineCount
        {
            get { return _lineCount; }
            private set { SetProperty(ref _lineCount, value); }
        }

        public string CaretText
        {
            get { return _caretText; }
            private set { SetProperty(ref _caretText, value); }
        }

        public bool IsDirty
        {
            get { return _isDirty; }
            private set
            {
                if (SetProperty(ref _isDirty, value))
                {
                    OnPropertyChanged(nameof(SaveToolTip));
                    OnPropertyChanged(nameof(DirtyLabel));
                    CommandManager.InvalidateRequerySuggested();
                }
            }
        }

        public string DirtyLabel
        {
            get { return _isDirty ? "已修改" : string.Empty; }
        }

        public bool IsSaving
        {
            get { return _isSaving; }
            private set
            {
                if (SetProperty(ref _isSaving, value))
                {
                    OnPropertyChanged(nameof(SaveToolTip));
                }
            }
        }

        public string StatusText
        {
            get { return _statusText; }
            private set
            {
                if (SetProperty(ref _statusText, value))
                {
                    OnPropertyChanged(nameof(HasStatus));
                }
            }
        }

        public bool HasStatus
        {
            get { return !string.IsNullOrEmpty(_statusText); }
        }

        public bool IsStatusError
        {
            get { return _isStatusError; }
            private set { SetProperty(ref _isStatusError, value); }
        }

        public bool CanSave
        {
            get { return !_isReadOnly && _document != null && !_document.IsBinary && !_document.IsTooLarge; }
        }

        public string SaveToolTip
        {
            get
            {
                if (!CanSave)
                {
                    return ReadOnlyLabel;
                }

                return IsDirty ? "保存 (Ctrl+S)" : "没有需要保存的修改";
            }
        }

        public RelayCommand SaveCommand { get; }

        public DateTime DiskStampUtc
        {
            get { return _diskStampUtc; }
        }

        public long DiskLength
        {
            get { return _diskLength; }
        }

        /// <summary>最近一次查找的关键词；视图按它决定选中的长度。</summary>
        public string LastFindQuery { get; private set; } = string.Empty;

        /// <summary>当前正文（优先向视图要，保证保存 / 查找拿到的不是上一次防抖快照）。</summary>
        public string CurrentText
        {
            get
            {
                Func<string> provider = TextProvider;
                if (provider != null)
                {
                    try
                    {
                        return provider() ?? _text;
                    }
                    catch (Exception)
                    {
                        return _text;
                    }
                }

                return _text;
            }
        }

        /// <summary>
        /// 装载用的正文快照：视图首次绑定 / 外部重新装载时读它，
        /// 此时 <see cref="TextProvider"/> 还指向上一个（或空的）文档。
        /// </summary>
        public string LoadedText
        {
            get { return _text; }
        }

        /// <summary>视图每次用户编辑都调用：立即置脏，正文与行数由视图防抖后送进来。</summary>
        public void MarkDirty()
        {
            if (_isReadOnly)
            {
                return;
            }

            IsDirty = true;
            if (_autoSaveProvider != null && _autoSaveProvider())
            {
                _autoSaveTimer.Stop();
                _autoSaveTimer.Start();
            }
        }

        /// <summary>视图防抖后把完整正文送回来，用于更新行数 / 元信息与自动保存计时。</summary>
        public void NotifyTextChanged(string text)
        {
            _text = text ?? string.Empty;
            LineCount = TextLineCounter.Count(_text);
            MetaText = BuildMeta();
            OnPropertyChanged(nameof(MetaText));

            if (_autoSaveProvider != null && _autoSaveProvider() && IsDirty)
            {
                _autoSaveTimer.Stop();
                _autoSaveTimer.Start();
            }
        }

        /// <summary>视图回写光标位置，顶部状态行显示“第 N 行，第 M 列”。</summary>
        public void UpdateCaret(int line, int column)
        {
            int safeLine = line < 1 ? 1 : line;
            int safeColumn = column < 1 ? 1 : column;
            CaretText = string.Format(
                CultureInfo.InvariantCulture,
                "第 {0} 行，第 {1} 列",
                safeLine,
                safeColumn);
        }

        /// <summary>顶部编码下拉：干净时按新编码重读文件；有修改时只改保存编码。</summary>
        public async Task SelectEncodingAsync(TextEncodingOption option)
        {
            if (option == null || option == _selectedEncoding)
            {
                return;
            }

            if (IsDirty || _isReadOnly)
            {
                SelectedEncoding = option;
                SetStatus("保存将使用 " + option.DisplayName, false);
                if (!_isReadOnly)
                {
                    IsDirty = true;
                }

                return;
            }

            _loadCancellation?.Cancel();
            _loadCancellation = new CancellationTokenSource();
            CancellationToken token = _loadCancellation.Token;

            try
            {
                TextFileContent reloaded = await _service.LoadAsync(FilePath, option, token);
                if (token.IsCancellationRequested)
                {
                    return;
                }

                if (reloaded.HasError)
                {
                    SetStatus(reloaded.ErrorMessage, true);
                    return;
                }

                _document = reloaded;
                _text = reloaded.Text ?? string.Empty;
                _diskStampUtc = reloaded.FileStampUtc;
                _diskLength = reloaded.ByteLength;
                LineCount = reloaded.LineCount > 0 ? reloaded.LineCount : TextLineCounter.Count(_text);
                SelectedEncoding = option;
                MetaText = BuildMeta();
                OnPropertyChanged(nameof(MetaText));
                IsDirty = false;

                EventHandler loaded = DocumentLoaded;
                if (loaded != null)
                {
                    loaded(this, EventArgs.Empty);
                }

                SetStatus("已按 " + option.DisplayName + " 重新打开", false);
            }
            catch (OperationCanceledException)
            {
                // 连续切换编码时以最后一次为准。
            }
            catch (Exception ex)
            {
                SetStatus("切换编码失败：" + ex.Message, true);
            }
        }

        /// <summary>重新读取磁盘内容（外部修改后由画布触发；有未保存修改时不调用）。</summary>
        public async Task ReloadAsync(bool preserveEdits)
        {
            _loadCancellation?.Cancel();
            _loadCancellation = new CancellationTokenSource();
            try
            {
                TextFileContent reloaded = await _service.LoadAsync(
                    FilePath,
                    _selectedEncoding,
                    _loadCancellation.Token);
                if (reloaded.HasError)
                {
                    SetStatus(reloaded.ErrorMessage, true);
                    return;
                }

                if (preserveEdits && IsDirty)
                {
                    return;
                }

                _document = reloaded;
                _text = reloaded.Text ?? string.Empty;
                _diskStampUtc = reloaded.FileStampUtc;
                _diskLength = reloaded.ByteLength;
                LineCount = reloaded.LineCount > 0 ? reloaded.LineCount : TextLineCounter.Count(_text);
                IsDirty = false;
                MetaText = BuildMeta();
                OnPropertyChanged(nameof(MetaText));

                EventHandler loaded = DocumentLoaded;
                if (loaded != null)
                {
                    loaded(this, EventArgs.Empty);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                SetStatus("重新读取失败：" + ex.Message, true);
            }
        }

        public void RequestSave()
        {
            if (!CanSave)
            {
                return;
            }

            _autoSaveTimer.Stop();
            _ = SaveAsync(false);
        }

        private async Task SaveAsync(bool auto)
        {
            if (!CanSave || IsSaving)
            {
                return;
            }

            string text = CurrentText;
            IsSaving = true;
            try
            {
                await _service.SaveAsync(FilePath, text, _selectedEncoding, _document.NewLine, CancellationToken.None);
                _text = text;
                var savedInfo = new FileInfo(FilePath);
                _diskLength = savedInfo.Exists ? savedInfo.Length : 0;
                _diskStampUtc = savedInfo.Exists ? savedInfo.LastWriteTimeUtc : DateTime.MinValue;
                _document.ByteLength = _diskLength;
                _document.FileStampUtc = _diskStampUtc;
                _document.Text = text;
                IsDirty = false;
                MetaText = BuildMeta();
                OnPropertyChanged(nameof(MetaText));
                SetStatus(
                    (auto ? "已自动保存 " : "已保存 ") + DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                    false);

                EventHandler saved = Saved;
                if (saved != null)
                {
                    saved(this, EventArgs.Empty);
                }
            }
            catch (Exception ex)
            {
                SetStatus("保存失败：" + ex.Message, true);
            }
            finally
            {
                IsSaving = false;
            }
        }

        private void OnAutoSaveTick(object sender, EventArgs e)
        {
            _autoSaveTimer.Stop();
            if (IsDirty && CanSave)
            {
                _ = SaveAsync(true);
            }
        }

        private void OnStatusTick(object sender, EventArgs e)
        {
            _statusTimer.Stop();
            StatusText = string.Empty;
            IsStatusError = false;
        }

        private void SetStatus(string message, bool isError)
        {
            IsStatusError = isError;
            StatusText = message ?? string.Empty;
            _statusTimer.Stop();
            if (!string.IsNullOrEmpty(message))
            {
                _statusTimer.Start();
            }
        }

        private string BuildMeta()
        {
            long bytes = _document == null ? 0 : _document.ByteLength;
            string encodingName = _selectedEncoding == null ? TextEncodingCatalog.Utf8.DisplayName : _selectedEncoding.DisplayName;
            return DocumentMetaFormatter.Format(
                encodingName,
                _document == null ? TextNewLineStyle.None : _document.NewLine,
                bytes,
                _lineCount);
        }

        public override bool CanFind
        {
            get { return _text.Length > 0 || _document != null; }
        }

        public override int Find(string query)
        {
            LastFindQuery = query ?? string.Empty;
            _matchOffsets = new List<int>();
            if (string.IsNullOrEmpty(query))
            {
                return 0;
            }

            string text = CurrentText;
            int index = 0;
            while (index < text.Length)
            {
                int found = text.IndexOf(query, index, StringComparison.OrdinalIgnoreCase);
                if (found < 0)
                {
                    break;
                }

                _matchOffsets.Add(found);
                index = found + Math.Max(1, query.Length);
            }

            return _matchOffsets.Count;
        }

        public override void GoToFindMatch(int index)
        {
            if (index < 0 || index >= _matchOffsets.Count)
            {
                return;
            }

            EventHandler<int> handler = FindMatchRequested;
            if (handler != null)
            {
                handler(this, _matchOffsets[index]);
            }
        }

        public override void ClearFind()
        {
            _matchOffsets.Clear();
            EventHandler<int> handler = FindMatchRequested;
            if (handler != null)
            {
                handler(this, -1);
            }
        }

        /// <summary>切换标签时让视图有机会把未落盘的自动保存立即写掉。</summary>
        public void FlushPendingEdits()
        {
            if (IsDirty && CanSave && _autoSaveProvider != null && _autoSaveProvider())
            {
                _autoSaveTimer.Stop();
                _ = SaveAsync(true);
            }
        }
    }
}
