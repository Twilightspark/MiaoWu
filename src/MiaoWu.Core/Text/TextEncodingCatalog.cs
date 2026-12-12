using System;
using System.Collections.Generic;
using System.Text;

namespace MiaoWu.Core.Text
{
    /// <summary>
    /// 编辑器里可选的一种文本编码。Id 写进用户偏好（只记 id，不记显示名），
    /// 显示名随“是否带 BOM”一起变化，例如 UTF-8 / UTF-8 BOM。
    /// </summary>
    public sealed class TextEncodingOption
    {
        internal TextEncodingOption(string id, string displayName, int codePage, bool writesBom)
        {
            Id = id;
            DisplayName = displayName;
            CodePage = codePage;
            WritesBom = writesBom;
        }

        /// <summary>稳定标识：<c>utf-8</c> / <c>utf-8-bom</c> / <c>utf-16le</c> / <c>gb18030</c> …</summary>
        public string Id { get; }

        /// <summary>顶部编码下拉里显示的名字。</summary>
        public string DisplayName { get; }

        /// <summary>代码页；UTF-16 用 1200 / 1201，UTF-8 用 65001。</summary>
        public int CodePage { get; }

        /// <summary>写盘时是否带 BOM（只有 UTF-8 BOM / UTF-16 系列会写）。</summary>
        public bool WritesBom { get; }

        /// <summary>建立用于解码 / 编码的实例；带 BOM 的 UTF-8 读取时由调用方按字节剥掉 BOM。</summary>
        public Encoding CreateEncoding()
        {
            switch (Id)
            {
                case "utf-8":
                    return new UTF8Encoding(false, false);
                case "utf-8-bom":
                    return new UTF8Encoding(true, false);
                case "utf-16le":
                    return new UnicodeEncoding(false, WritesBom, false);
                case "utf-16be":
                    return new UnicodeEncoding(true, WritesBom, false);
                case "ascii":
                    return Encoding.ASCII;
                case "iso-8859-1":
                    return Encoding.GetEncoding(28591);
                default:
                    return Encoding.GetEncoding(CodePage);
            }
        }

        public override string ToString()
        {
            return DisplayName;
        }
    }

    /// <summary>一次探测的结果：编码选项 + 是否真的带 BOM（BOM 在解码前已剥离）。</summary>
    public sealed class DetectedTextEncoding
    {
        public DetectedTextEncoding(TextEncodingOption option, bool hasBom, int bomLength)
        {
            Option = option ?? TextEncodingCatalog.Utf8;
            HasBom = hasBom;
            BomLength = bomLength;
        }

        public TextEncodingOption Option { get; }

        public bool HasBom { get; }

        /// <summary>文件开头属于 BOM 的字节数（0 / 2 / 3）。</summary>
        public int BomLength { get; }
    }

    /// <summary>
    /// 编辑器可选的文本编码集合与自动探测规则。
    /// 智能体工具仍只认严格 UTF-8（见 <see cref="Utf8Text"/>）；这里只服务右栏的编辑器，
    /// 让用户能打开 GBK / UTF-16 这类老文件并按原编码保存。
    /// </summary>
    public static class TextEncodingCatalog
    {
        /// <summary>默认编码（无 BOM UTF-8），新文件与“还原默认”都用它。</summary>
        public static readonly TextEncodingOption Utf8 =
            new TextEncodingOption("utf-8", "UTF-8", 65001, false);

        public static readonly TextEncodingOption Utf8Bom =
            new TextEncodingOption("utf-8-bom", "UTF-8 BOM", 65001, true);

        public static readonly TextEncodingOption Utf16Le =
            new TextEncodingOption("utf-16le", "UTF-16 LE", 1200, true);

        public static readonly TextEncodingOption Utf16Be =
            new TextEncodingOption("utf-16be", "UTF-16 BE", 1201, true);

        public static readonly TextEncodingOption Gb18030 =
            new TextEncodingOption("gb18030", "GB18030", 54936, false);

        public static readonly TextEncodingOption Gbk =
            new TextEncodingOption("gbk", "GBK", 936, false);

        public static readonly TextEncodingOption Big5 =
            new TextEncodingOption("big5", "Big5", 950, false);

        public static readonly TextEncodingOption ShiftJis =
            new TextEncodingOption("shift_jis", "Shift-JIS", 932, false);

        public static readonly TextEncodingOption Windows1252 =
            new TextEncodingOption("windows-1252", "Windows-1252", 1252, false);

        public static readonly TextEncodingOption Iso88591 =
            new TextEncodingOption("iso-8859-1", "ISO-8859-1", 28591, false);

        public static readonly TextEncodingOption Ascii =
            new TextEncodingOption("ascii", "ASCII", 20127, false);

        private static readonly TextEncodingOption[] Ordered =
        {
            Utf8,
            Utf8Bom,
            Utf16Le,
            Utf16Be,
            Gb18030,
            Gbk,
            Big5,
            ShiftJis,
            Windows1252,
            Iso88591,
            Ascii
        };

