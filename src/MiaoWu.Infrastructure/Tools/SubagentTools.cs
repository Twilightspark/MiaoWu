using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Agents.Subagents;
using MiaoWu.Core.Agents.Tools;

namespace MiaoWu.Infrastructure.Tools
{
    /// <summary>
    /// <c>subagent</c>：把一个自足任务委派给子智能体，立即返回它的名字，不等待结果。
    /// 工具本身不改文件、不读文件，所以风险只到 Medium 且不需要审批——子级自己的写操作
    /// 各自走审批裁决（子级需要审批的动作会被直接拒绝，见 <c>PermissionAccess.Deny</c>）。
    /// </summary>
    public sealed class SubagentTool : IAgentTool, IToolAuditRedactor
    {
        private const int MaxLabelLength = 200;
        private const int MaxNameLength = SubagentNames.MaxLength + 8;
        private const int MaxCwdLength = 1024;
        private const int MaxAuditPromptLength = 80;

        private readonly SubagentMode _mode;

        public SubagentTool()
            : this(SubagentMode.Spawn)
        {
        }

        public SubagentTool(SubagentMode mode)
        {
            _mode = mode;
        }

        public string Name
        {
            get { return _mode == SubagentMode.Fork ? ToolNames.SubagentFork : ToolNames.Subagent; }
        }

        public string Description
        {
            get
            {
                if (_mode == SubagentMode.Fork)
                {
                    return "把一个任务委派给继承本会话已完成后轮次的子智能体（它看不到正在进行的这一轮）。"
                        + "当子任务要接着本会话的上下文做——后续分析、复查、延展——而又不想让这些工作占用"
                        + "本会话的上下文时用它。你只会收到它的结果，不会收到它的中间步骤。"
                        + "这个工具启动一个受管理的子智能体并立即返回它的名字。如果它结束时你还在线，"
                        + "运行时会自动投递完成通知，通知包含最终回答（除非它在结束前刚给你发过消息）。"
                        + "用 send_message 在它运行中引导它，或用 list_agents 查看协作者。";
                }

                return "把一个自足的任务委派给子智能体（一个在自己的上下文里干活的独立智能体），"
                    + "用来卸载聚焦、独立的工作——调研、限定范围的实现、一段分析——不占用本会话的上下文。"
                    + "子智能体只回传结果，不回传中间步骤。这个工具启动一个受管理的子智能体并立即返回它的名字。"
                    + "如果它结束时你还在线，运行时会自动投递完成通知，通知包含最终回答（除非它在结束前"
                    + "刚给你发过消息）。用 send_message 在它运行中引导它，或在它结束后继续它的对话。";
            }
        }

        public ToolRisk Risk
        {
            get { return ToolRisk.Medium; }
        }

        public bool RequiresApproval
        {
            get { return false; }
        }

        public ToolApprovalPreview Describe(ToolCall call, ToolContext context)
        {
            return null;
        }

        public async Task<ToolResult> ExecuteAsync(
            ToolCall call,
            ToolContext context,
            CancellationToken cancellationToken)
        {
            ISubagentDelegation delegation = context == null ? null : context.Subagents;
            if (delegation == null)
            {
                return ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    SubagentErrorCodes.Disabled,
                    "本版本没有子智能体委派通道（宿主未注入协调器）。"
                        + "\n[下一步建议] " + SubagentErrorCodes.Guidance(SubagentErrorCodes.Disabled));
            }

            if (!delegation.Enabled)
            {
                return ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    SubagentErrorCodes.Disabled,
                    "子智能体已在设置里关闭。"
                        + "\n[下一步建议] " + SubagentErrorCodes.Guidance(SubagentErrorCodes.Disabled));
            }

