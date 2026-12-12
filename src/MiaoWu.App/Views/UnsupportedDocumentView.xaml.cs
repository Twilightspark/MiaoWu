using System.Windows.Controls;

namespace MiaoWu.App.Views
{
    /// <summary>
    /// 不支持的文件格式：居中文件图标、文件名与大小，下方是打开方式分体按钮
    /// （左侧用默认程序打开，右侧箭头展开其他应用 / 在资源管理器中显示）。
    /// </summary>
    public partial class UnsupportedDocumentView : UserControl
    {
        public UnsupportedDocumentView()
        {
            InitializeComponent();
        }
    }
}
