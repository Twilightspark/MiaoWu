using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using MiaoWu.App.Mvvm;
using MiaoWu.Core.Versions;

namespace MiaoWu.App.ViewModels
{
    /// <summary>一条 diff 预览行；按前缀决定颜色（新增 / 删除 / hunk 头）。</summary>
    public sealed class DiffLineViewModel
    {
        public DiffLineViewModel(string text)
        {
            Text = text ?? string.Empty;
            IsAdded = Text.StartsWith("+", StringComparison.Ordinal)
                && !Text.StartsWith("+++", StringComparison.Ordinal);
            IsRemoved = Text.StartsWith("-", StringComparison.Ordinal)
                && !Text.StartsWith("---", StringComparison.Ordinal);
            IsHunk = Text.StartsWith("@@", StringComparison.Ordinal);
            IsMeta = !IsAdded && !IsRemoved && !IsHunk
                && (Text.StartsWith("--- ", StringComparison.Ordinal)
                    || Text.StartsWith("+++ ", StringComparison.Ordinal));
        }

        public string Text { get; }

        public bool IsAdded { get; }

        public bool IsRemoved { get; }

        public bool IsHunk { get; }

        /// <summary>diff 的文件头（--- / +++）：用 tertiary 而不是正文色。</summary>
        public bool IsMeta { get; }
    }

    /// <summary>改动卡片里的一行：相对路径 + 行数（或二进制 / 过大 / 未统计状态）。</summary>
    public sealed class TurnChangedFileViewModel : ObservableObject
    {
        private readonly Action<TurnChangedFileViewModel> _open;
        private readonly Action<TurnChangedFileViewModel> _reveal;
        private bool _isVisible;
        private bool _isPreviewOpen;
        private bool _isPreviewLoading;
        private string _previewStatus = string.Empty;
        private bool _previewLoaded;

        public TurnChangedFileViewModel(
            TurnChanges changes,
            TurnChangedFile file,
            int index,
            int previewMaxLines,
            Func<TurnChanges, int, CancellationToken, Task<TurnFileDiff>> diffProvider,
            Action<TurnChangedFileViewModel> open,
            Action<TurnChangedFileViewModel> reveal)
        {
            Changes = changes;
            File = file;
            Index = index;
            PreviewMaxLines = previewMaxLines;
            DiffProvider = diffProvider;
            _open = open;
            _reveal = reveal;

            PreviewLines = new ObservableCollection<DiffLineViewModel>();
            OpenCommand = new RelayCommand(() => _open(this));
            RevealCommand = new RelayCommand(() => _reveal(this));
            IsVisible = index < TurnChangesChatItemViewModel.FoldedRows;
        }

        public TurnChanges Changes { get; }

        /// <summary>所属卡片：悬停计时与预览开关都由卡片统一管。</summary>
        internal TurnChangesChatItemViewModel Owner { get; set; }

        public TurnChangedFile File { get; }

        public int Index { get; }

        public int PreviewMaxLines { get; }

        public Func<TurnChanges, int, CancellationToken, Task<TurnFileDiff>> DiffProvider { get; }

        public string Display
        {
            get { return string.IsNullOrEmpty(File.Display) ? File.Path : File.Display; }
        }

        public VersionChangeKind Kind
        {
            get { return File.Kind; }
        }

        public bool IsBinary
        {
            get { return File.Binary; }
        }

        public bool IsOversized
        {
            get { return File.Oversized; }
        }

        public bool IsCountsSkipped
        {
            get { return File.CountsSkipped; }
        }

        public bool HasCounts
        {
            get { return !File.Binary && !File.Oversized && !File.CountsSkipped; }
        }

        public string AddedText
        {
            get { return TurnChangesText.Signed(File.Added, true); }
        }

        public string DeletedText
        {
            get { return TurnChangesText.Signed(File.Deleted, false); }
        }

        /// <summary>二进制 / 过大 / 未统计；有行数时为空串。</summary>
        public string StatusText
        {
            get
            {
                if (File.Binary)
                {
                    return "二进制";
                }

                if (File.Oversized)
                {
                    return "过大";
                }

                return File.CountsSkipped ? "未统计" : string.Empty;
            }
        }

