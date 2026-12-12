using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Input;
using MiaoWu.App.Mvvm;
using MiaoWu.App.Resources;
using MiaoWu.Core.Files;
using MiaoWu.Core.Text;

namespace MiaoWu.App.ViewModels
{
    /// <summary>
    /// 中栏文档内容基类。加载、错误、截断、查找状态都在这里统一表达，
    /// 具体渲染由子类与对应的 DataTemplate 负责。
    /// </summary>
    public abstract class DocumentContentViewModel : ObservableObject
    {
        private bool _isLoading;
        private string _errorMessage;
        private string _metaText;
        private bool _isTruncated;
        private string _truncationReason;
        private double _scrollOffset;

        public bool IsLoading
        {
            get { return _isLoading; }
            protected set { SetProperty(ref _isLoading, value); }
        }

        public string ErrorMessage
        {
            get { return _errorMessage; }
            protected set
            {
                if (SetProperty(ref _errorMessage, value))
                {
                    OnPropertyChanged(nameof(HasError));
                }
            }
        }

        public bool HasError
        {
            get { return !string.IsNullOrEmpty(_errorMessage); }
        }

        public string MetaText
        {
            get { return _metaText; }
            protected set { SetProperty(ref _metaText, value); }
        }

        public bool IsTruncated
        {
            get { return _isTruncated; }
            protected set { SetProperty(ref _isTruncated, value); }
        }

        public string TruncationReason
        {
            get { return _truncationReason; }
            protected set { SetProperty(ref _truncationReason, value); }
        }

        /// <summary>由视图回写，切标签/重启时恢复。值不参与查找。</summary>
        public double ScrollOffset
        {
            get { return _scrollOffset; }
            set
            {
                double normalized = double.IsNaN(value) || value < 0 ? 0 : value;
                SetProperty(ref _scrollOffset, normalized);
            }
        }

        public virtual bool CanFind
        {
            get { return false; }
        }

        /// <summary>页签重新选中时调用；终端刷新权限提示、版本页按工作区重读。</summary>
        public virtual void OnActivated()
        {
        }

        public virtual int Find(string query)
        {
            return 0;
        }

        public virtual void GoToFindMatch(int index)
        {
        }

        public virtual void ClearFind()
        {
        }
    }

    /// <summary>加载中的占位内容：中栏显示单行“正在读取…”，不用骨架屏。</summary>
    public sealed class LoadingDocumentContent : DocumentContentViewModel
    {
        public LoadingDocumentContent()
        {
            IsLoading = true;
            MetaText = Strings.Loading;
        }

        public LoadingDocumentContent(string metaText)
        {
            IsLoading = true;
            MetaText = metaText;
        }
    }

    /// <summary>打开失败：栏位内错误卡，不弹全局对话框。</summary>
    public sealed class ErrorDocumentContent : DocumentContentViewModel
    {
        public ErrorDocumentContent(string message)
        {
            ErrorMessage = string.IsNullOrWhiteSpace(message)
                ? Strings.FileMissingError
                : message;
            MetaText = string.Empty;
        }
    }

    /// <summary>二进制拒绝：保留文件名与大小，说明为什么不能预览。</summary>
    public sealed class BinaryDocumentContent : DocumentContentViewModel
    {
        public BinaryDocumentContent(string filePath, long byteLength)
        {
            FileName = Path.GetFileName(filePath);
            FilePath = filePath;
            SizeText = FileSizeFormatter.Format(byteLength);
            MetaText = DocumentMetaFormatter.Format("二进制", TextNewLineStyle.None, byteLength, 0);
        }

        public string FileName { get; }

        public string FilePath { get; }

        public string SizeText { get; }
    }

    /// <summary>
    /// 图片查看器：默认按原始尺寸显示，宽或高超过查看窗口时自动缩放到适应大小；
    /// 滚轮 / 工具条按钮在同一次查看里缩放（10%–800%）。
    /// </summary>
    public sealed class ImageDocumentViewModel : DocumentContentViewModel
    {
        public const double MinZoom = 0.1;

        public const double MaxZoom = 8.0;

        private double _zoom = 1.0;
        private bool _isFitToWindow = true;

