using System.Windows.Controls;

namespace MiaoWu.App.Views
{
    /// <summary>版本历史面板：列表、变更文件与恢复入口都由 ViewModel 驱动，视图保持无状态。</summary>
    public partial class VersionsPanelView : UserControl
    {
        public VersionsPanelView()
        {
            InitializeComponent();
        }
    }
}
