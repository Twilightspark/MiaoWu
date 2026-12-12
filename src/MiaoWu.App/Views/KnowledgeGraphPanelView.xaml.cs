using System.Windows.Controls;

namespace MiaoWu.App.Views
{
    /// <summary>
    /// 知识图页面板：工具栏、图例、画布与底部读数都由 ViewModel 驱动；
    /// 缩放 / 平移 / 悬停 / 点击等交互在 <see cref="Controls.KnowledgeGraphView"/> 内完成。
    /// </summary>
    public partial class KnowledgeGraphPanelView : UserControl
    {
        public KnowledgeGraphPanelView()
        {
            InitializeComponent();
        }
    }
}
