using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MiaoWu.App.Mvvm;
using MiaoWu.Core.Input;
using MiaoWu.Core.Markdown;
using MiaoWu.Core.RichContent;
using MiaoWu.Infrastructure.RichContent;

namespace MiaoWu.App.ViewModels
{
    /// <summary>
    /// 回答里的富内容块（图表 / 文件索引 / 图片）需要的宿主能力：解析工作区相对路径、点行打开文件。
    /// 中栏会话实现它；右栏文档没有会话上下文时可以传 null（图表仍渲染，文件行不可点）。
    /// </summary>
    public interface IRichContentHost
    {
        /// <summary>当前工作区根目录；没有工作区时为 null。</summary>
        string WorkspaceRoot { get; }

        /// <summary>把工作区相对路径解析成绝对路径；越界、不存在或不是文件时返回 null。</summary>
        string ResolveFile(string relativePath);

        /// <summary>在右栏打开一个工作区文件。</summary>
        void OpenFile(string relativePath, string displayName);
    }

    /// <summary>把富内容围栏代码块转成渲染模型；语言不认识或数据无效时返回错误卡。</summary>
    public static class RichContentViewModelFactory
    {
        /// <summary>识别 <c>```chart</c> / <c>```files</c> / <c>```image</c> 三种围栏。</summary>
        public static MarkdownBlockViewModel TryCreate(MarkdownCodeBlock code, IRichContentHost host)
        {
            // 流式期间宿主传 null：围栏还没闭合时 JSON 必然不完整，先按代码块显示原文，
            // 等这一条回答结束（或回放）时再换成图表 / 文件索引 / 图片。
            if (host == null || code == null || string.IsNullOrEmpty(code.Language))
            {
                return null;
            }

            string language = code.Language.Trim().ToLowerInvariant();
            string error;
            if (language == "chart")
            {
                return CreateChart(code, host);
            }

            if (language == "files")
            {
                FileIndexSpec spec;
                if (RichContentParser.TryParseFiles(code.Text, out spec, out error))
                {
                    return new MarkdownFilesViewModel(spec, host);
                }

                return new MarkdownRichErrorViewModel("文件索引格式有误：" + error, code.Text);
            }

            if (language == "image" || language == "img")
            {
                ImageSpec spec;
                if (!RichContentParser.TryParseImage(code.Text, out spec, out error))
                {
                    return new MarkdownRichErrorViewModel("图片块格式有误：" + error, code.Text);
                }

                return new MarkdownImageViewModel(spec, host);
            }

            return null;
        }

        /// <summary>饼图最多 12 个切片；多出来的按数值合并成“其他”。</summary>
        private const int MaxPieSlices = 12;

