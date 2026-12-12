using System;
using System.ComponentModel;
using System.Threading.Tasks;
using MiaoWu.App.Mvvm;
using MiaoWu.App.Services;
using MiaoWu.Core.Files;
using MiaoWu.Core.Markdown;

namespace MiaoWu.App.ViewModels
{
    /// <summary>Markdown 文档的三种展示形态。</summary>
    public enum MarkdownViewMode
    {
        /// <summary>渲染后的预览（只读）。</summary>
        Preview,

        /// <summary>原始 Markdown 文本（只读、带行号与着色）。</summary>
        Source,

        /// <summary>文本编辑器形态：可修改，保存按钮出现在操作栏。</summary>
        Edit
    }

    /// <summary>
    /// Markdown 文档：预览 / 原始 / 编辑三种形态共用一套顶部操作栏。
    /// 只有“编辑”允许改正文；“原始”与“预览”都是只读，切回预览时用当前正文重新解析。
    /// </summary>
    public sealed class MarkdownEditorDocumentViewModel : DocumentContentViewModel, ISavableDocument
    {
        private readonly IClipboardService _clipboard;
        private readonly IRichContentHost _host;
        private readonly FilePreview _previewInfo;
        private MarkdownViewMode _mode = MarkdownViewMode.Preview;
        private MarkdownDocumentViewModel _preview;
        private bool _previewDirty;
        private bool _isRebuilding;

        public MarkdownEditorDocumentViewModel(
            CodeEditorViewModel editor,
            MarkdownDocumentViewModel preview,
            IClipboardService clipboard,
            IRichContentHost host,
            FilePreview previewInfo)
        {
            Editor = editor ?? throw new ArgumentNullException(nameof(editor));
            _preview = preview;
            _clipboard = clipboard;
            _host = host;
            _previewInfo = previewInfo ?? new FilePreview();

            ShowPreviewCommand = new RelayCommand(() => _ = ShowPreviewAsync());
            ShowSourceCommand = new RelayCommand(ShowSource);
            ShowEditCommand = new RelayCommand(ShowEdit);

            Editor.PropertyChanged += OnEditorPropertyChanged;
            MetaText = editor.MetaText;
        }

        public CodeEditorViewModel Editor { get; }

        public MarkdownDocumentViewModel Preview
        {
            get { return _preview; }
            private set { SetProperty(ref _preview, value); }
        }

        public MarkdownViewMode Mode
        {
            get { return _mode; }
            private set
            {
                if (SetProperty(ref _mode, value))
                {
                    OnPropertyChanged(nameof(IsPreviewMode));
                    OnPropertyChanged(nameof(IsSourceMode));
                    OnPropertyChanged(nameof(IsEditMode));
                    OnPropertyChanged(nameof(CanSave));
                    OnPropertyChanged(nameof(SaveToolTip));
                    OnPropertyChanged(nameof(StatusHint));
                }
            }
        }

        public bool IsPreviewMode
        {
            get { return _mode == MarkdownViewMode.Preview; }
        }

        public bool IsSourceMode
        {
            get { return _mode == MarkdownViewMode.Source; }
        }

        public bool IsEditMode
        {
            get { return _mode == MarkdownViewMode.Edit; }
        }

        /// <summary>原始形态的提示：只读，要改就切到编辑。</summary>
        public string StatusHint
        {
            get
            {
                if (_isRebuilding)
                {
                    return "正在重新渲染…";
                }

                if (IsSourceMode)
                {
                    return "原始 Markdown 只读，切换到“编辑”才能修改";
                }

                return IsEditMode ? "正在编辑 Markdown" : string.Empty;
            }
        }

        public RelayCommand ShowPreviewCommand { get; }

        public RelayCommand ShowSourceCommand { get; }

        public RelayCommand ShowEditCommand { get; }

        public bool CanSave
        {
            get { return Editor.CanSave; }
        }

        public bool IsDirty
        {
            get { return Editor.IsDirty; }
        }

        public string SaveToolTip
        {
            get { return Editor.SaveToolTip; }
        }

        public void RequestSave()
        {
            Editor.RequestSave();
        }

        public System.DateTime DiskStampUtc
        {
            get { return Editor.DiskStampUtc; }
        }

        public long DiskLength
        {
            get { return Editor.DiskLength; }
        }

        public void ShowSource()
        {
            Editor.ClearFind();
            Editor.IsReadOnly = true;
            Mode = MarkdownViewMode.Source;
        }

        public void ShowEdit()
        {
            Editor.ClearFind();
            Editor.IsReadOnly = false;
            Mode = MarkdownViewMode.Edit;
        }

        /// <summary>切回预览：正文有改动就先重新解析，再显示渲染结果。</summary>
        public async Task ShowPreviewAsync()
        {
            if (Preview == null || _previewDirty || Editor.IsDirty)
            {
                _isRebuilding = true;
                OnPropertyChanged(nameof(StatusHint));
                try
                {
                    string text = Editor.CurrentText ?? string.Empty;
                    MarkdownDocument document = await Task.Run(() => MarkdownParser.Parse(text));
                    Preview = new MarkdownDocumentViewModel(_previewInfo, document, _clipboard, _host);
                    _previewDirty = false;
                }
                catch (Exception ex)
                {
                    ErrorMessage = "Markdown 解析失败：" + ex.Message;
                }
                finally
                {
                    _isRebuilding = false;
                    OnPropertyChanged(nameof(StatusHint));
                }
            }

            Editor.ClearFind();
            Mode = MarkdownViewMode.Preview;
        }

        private void OnEditorPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == "MetaText")
            {
                MetaText = Editor.MetaText;
            }
            else if (e.PropertyName == "IsDirty")
            {
                if (Editor.IsDirty)
                {
                    _previewDirty = true;
                }

                OnPropertyChanged(nameof(IsDirty));
                OnPropertyChanged(nameof(CanSave));
                OnPropertyChanged(nameof(SaveToolTip));
            }
            else if (e.PropertyName == "CanSave")
            {
                OnPropertyChanged(nameof(CanSave));
                OnPropertyChanged(nameof(SaveToolTip));
            }
        }

        public override bool CanFind
        {
            get { return IsPreviewMode ? Preview != null && Preview.CanFind : Editor.CanFind; }
        }

        public override int Find(string query)
        {
            return IsPreviewMode && Preview != null ? Preview.Find(query) : Editor.Find(query);
        }

        public override void GoToFindMatch(int index)
        {
            if (IsPreviewMode && Preview != null)
            {
                Preview.GoToFindMatch(index);
                return;
            }

            Editor.GoToFindMatch(index);
        }

        public override void ClearFind()
        {
            if (Preview != null)
            {
                Preview.ClearFind();
            }

            Editor.ClearFind();
        }

        public override void OnActivated()
        {
            if (Editor.IsDirty)
            {
                _previewDirty = true;
            }
        }
    }
}
