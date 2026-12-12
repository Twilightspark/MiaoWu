using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows.Input;
using MiaoWu.App.Mvvm;
using MiaoWu.Core.Abstractions;
using MiaoWu.Core.Documents;
using MiaoWu.Core.Text;

namespace MiaoWu.App.ViewModels
{
    /// <summary>
    /// SVG：默认按图片查看器展示（矢量渲染、可缩放），随时切回文本编辑器改原始内容。
    /// 源码保存成功后自动重新解析；切回图片时用当前正文（含未保存修改）现渲染。
    /// </summary>
    public sealed class SvgDocumentViewModel : DocumentContentViewModel, ISavableDocument
    {
        private readonly ITextFileService _service;
        private readonly string _filePath;
        private SvgDocument _svg;
        private bool _isImageMode = true;
        private bool _isRebuilding;
        private double _zoom = 1.0;
        private bool _isFitToWindow = true;

        public SvgDocumentViewModel(
            ITextFileService service,
            TextFileContent content,
            Func<bool> autoSaveProvider)
        {
            _service = service ?? throw new ArgumentNullException(nameof(service));
            if (content == null)
            {
                throw new ArgumentNullException(nameof(content));
            }

            _filePath = content.FilePath ?? string.Empty;
            Editor = new CodeEditorViewModel(service, content, CodeLanguage.Xml, autoSaveProvider);
            Editor.Saved += OnEditorSaved;
            Editor.PropertyChanged += OnEditorPropertyChanged;

            ParseAndApply(content.Text);
            MetaText = DocumentMetaFormatter.Format(
                Editor.EncodingLabel,
                content.NewLine,
                content.ByteLength,
                content.LineCount);

            ShowImageCommand = new RelayCommand(ShowImage);
            ShowSourceCommand = new RelayCommand(ShowSource);
            ZoomInCommand = new RelayCommand(() => StepZoom(1.25), () => _zoom < ImageZoomMax);
            ZoomOutCommand = new RelayCommand(() => StepZoom(1 / 1.25), () => _zoom > ImageZoomMin);
            ResetZoomCommand = new RelayCommand(() => { IsFitToWindow = false; Zoom = 1.0; });
            FitCommand = new RelayCommand(() => { IsFitToWindow = true; }, () => true);
        }

        private const double ImageZoomMin = 0.1;

        private const double ImageZoomMax = 8.0;

        public CodeEditorViewModel Editor { get; }

        public string FileName
        {
            get { return Path.GetFileName(_filePath); }
        }

        public SvgDocument Svg
        {
            get { return _svg; }
            private set
            {
                if (SetProperty(ref _svg, value))
                {
                    OnPropertyChanged(nameof(SvgWidth));
                    OnPropertyChanged(nameof(SvgHeight));
                    OnPropertyChanged(nameof(SizeText));
                    OnPropertyChanged(nameof(HasSvg));
                }
            }
        }

        public bool HasSvg
        {
            get { return _svg != null && _svg.Nodes.Count > 0; }
        }

        public double SvgWidth
        {
            get { return _svg == null || _svg.Width <= 0 ? 300 : _svg.Width; }
        }

        public double SvgHeight
        {
            get { return _svg == null || _svg.Height <= 0 ? 150 : _svg.Height; }
        }