        public ImageDocumentViewModel(string filePath)
        {
            FilePath = filePath;
            FileName = Path.GetFileName(filePath);

            var info = new FileInfo(filePath);
            long length = info.Exists ? info.Length : 0;
            FileStampUtc = info.Exists ? info.LastWriteTimeUtc : DateTime.MinValue;

            try
            {
                int pixelWidth;
                int pixelHeight;
                int decodeWidth;
                using (var probeStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    BitmapFrame probe = BitmapFrame.Create(
                        probeStream,
                        BitmapCreateOptions.DelayCreation,
                        BitmapCacheOption.None);
                    pixelWidth = probe.PixelWidth;
                    pixelHeight = probe.PixelHeight;
                }

                // 超大图只按 4096 宽解码，既保留“原始尺寸”的观感，又不让一次预览吃掉几百 MB。
                decodeWidth = pixelWidth > 4096
                    ? 4096
                    : 0;

                var bitmap = new BitmapImage();
                using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    bitmap.BeginInit();
                    bitmap.StreamSource = stream;
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                    if (decodeWidth > 0)
                    {
                        bitmap.DecodePixelWidth = decodeWidth;
                    }

                    bitmap.EndInit();
                }

                bitmap.Freeze();

                Image = bitmap;
                ImageWidth = pixelWidth;
                ImageHeight = pixelHeight;
                DecodedWidth = bitmap.PixelWidth;
                DecodedHeight = bitmap.PixelHeight;
                ImageInfo = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} × {1} · {2}",
                    ImageWidth,
                    ImageHeight,
                    FileSizeFormatter.Format(length));
                MetaText = DocumentMetaFormatter.Format("图片", TextNewLineStyle.None, length, 0);
            }
            catch (Exception ex)
            {
                ErrorMessage = "图片解码失败：" + ex.Message;
                MetaText = string.Empty;
            }

            ZoomInCommand = new RelayCommand(() => StepZoom(1.25), () => _zoom < MaxZoom);
            ZoomOutCommand = new RelayCommand(() => StepZoom(1 / 1.25), () => _zoom > MinZoom);
            ResetZoomCommand = new RelayCommand(() => { IsFitToWindow = false; Zoom = 1.0; });
            FitCommand = new RelayCommand(() => { IsFitToWindow = true; }, () => true);
        }

        public string FilePath { get; }

        public string FileName { get; }

        public ImageSource Image { get; private set; }

        /// <summary>图片的原始像素宽（不是解码宽）。</summary>
        public int ImageWidth { get; private set; }

        public int ImageHeight { get; private set; }

        public int DecodedWidth { get; private set; }

        public int DecodedHeight { get; private set; }

        public string ImageInfo { get; private set; }

        public DateTime FileStampUtc { get; }

        /// <summary>当前缩放倍率，1.0 = 原始尺寸。</summary>
        public double Zoom
        {
            get { return _zoom; }
            set
            {
                double clamped = double.IsNaN(value) || value <= 0 ? 1.0 : value;
                if (clamped < MinZoom)
                {
                    clamped = MinZoom;
                }
                else if (clamped > MaxZoom)
                {
                    clamped = MaxZoom;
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

        /// <summary>是否跟随窗口大小自动缩放；用户手动缩放后置 false。</summary>
        public bool IsFitToWindow
        {
            get { return _isFitToWindow; }
            set
            {
                if (SetProperty(ref _isFitToWindow, value))
                {
                    OnPropertyChanged(nameof(ZoomText));
                }
            }
        }

        public string ZoomText
        {
            get { return Math.Round(_zoom * 100).ToString("0", CultureInfo.InvariantCulture) + "%"; }
        }

        /// <summary>按当前倍率放大后的显示宽高（DIP）。位图 / SVG 都用显式尺寸而不是缩放变换，避免布局环。</summary>
        public double ScaledWidth
        {
            get { return Math.Max(1, ImageWidth * _zoom); }
        }

        public double ScaledHeight
        {
            get { return Math.Max(1, ImageHeight * _zoom); }
        }

        public RelayCommand ZoomInCommand { get; }

        public RelayCommand ZoomOutCommand { get; }

        public RelayCommand ResetZoomCommand { get; }

        public RelayCommand FitCommand { get; }

        /// <summary>滚轮缩放：factor &gt; 1 放大；缩放后不再自动适应窗口。</summary>
        public void StepZoom(double factor)
        {
            IsFitToWindow = false;
            Zoom = _zoom * factor;
        }

        /// <summary>按查看窗口尺寸计算“适应窗口”的倍率；比原始尺寸大时不放大。</summary>
        public double GetFitZoom(double viewportWidth, double viewportHeight)
        {
            if (viewportWidth <= 0 || viewportHeight <= 0 || ImageWidth <= 0 || ImageHeight <= 0)
            {
                return 1.0;
            }

            double scaleX = viewportWidth / ImageWidth;
            double scaleY = viewportHeight / ImageHeight;
            double scale = Math.Min(scaleX, scaleY);
            if (scale > 1.0)
            {
                scale = 1.0;
            }

            return Math.Max(MinZoom, scale);
        }
    }

    /// <summary>一行统一行模型：文本 / 代码 / diff / 命令输出共用。数字列是否显示由内容决定。</summary>
    public sealed class DocumentLineViewModel : ObservableObject
    {
        private bool _isFindMatch;

        public DocumentLineViewModel(
            string text,
            DiffLineKind? kind,
            int? oldNumber,
            int? newNumber,
            bool showNumbers,
            bool isMonospace,
            double lineHeight)
        {
            Text = text ?? string.Empty;
            Kind = kind;
            ShowNumbers = showNumbers;
            IsMonospace = isMonospace;
            LineHeight = lineHeight;
            OldNumberText = oldNumber.HasValue ? oldNumber.Value.ToString(CultureInfo.InvariantCulture) : string.Empty;
            NewNumberText = newNumber.HasValue ? newNumber.Value.ToString(CultureInfo.InvariantCulture) : string.Empty;
        }

        public string Text { get; }

        public DiffLineKind? Kind { get; }

        public bool ShowNumbers { get; }

        /// <summary>代码 / diff 用 Consolas 12/19；正文用微软雅黑 13/22 并换行。</summary>
        public bool IsMonospace { get; }

        public double LineHeight { get; }

        public string OldNumberText { get; }

        public string NewNumberText { get; }

        public bool IsProse
        {
            get { return !IsMonospace; }
        }

        public bool IsAdded
        {
            get { return Kind == DiffLineKind.Added; }
        }

        public bool IsRemoved
        {
            get { return Kind == DiffLineKind.Removed; }
        }

        public bool IsHeaderLine
        {
            get { return Kind == DiffLineKind.FileHeader || Kind == DiffLineKind.HunkHeader; }
        }

        public bool IsNoNewline
        {
            get { return Kind == DiffLineKind.NoNewline; }
        }

        public string Sign
        {
            get
            {
                if (Kind == DiffLineKind.Added)
                {
                    return "+";
                }

                if (Kind == DiffLineKind.Removed)
                {
                    return "-";
                }

                return string.Empty;
            }
        }

        public bool IsFindMatch
        {
            get { return _isFindMatch; }
            set { SetProperty(ref _isFindMatch, value); }
        }
    }

    /// <summary>diff / 命令输出：统一行号列、+/− 配色、等宽文本与虚拟化。</summary>
    public sealed class LineDocumentViewModel : DocumentContentViewModel
    {
        private readonly List<int> _matchLineIndexes = new List<int>();
        private DocumentLineViewModel _currentFindLine;

        public LineDocumentViewModel(
            IEnumerable<DocumentLineViewModel> lines,
            bool showNumbers,
            string metaText,
            string headerCommand = null,
            string exitCodeText = null,
            string durationText = null,
            bool isTruncated = false,
            string truncationReason = null)
        {
            Lines = new ObservableCollection<DocumentLineViewModel>(lines ?? new DocumentLineViewModel[0]);
            ShowNumbers = showNumbers;
            MetaText = metaText;
            HeaderCommand = headerCommand;
            ExitCodeText = exitCodeText;
            DurationText = durationText;
            IsTruncated = isTruncated;
            TruncationReason = truncationReason;
        }

        public ObservableCollection<DocumentLineViewModel> Lines { get; }

        public bool ShowNumbers { get; }

        public string HeaderCommand { get; }

        public string ExitCodeText { get; }

        public string DurationText { get; }

        public bool HasHeader
        {
            get { return !string.IsNullOrEmpty(HeaderCommand); }
        }

        public DocumentLineViewModel CurrentFindLine
        {
            get { return _currentFindLine; }
            private set { SetProperty(ref _currentFindLine, value); }
        }

        public override bool CanFind
        {
            get { return Lines.Count > 0; }
        }

        public override int Find(string query)
        {
            ClearFind();
            _matchLineIndexes.Clear();

            if (string.IsNullOrWhiteSpace(query))
            {
                return 0;
            }

            for (int index = 0; index < Lines.Count; index++)
            {
                if (Lines[index].Text.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    _matchLineIndexes.Add(index);
                }
            }

            return _matchLineIndexes.Count;
        }

        public override void GoToFindMatch(int index)
        {
            if (_currentFindLine != null)
            {
                _currentFindLine.IsFindMatch = false;
                _currentFindLine = null;
            }

            if (index < 0 || index >= _matchLineIndexes.Count)
            {
                return;
            }

            _currentFindLine = Lines[_matchLineIndexes[index]];
            _currentFindLine.IsFindMatch = true;
        }

        public override void ClearFind()
        {
            foreach (DocumentLineViewModel line in Lines)
            {
                line.IsFindMatch = false;
            }

            CurrentFindLine = null;
            _matchLineIndexes.Clear();
        }

        public static LineDocumentViewModel FromDiff(DiffDocument document)
        {
            var lines = new List<DocumentLineViewModel>();
            foreach (DiffLine line in document.Lines)
            {
                lines.Add(new DocumentLineViewModel(
                    line.Text,
                    line.Kind,
                    line.OldLineNumber,
                    line.NewLineNumber,
                    true,
                    true,
                    19));
            }

            string meta = string.Format(
                CultureInfo.InvariantCulture,
                "统一 diff · +{0} −{1}",
                document.AddedCount,
                document.RemovedCount);

            return new LineDocumentViewModel(lines, true, meta);
        }

        public static LineDocumentViewModel FromCommand(CommandOutputSample sample)
        {
            string[] rawLines = (sample.Output ?? string.Empty)
                .Replace("\r\n", "\n")
                .Replace('\r', '\n')
                .Split('\n');

            var lines = new List<DocumentLineViewModel>(rawLines.Length);
            foreach (string raw in rawLines)
            {
                lines.Add(new DocumentLineViewModel(raw, null, null, null, false, true, 19));
            }

            string meta = string.Format(
                CultureInfo.InvariantCulture,
                "命令输出 · {0} 行",
                lines.Count);

            return new LineDocumentViewModel(
                lines,
                false,
                meta,
                sample.CommandText,
                Strings.ExitCode(sample.ExitCode),
                Strings.Duration(sample.DurationText));
        }

        /// <summary>
        /// 文本预览：正文按 13/22 换行；代码按 Consolas 12/19 不换行、可横向滚动。
        /// 每行一个虚拟化项，5000 行也不会一次性排版。
        /// </summary>
        public static LineDocumentViewModel FromText(FilePreview preview, bool isCode)
        {
            string content = preview == null ? string.Empty : preview.Content ?? string.Empty;
            string normalized = content.Replace("\r\n", "\n").Replace('\r', '\n');
            string[] rawLines = normalized.Length == 0 ? new string[0] : normalized.Split('\n');

            int count = rawLines.Length;
            if (count > 0 && rawLines[count - 1].Length == 0 && normalized.EndsWith("\n", StringComparison.Ordinal))
            {
                count--;
            }

            double lineHeight = isCode ? 19 : 22;
            var lines = new List<DocumentLineViewModel>(count);
            for (int index = 0; index < count; index++)
            {
                lines.Add(new DocumentLineViewModel(
                    rawLines[index],
                    null,
                    null,
                    null,
                    false,
                    isCode,
                    lineHeight));
            }

            return new LineDocumentViewModel(
                lines,
                false,
                preview == null ? string.Empty : preview.MetaText,
                null,
                null,
                null,
                preview != null && preview.IsTruncated,
                preview == null ? null : preview.TruncationReason);
        }
    }
}