        /// <summary>下拉里的完整顺序：UTF-8 打头，其后是常见中英文编码。</summary>
        public static IReadOnlyList<TextEncodingOption> All
        {
            get { return Ordered; }
        }

        /// <summary>按 id 找编码；找不到回落到 UTF-8。</summary>
        public static TextEncodingOption Find(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return Utf8;
            }

            foreach (TextEncodingOption option in Ordered)
            {
                if (string.Equals(option.Id, id.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return option;
                }
            }

            return Utf8;
        }

        /// <summary>
        /// 探测整段字节的编码：
        /// 1. BOM 优先（UTF-8 / UTF-16 LE / UTF-16 BE）；
        /// 2. 没有 BOM 但出现零字节，且奇偶交错 → UTF-16；
        /// 3. 严格 UTF-8；
        /// 4. GB18030 严格往返；
        /// 5. 回落系统 ANSI（中文 Windows 上是 GBK），显示为 ANSI。
        /// </summary>
        public static DetectedTextEncoding Detect(byte[] bytes, int count)
        {
            int length = bytes == null ? 0 : Math.Max(0, Math.Min(bytes.Length, count));
            if (length == 0)
            {
                return new DetectedTextEncoding(Utf8, false, 0);
            }

            if (length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                return new DetectedTextEncoding(Utf8Bom, true, 3);
            }

            if (length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            {
                return new DetectedTextEncoding(Utf16Le, true, 2);
            }

            if (length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            {
                return new DetectedTextEncoding(Utf16Be, true, 2);
            }

            DetectedTextEncoding utf16 = DetectBomlessUtf16(bytes, length);
            if (utf16 != null)
            {
                return utf16;
            }

            Utf8TextInfo utf8 = Utf8Text.Read(bytes, length, false);
            if (utf8.IsValid)
            {
                return new DetectedTextEncoding(Utf8, false, 0);
            }

            if (LooksLikeGb18030(bytes, length))
            {
                return new DetectedTextEncoding(Gb18030, false, 0);
            }

            return new DetectedTextEncoding(Ansi, false, 0);
        }

        /// <summary>系统 ANSI 代码页（中文 Windows 是 936）。仅作为无法判定时的兜底。</summary>
        public static TextEncodingOption Ansi
        {
            get
            {
                int codePage;
                try
                {
                    codePage = Encoding.Default.CodePage;
                }
                catch (Exception)
                {
                    codePage = 936;
                }

                if (codePage == 936)
                {
                    return Gbk;
                }

                if (codePage == 54936)
                {
                    return Gb18030;
                }

                return new TextEncodingOption(
                    "ansi",
                    "ANSI",
                    codePage,
                    false);
            }
        }

        /// <summary>把文本统一成指定换行风格；None 视作 CRLF（Windows 默认）。</summary>
        public static string ApplyNewLine(string text, TextNewLineStyle style)
        {
            string normalized = (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
            if (style == TextNewLineStyle.Lf)
            {
                return normalized;
            }

            if (style == TextNewLineStyle.Cr)
            {
                return normalized.Replace("\n", "\r");
            }

            return normalized.Replace("\n", "\r\n");
        }

        private static DetectedTextEncoding DetectBomlessUtf16(byte[] bytes, int length)
        {
            int probe = Math.Min(length, 4096);
            if (probe < 4)
            {
                return null;
            }

            int zerosAtEven = 0;
            int zerosAtOdd = 0;
            int pairs = probe / 2;
            for (int index = 0; index < pairs; index++)
            {
                if (bytes[index * 2] == 0)
                {
                    zerosAtEven++;
                }

                if (bytes[index * 2 + 1] == 0)
                {
                    zerosAtOdd++;
                }
            }

            // 纯 ASCII 的 UTF-16 LE 高字节全是零：偶数位为零 = BE，奇数位为零 = LE。
            if (zerosAtOdd > pairs / 2 && zerosAtEven <= pairs / 10)
            {
                return new DetectedTextEncoding(Utf16Le, false, 0);
            }

            if (zerosAtEven > pairs / 2 && zerosAtOdd <= pairs / 10)
            {
                return new DetectedTextEncoding(Utf16Be, false, 0);
            }

            return null;
        }

        private static bool LooksLikeGb18030(byte[] bytes, int length)
        {
            try
            {
                var encoding = (Encoding)Encoding.GetEncoding(
                    54936,
                    EncoderFallback.ExceptionFallback,
                    DecoderFallback.ExceptionFallback);
                string text = encoding.GetString(bytes, 0, length);

                // 能解码还不够：还要能原样编回去，避免把二进制噪声当成 GB18030 文本。
                byte[] roundTrip = encoding.GetBytes(text);
                if (roundTrip.Length != length)
                {
                    return false;
                }

                for (int index = 0; index < length; index++)
                {
                    if (roundTrip[index] != bytes[index])
                    {
                        return false;
                    }
                }

                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