        /// <summary>
        /// 图表块：内联数据直接用；带 data 的先按工作区沙箱找到数据文件，再读表、抽样、换算。
        /// 数据文件读不出来时给错误卡并保留原始 JSON。
        /// </summary>
        private static MarkdownBlockViewModel CreateChart(MarkdownCodeBlock code, IRichContentHost host)
        {
            ChartSpec spec;
            string error;
            if (!RichContentParser.TryParseChart(code.Text, out spec, out error))
            {
                return new MarkdownRichErrorViewModel("图表块格式有误：" + error, code.Text);
            }

            if (!spec.HasDataReference)
            {
                return new MarkdownChartViewModel(spec);
            }

            ChartDataReference reference = spec.DataReference;
            string full = host.ResolveFile(reference.Path);
            if (full == null)
            {
                return new MarkdownRichErrorViewModel(
                    "图表数据文件不在当前工作区或已被移动：" + reference.Path,
                    code.Text);
            }

            ChartData data;
            // 柱状图每根柱子要占宽度，抽到 60 根就够看趋势；折线图可以密一点。
            int maxPoints = spec.Kind == ChartKind.Bar ? 60 : ChartDataLoader.MaxPoints;
            if (!ChartDataLoader.TryLoad(full, reference, maxPoints, out data, out error))
            {
                return new MarkdownRichErrorViewModel("图表数据读取失败：" + error, code.Text);
            }

            string note = "数据：" + reference.Path
                + (data.Sampled
                    ? " · 抽样 " + data.UsedRows + "/" + data.TotalRows + " 行"
                    : " · " + data.TotalRows + " 行");

            if (spec.IsPie)
            {
                if (data.Series.Count > 1)
                {
                    var names = new List<string>();
                    foreach (ChartSeries series in data.Series)
                    {
                        names.Add(series.Name);
                    }

                    return new MarkdownRichErrorViewModel(
                        "饼图数据文件只能有一个数值列，请用 value 指定（当前：" + string.Join("、", names) + "）。",
                        code.Text);
                }

                string merged;
                IReadOnlyList<ChartSlice> slices = BuildPieSlices(data, out merged);
                if (slices.Count == 0)
                {
                    return new MarkdownRichErrorViewModel("饼图数据里没有可用的数值。", code.Text);
                }

                return new MarkdownChartViewModel(spec.WithSlices(slices), note + merged);
            }

            return new MarkdownChartViewModel(spec.WithData(data.Labels, data.Series), note);
        }

        /// <summary>把数据文件的第一条数值列变成饼图切片：按数值降序，超过 12 项合并成“其他”。</summary>
        private static IReadOnlyList<ChartSlice> BuildPieSlices(ChartData data, out string note)
        {
            note = string.Empty;
            if (data == null || data.Series.Count == 0 || data.Labels.Count == 0)
            {
                return Array.Empty<ChartSlice>();
            }

            ChartSeries series = data.Series[0];
            var slices = new List<ChartSlice>();
            int count = Math.Min(data.Labels.Count, series.Values.Count);
            for (int index = 0; index < count; index++)
            {
                double value = series.Values[index];
                if (value < 0)
                {
                    continue;
                }

                slices.Add(new ChartSlice(data.Labels[index], value));
            }

            slices.Sort((left, right) => right.Value.CompareTo(left.Value));
            if (slices.Count <= MaxPieSlices)
            {
                return slices;
            }

            double other = 0;
            for (int index = MaxPieSlices - 1; index < slices.Count; index++)
            {
                other += slices[index].Value;
            }

            var top = new List<ChartSlice>(MaxPieSlices);
            for (int index = 0; index < MaxPieSlices - 1; index++)
            {
                top.Add(slices[index]);
            }

            top.Add(new ChartSlice("其他", other));
            note = " · 其余 " + (slices.Count - (MaxPieSlices - 1)) + " 项合并为“其他”";
            return top;
        }

        /// <summary>
        /// 段落全文就是一条 <c>![说明](相对路径)</c> 时按图片卡渲染：模型常把 Markdown 图片语法
        /// 单独写成一行，这样不用额外教它换围栏。
        /// </summary>
        public static MarkdownBlockViewModel TryCreateImageParagraph(MarkdownParagraph paragraph, IRichContentHost host)
        {
            if (host == null || paragraph == null || paragraph.Inlines == null)
            {
                return null;
            }

            var builder = new System.Text.StringBuilder();
            foreach (MarkdownInline inline in paragraph.Inlines)
            {
                builder.Append(inline.Text);
            }

            string text = builder.ToString().Trim();
            if (text.Length < 8
                || !text.StartsWith("![", StringComparison.Ordinal)
                || !text.EndsWith(")", StringComparison.Ordinal))
            {
                return null;
            }

            int split = text.IndexOf("](", StringComparison.Ordinal);
            if (split < 2)
            {
                return null;
            }

            string caption = text.Substring(2, split - 2).Trim();
            string path = text.Substring(split + 2, text.Length - split - 3).Trim();
            if (path.StartsWith("<", StringComparison.Ordinal) && path.EndsWith(">", StringComparison.Ordinal))
            {
                path = path.Substring(1, path.Length - 2).Trim();
            }

            if (path.Length == 0 || path.IndexOf(')') >= 0)
            {
                return null;
            }

            return new MarkdownImageViewModel(new ImageSpec(path, caption), host);
        }
    }