        public string SizeText
        {
            get
            {
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} × {1}",
                    Math.Round(SvgWidth),
                    Math.Round(SvgHeight));
            }
        }

        /// <summary>解析告警（例如渐变退化成中性灰、忽略的裁剪路径）。</summary>
        public string WarningText
        {
            get
            {
                if (_svg == null || _svg.Warnings == null || _svg.Warnings.Count == 0)
                {
                    return string.Empty;
                }

                return _svg.Warnings.Count == 1
                    ? _svg.Warnings[0]
                    : _svg.Warnings[0] + "（另有 " + (_svg.Warnings.Count - 1) + " 条提示）";
            }
        }

        public bool HasWarning
        {
            get { return !string.IsNullOrEmpty(WarningText); }
        }

        public bool IsImageMode
        {
            get { return _isImageMode; }
            private set
            {
                if (SetProperty(ref _isImageMode, value))
                {
                    OnPropertyChanged(nameof(IsSourceMode));
                    OnPropertyChanged(nameof(SaveToolTip));
                }
            }
        }

        public bool IsSourceMode
        {
            get { return !_isImageMode; }
        }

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
                    return "编辑 SVG 源码，保存后图片自动更新";
                }

                return Editor.IsDirty ? "图片里有未保存的源码改动" : string.Empty;
            }
        }

        public double Zoom
        {
            get { return _zoom; }
            set
            {
                double clamped = double.IsNaN(value) || value <= 0 ? 1.0 : value;
                if (clamped < ImageZoomMin)
                {
                    clamped = ImageZoomMin;
                }
                else if (clamped > ImageZoomMax)
                {
                    clamped = ImageZoomMax;
                }

                if (SetProperty(ref _zoom, clamped))
                {
                    OnPropertyChanged(nameof(ZoomText));
                    OnPropertyChanged(nameof(ScaledWidth));
                    OnPropertyChanged(nameof(ScaledHeight));
                    CommandManager.InvalidateRequerySuggested();
                }
            }
        }

        public string ZoomText
        {
            get { return Math.Round(_zoom * 100).ToString("0", CultureInfo.InvariantCulture) + "%"; }
        }

        public double ScaledWidth
        {
            get { return Math.Max(1, SvgWidth * _zoom); }
        }

        public double ScaledHeight
        {
            get { return Math.Max(1, SvgHeight * _zoom); }
        }

        public bool IsFitToWindow
        {
            get { return _isFitToWindow; }
            set { SetProperty(ref _isFitToWindow, value); }
        }

        public RelayCommand ShowImageCommand { get; }

        public RelayCommand ShowSourceCommand { get; }

        public RelayCommand ZoomInCommand { get; }

        public RelayCommand ZoomOutCommand { get; }

        public RelayCommand ResetZoomCommand { get; }

        public RelayCommand FitCommand { get; }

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

        public DateTime DiskStampUtc
        {
            get { return Editor.DiskStampUtc; }
        }

        public long DiskLength
        {
            get { return Editor.DiskLength; }
        }

        public void StepZoom(double factor)
        {
            IsFitToWindow = false;
            Zoom = _zoom * factor;
        }

        public double GetFitZoom(double viewportWidth, double viewportHeight)
        {
            if (viewportWidth <= 0 || viewportHeight <= 0 || SvgWidth <= 0 || SvgHeight <= 0)
            {
                return 1.0;
            }

            double scale = Math.Min(viewportWidth / SvgWidth, viewportHeight / SvgHeight);
            if (scale > 1.0)
            {
                scale = 1.0;
            }

            return Math.Max(ImageZoomMin, scale);
        }

        public void ShowImage()
        {
            RebuildFromCurrentText();
            IsImageMode = true;
            OnPropertyChanged(nameof(StatusHint));
        }

        public void ShowSource()
        {
            IsImageMode = false;
            OnPropertyChanged(nameof(StatusHint));
        }

        private void OnEditorSaved(object sender, EventArgs e)
        {
            RebuildFromCurrentText();
        }

        private void OnEditorPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == "IsDirty" || e.PropertyName == "CanSave")
            {
                OnPropertyChanged(nameof(IsDirty));
                OnPropertyChanged(nameof(CanSave));
                OnPropertyChanged(nameof(SaveToolTip));
                OnPropertyChanged(nameof(StatusHint));
            }
            else if (e.PropertyName == "MetaText")
            {
                MetaText = Editor.MetaText;
            }
        }

        /// <summary>用编辑器当前正文重新解析 SVG（不读盘，未保存的修改也能预览）。</summary>
        private void RebuildFromCurrentText()
        {
            string text = Editor.CurrentText;
            _isRebuilding = true;
            OnPropertyChanged(nameof(StatusHint));
            try
            {
                ParseAndApply(text);
            }
            finally
            {
                _isRebuilding = false;
                OnPropertyChanged(nameof(StatusHint));
            }
        }

        private void ParseAndApply(string text)
        {
            try
            {
                Svg = SvgReader.Load(text ?? string.Empty);
            }
            catch (Exception ex)
            {
                Svg = null;
                ErrorMessage = "SVG 解析失败：" + ex.Message;
            }

            OnPropertyChanged(nameof(WarningText));
            OnPropertyChanged(nameof(HasWarning));
        }

        public override bool CanFind
        {
            get { return IsSourceMode && Editor.CanFind; }
        }

        public override int Find(string query)
        {
            return IsSourceMode ? Editor.Find(query) : 0;
        }

        public override void GoToFindMatch(int index)
        {
            if (IsSourceMode)
            {
                Editor.GoToFindMatch(index);
            }
        }

        public override void ClearFind()
        {
            Editor.ClearFind();
        }

        public override void OnActivated()
        {
            if (Editor.IsDirty && IsImageMode)
            {
                RebuildFromCurrentText();
            }
        }
    }
}
