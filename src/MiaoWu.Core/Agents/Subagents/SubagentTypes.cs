using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Agents.Tools;

namespace MiaoWu.Core.Agents.Subagents
{
    /// <summary>子智能体后端。MiaoWu 只有两个本地后端：全新开一个（spawn）与继承已完成轮次（fork）。</summary>
    public enum SubagentMode
    {
        Spawn = 0,
        Fork = 1
    }

    /// <summary>子级结算原因。<c>StopReason</c> 到它的映射见 <see cref="SubagentStopReasonText"/>。</summary>
    public enum SubagentStopReason
    {
        Completed = 0,

        /// <summary>被停止（用户中断 / 关闭会话 / 退出应用）。</summary>
        Aborted = 1,

        /// <summary>用尽输出空间；父级可以再发消息让它继续。</summary>
        MaxTokens = 2,

        /// <summary>拒绝任务（MiaoWu 目前没有前置拒绝路径，留作协议位）。</summary>
        Refusal = 3,

        /// <summary>模型 / 网络 / 存储失败。</summary>
        Error = 4
    }

    /// <summary>
    /// 目录树上的活动状态。注意 <see cref="Inactive"/> 只表示“现在没在跑”，
    /// 不表示完成或成功——完成与否看子会话自己的消息流。
    /// </summary>
    public enum SubagentStatus
    {
        Starting = 0,
        Running = 1,
        Inactive = 2,

        /// <summary>会话文件读不出来 / 记录损坏；行仍然可寻址，工具提示诊断。</summary>
        Unavailable = 3
    }

    /// <summary>一次委派的输入。由工具解析参数后交给协调器，协调器负责校验与补齐。</summary>
    public sealed class SubagentStartRequest
    {
        public string ParentSessionId { get; set; }

        public string ParentWorkspaceId { get; set; }

        /// <summary>可选起始目录；相对路径按父级当前工作目录解析。为空表示继承。</summary>
        public string Cwd { get; set; }

        /// <summary>3–5 个词的展示标签（工具参数 description）。</summary>
        public string Label { get; set; }

        /// <summary>可选名字；省略时取第一个空闲 <c>agent-N</c>。</summary>
        public string Name { get; set; }

        public SubagentMode Mode { get; set; }

        /// <summary>完整任务正文（工具参数 prompt）；协调器负责追加「返回指导」。</summary>
        public string Prompt { get; set; }

        public SubagentStartOptions Options { get; set; }
    }

    /// <summary>委派时的组装覆盖项。为空字段一律继承父级。</summary>
    public sealed class SubagentStartOptions
    {
        public string ProviderId { get; set; }

        public string ModelId { get; set; }

        public string ReasoningEffort { get; set; }

        /// <summary>调用时已经读过的深度上限（0 表示禁止委派）。</summary>
        public int MaxDepth { get; set; }
    }

    /// <summary>一次已发布的委派。返回即表示子级已经接受任务、句柄可取消。</summary>
    public sealed class SubagentActivation
    {
        public string ChildSessionId { get; set; }

        /// <summary>单段名字（<c>reviewer</c>）；完整路径见 <see cref="FullPath"/>。</summary>
        public string Name { get; set; }

        /// <summary>从根起的完整路径（<c>reviewer/checker</c>）；直接子级就是一个名字。</summary>
        public string FullPath { get; set; }

        public string RunId { get; set; }

        public int Depth { get; set; }

        /// <summary>结算后完成；不因失败而 fault（与 <see cref="AgentRun.Completion"/> 一致）。</summary>
        public Task<SubagentResult> Result { get; set; }
    }

    /// <summary>一次委派的结算结果。父级只看到这里的内容，看不到子级的记录。</summary>
    public sealed class SubagentResult
    {
        public string ChildSessionId { get; set; }

        public string Name { get; set; }

        /// <summary>子级最后一条非空助手文本；没有正文时为空串（失败时也可能是部分输出）。</summary>
        public string OutputText { get; set; }

        public SubagentStopReason StopReason { get; set; }

        /// <summary>非 Completed 时给父级看的短诊断；不含工具输入、文件内容与密钥。</summary>
        public string Diagnostic { get; set; }

        /// <summary>子级结算前最后一个动作是否是给父级发消息（完成通知据此省略收尾消息）。</summary>
        public bool MessagedParent { get; set; }
    }

    /// <summary><c>list_agents</c> 的一行；<see cref="Name"/> 是相对树根的完整路径。</summary>
    public sealed class SubagentMember
    {
        public string SessionId { get; set; }

        /// <summary>完整路径名；根是 <c>lead</c>。</summary>
        public string Name { get; set; }

        /// <summary>单段名字。</summary>
        public string ShortName { get; set; }

        public string Label { get; set; }

        public SubagentStatus Status { get; set; }

        public int Depth { get; set; }

