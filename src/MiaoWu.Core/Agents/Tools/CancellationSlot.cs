using System;
using System.Threading;

namespace MiaoWu.Core.Agents.Tools
{
    /// <summary>
    /// 一次挂起（审批 / 提问）与取消令牌之间的注册槽。
    /// </summary>
    /// <remarks>
    /// 两处挂起表原先各自维护 <c>CancellationRegistration + HasCancellation + ReleaseCancellation</c>
    /// 三件套，任何一处漏掉「注册前先看 CanBeCanceled」都会在已取消的令牌上提前触发。
    /// 这里把三步收成一处：<see cref="Attach"/> 负责判断与注册，<see cref="Release"/> 幂等释放。
    /// </remarks>
    internal sealed class CancellationSlot
    {
        private CancellationTokenRegistration _registration;
        private bool _attached;

        /// <summary>把回调挂到令牌上；令牌不可取消时什么都不做。</summary>
        public void Attach(CancellationToken token, Action onCancel)
        {
            if (!token.CanBeCanceled)
            {
                return;
            }

            Release();

            // 已取消的令牌会同步执行回调（回调里可能又调 Release），所以先置位再注册。
            _attached = true;
            _registration = token.Register(onCancel);
        }

        /// <summary>释放注册；可重复调用。</summary>
        public void Release()
        {
            if (!_attached)
            {
                return;
            }

            _attached = false;
            CancellationTokenRegistration registration = _registration;
            _registration = default(CancellationTokenRegistration);
            registration.Dispose();
        }
    }
}