        public bool HasStatus
        {
            get { return !HasCounts; }
        }

        public string KindText
        {
            get
            {
                switch (File.Kind)
                {
                    case VersionChangeKind.Added:
                        return "A";
                    case VersionChangeKind.Deleted:
                        return "D";
                    default:
                        return "M";
                }
            }
        }

        /// <summary>折叠态只显示前 4 行；展开后全部可见。</summary>
        public bool IsVisible
        {
            get { return _isVisible; }
            set { SetProperty(ref _isVisible, value); }
        }

        public bool IsPreviewOpen
        {
            get { return _isPreviewOpen; }
            set { SetProperty(ref _isPreviewOpen, value); }
        }

        public bool IsPreviewLoading
        {
            get { return _isPreviewLoading; }
            set
            {
                if (SetProperty(ref _isPreviewLoading, value))
                {
                    OnPropertyChanged(nameof(ShowPreviewStatus));
                }
            }
        }

        /// <summary>预览不可用时的说明（二进制 / 过大 / 已不可用）；有 diff 行时为空串。</summary>
        public string PreviewStatus
        {
            get { return _previewStatus; }
            set
            {
                if (SetProperty(ref _previewStatus, value))
                {
                    OnPropertyChanged(nameof(ShowPreviewStatus));
                }
            }
        }

        public bool ShowPreviewStatus
        {
            get { return !string.IsNullOrEmpty(_previewStatus) && !IsPreviewLoading; }
        }

        public ObservableCollection<DiffLineViewModel> PreviewLines { get; }

        public bool HasPreviewLines
        {
            get { return PreviewLines.Count > 0; }
        }

        public RelayCommand OpenCommand { get; }

        public RelayCommand RevealCommand { get; }

        public string AutomationName
        {
            get
            {
                string counts = HasCounts
                    ? "新增 " + File.Added.ToString(CultureInfo.InvariantCulture)
                        + " 行，删除 " + File.Deleted.ToString(CultureInfo.InvariantCulture) + " 行"
                    : StatusText;
                return Display + "，" + counts;
            }
        }

        /// <summary>悬停 500ms 后由卡片调用：只在第一次真正请求 diff。</summary>
        internal async Task LoadPreviewAsync()
        {
            if (_previewLoaded || DiffProvider == null)
            {
                if (!_previewLoaded)
                {
                    PreviewStatus = "这轮改动的内容已不可用";
                }

                return;
            }

            IsPreviewLoading = true;
            PreviewStatus = string.Empty;
            try
            {
                TurnFileDiff diff = await DiffProvider(Changes, Index, CancellationToken.None);
                _previewLoaded = true;
                ApplyDiff(diff);
            }
            catch (Exception)
            {
                _previewLoaded = true;
                PreviewStatus = "无法读取改动";
            }
            finally
            {
                IsPreviewLoading = false;
            }
        }

        private void ApplyDiff(TurnFileDiff diff)
        {
            PreviewLines.Clear();
            if (diff == null)
            {
                PreviewStatus = "无法读取改动";
                return;
            }

            switch (diff.Kind)
            {
                case TurnFileDiffKind.Binary:
                    PreviewStatus = "二进制文件，无法显示改动";
                    return;
                case TurnFileDiffKind.Oversized:
                    PreviewStatus = "文件过大，无法显示改动";
                    return;
                case TurnFileDiffKind.Unavailable:
                    PreviewStatus = "这轮改动的内容已不可用";
                    return;
            }

            if (string.IsNullOrEmpty(diff.Text))
            {
                PreviewStatus = "没有可显示的改动";
                return;
            }

            int lines = 0;
            foreach (string line in diff.Text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                if (lines >= PreviewMaxLines)
                {
                    PreviewLines.Add(new DiffLineViewModel("…（已截断，打开版本页看完整改动）"));
                    break;
                }

                PreviewLines.Add(new DiffLineViewModel(line));
                lines++;
            }

            if (PreviewLines.Count == 0)
            {
                PreviewStatus = "没有可显示的改动";
            }

            OnPropertyChanged(nameof(HasPreviewLines));
        }
    }

