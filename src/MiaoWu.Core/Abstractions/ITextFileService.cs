using System;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Documents;
using MiaoWu.Core.Text;

namespace MiaoWu.Core.Abstractions
{
    /// <summary>
    /// 右栏文本编辑器的文件读写。与 <see cref="IFilePreviewService"/> 的区别：
    /// 不截断、不限定 UTF-8，编码由调用方（顶部下拉）决定。
    /// </summary>
    public interface ITextFileService
    {
        /// <summary>按自动探测的编码读取完整正文；encoding 不为 null 时强制用它解码。</summary>
        Task<TextFileContent> LoadAsync(
            string filePath,
            TextEncodingOption encoding,
            CancellationToken cancellationToken);

        /// <summary>按指定编码与换行风格保存；失败抛 <see cref="System.IO.IOException"/>。</summary>
        Task SaveAsync(
            string filePath,
            string text,
            TextEncodingOption encoding,
            TextNewLineStyle newLine,
            CancellationToken cancellationToken);
    }
}
