using System;
using MiaoWu.Core.Agents;
using MiaoWu.Core.Agents.Subagents;

namespace MiaoWu.App.Services
{
    /// <summary>子智能体生命周期事件的一次分发（父会话 id + 事件本身）。</summary>
    public sealed class SubagentEventArgs : EventArgs
    {
        public string ParentSessionId { get; set; }

        public AgentEvent Event { get; set; }
    }

    /// <summary>
    /// 把协调器发布的子智能体事件转给 <see cref="AppServices"/> 的公开事件。
    /// 单独一个类型是为了让协调器只依赖 Core 的窄接口，不反向引用组合根。
    /// </summary>
    internal sealed class SubagentEventRelay : ISubagentObserver
    {
        private readonly AppServices _owner;

        public SubagentEventRelay(AppServices owner)
        {
            _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        }

        public void OnSubagentEvent(string parentSessionId, AgentEvent evt)
        {
            if (_owner == null || evt == null)
            {
                return;
            }

            _owner.RaiseSubagentEvent(parentSessionId, evt);
        }
    }
}
