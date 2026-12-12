using MiaoWu.Core.Documents;

namespace MiaoWu.Core.Abstractions
{
    /// <summary>
    /// 只读 Office 预览。实现按扩展名解析 .docx / .xlsx / .pptx；
    /// 旧版二进制格式与无法识别的文件不抛异常，返回带 <see cref="OfficePreview.Warning"/> 的空结果。
    /// </summary>
    public interface IOfficePreviewService
    {
        /// <summary>同步读取并解析一个 Office 文件；任何错误都转成结构化字段，不抛异常。</summary>
        OfficePreview Load(string filePath);
    }
}
