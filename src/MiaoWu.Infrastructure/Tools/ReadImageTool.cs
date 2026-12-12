using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Abstractions;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.Workspaces;

namespace MiaoWu.Infrastructure.Tools
{
    /// <summary>
    /// read_image：读取工作区内的一张图片，把图像本身作为工具结果交给模型
    /// （对齐 DSH 的 <c>read_image</c>）。只读，不需要审批。
    ///
    /// 边界：
    /// <list type="bullet">
    /// <item>只接受 PNG / JPEG / GIF / BMP / TIFF；WebP / SVG 无法用 GDI+ 解码，直接拒绝并提示先转 PNG。</item>
    /// <item>输入 ≤ 24 MB、≤ 4000 万像素；解码后长边压到 1568，重新编码到 ≤ 2.5 MB，
    /// 避免把上下文窗口和大请求挤爆（请求装配阶段还有 4 MB 的单图上限）。</item>
    /// <item>输出落内容寻址缓存 <c>cache\images\{sha256}.{ext}</c>，同一张图重复读取不会重复占盘。</item>
    /// <item>会话 JSONL 只存缓存路径 / 哈希 / 尺寸；模型不支持图片时直接返回
    /// <c>image_unsupported_model</c>，不产生空转的图片块。</item>
    /// </list>
    /// </summary>
    public sealed class ReadImageTool : IAgentTool
    {
        private const int MaxPathLength = 400;
        private const long MaxInputBytes = 24L * 1024 * 1024;
        private const long MaxInputPixels = 24L * 1000 * 1000;
        private const int MaxLongEdge = 1568;
        private const long MaxOutputBytes = 2560L * 1024;

        private static readonly int[] ScaleEdges = { MaxLongEdge, 1024, 768 };

        private static readonly Dictionary<string, string> ExtensionMimeTypes =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { ".png", "image/png" },
                { ".jpg", "image/jpeg" },
                { ".jpeg", "image/jpeg" },
                { ".gif", "image/gif" },
                { ".bmp", "image/bmp" },
                { ".tif", "image/tiff" },
                { ".tiff", "image/tiff" }
            };

        private readonly IAppPaths _paths;

        public ReadImageTool(IAppPaths paths)
        {
            _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        }

        public string Name
        {
            get { return ToolNames.ReadImage; }
        }

        public string Description
        {
            get
            {
                return "读取工作区内的一张图片（PNG / JPEG / GIF / BMP / TIFF），把图像本身作为工具结果交给模型。"
                    + "参数：path（相对工作区根的图片路径）。"
                    + "大图会自动等比缩小；当前模型不支持图片输入时会直接拒绝。"
                    + "文本文件请用 read，不要用 read_image。";
            }
        }

        public ToolRisk Risk
        {
            get { return ToolRisk.Low; }
        }

        public bool RequiresApproval
        {
            get { return false; }
        }

        public ToolApprovalPreview Describe(ToolCall call, ToolContext context)
        {
            return null;
        }

        public async Task<ToolResult> ExecuteAsync(
            ToolCall call,
            ToolContext context,
            CancellationToken cancellationToken)
        {
            try
            {
                return await Task.Run(
                    () => ExecuteCore(call, context, cancellationToken),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return ToolResult.Failure(
                    call,
                    ToolResultStatus.Cancelled,
                    "cancelled",
                    "操作已取消。");
            }
            catch (Exception exception)
            {
                // GDI+ 在极端尺寸 / 损坏文件上会抛 ExternalException / OutOfMemoryException；
                // 工具契约要求结构化结果，不允许异常穿到调度器。
                return ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    "image_process_failed",
                    "处理图片时出错：" + ToolText.ShortenLine(exception.Message, 160));
            }
        }

        private ToolResult ExecuteCore(
            ToolCall call,
            ToolContext context,
            CancellationToken cancellationToken)
        {
            ToolArguments arguments;
            try
            {
                arguments = ToolArguments.Parse(call == null ? null : call.ArgumentsJson);
            }
            catch (ToolArgumentException exception)
            {
                return ToolResultFactory.InvalidArguments(call, exception);
            }

            string requestedPath;
            try
            {
                requestedPath = arguments.GetRequiredString(ToolArgumentNames.Path, MaxPathLength);
            }
            catch (ToolArgumentException exception)
            {
                return ToolResultFactory.InvalidArguments(call, exception);
            }

            if (context == null || context.Sandbox == null)
            {
                return ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    "image_unavailable",
                    "当前会话没有工作区上下文，无法读取图片。");
            }

