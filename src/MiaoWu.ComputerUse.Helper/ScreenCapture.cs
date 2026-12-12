using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Security.Cryptography;
using MiaoWu.Core.ComputerUse;

namespace MiaoWu.ComputerUse.Helper
{
    /// <summary>
    /// 截图：窗口优先 PrintWindow，失败退回屏幕 BitBlt（CopyFromScreen）；
    /// 输出 JPEG（长边受限），只写调用方给的缓存路径。
    /// </summary>
    internal static class ScreenCapture
    {
        public static ComputerImageInfo CaptureWindow(
            IntPtr hwnd,
            ComputerRect bounds,
            string path,
            int longEdge,
            IList<string> warnings,
            IList<ComputerRect> redactions = null)
        {
            if (bounds == null || bounds.Width <= 0 || bounds.Height <= 0)
            {
                return null;
            }

            Bitmap bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
            bool printed = false;
            try
            {
                using (Graphics graphics = Graphics.FromImage(bitmap))
                {
                    IntPtr hdc = graphics.GetHdc();
                    try
                    {
                        printed = Win32.PrintWindow(hwnd, hdc, 0);
                    }
                    finally
                    {
                        graphics.ReleaseHdc(hdc);
                    }
                }

                if (!printed || IsMostlyBlack(bitmap))
                {
                    // 屏幕 BitBlt 只能反映“当前屏幕上真实可见的像素”。目标不在前台时，
                    // 截到的会是覆盖它的窗口（例如浏览器），这比没有截图更糟：直接拒绝。
                    if (Win32.GetForegroundWindow() != hwnd)
                    {
                        if (warnings != null)
                        {
                            warnings.Add(
                                "cu_capture_denied：PrintWindow 失败且目标窗口不在前台，"
                                + "为避免截到别的窗口，本次没有截图。可先 computer_app activate 再观察。");
                        }

                        return null;
                    }

                    using (Graphics graphics = Graphics.FromImage(bitmap))
                    {
                        graphics.CopyFromScreen(
                            bounds.Left,
                            bounds.Top,
                            0,
                            0,
                            new Size(bounds.Width, bounds.Height),
                            CopyPixelOperation.SourceCopy);
                    }

                    if (warnings != null)
                    {
                        warnings.Add(printed
                            ? "PrintWindow 返回空白，已退回前台屏幕截图。"
                            : "PrintWindow 失败，已退回前台屏幕截图。");
                    }
                }

                Redact(bitmap, redactions, bounds.Left, bounds.Top);
                return Encode(bitmap, path, longEdge);
            }
            catch (Exception exception)
            {
                if (warnings != null)
                {
                    warnings.Add("截图失败：" + exception.Message);
                }

                return null;
            }
            finally
            {
                bitmap.Dispose();
            }
        }

        public static ComputerImageInfo CaptureScreen(
            string path,
            int longEdge,
            IList<string> warnings,
            IList<ComputerRect> redactions = null)
        {
            try
            {
                int left = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
                int top = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
                int width = Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN);
                int height = Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN);
                if (width <= 0 || height <= 0)
                {
                    return null;
                }