    /// <summary>回答里的图表块：标题 + 图表 + 单位，绘制交给 <see cref="MiaoWu.App.Controls.ChartView"/>。</summary>
    public sealed class MarkdownChartViewModel : MarkdownBlockViewModel
    {
        public MarkdownChartViewModel(ChartSpec chart, string sourceNote = null)
        {
            Chart = chart;
            SourceNote = sourceNote ?? string.Empty;
            string kind;
            switch (chart.Kind)
            {
                case ChartKind.Bar:
                    kind = "柱状图";
                    break;
                case ChartKind.Pie:
                    kind = "饼图";
                    break;
                default:
                    kind = "折线图";
                    break;
            }

            string unit = string.IsNullOrEmpty(chart.Unit) ? string.Empty : "单位：" + chart.Unit;
            MetaText = unit.Length == 0 ? kind : kind + " · " + unit;

            var text = new System.Text.StringBuilder(string.IsNullOrEmpty(chart.Title) ? string.Empty : chart.Title + " ");
            foreach (string label in chart.Labels)
            {
                text.Append(label).Append(' ');
            }

            foreach (ChartSeries series in chart.Series)
            {
                text.Append(series.Name).Append(' ');
            }

            foreach (ChartSlice slice in chart.Slices)
            {
                text.Append(slice.Label).Append(' ');
            }

            PlainText = text.ToString().Trim();
        }

        public ChartSpec Chart { get; }

        /// <summary>标题；模型没写时给一个中性标题，卡片不留空行。</summary>
        public string Title
        {
            get { return string.IsNullOrEmpty(Chart.Title) ? "图表" : Chart.Title; }
        }

        /// <summary>“折线图 · 单位：次”，卡片标题行右端的小字。</summary>
        public string MetaText { get; }

        /// <summary>数据来源说明（文件、行数、抽样 / 合并情况）；内联数据时为空。</summary>
        public string SourceNote { get; }

        public bool HasSourceNote
        {
            get { return SourceNote.Length > 0; }
        }

        public override string PlainText { get; }

        protected override System.Windows.Thickness BlockMargin
        {
            get { return new System.Windows.Thickness(0, 0, 0, 12); }
        }
    }

    /// <summary>回答里的文件索引：标题 + 可点开的文件行（工作区相对路径 + 一句说明）。</summary>
    public sealed class MarkdownFilesViewModel : MarkdownBlockViewModel
    {
        public MarkdownFilesViewModel(FileIndexSpec spec, IRichContentHost host)
        {
            Items = new ObservableCollection<FileIndexRowViewModel>();
            int missing = 0;
            foreach (FileIndexItem item in spec.Items)
            {
                var row = new FileIndexRowViewModel(item, host);
                if (!row.CanOpen)
                {
                    missing++;
                }

                Items.Add(row);
            }

            Title = string.IsNullOrEmpty(spec.Title) ? "文件索引" : spec.Title;
            CountText = Items.Count.ToString(CultureInfo.CurrentCulture) + " 个文件"
                + (missing > 0 ? " · " + missing + " 个不在工作区" : string.Empty);

            var text = new System.Text.StringBuilder(Title).Append(' ');
            foreach (FileIndexRowViewModel row in Items)
            {
                text.Append(row.Path).Append(' ');
            }

            PlainText = text.ToString().Trim();
        }

        public ObservableCollection<FileIndexRowViewModel> Items { get; }

        public string Title { get; }

        public string CountText { get; }

        public override string PlainText { get; }

        protected override System.Windows.Thickness BlockMargin
        {
            get { return new System.Windows.Thickness(0, 0, 0, 12); }
        }
    }

