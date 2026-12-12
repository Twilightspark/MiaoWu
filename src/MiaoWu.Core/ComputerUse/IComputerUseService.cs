using System;
using System.Threading;
using System.Threading.Tasks;

namespace MiaoWu.Core.ComputerUse
{
    /// <summary>
    /// 电脑操作的宿主服务：会话门禁、全局串行锁、helper 生命周期、截图缓存与审计。
    /// 工具只依赖这个接口；UIA / 截图 / 输入在独立 helper 进程里执行。
    /// </summary>
    public interface IComputerUseService
    {
        /// <summary>设置里的全局开关。</summary>
        bool IsEnabled { get; }

        /// <summary>当前配置快照（只读）；工具用它解释能力边界。</summary>
        ComputerUseSettings Settings { get; }

        /// <summary>一行状态：helper 已连接 / 未连接 / 平台不支持。</summary>
        string DescribeStatus();

        /// <summary>列窗口，或观察一个窗口并生成新快照。</summary>
        Task<ComputerObservation> ObserveAsync(
            ComputerObserveRequest request,
            string sessionId,
            CancellationToken cancellationToken);

        /// <summary>执行一个输入 / 元素动作。调用方已通过会话确认。</summary>
        Task<ComputerActionResult> ActAsync(
            ComputerUseActionRequest request,
            string sessionId,
            CancellationToken cancellationToken);

        /// <summary>启动或激活应用。</summary>
        Task<ComputerAppResult> AppAsync(
            ComputerAppRequest request,
            string sessionId,
            CancellationToken cancellationToken);

        /// <summary>结束本次电脑操作：释放按键、隐藏光标、清空快照；不影响其他会话的授权。</summary>
        Task EndAsync(string sessionId, CancellationToken cancellationToken);
    }
}
