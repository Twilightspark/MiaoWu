using System.Windows.Controls;

namespace MiaoWu.App.Views
{
    /// <summary>
    /// Markdown 编辑器：预览 / 原始 / 编辑三态切换。状态与命令都在
    /// <see cref="MiaoWu.App.ViewModels.MarkdownEditorDocumentViewModel"/>，这里只做宿主。
    /// </summary>
    public partial class MarkdownEditorDocumentView : UserControl
    {
        public MarkdownEditorDocumentView()
        {
            InitializeComponent();
        }
    }
}