    /// <summary>文件索引里的一行：点它把文件打开到右栏；不在工作区内的行置灰不可点。</summary>
    public sealed class FileIndexRowViewModel : ObservableObject
    {
        public FileIndexRowViewModel(FileIndexItem item, IRichContentHost host)
        {
            string path = (item.Path ?? string.Empty).Replace('\\', '/').Trim();
            Path = path;
            Note = item.Note ?? string.Empty;
            HasNote = Note.Length > 0;
            IsImage = MentionFormatter.IsImagePath(path);
            CanOpen = host != null && host.ResolveFile(path) != null;

            string trimmed = path.TrimEnd('/');
            int slash = trimmed.LastIndexOf('/');
            Name = slash < 0 ? trimmed : trimmed.Substring(slash + 1);
            if (Name.Length == 0)
            {
                Name = path;
            }

            ParentPath = slash < 0 ? string.Empty : trimmed.Substring(0, slash);
            Detail = HasNote ? Path + " · " + Note : Path;
            if (host != null)
            {
                OpenCommand = new RelayCommand(() => host.OpenFile(Path, Name), () => CanOpen);
            }
        }

        /// <summary>工作区相对路径（正斜杠），行尾展示。</summary>
        public string Path { get; }

        public string Name { get; }

        /// <summary>父目录；根目录下的文件为空串。</summary>
        public string ParentPath { get; }

        /// <summary>模型给的一句说明；为空时模板不占第二行。</summary>
        public string Note { get; }

        /// <summary>第二行：路径 + 可选说明，用「·」连起来。</summary>
        public string Detail { get; }

        public bool HasNote { get; }

        public bool IsImage { get; }

        public bool CanOpen { get; }

        public RelayCommand OpenCommand { get; }

        public string AutomationName
        {
            get { return CanOpen ? "打开 " + Path : Path + "（不在工作区）"; }
        }
    }

    /// <summary>回答里嵌入的图片：工作区内的本地图片，按内容列宽度等比缩放。</summary>
    public sealed class MarkdownImageViewModel : MarkdownBlockViewModel
    {
        /// <summary>与图片附件同一套准入上限：超过 10 MB 的图片不读进内存。</summary>
        private const long MaxBytes = ImageAttachmentPolicy.MaxBytes;

        /// <summary>解码宽度上限，避免一张几千万像素的图把消息流拖慢。</summary>
        private const int MaxDecodeWidth = 1400;

        /// <summary>已解码图片的进程内缓存：同一条回答流式重建时不反复读盘。</summary>
        private const int MaxCachedImages = 24;

        private static readonly Dictionary<string, CachedImage> ImageCache =
            new Dictionary<string, CachedImage>(StringComparer.OrdinalIgnoreCase);

        /// <summary>缓存条目：冻结的位图 + 原图像素尺寸（InfoText 要显示原图尺寸）。</summary>
        private sealed class CachedImage
        {
            public ImageSource Source;
            public int Width;
            public int Height;
        }