    /// <summary>
    /// 一轮改动卡片：头部「已编辑 N 个文件 +X −Y」，默认 4 行、可展开；
    /// 点行打开右栏版本页并定位到该文件，悬停 500ms 弹 diff 预览。
    /// </summary>
    public sealed class TurnChangesChatItemViewModel : ChatItemViewModel
    {
        /// <summary>折叠态显示的文件行数（与参考版式一致）。</summary>
        public const int FoldedRows = 4;

        private readonly DispatcherTimer _previewTimer;
        private TurnChangedFileViewModel _previewRow;
        private bool _isExpanded;
        private int _previewMaxLines;

        public TurnChangesChatItemViewModel(
            TurnChanges changes,
            Func<TurnChanges, int, CancellationToken, Task<TurnFileDiff>> diffProvider,
            Func<int> previewMaxLinesProvider,
            DateTimeOffset timestamp)
            : base(timestamp)
        {
            Changes = changes ?? throw new ArgumentNullException(nameof(changes));
            DiffProvider = diffProvider;
            _previewMaxLines = previewMaxLinesProvider == null ? 400 : previewMaxLinesProvider();

            Files = new ObservableCollection<TurnChangedFileViewModel>();
            RefreshRows();

            ToggleCommand = new RelayCommand(Toggle);
            OpenReviewCommand = new RelayCommand(() => RaiseOpen(null));
            _previewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _previewTimer.Tick += OnPreviewTick;
        }

        public TurnChanges Changes { get; }

        public Func<TurnChanges, int, CancellationToken, Task<TurnFileDiff>> DiffProvider { get; }

        public ObservableCollection<TurnChangedFileViewModel> Files { get; private set; }

        public int Turn
        {
            get { return Changes.Turn; }
        }

        public int Total
        {
            get { return Changes.Total <= 0 ? Changes.Files.Count : Changes.Total; }
        }

        public string Title
        {
            get
            {
                if (Total == 1 && Files.Count > 0)
                {
                    return "已编辑 " + Files[0].Display;
                }

                return "已编辑 " + Total.ToString(CultureInfo.InvariantCulture) + " 个文件";
            }
        }

        public string AddedText
        {
            get { return TurnChangesText.Signed(Changes.Added, true); }
        }

        public string DeletedText
        {
            get { return TurnChangesText.Signed(Changes.Deleted, false); }
        }

        public bool CanFold
        {
            get { return Total > FoldedRows; }
        }

        public bool IsExpanded
        {
            get { return _isExpanded; }
            set
            {
                if (_isExpanded == value)
                {
                    return;
                }

                _isExpanded = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(FoldText));
                ApplyFold();
            }
        }

        public string FoldText
        {
            get
            {
                if (!CanFold)
                {
                    return string.Empty;
                }

                return _isExpanded
                    ? "收起"
                    : "全部 " + Total.ToString(CultureInfo.InvariantCulture) + " 个文件";
            }
        }

        public RelayCommand ToggleCommand { get; }

        public RelayCommand OpenReviewCommand { get; }

        /// <summary>点卡片头 / 点行：打开右栏版本页；<see cref="TurnChangesOpenRequestedEventArgs.RelativePath"/> 为空时只打开版本详情。</summary>
        public event EventHandler<TurnChangesOpenRequestedEventArgs> OpenRequested;

        public event EventHandler<TurnChangesRevealRequestedEventArgs> RevealRequested;

        public override string AutomationName
        {
            get
            {
                return "本轮改动："
                    + Total.ToString(CultureInfo.InvariantCulture) + " 个文件，新增 "
                    + Changes.Added.ToString(CultureInfo.InvariantCulture) + " 行，删除 "
                    + Changes.Deleted.ToString(CultureInfo.InvariantCulture) + " 行";
            }
        }

        /// <summary>展开 / 收起的判定超出 4 行才有意义；少于等于 4 行时不动。</summary>
        public void Toggle()
        {
            if (!CanFold)
            {
                return;
            }

            IsExpanded = !IsExpanded;
        }

        /// <summary>行悬停进入：延迟 500ms 再请求 diff，离开立刻取消。</summary>
        public void SchedulePreview(TurnChangedFileViewModel row)
        {
            if (row == null || row.IsPreviewOpen)
            {
                return;
            }

            CancelPreview();
            _previewRow = row;
            _previewTimer.Start();
        }