            try
            {
                ToolArguments arguments = ToolArguments.Parse(call == null ? null : call.ArgumentsJson);
                int maxPrompt = delegation.MaxPromptChars > 0 ? delegation.MaxPromptChars : 20000;
                string prompt = arguments.GetRequiredString("prompt", maxPrompt);
                string label = arguments.GetRequiredString("description", MaxLabelLength);
                string name = arguments.GetOptionalString("name", null, MaxNameLength);
                string cwd = arguments.GetOptionalString("cwd", null, MaxCwdLength);

                var request = new SubagentStartRequest
                {
                    ParentSessionId = delegation.CallerSessionId,
                    Label = label,
                    Name = string.IsNullOrWhiteSpace(name) ? null : name.Trim(),
                    Mode = _mode,
                    Prompt = prompt,
                    Cwd = string.IsNullOrWhiteSpace(cwd) ? null : cwd.Trim()
                };

                SubagentActivation activation = await delegation
                    .StartAsync(request, cancellationToken)
                    .ConfigureAwait(false);

                if (activation == null || string.IsNullOrWhiteSpace(activation.Name))
                {
                    return ToolResult.Failure(
                        call,
                        ToolResultStatus.Failed,
                        SubagentErrorCodes.StartFailed,
                        "委派没有返回子智能体名字。");
                }

                return ToolResult.Success(
                    call,
                    "started subagent " + activation.Name,
                    "启动子智能体 " + activation.Name,
                    false,
                    false);
            }
            catch (SubagentException exception)
            {
                return Failure(call, exception.Code, exception.Message);
            }
            catch (ToolArgumentException exception)
            {
                return ToolResultFactory.InvalidArguments(call, exception);
            }
            catch (OperationCanceledException)
            {
                return ToolResult.Failure(
                    call,
                    ToolResultStatus.Cancelled,
                    "cancelled",
                    "委派已取消。");
            }
            catch (Exception exception)
            {
                return ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    SubagentErrorCodes.StartFailed,
                    "启动子智能体失败：" + Shorten(exception.Message, 200));
            }
        }

        /// <summary>审计只留 name / label 与任务正文长度和前 80 字，绝不写整段任务。</summary>
        public string GetAuditArguments(ToolCall call, ToolContext context)
        {
            try
            {
                ToolArguments arguments = ToolArguments.Parse(call == null ? null : call.ArgumentsJson);
                string prompt = arguments.GetOptionalString("prompt", string.Empty, int.MaxValue);
                var builder = new StringBuilder();
                builder.Append("prompt=");
                builder.Append((prompt ?? string.Empty).Length.ToString(CultureInfo.InvariantCulture));
                builder.Append(" 字符");
                if (arguments.Has("name"))
                {
                    builder.Append("；name=");
                    builder.Append(arguments.GetOptionalString("name", "?", MaxNameLength));
                }

                if (arguments.Has("description"))
                {
                    builder.Append("；description=");
                    builder.Append(Shorten(
                        arguments.GetOptionalString("description", string.Empty, MaxLabelLength),
                        MaxAuditPromptLength));
                }

                if (arguments.Has("cwd"))
                {
                    builder.Append("；cwd=");
                    builder.Append(arguments.GetOptionalString("cwd", "?", MaxCwdLength));
                }

                return builder.ToString();
            }
            catch (Exception)
            {
                return _mode == SubagentMode.Fork ? ToolNames.SubagentFork : ToolNames.Subagent;
            }
        }

        internal static ToolResult Failure(ToolCall call, string errorCode, string message)
        {
            return ToolResult.Failure(
                call,
                ToolResultStatus.Failed,
                errorCode,
                message + "\n[下一步建议] " + SubagentErrorCodes.Guidance(errorCode));
        }

        private static string Shorten(string text, int maxLength)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= maxLength)
            {
                return text ?? string.Empty;
            }

            return text.Substring(0, maxLength) + "…";
        }
    }

    /// <summary>
    /// <c>send_message</c>：给树内成员发一条消息。运行中在下一步收到（Steer），
    /// 空闲则开一轮；只恢复目标，创建祖先保持离线。**不返回回复**。
    /// </summary>
    public sealed class SendMessageTool : IAgentTool, IToolAuditRedactor
    {
        private const int MaxAgentLength = 128;
        private const int MaxMessageLength = 20000;

        public string Name
        {
            get { return ToolNames.SendMessage; }
        }

        public string Description
        {
            get
            {
                return "给同一棵协作树里的另一个智能体发一条消息。目标可以是名字（含斜杠路径）或会话 id。"
                    + "它正在运行时会在下一步收到这条消息，空闲时会开一轮新对话。它没有自动回信："
                    + "要拿它的结果，要么让它做完整的事并等完成通知，要么用 list_agents 查状态。";
            }
        }

        public ToolRisk Risk
        {
            get { return ToolRisk.Low; }
        }

        public bool RequiresApproval
        {
            get { return false; }
        }

        public ToolApprovalPreview Describe(ToolCall call, ToolContext context)
        {
            return null;
        }

        public async Task<ToolResult> ExecuteAsync(
            ToolCall call,
            ToolContext context,
            CancellationToken cancellationToken)
        {
            ISubagentDelegation delegation = context == null ? null : context.Subagents;
            if (delegation == null || !delegation.Enabled)
            {
                return ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    SubagentErrorCodes.Disabled,
                    "子智能体已在设置里关闭或本版本没有委派通道。");
            }

            try
            {
                ToolArguments arguments = ToolArguments.Parse(call == null ? null : call.ArgumentsJson);
                string target = arguments.GetRequiredString("agent", MaxAgentLength);
                string message = arguments.GetRequiredString("message", MaxMessageLength);

                string sessionId = await delegation
                    .SendMessageAsync(target, message, cancellationToken)
                    .ConfigureAwait(false);

                return ToolResult.Success(
                    call,
                    "message delivered to agent " + target,
                    "给 " + target + " 发消息",
                    false,
                    false);
            }
            catch (SubagentException exception)
            {
                return SubagentTool.Failure(call, exception.Code, exception.Message);
            }
            catch (ToolArgumentException exception)
            {
                return ToolResultFactory.InvalidArguments(call, exception);
            }
            catch (Exception exception)
            {
                return ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    SubagentErrorCodes.StartFailed,
                    "发送消息失败：" + Shorten(exception.Message, 200));
            }
        }

        public string GetAuditArguments(ToolCall call, ToolContext context)
        {
            try
            {
                ToolArguments arguments = ToolArguments.Parse(call == null ? null : call.ArgumentsJson);
                string text = arguments.GetOptionalString("message", string.Empty, int.MaxValue);
                return "agent=" + arguments.GetOptionalString("agent", "?", MaxAgentLength)
                    + "；message=" + (text ?? string.Empty).Length.ToString(CultureInfo.InvariantCulture)
                    + " 字符";
            }
            catch (Exception)
            {
                return ToolNames.SendMessage;
            }
        }

        private static string Shorten(string text, int maxLength)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= maxLength)
            {
                return text ?? string.Empty;
            }

            return text.Substring(0, maxLength) + "…";
        }
    }

    /// <summary>
    /// <c>interrupt_agent</c>：中断一个成员的当前轮次。只停这一轮，排队消息与后代保留；
    /// 已结束的目标是成功的空操作；self / 兄弟 / 过期目标报 unauthorized。
    /// </summary>
    public sealed class InterruptAgentTool : IAgentTool
    {
        private const int MaxAgentLength = 128;

        public string Name
        {
            get { return ToolNames.InterruptAgent; }
        }

        public string Description
        {
            get
            {
                return "中断同一棵协作树里某个成员正在进行的这一轮。只停这一轮：它排队的消息、"
                    + "它自己的子智能体都保留，之后仍可以用 send_message 继续它。只能中断自己的后代。";
            }
        }

        public ToolRisk Risk
        {
            get { return ToolRisk.Low; }
        }

        public bool RequiresApproval
        {
            get { return false; }
        }

        public ToolApprovalPreview Describe(ToolCall call, ToolContext context)
        {
            return null;
        }

        public Task<ToolResult> ExecuteAsync(
            ToolCall call,
            ToolContext context,
            CancellationToken cancellationToken)
        {
            ISubagentDelegation delegation = context == null ? null : context.Subagents;
            if (delegation == null || !delegation.Enabled)
            {
                return Task.FromResult(ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    SubagentErrorCodes.Disabled,
                    "子智能体已在设置里关闭或本版本没有委派通道。"));
            }

            try
            {
                ToolArguments arguments = ToolArguments.Parse(call == null ? null : call.ArgumentsJson);
                string target = arguments.GetRequiredString("agent", MaxAgentLength);
                delegation.Interrupt(target);
                return Task.FromResult(ToolResult.Success(
                    call,
                    "interrupt requested for agent " + target,
                    "中断 " + target,
                    false,
                    false));
            }
            catch (SubagentException exception)
            {
                return Task.FromResult(SubagentTool.Failure(call, exception.Code, exception.Message));
            }
            catch (ToolArgumentException exception)
            {
                return Task.FromResult(ToolResultFactory.InvalidArguments(call, exception));
            }
            catch (Exception exception)
            {
                return Task.FromResult(ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    SubagentErrorCodes.StartFailed,
                    "中断失败：" + Shorten(exception.Message, 200)));
            }
        }

        private static string Shorten(string text, int maxLength)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= maxLength)
            {
                return text ?? string.Empty;
            }

            return text.Substring(0, maxLength) + "…";
        }
    }

    /// <summary>
    /// <c>list_agents</c>：列出调用者所在树的成员。顺序稳定（先序，根在最前），
    /// 每行 <c>&lt;name&gt; [&lt;status&gt;] — &lt;label&gt;</c>；不返回正文。
    /// </summary>
    public sealed class ListAgentsTool : IAgentTool
    {
        public string Name
        {
            get { return ToolNames.ListAgents; }
        }

        public string Description
        {
            get
            {
                return "列出本协作树的全部成员（含根），每行是「名字 [状态] — 描述」。"
                    + "状态 running 表示正在跑，inactive 只表示现在没在跑（不代表完成或成功）。"
                    + "用它确认协作者的名字，再决定给谁 send_message。";
            }
        }

        public ToolRisk Risk
        {
            get { return ToolRisk.Low; }
        }

        public bool RequiresApproval
        {
            get { return false; }
        }

        public ToolApprovalPreview Describe(ToolCall call, ToolContext context)
        {
            return null;
        }

        public async Task<ToolResult> ExecuteAsync(
            ToolCall call,
            ToolContext context,
            CancellationToken cancellationToken)
        {
            ISubagentDelegation delegation = context == null ? null : context.Subagents;
            if (delegation == null || !delegation.Enabled)
            {
                return ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    SubagentErrorCodes.Disabled,
                    "子智能体已在设置里关闭或本版本没有委派通道。");
            }

            try
            {
                IReadOnlyList<SubagentMember> members = await delegation
                    .ListAsync(cancellationToken)
                    .ConfigureAwait(false);

                var builder = new StringBuilder();
                if (members != null)
                {
                    foreach (SubagentMember member in members)
                    {
                        if (member == null)
                        {
                            continue;
                        }

                        if (builder.Length > 0)
                        {
                            builder.Append('\n');
                        }

                        builder.Append(string.IsNullOrWhiteSpace(member.Name) ? "?" : member.Name);
                        builder.Append(" [");
                        builder.Append(SubagentStatusText.Display(member.Status));
                        builder.Append("] — ");
                        builder.Append(string.IsNullOrWhiteSpace(member.Label)
                            ? (member.IsRoot ? "根智能体" : string.Empty)
                            : member.Label);

                        if (!string.IsNullOrWhiteSpace(member.Diagnostic))
                        {
                            builder.Append("（").Append(member.Diagnostic).Append("）");
                        }
                    }
                }

                if (builder.Length == 0)
                {
                    return ToolResult.Success(call, "当前协作树里没有成员。", "无成员", false, false);
                }

                return ToolResult.Success(
                    call,
                    builder.ToString(),
                    "列出 " + (members == null ? 0 : members.Count) + " 个成员",
                    false,
                    false);
            }
            catch (SubagentException exception)
            {
                return SubagentTool.Failure(call, exception.Code, exception.Message);
            }
            catch (Exception exception)
            {
                return ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    SubagentErrorCodes.StartFailed,
                    "列出成员失败：" + exception.Message);
            }
        }
    }
}
