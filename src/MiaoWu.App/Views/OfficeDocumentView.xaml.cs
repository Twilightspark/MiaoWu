using System.Windows.Controls;

namespace MiaoWu.App.Views
{
    /// <summary>Word / Excel / PowerPoint 只读预览宿主；数据与状态在 <see cref="ViewModels.OfficeDocumentViewModel"/>。</summary>
    public partial class OfficeDocumentView : UserControl
    {
        public OfficeDocumentView()
        {
            InitializeComponent();
        }
    }
}
