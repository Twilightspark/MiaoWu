using System.Windows.Controls;

namespace MiaoWu.App.Views
{
    /// <summary>
    /// 窗口右下角的轻提示层：只渲染 <c>MainWindowViewModel.Toasts</c>，不处理交互；
    /// 每条提示的 5 秒生命周期由主壳的计时器管理。
    /// </summary>
    public partial class ToastHost : UserControl
    {
        public ToastHost()
        {
            InitializeComponent();
        }
    }
}