                using (var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb))
                {
                    using (Graphics graphics = Graphics.FromImage(bitmap))
                    {
                        graphics.CopyFromScreen(
                            left,
                            top,
                            0,
                            0,
                            new Size(width, height),
                            CopyPixelOperation.SourceCopy);
                    }

                    Redact(bitmap, redactions, left, top);
                    return Encode(bitmap, path, longEdge);
                }
            }
            catch (Exception exception)
            {
                if (warnings != null)
                {
                    warnings.Add("全屏截图失败：" + exception.Message);
                }

                return null;
            }
        }

        /// <summary>把密码框区域涂黑；只处理与截图相交、尺寸有效的矩形。</summary>
        private static void Redact(Bitmap bitmap, IList<ComputerRect> redactions, int originX, int originY)
        {
            if (bitmap == null || redactions == null || redactions.Count == 0)
            {
                return;
            }

            using (Graphics graphics = Graphics.FromImage(bitmap))
            using (var brush = new SolidBrush(Color.Black))
            {
                foreach (ComputerRect rect in redactions)
                {
                    if (rect == null || rect.Width <= 0 || rect.Height <= 0)
                    {
                        continue;
                    }

                    int x = rect.Left - originX;
                    int y = rect.Top - originY;
                    var target = Rectangle.Intersect(
                        new Rectangle(x, y, rect.Width, rect.Height),
                        new Rectangle(0, 0, bitmap.Width, bitmap.Height));
                    if (target.Width > 0 && target.Height > 0)
                    {
                        graphics.FillRectangle(brush, target);
                    }
                }
            }
        }

        /// <summary>窗口长时间不可见时，PrintWindow 可能返回整块黑色；按网格抽样判断。</summary>
        private static bool IsMostlyBlack(Bitmap bitmap)
        {
            if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0)
            {
                return false;
            }

            int stepX = Math.Max(1, bitmap.Width / 24);
            int stepY = Math.Max(1, bitmap.Height / 24);
            int samples = 0;
            int black = 0;
            for (int y = 0; y < bitmap.Height; y += stepY)
            {
                for (int x = 0; x < bitmap.Width; x += stepX)
                {
                    Color color = bitmap.GetPixel(x, y);
                    samples++;
                    if (color.R < 8 && color.G < 8 && color.B < 8)
                    {
                        black++;
                    }
                }
            }

            // 只有几乎整张图都是纯黑才认为 PrintWindow 失败；深色主题仍会有文字 / 控件像素。
            return samples > 0 && black * 100 >= samples * 98;
        }

        private static ComputerImageInfo Encode(Bitmap source, string path, int longEdge)
        {
            int max = longEdge <= 0 ? 1280 : longEdge;
            int width = source.Width;
            int height = source.Height;
            if (width > max || height > max)
            {
                double scale = (double)max / Math.Max(width, height);
                width = Math.Max(1, (int)Math.Round(width * scale));
                height = Math.Max(1, (int)Math.Round(height * scale));
            }

            using (var output = new Bitmap(width, height, PixelFormat.Format24bppRgb))
            {
                using (Graphics graphics = Graphics.FromImage(output))
                {
                    graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    graphics.DrawImage(source, 0, 0, width, height);
                }

                var info = new ComputerImageInfo
                {
                    Path = path ?? string.Empty,
                    MimeType = "image/jpeg",
                    Width = width,
                    Height = height
                };

                if (string.IsNullOrWhiteSpace(path))
                {
                    return info;
                }

                string directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                SaveJpeg(output, path);
                info.Sha256 = HashFile(path);
                return info;
            }
        }

        private static void SaveJpeg(Bitmap bitmap, string path)
        {
            ImageCodecInfo encoder = null;
            foreach (ImageCodecInfo codec in ImageCodecInfo.GetImageEncoders())
            {
                if (string.Equals(codec.MimeType, "image/jpeg", StringComparison.OrdinalIgnoreCase))
                {
                    encoder = codec;
                    break;
                }
            }

            if (encoder == null)
            {
                bitmap.Save(path, ImageFormat.Jpeg);
                return;
            }

            using (var parameters = new EncoderParameters(1))
            {
                parameters.Param[0] = new EncoderParameter(Encoder.Quality, 75L);
                bitmap.Save(path, encoder, parameters);
            }
        }

        private static string HashFile(string path)
        {
            try
            {
                using (FileStream stream = File.OpenRead(path))
                using (var sha = SHA256.Create())
                {
                    byte[] digest = sha.ComputeHash(stream);
                    var text = new System.Text.StringBuilder(digest.Length * 2);
                    foreach (byte value in digest)
                    {
                        text.Append(value.ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
                    }

                    return text.ToString();
                }
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