        /// <summary>直接父级会话 id；根为空。</summary>
        public string ParentSessionId { get; set; }

        /// <summary>目录读不出来时的诊断：unsupported / corrupt / unavailable。</summary>
        public string Diagnostic { get; set; }

        public bool IsRoot { get; set; }
    }

    /// <summary>
    /// 会话的委派身份：根是 <c>lead</c>（Depth 0、ParentName 为空），
    /// 子级带父名与根名。冷恢复时由 descriptor 重建。
    /// </summary>
    public sealed class SubagentIdentity
    {
        /// <summary>本会话的 id（工具用它绑定调用者）。</summary>
        public string SessionId { get; set; }

        /// <summary>本会话的单段名字；根固定 <c>lead</c>。</summary>
        public string Name { get; set; }

        /// <summary>从根起的完整路径：根是 <c>lead</c>，子级是 <c>lead 之下</c> 的斜杠路径。</summary>
        public string FullPath { get; set; }

        public int Depth { get; set; }

        /// <summary>子级才有：直接父级的单段名字。</summary>
        public string ParentName { get; set; }

        /// <summary>树根的单段名字；根自己就是 <c>lead</c>。</summary>
        public string RootName { get; set; }

        public string RootSessionId { get; set; }

        /// <summary>根身份（<c>lead</c>，深度 0）。</summary>
        public static SubagentIdentity CreateRoot(string rootSessionId)
        {
            return new SubagentIdentity
            {
                SessionId = rootSessionId,
                Name = SubagentNames.Root,
                FullPath = SubagentNames.Root,
                Depth = 0,
                ParentName = null,
                RootName = SubagentNames.Root,
                RootSessionId = rootSessionId
            };
        }

        public SubagentIdentity Clone()
        {
            return new SubagentIdentity
            {
                SessionId = SessionId,
                Name = Name,
                FullPath = FullPath,
                Depth = Depth,
                ParentName = ParentName,
                RootName = RootName,
                RootSessionId = RootSessionId
            };
        }
    }

    /// <summary>树内在线数变化（UI 用，避免每次刷新都读盘）。</summary>
    public sealed class SubagentTreeChangedEventArgs : EventArgs
    {
        public string RootSessionId { get; set; }

        public int Running { get; set; }

        public int Total { get; set; }
    }

    /// <summary>
    /// 委派相关的可预期失败。工具层把它转成 <c>isError</c> 工具结果，不抛给循环。
    /// </summary>
    public sealed class SubagentException : Exception
    {
        public SubagentException(string code, string message)
            : base(message)
        {
            Code = code ?? SubagentErrorCodes.StartFailed;
        }

        /// <summary>稳定错误码，见 <see cref="SubagentErrorCodes"/>。</summary>
        public string Code { get; private set; }
    }

    /// <summary>子智能体错误码。工具结果的 <c>ErrorCode</c> 直接用它。</summary>
    public static class SubagentErrorCodes
    {
        public const string Disabled = "subagent_disabled";
        public const string DepthExceeded = "subagent_depth_exceeded";
        public const string CapacityExceeded = "subagent_capacity_exceeded";
        public const string DuplicateName = "duplicate_agent_name";
        public const string InvalidName = "invalid_agent_name";
        public const string NameNotFound = "agent_name_not_found";
        public const string NotResumable = "not_resumable";
        public const string Unauthorized = "unauthorized";
        public const string ApprovalUnavailable = "approval_unavailable";
        public const string ProviderUnavailable = "provider_unavailable";
        public const string PromptTooLong = "subagent_prompt_too_long";
        public const string StartFailed = "start_failed";

        /// <summary>给模型的下一步建议：错误码 → 一句可执行的话。</summary>
        public static string Guidance(string code)
        {
            switch (code)
            {
                case Disabled:
                    return "不要重试；这个任务由你自己完成。";
                case DepthExceeded:
                    return "你已经不能再委派；直接完成工作。";
                case CapacityExceeded:
                    return "等一个子智能体结束（它的完成通知会叫醒你），或直接用现有成员继续。";
                case DuplicateName:
                case InvalidName:
                    return "换一个名字（小写字母、数字、连字符，字母开头），或省略 name 用默认。";
                case NameNotFound:
                    return "先用 list_agents 看协作者的名字，再按名字或会话 id 发送。";
                case Unauthorized:
                    return "只能操作自己的后代；不要重试同一个目标。";
                case PromptTooLong:
                    return "把任务正文缩短到上限以内（只放必要信息与相关路径）。";
                case ApprovalUnavailable:
                    return "子智能体不能弹审批：改用只读路径，或在回答里说明这个限制。";
                case NotResumable:
                    return "这个子会话无法恢复；重新委派一次。";
                default:
                    return "不要原样重试；换个做法，或直接自己完成。";
            }
        }
    }
}
