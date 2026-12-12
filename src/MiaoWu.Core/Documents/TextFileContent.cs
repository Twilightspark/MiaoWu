using System;
using MiaoWu.Core.Text;

namespace MiaoWu.Core.Documents
{
    /// <summary>
    /// 编辑器一次读取的结果。与预览用的 <c>FilePreview</c> 分开：
    /// 预览会被 2 MB / 5000 行截断且只认严格 UTF-8，编辑器要拿到完整正文与真实编码。
    /// </summary>
    public sealed class TextFileContent
    {
        public string FilePath { get; set; }

        /// <summary>完整正文（解码后的字符串；换行保持文件原样，编辑器内部再归一化）。</summary>
        public string Text { get; set; }

        /// <summary>实际使用的编码。</summary>
        public TextEncodingOption Encoding { get; set; }

        /// <summary>文件开头是否真的带 BOM（用户改选编码后可能变化）。</summary>
        public bool HasBom { get; set; }

        public TextNewLineStyle NewLine { get; set; }

        public long ByteLength { get; set; }

        /// <summary>读取时文件的最后写入时间（UTC），编辑器保存后用它判断“磁盘上是不是自己刚写的”。</summary>
        public DateTime FileStampUtc { get; set; }

        public int LineCount { get; set; }

        /// <summary>二进制文件：不打开编辑器。</summary>
        public bool IsBinary { get; set; }

        /// <summary>超过编辑器上限：只读展示，不允许保存。</summary>
        public bool IsTooLarge { get; set; }

        /// <summary>读取失败的原因；成功时为空串。</summary>
        public string ErrorMessage { get; set; }

        public bool HasError
        {
            get { return !string.IsNullOrEmpty(ErrorMessage); }
        }

        public static TextFileContent Failed(string filePath, string message)
        {
            return new TextFileContent
            {
                FilePath = filePath,
                Text = string.Empty,
                Encoding = TextEncodingCatalog.Utf8,
                ErrorMessage = message ?? "读取失败。"
            };
        }
    }
}