        /// <summary>行悬停离开：取消尚未触发的请求，并关掉已经弹出的预览。</summary>
        public void CancelPreview()
        {
            _previewTimer.Stop();
            if (_previewRow != null)
            {
                _previewRow.IsPreviewOpen = false;
                _previewRow = null;
            }
        }

        private void OnPreviewTick(object sender, EventArgs e)
        {
            _previewTimer.Stop();
            TurnChangedFileViewModel row = _previewRow;
            if (row == null)
            {
                return;
            }

            row.IsPreviewOpen = true;
            _ = row.LoadPreviewAsync();
        }

        private void RaiseOpen(string relativePath)
        {
            string snapshot = string.IsNullOrEmpty(Changes.AfterSnapshotId)
                ? Changes.BaselineSnapshotId
                : Changes.AfterSnapshotId;
            if (string.IsNullOrEmpty(snapshot))
            {
                return;
            }

            EventHandler<TurnChangesOpenRequestedEventArgs> handler = OpenRequested;
            if (handler != null)
            {
                handler(this, new TurnChangesOpenRequestedEventArgs(
                    snapshot,
                    relativePath,
                    !string.IsNullOrEmpty(Changes.AfterSnapshotId)));
            }
        }

        private void Reveal(TurnChangedFileViewModel row)
        {
            EventHandler<TurnChangesRevealRequestedEventArgs> handler = RevealRequested;
            if (handler != null)
            {
                handler(this, new TurnChangesRevealRequestedEventArgs(row.File.Path));
            }
        }

        private void RefreshRows()
        {
            Files.Clear();
            IList<TurnChangedFile> files = Changes.Files ?? new List<TurnChangedFile>();
            for (int i = 0; i < files.Count; i++)
            {
                TurnChangedFile file = files[i];
                if (file == null)
                {
                    continue;
                }

                Files.Add(new TurnChangedFileViewModel(
                    Changes,
                    file,
                    i,
                    _previewMaxLines,
                    DiffProvider,
                    row => RaiseOpen(row.File.Path),
                    Reveal)
                {
                    Owner = this
                });
            }
        }

        private void ApplyFold()
        {
            if (!CanFold)
            {
                foreach (TurnChangedFileViewModel row in Files)
                {
                    row.IsVisible = true;
                }

                return;
            }

            for (int i = 0; i < Files.Count; i++)
            {
                Files[i].IsVisible = _isExpanded || i < FoldedRows;
            }
        }
    }

    /// <summary>点改动卡片 / 行时请求打开右栏版本页。</summary>
    public sealed class TurnChangesOpenRequestedEventArgs : EventArgs
    {
        public TurnChangesOpenRequestedEventArgs(
            string snapshotId,
            string relativePath,
            bool hasAfterSnapshot)
        {
            SnapshotId = snapshotId;
            RelativePath = relativePath;
            HasAfterSnapshot = hasAfterSnapshot;
        }

        public string SnapshotId { get; }

        /// <summary>为空表示只打开版本详情，不定位到具体文件。</summary>
        public string RelativePath { get; }

        /// <summary>
        /// 这一轮是否真有轮末快照。老卡片（落盘时快照服务认为「没有变化」，after 为空）
        /// 为 false，此时版本页退到当前 HEAD 定位，而不是打开更旧的轮前基线。
        /// </summary>
        public bool HasAfterSnapshot { get; }
    }

    /// <summary>在资源管理器中定位改动文件。</summary>
    public sealed class TurnChangesRevealRequestedEventArgs : EventArgs
    {
        public TurnChangesRevealRequestedEventArgs(string relativePath)
        {
            RelativePath = relativePath;
        }

        public string RelativePath { get; }
    }

    /// <summary>卡片上的数字格式：千分位 + 前缀符号（+1,022 / -341）。</summary>
    public static class TurnChangesText
    {
        public static string Signed(int value, bool added)
        {
            int magnitude = value < 0 ? 0 : value;
            return (added ? "+" : "-") + magnitude.ToString("N0", CultureInfo.InvariantCulture);
        }
    }
}
