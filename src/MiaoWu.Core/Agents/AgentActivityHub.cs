using System;

namespace MiaoWu.Core.Agents
{
    /// <summary>
    /// 会话事件的旁路观察者：只被告知「发生了什么」，不参与会话订阅计数。
    /// 桌宠、托盘提示这类常驻观察者必须走这条路——如果直接 <see cref="IAgentSession.Subscribe"/>，
    /// 它们的订阅会让 <c>SubscriberCount</c> 永远不为 0，热会话池就再也淘汰不掉旧会话。
    /// </summary>
    public interface IAgentActivitySink
    {
        /// <summary>在会话的发布线程上同步调用；实现方不得阻塞，也不得抛异常。</summary>
        void OnAgentActivity(AgentEvent evt);
    }

    /// <summary>
    /// 旁路事件的中转站：<see cref="AgentSession"/> 每发布一个事件就投一份到这里，
    /// 由宿主（桌宠等）自行过滤。没有任何观察者时只有一次空引用判断。
    /// </summary>
    public sealed class AgentActivityHub : IAgentActivitySink
    {
        /// <summary>收到一条会话事件。观察者异常在这里被吞掉，不影响会话本身。</summary>
        public event Action<AgentEvent> Activity;

        public void OnAgentActivity(AgentEvent evt)
        {
            if (evt == null)
            {
                return;
            }

            Action<AgentEvent> handler = Activity;
            if (handler == null)
            {
                return;
            }

            // 逐个调用：一个观察者崩了不能连累其他观察者与会话循环。
            Delegate[] subscribers = handler.GetInvocationList();
            for (int i = 0; i < subscribers.Length; i++)
            {
                var subscriber = subscribers[i] as Action<AgentEvent>;
                if (subscriber == null)
                {
                    continue;
                }

                try
                {
                    subscriber(evt);
                }
                catch (Exception)
                {
                }
            }
        }
    }
}
