using System;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace MiaoWu.App.Mvvm
{
    /// <summary>
    /// 把 <c>async</c> 命令接到同步的 <see cref="System.Windows.Input.ICommand"/> 上：
    /// 任务继续在后台跑，失败时回到 UI 线程把原因交给调用方展示。
    /// 主窗口、会话与设置三处以前各写一份，改一处容易漏另外两处。
    /// </summary>
    internal static class FireAndForgetHelper
    {
        public static void Run(Task task, Dispatcher dispatcher, Action<Exception> onError)
        {
            if (task == null)
            {
                return;
            }

            task.ContinueWith(
                finished =>
                {
                    Exception error = finished.Exception == null
                        ? null
                        : finished.Exception.GetBaseException();
                    if (error == null || dispatcher == null || onError == null)
                    {
                        return;
                    }

                    dispatcher.BeginInvoke(new Action(() => onError(error)));
                },
                TaskScheduler.Default);
        }
    }
}