            if (!ModelSupportsImages(context))
            {
                return ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    "image_unsupported_model",
                    "当前模型不支持图片输入：read_image 需要能看图的模型。"
                        + "请让用户切换到支持图片的模型，或改用文字说明 / OCR 结果。");
            }

            PathSandboxResult resolved = context.Sandbox.Resolve(requestedPath, PathAccessKind.File);
            if (!resolved.IsAllowed)
            {
                return ToolResultFactory.PathFailure(call, resolved);
            }

            string extension = Path.GetExtension(resolved.NormalizedPath) ?? string.Empty;
            string declaredMime = null;
            if (extension.Length > 0 && !ExtensionMimeTypes.TryGetValue(extension, out declaredMime))
            {
                return ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    "image_unsupported_format",
                    "不支持的图片格式 " + extension + "：read_image 只读取 PNG / JPEG / GIF / BMP / TIFF。"
                        + "WebP / SVG / 其他格式请先转成 PNG 再读。");
            }

            long length;
            try
            {
                length = new FileInfo(resolved.NormalizedPath).Length;
            }
            catch (Exception exception) when (
                exception is IOException || exception is UnauthorizedAccessException)
            {
                return ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    "image_read_failed",
                    "无法读取图片文件属性。");
            }

            if (length <= 0)
            {
                return ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    "image_empty",
                    "图片文件是空的。");
            }

            if (length > MaxInputBytes)
            {
                return ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    "image_too_large",
                    "图片超过 24 MB，read_image 不直接读取。请先缩小尺寸或降低质量。");
            }

            byte[] source;
            try
            {
                using (var stream = new FileStream(
                    resolved.NormalizedPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                {
                    source = new byte[(int)length];
                    int readOffset = 0;
                    while (readOffset < source.Length)
                    {
                        int read = stream.Read(source, readOffset, source.Length - readOffset);
                        if (read <= 0)
                        {
                            break;
                        }

                        readOffset += read;
                    }

                    if (readOffset != source.Length)
                    {
                        return ToolResult.Failure(
                            call,
                            ToolResultStatus.Failed,
                            "image_read_failed",
                            "图片在读取过程中被截断，请重试。");
                    }
                }
            }
            catch (Exception exception) when (
                exception is IOException || exception is UnauthorizedAccessException)
            {
                return ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    "image_read_failed",
                    "读取图片失败，可能被其他程序占用。");
            }

            string sniffedMime = SniffMimeType(source);
            if (declaredMime == null)
            {
                if (sniffedMime == null)
                {
                    return ToolResult.Failure(
                        call,
                        ToolResultStatus.Failed,
                        "image_unsupported_format",
                        "文件内容不是可识别的图片：read_image 只接受 PNG / JPEG / GIF / BMP / TIFF。");
                }

                declaredMime = sniffedMime;
            }

            cancellationToken.ThrowIfCancellationRequested();

            using (var memory = new MemoryStream(source, false))
            {
                Image image;
                try
                {
                    image = Image.FromStream(memory, false, false);
                }
                catch (Exception exception) when (
                    exception is ArgumentException
                        || exception is ExternalException
                        || exception is IOException
                        || exception is OutOfMemoryException)
                {
                    return ToolResult.Failure(
                        call,
                        ToolResultStatus.Failed,
                        "image_decode_failed",
                        "图片内容无法解码；文件可能已损坏，或格式与扩展名不符。");
                }

                using (image)
                {
                    return ProcessDecodedImage(
                        call,
                        context,
                        image,
                        declaredMime,
                        source,
                        extension,
                        resolved,
                        cancellationToken);
                }
            }
        }

        private ToolResult ProcessDecodedImage(
            ToolCall call,
            ToolContext context,
            Image image,
            string declaredMime,
            byte[] source,
            string extension,
            PathSandboxResult resolved,
            CancellationToken cancellationToken)
        {
            int width = image.Width;
            int height = image.Height;
            if (width <= 0 || height <= 0)
            {
                return ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    "image_decode_failed",
                    "图片尺寸无效。");
            }

            if ((long)width * height > MaxInputPixels)
            {
                return ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    "image_too_large",
                    "图片超过 2400 万像素（" + width.ToString(CultureInfo.InvariantCulture)
                        + "×" + height.ToString(CultureInfo.InvariantCulture)
                        + "），请先缩小尺寸再读。");
            }

            cancellationToken.ThrowIfCancellationRequested();

            string display = ToolText.ToDisplayPath(resolved.RelativePath);
            int orientation = ReadOrientation(image);
            bool alpha = Image.IsAlphaPixelFormat(image.PixelFormat);
            bool needsScale = Math.Max(width, height) > MaxLongEdge;

            // 原样落缓存的条件：方向和格式都不用改、尺寸与字节数都在预算内。
            bool passThrough = orientation <= 1
                && !needsScale
                && source.Length <= MaxOutputBytes
                && (string.Equals(declaredMime, "image/png", StringComparison.Ordinal)
                    || string.Equals(declaredMime, "image/jpeg", StringComparison.Ordinal));

            byte[] output;
            string outputMime;
            string outputExtension;
            int outputWidth;
            int outputHeight;

            if (passThrough)
            {
                output = source;
                outputMime = declaredMime;
                outputExtension = string.Equals(declaredMime, "image/png", StringComparison.Ordinal)
                    ? ".png"
                    : ".jpg";
                outputWidth = width;
                outputHeight = height;
            }
            else
            {
                Bitmap oriented = null;
                try
                {
                    if (orientation > 1)
                    {
                        oriented = ApplyOrientation(image, orientation);
                    }

                    Image sourceImage = oriented ?? image;
                    EncodedImage encoded = EncodeWithinBudget(
                        sourceImage,
                        alpha,
                        cancellationToken);
                    output = encoded.Bytes;
                    outputMime = encoded.MimeType;
                    outputExtension = encoded.Extension;
                    outputWidth = encoded.Width;
                    outputHeight = encoded.Height;
                }
                finally
                {
                    if (oriented != null)
                    {
                        oriented.Dispose();
                    }
                }
            }

            string cachePath;
            string sha256;
            try
            {
                sha256 = ComputeSha256(output);
                cachePath = WriteCache(output, sha256, outputExtension);
            }
            catch (Exception exception) when (
                exception is IOException || exception is UnauthorizedAccessException)
            {
                return ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    "image_cache_failed",
                    "无法写入图片缓存，请检查数据目录是否可写。");
            }

            bool reduced = !passThrough;
            var builder = new StringBuilder();
            builder.Append("图片：").Append(display)
                .Append("（").Append(width.ToString(CultureInfo.InvariantCulture))
                .Append('×').Append(height.ToString(CultureInfo.InvariantCulture));
            if (outputWidth != width || outputHeight != height)
            {
                builder.Append(" → ")
                    .Append(outputWidth.ToString(CultureInfo.InvariantCulture))
                    .Append('×').Append(outputHeight.ToString(CultureInfo.InvariantCulture));
            }

            builder.Append("，").Append(outputMime)
                .Append("，").Append(FormatSize(output.Length))
                .Append("）\n");
            if (reduced)
            {
                builder.Append("（原图已按长边 ")
                    .Append(MaxLongEdge.ToString(CultureInfo.InvariantCulture))
                    .Append(" px / 2.5 MB 预算归一化，图像已附在工具结果里。）\n");
            }
            else
            {
                builder.Append("（图像已原样附在工具结果里。）\n");
            }

            var result = ToolResult.Success(
                call,
                builder.ToString(),
                display + " · " + outputWidth.ToString(CultureInfo.InvariantCulture)
                    + "×" + outputHeight.ToString(CultureInfo.InvariantCulture),
                true,
                false);

            result.Images = new List<ToolImage>
            {
                new ToolImage
                {
                    MimeType = outputMime,
                    CachePath = cachePath,
                    Sha256 = sha256,
                    Width = outputWidth,
                    Height = outputHeight,
                    Caption = display,
                    // 同一张图（规范化绝对路径）只保留最近 2 张，避免反复查看把上下文占满。
                    GroupKey = "image:" + resolved.NormalizedPath.ToLowerInvariant()
                }
            };

            return result;
        }

        /// <summary>
        /// 在“长边 ≤ 1568、单图 ≤ 2.5 MB”的预算内编码。先试 PNG（仅带透明通道的图），
        /// 超预算再退回 JPEG；仍超预算就逐档缩到 1024 / 768。
        /// </summary>
        private static EncodedImage EncodeWithinBudget(
            Image source,
            bool alpha,
            CancellationToken cancellationToken)
        {
            EncodedImage best = null;
            for (int i = 0; i < ScaleEdges.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                int targetWidth;
                int targetHeight;
                ComputeScaledSize(
                    source.Width,
                    source.Height,
                    ScaleEdges[i],
                    out targetWidth,
                    out targetHeight);

                using (var scaled = Scale(source, targetWidth, targetHeight, alpha))
                {
                    if (alpha)
                    {
                        byte[] png = EncodePng(scaled);
                        if (png.Length <= MaxOutputBytes)
                        {
                            return new EncodedImage(png, "image/png", ".png", targetWidth, targetHeight);
                        }

                        if (best == null || png.Length < best.Bytes.Length)
                        {
                            best = new EncodedImage(png, "image/png", ".png", targetWidth, targetHeight);
                        }
                    }

                    byte[] jpeg = EncodeJpeg(scaled, 85);
                    if (jpeg.Length <= MaxOutputBytes)
                    {
                        // 带透明的 PNG 超预算时不能因为“比 JPEG 小”就原样返回，
                        // 它自己也已经超了单图上限；这里只接受预算内的结果。
                        if (best == null
                            || best.Bytes.Length > MaxOutputBytes
                            || jpeg.Length < best.Bytes.Length)
                        {
                            return new EncodedImage(jpeg, "image/jpeg", ".jpg", targetWidth, targetHeight);
                        }

                        return best;
                    }

                    if (best == null || jpeg.Length < best.Bytes.Length)
                    {
                        best = new EncodedImage(jpeg, "image/jpeg", ".jpg", targetWidth, targetHeight);
                    }
                }
            }

            if (best == null)
            {
                throw new InvalidOperationException("图片编码没有产出结果。");
            }

            return best;
        }

        private static void ComputeScaledSize(
            int width,
            int height,
            int maxEdge,
            out int targetWidth,
            out int targetHeight)
        {
            int longest = Math.Max(width, height);
            if (longest <= maxEdge)
            {
                targetWidth = width;
                targetHeight = height;
                return;
            }

            double ratio = maxEdge / (double)longest;
            targetWidth = Math.Max(1, (int)Math.Round(width * ratio));
            targetHeight = Math.Max(1, (int)Math.Round(height * ratio));
        }

        private static Bitmap Scale(Image source, int width, int height, bool alpha)
        {
            var bitmap = new Bitmap(
                width,
                height,
                alpha ? PixelFormat.Format32bppArgb : PixelFormat.Format24bppRgb);
            bitmap.SetResolution(96, 96);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.CompositingMode = CompositingMode.SourceCopy;
                graphics.CompositingQuality = CompositingQuality.HighQuality;
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                graphics.SmoothingMode = SmoothingMode.HighQuality;
                if (!alpha)
                {
                    graphics.Clear(Color.White);
                }

                using (var attributes = new ImageAttributes())
                {
                    // 缩放时边缘按镜像采样，避免半透明 / 深色边缘被拉出一圈脏边。
                    attributes.SetWrapMode(WrapMode.TileFlipXY);
                    graphics.DrawImage(
                        source,
                        new Rectangle(0, 0, width, height),
                        0,
                        0,
                        source.Width,
                        source.Height,
                        GraphicsUnit.Pixel,
                        attributes);
                }
            }

            return bitmap;
        }

        private static byte[] EncodeJpeg(Bitmap bitmap, long quality)
        {
            ImageCodecInfo codec = GetEncoder(ImageFormat.Jpeg);
            using (var parameters = new EncoderParameters(1))
            {
                parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
                using (var memory = new MemoryStream())
                {
                    bitmap.Save(memory, codec, parameters);
                    return memory.ToArray();
                }
            }
        }

        private static byte[] EncodePng(Bitmap bitmap)
        {
            using (var memory = new MemoryStream())
            {
                bitmap.Save(memory, ImageFormat.Png);
                return memory.ToArray();
            }
        }

        private static ImageCodecInfo GetEncoder(ImageFormat format)
        {
            ImageCodecInfo[] codecs = ImageCodecInfo.GetImageEncoders();
            for (int i = 0; i < codecs.Length; i++)
            {
                if (codecs[i].FormatID == format.Guid)
                {
                    return codecs[i];
                }
            }

            return codecs[0];
        }

        /// <summary>
        /// EXIF 方向（0x0112）。只有 JPEG / TIFF 会带；读不到或值非法按 1 处理。
        /// </summary>
        private static int ReadOrientation(Image image)
        {
            try
            {
                int[] ids = image.PropertyIdList;
                if (ids == null)
                {
                    return 1;
                }

                bool hasOrientation = false;
                for (int i = 0; i < ids.Length; i++)
                {
                    if (ids[i] == 0x0112)
                    {
                        hasOrientation = true;
                        break;
                    }
                }

                if (!hasOrientation)
                {
                    return 1;
                }

                PropertyItem item = image.GetPropertyItem(0x0112);
                if (item == null || item.Value == null || item.Value.Length < 2)
                {
                    return 1;
                }

                int value = (item.Value[0] << 8) | item.Value[1];
                return value >= 1 && value <= 8 ? value : 1;
            }
            catch (Exception)
            {
                return 1;
            }
        }

        private static Bitmap ApplyOrientation(Image image, int orientation)
        {
            RotateFlipType transform;
            switch (orientation)
            {
                case 2:
                    transform = RotateFlipType.RotateNoneFlipX;
                    break;
                case 3:
                    transform = RotateFlipType.Rotate180FlipNone;
                    break;
                case 4:
                    transform = RotateFlipType.RotateNoneFlipY;
                    break;
                case 5:
                    transform = RotateFlipType.Rotate90FlipX;
                    break;
                case 6:
                    transform = RotateFlipType.Rotate90FlipNone;
                    break;
                case 7:
                    transform = RotateFlipType.Rotate270FlipX;
                    break;
                case 8:
                    transform = RotateFlipType.Rotate270FlipNone;
                    break;
                default:
                    return null;
            }

            var bitmap = new Bitmap(image.Width, image.Height, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.DrawImage(image, new Rectangle(0, 0, image.Width, image.Height));
            }

            bitmap.RotateFlip(transform);
            return bitmap;
        }

        /// <summary>按文件头识别格式；识别不了返回 null。</summary>
        private static string SniffMimeType(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 4)
            {
                return null;
            }

            if (bytes.Length >= 8
                && bytes[0] == 0x89
                && bytes[1] == 0x50
                && bytes[2] == 0x4E
                && bytes[3] == 0x47
                && bytes[4] == 0x0D
                && bytes[5] == 0x0A
                && bytes[6] == 0x1A
                && bytes[7] == 0x0A)
            {
                return "image/png";
            }

            if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            {
                return "image/jpeg";
            }

            if (bytes[0] == 'G' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == '8')
            {
                return "image/gif";
            }

            if (bytes[0] == 'B' && bytes[1] == 'M')
            {
                return "image/bmp";
            }

            if (bytes.Length >= 4
                && ((bytes[0] == 'I' && bytes[1] == 'I' && bytes[2] == 0x2A && bytes[3] == 0x00)
                    || (bytes[0] == 'M' && bytes[1] == 'M' && bytes[2] == 0x00 && bytes[3] == 0x2A)))
            {
                return "image/tiff";
            }

            return null;
        }

        private string WriteCache(byte[] bytes, string sha256, string extension)
        {
            string directory = Path.Combine(_paths.CacheDirectory, "images");
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, sha256 + extension);
            if (File.Exists(path))
            {
                return path;
            }

            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporary, bytes);
                try
                {
                    File.Move(temporary, path);
                }
                catch (IOException)
                {
                    // 另一个调用先写入了同一份内容（内容寻址，文件名相同），直接复用。
                    if (!File.Exists(path))
                    {
                        throw;
                    }
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(temporary))
                    {
                        File.Delete(temporary);
                    }
                }
                catch (Exception)
                {
                }
            }

            return path;
        }

        private static string ComputeSha256(byte[] bytes)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(bytes);
                var builder = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                {
                    builder.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                }

                return builder.ToString();
            }
        }

        private static string FormatSize(long bytes)
        {
            if (bytes >= 1024L * 1024)
            {
                return (bytes / (double)(1024L * 1024)).ToString("0.0", CultureInfo.InvariantCulture) + " MB";
            }

            long kilobytes = Math.Max(1, bytes / 1024);
            return kilobytes.ToString(CultureInfo.InvariantCulture) + " KB";
        }

        private static bool ModelSupportsImages(ToolContext context)
        {
            Func<bool> provider = context == null ? null : context.ModelSupportsImages;
            if (provider == null)
            {
                return true;
            }

            try
            {
                return provider();
            }
            catch (Exception)
            {
                // 能力查询失败不阻断读取：装配阶段还会再按模型能力丢弃图片。
                return true;
            }
        }

        private sealed class EncodedImage
        {
            public EncodedImage(byte[] bytes, string mimeType, string extension, int width, int height)
            {
                Bytes = bytes;
                MimeType = mimeType;
                Extension = extension;
                Width = width;
                Height = height;
            }

            public byte[] Bytes { get; }

            public string MimeType { get; }

            public string Extension { get; }

            public int Width { get; }

            public int Height { get; }
        }
    }
}
