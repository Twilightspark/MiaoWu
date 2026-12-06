using System;

namespace MiaoWu.App.ViewModels
{
    /// <summary>请求打开某个子智能体会话（点通知行行尾的名字、点左栏子行、面包屑返回）。</summary>
    public sealed class SubagentOpenRequestedEventArgs : EventArgs
    {
        public SubagentOpenRequestedEventArgs(string sessionId)
        {
            SessionId = sessionId;
        }

        /// <summary>要打开的会话 id；为空时不做任何事。</summary>
        public string SessionId { get; }
    }
}