        public MarkdownImageViewModel(ImageSpec spec, IRichContentHost host)
        {
            Caption = spec.Caption ?? string.Empty;
            Path = (spec.Path ?? string.Empty).Replace('\\', '/').Trim();
            PlainText = Caption.Length == 0 ? Path : Caption;

            if (host == null)
            {
                ErrorText = "图片需要工作区上下文，当前视图无法解析：" + Path;
                return;
            }

            string full = host.ResolveFile(Path);
            if (full == null)
            {
                ErrorText = "图片不在当前工作区或已被移动：" + Path;
                return;
            }

            if (!MentionFormatter.IsImagePath(full))
            {
                ErrorText = "不是可显示的图片格式：" + Path;
                return;
            }

            FileInfo info;
            try
            {
                info = new FileInfo(full);
                if (!info.Exists)
                {
                    ErrorText = "图片不存在或已被移动：" + Path;
                    return;
                }
            }
            catch (Exception exception)
            {
                ErrorText = "无法读取图片：" + exception.Message;
                return;
            }

            if (info.Length <= 0)
            {
                ErrorText = "图片是空文件：" + Path;
                return;
            }

            if (info.Length > MaxBytes)
            {
                ErrorText = "图片超过 10 MB，未在消息流里加载：" + Path;
                return;
            }

            string cacheKey = full + "|" + info.Length.ToString(CultureInfo.InvariantCulture)
                + "|" + info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
            CachedImage cached;
            if (ImageCache.TryGetValue(cacheKey, out cached))
            {
                Image = cached.Source;
                InfoText = Name + " · " + cached.Width.ToString(CultureInfo.CurrentCulture)
                    + "×" + cached.Height.ToString(CultureInfo.CurrentCulture);
                return;
            }

            try
            {
                int pixelWidth;
                int pixelHeight;
                using (FileStream stream = File.OpenRead(full))
                {
                    BitmapDecoder decoder = BitmapDecoder.Create(
                        stream,
                        BitmapCreateOptions.PreservePixelFormat,
                        BitmapCacheOption.None);
                    BitmapFrame frame = decoder.Frames[0];
                    pixelWidth = frame.PixelWidth;
                    pixelHeight = frame.PixelHeight;
                }

                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                image.UriSource = new Uri(full, UriKind.Absolute);
                if (pixelWidth > MaxDecodeWidth)
                {
                    image.DecodePixelWidth = MaxDecodeWidth;
                }

                image.EndInit();
                image.Freeze();
                Image = image;
                InfoText = Name + " · " + pixelWidth.ToString(CultureInfo.CurrentCulture)
                    + "×" + pixelHeight.ToString(CultureInfo.CurrentCulture);

                if (ImageCache.Count >= MaxCachedImages)
                {
                    ImageCache.Clear();
                }

                ImageCache[cacheKey] = new CachedImage
                {
                    Source = image,
                    Width = pixelWidth,
                    Height = pixelHeight
                };
            }
            catch (Exception exception)
            {
                ErrorText = "图片无法解码：" + exception.Message;
            }
        }

        public ImageSource Image { get; }

        public string Caption { get; }

        public bool HasCaption
        {
            get { return Caption.Length > 0; }
        }

        public string Path { get; }

        public string InfoText { get; }

        public string ErrorText { get; }

        public bool HasImage
        {
            get { return Image != null; }
        }

        public bool HasError
        {
            get { return !string.IsNullOrEmpty(ErrorText); }
        }

        public override string PlainText { get; }

        private string Name
        {
            get
            {
                string trimmed = Path.TrimEnd('/');
                int slash = trimmed.LastIndexOf('/');
                return slash < 0 ? trimmed : trimmed.Substring(slash + 1);
            }
        }

        protected override System.Windows.Thickness BlockMargin
        {
            get { return new System.Windows.Thickness(0, 0, 0, 12); }
        }
    }

    /// <summary>
    /// 富内容围栏格式有误时的兜底卡：说清哪里错了，并原样保留 JSON，方便用户或模型对照修正。
    /// </summary>
    public sealed class MarkdownRichErrorViewModel : MarkdownBlockViewModel
    {
        public MarkdownRichErrorViewModel(string message, string raw)
        {
            Message = message ?? string.Empty;
            Raw = string.IsNullOrEmpty(raw) ? string.Empty : raw.TrimEnd('\r', '\n');
            PlainText = Message + "\n" + Raw;
        }

        public string Message { get; }

        public string Raw { get; }

        public bool HasRaw
        {
            get { return Raw.Length > 0; }
        }

        public override string PlainText { get; }

        protected override System.Windows.Thickness BlockMargin
        {
            get { return new System.Windows.Thickness(0, 0, 0, 12); }
        }
    }
}
