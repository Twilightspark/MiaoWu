using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Abstractions;
using MiaoWu.Core.Agents.Subagents;
using MiaoWu.Core.Agents.Tools;

namespace MiaoWu.Infrastructure.Tools
{
    /// <summary>
    /// 工具调度管线：查表 → 风险分级 → 审批 → 执行 → 审计。
    /// 所有失败都转成结构化结果，不向会话循环抛业务异常。
    /// 同时实现 <see cref="IToolConcurrencyPolicy"/>：会话循环按“这次会不会弹审批”
    /// 决定一个调用能否进并行池，而不是按工具名字一刀切。
    /// </summary>
    public sealed class AgentToolDispatcher : IToolConcurrencyPolicy
    {
        private const int MaxArgumentsAuditLength = 400;
        private const int MaxTargetAuditLength = 300;

        private readonly IToolRegistry _registry;
        private readonly IToolApprovalService _approvals;
        private readonly IToolAuditLog _auditLog;
        private readonly IClock _clock;

        public AgentToolDispatcher(
            IToolRegistry registry,
            IToolApprovalService approvals,
            IToolAuditLog auditLog,
            IClock clock)
        {
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            _approvals = approvals ?? throw new ArgumentNullException(nameof(approvals));
            _auditLog = auditLog ?? NullToolAuditLog.Instance;
            _clock = clock ?? SystemClock.Instance;
        }

        public async Task<ToolExecution> ExecuteAsync(
            ToolCall call,
            ToolContext context,
            CancellationToken cancellationToken)
        {
            var execution = new ToolExecution
            {
                Call = call ?? new ToolCall { Name = string.Empty },
                Risk = ToolRisk.Medium,
                Decision = ToolExecutionDecision.Invalid
            };

            if (call == null || string.IsNullOrWhiteSpace(call.Name))
            {
                execution.Result = ToolResult.Failure(
                    call,
                    ToolResultStatus.InvalidArguments,
                    "missing_tool_name",
                    "模型没有给出工具名。");
                RecordAudit(execution, context, null);
                return execution;
            }

            if (context == null)
            {
                execution.Result = ToolResult.Failure(
                    call,
                    ToolResultStatus.InvalidArguments,
                    "missing_context",
                    "工具执行缺少工作区上下文。");
                return execution;
            }

            IAgentTool tool;
            if (!_registry.TryGet(call.Name, out tool) || tool == null)
            {
                execution.Risk = ToolRisk.Medium;
                execution.Result = ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    "unknown_tool",
                    "未知工具：" + call.Name + "。可用工具：" + DescribeRegisteredTools() + "。");
                RecordAudit(execution, context, null);
                return execution;
            }

            ToolApprovalPreview preview = null;
            try
            {
                execution.Risk = EvaluateRisk(tool, call, context, out string riskReason);
                execution.RiskReason = riskReason;

                if (execution.Risk == ToolRisk.Blocked)
                {
                    execution.Decision = ToolExecutionDecision.Blocked;
                    execution.Result = ToolResult.Failure(
                        call,
                        ToolResultStatus.Blocked,
                        "risk_blocked",
                        string.IsNullOrWhiteSpace(riskReason) ? "该操作被安全策略拦截。" : riskReason);
                    return execution;
                }

                // DSH 的 never 策略：从不询问，需要审批的动作直接放行；
                // 风险分级为 Blocked 的情况在上一段已经返回，不受策略影响。
                //
                // 权限档位在风险分级之后再裁决：完全权限跳过审批；
                // “默认权限”把工作区内的写入（write / edit 的路径沙箱、pwsh 的命令沙箱）
                // 直接放行，只有越界能力（后台任务、沙箱不可用）才按审批策略询问。
                PermissionMode permission = ResolvePermissionMode(context);
                bool confinedToWorkspace = ResolveWorkspaceConfinement(tool, call, context);
                PermissionAccess access = PermissionPolicy.Evaluate(
                    permission,
                    context.ApprovalPolicy,
                    tool.RequiresApproval,
                    execution.Risk,
                    confinedToWorkspace,
                    context.IsDelegatedChild);

                // 需要“无论如何都显式批准”的工具（例如设置写入）独立于权限档位：
                // 即使会话切到完全权限 / never，仍然要求用户批准（已有会话授权时不会重复弹卡）。
                if (access == PermissionAccess.Auto && RequiresExplicitApproval(tool, call, context))
                {
                    access = context.IsDelegatedChild
                        ? PermissionAccess.Deny
                        : PermissionAccess.Ask;
                }

                // 委派子级没有人可以审批：需要审批的动作直接拒绝，既不放行也不弹窗。
                // 这与 Blocked（危险命令黑名单）刻意分开：审计里记 denied + approval_unavailable。
                if (access == PermissionAccess.Deny)
                {
                    execution.Decision = ToolExecutionDecision.Denied;
                    execution.Result = ToolResult.Failure(
                        call,
                        ToolResultStatus.Denied,
                        SubagentErrorCodes.ApprovalUnavailable,
                        "子智能体不能弹审批：这个操作需要人工批准，当前会话没有人可以批准，因此被拒绝。"
                            + "\n[下一步建议] " + SubagentErrorCodes.Guidance(SubagentErrorCodes.ApprovalUnavailable));
                    return execution;
                }

                bool needsApproval = access == PermissionAccess.Ask;
                if (!needsApproval)
                {
                    string suffix = null;
                    if (permission == PermissionMode.FullAccess)
                    {
                        suffix = "权限为“完全权限”，自动放行（危险命令黑名单仍生效）。";
                    }
                    else if (confinedToWorkspace)
                    {
                        suffix = IsCommandTool(tool)
                            ? "命令在受限沙箱内执行（只能写工作区），自动放行。"
                            : "写入限制在工作区内，自动放行（工作区外路径由路径沙箱拒绝）。";
                    }
                    else if (context.ApprovalPolicy == ToolApprovalPolicy.Never)
                    {
                        suffix = "会话审批策略为 never，自动放行。";
                    }

                    if (!string.IsNullOrEmpty(suffix))
                    {
                        execution.RiskReason = string.IsNullOrEmpty(execution.RiskReason)
                            ? suffix
                            : execution.RiskReason + " " + suffix;
                    }
                }

                // 自动放行的写文件 / 命令也必须 Describe：工具的 StateToken 与
                // “审批后文件被外部修改”校验依赖 context.ApprovalPreview；这里只准备状态，不弹审批。
                bool needsPreview = needsApproval || tool.RequiresApproval;
                if (needsPreview)
                {
                    try
                    {
                        preview = tool.Describe(call, context);
                    }
                    catch (ToolArgumentException exception)
                    {
                        execution.Decision = ToolExecutionDecision.Invalid;
                        execution.Result = ToolResult.Failure(
                            call,
                            ToolResultStatus.InvalidArguments,
                            exception.Code,
                            exception.Message);
                        return execution;
                    }
                    catch (ToolPreparationException exception)
                    {
                        execution.Decision = ToolExecutionDecision.Invalid;
                        execution.Result = ToolResult.Failure(
                            call,
                            exception.Status,
                            exception.Code,
                            exception.Message);
                        return execution;
                    }
                    catch (Exception)
                    {
                        // 描述失败不阻断主流程；审批仍会显示工具名与参数摘要。
                        preview = null;
                    }
                }

                if (needsApproval)
                {
                    ApprovalOutcome approval = await RequestApprovalAsync(
                        call,
                        context,
                        tool,
                        execution.Risk,
                        preview,
                        cancellationToken).ConfigureAwait(false);

                    execution.Decision = approval.Decision;

                    if (approval.Result != null)
                    {
                        // 审批被拒绝或取消：不再执行工具。
                        execution.Result = approval.Result;
                        return execution;
                    }
                }
                else
                {
                    execution.Decision = ToolExecutionDecision.Auto;
                }

                // 工具在 Describe 阶段可能记录了读后写校验状态（文件哈希/mtime）。
                context.ApprovalPreview = preview;

                execution.Result = await RunToolAsync(tool, call, context, cancellationToken)
                    .ConfigureAwait(false);
                return execution;
            }
            finally
            {
                if (execution.Result == null)
                {
                    execution.Result = ToolResult.Failure(
                        call,
                        ToolResultStatus.Failed,
                        "tool_crashed",
                        "工具执行中断。");
                }

                RecordAudit(execution, context, preview);
            }
        }

        /// <summary>
        /// 运行时并发裁决：只有“这次调用会不会弹审批”决定独占。风险拦截、未知工具、
        /// 参数 / 沙箱判定异常都按独占处理；自动放行（只读工具、沙箱内命令、
        /// 完全权限档、never 策略）可以进并行池。裁决本身不产生副作用，也不预演 Describe。
        /// </summary>
        public ToolConcurrency Resolve(ToolCall call, ToolContext context)
        {
            if (call == null || string.IsNullOrWhiteSpace(call.Name) || context == null)
            {
                return ToolConcurrency.Exclusive;
            }

            IAgentTool tool;
            if (!_registry.TryGet(call.Name, out tool) || tool == null)
            {
                return ToolConcurrency.Exclusive;
            }

            try
            {
                string reason;
                ToolRisk risk = EvaluateRisk(tool, call, context, out reason);
                if (risk == ToolRisk.Blocked)
                {
                    return ToolConcurrency.Exclusive;
                }

                PermissionAccess access = PermissionPolicy.Evaluate(
                    ResolvePermissionMode(context),
                    context.ApprovalPolicy,
                    tool.RequiresApproval,
                    risk,
                    ResolveWorkspaceConfinement(tool, call, context),
                    context.IsDelegatedChild);

                if (access == PermissionAccess.Auto && RequiresExplicitApproval(tool, call, context))
                {
                    access = context.IsDelegatedChild
                        ? PermissionAccess.Deny
                        : PermissionAccess.Ask;
                }

                return access == PermissionAccess.Ask
                    ? ToolConcurrency.Exclusive
                    : ToolConcurrency.Parallel;
            }
            catch (Exception)
            {
                // 并行只是加速，不是正确性依赖：裁决失败按独占处理。
                return ToolConcurrency.Exclusive;
            }
        }

        /// <summary>
        /// 这次调用是否要求显式批准（不随权限档位放行）。工具自己回答；异常按“不要求”处理，
        /// 因为工具的风险仍然生效，不能因为接口抛错把所有调用都变成审批。
        /// </summary>
        private static bool RequiresExplicitApproval(IAgentTool tool, ToolCall call, ToolContext context)
        {
            var explicitApproval = tool as IToolExplicitApproval;
            if (explicitApproval == null)
            {
                return false;
            }

            try
            {
                return explicitApproval.RequiresExplicitApproval(call, context);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static ToolRisk EvaluateRisk(
            IAgentTool tool,
            ToolCall call,
            ToolContext context,
            out string reason)
        {
            if (tool is IToolRiskEvaluator evaluator)
            {
                ToolRiskAssessment assessment = evaluator.AssessRisk(call, context);
                reason = assessment == null ? string.Empty : assessment.Reason;
                return assessment == null ? tool.Risk : assessment.Risk;
            }

            reason = tool.Risk == ToolRisk.Low ? "只读工具，自动放行。" : string.Empty;
            return tool.Risk;
        }

        /// <summary>
        /// 当前权限档位：优先读会话注入的实时 provider（审批挂起期间切换也能被看到），
        /// 读不到或 provider 抛异常时退回调用开始时的快照。
        /// </summary>
        private static PermissionMode ResolvePermissionMode(ToolContext context)
        {
            if (context == null)
            {
                return PermissionMode.WorkspaceWrite;
            }

            Func<PermissionMode> provider = context.PermissionModeProvider;
            if (provider != null)
            {
                try
                {
                    return PermissionPolicy.Normalize(provider());
                }
                catch (Exception)
                {
                    // 读取失败按快照处理；回调异常不能把权限放大或缩小。
                }
            }

            return PermissionPolicy.Normalize(context.PermissionMode);
        }

        /// <summary>
        /// 这次调用是否一定落在工作区内。命令工具（<c>pwsh</c>）由命令沙箱覆盖、
        /// 文件工具（<c>write</c> / <c>edit</c>）由路径沙箱覆盖，两类都由工具自己声明
        /// （<see cref="IToolSandboxAware"/>）：调度器据此跳过审批，判断失误就等于绕过审批，
        /// 所以异常、缺沙箱、缺上下文一律按“不受限”处理。后台任务与沙箱不可用时仍然逐次审批；
        /// 完全权限档不依赖这条判断，它在 <see cref="PermissionPolicy"/> 里整体放行。
        /// </summary>
        private static bool ResolveWorkspaceConfinement(IAgentTool tool, ToolCall call, ToolContext context)
        {
            var aware = tool as IToolSandboxAware;
            if (aware == null || context == null)
            {
                return false;
            }

            try
            {
                return aware.IsConfinedToWorkspace(call, context);
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>命令工具（pwsh）：权限裁决里的说明文案按“命令沙箱”而不是“路径沙箱”来写。</summary>
        private static bool IsCommandTool(IAgentTool tool)
        {
            return tool != null
                && string.Equals(tool.Name, ToolNames.Pwsh, StringComparison.Ordinal);
        }

        private async Task<ApprovalOutcome> RequestApprovalAsync(
            ToolCall call,
            ToolContext context,
            IAgentTool tool,
            ToolRisk risk,
            ToolApprovalPreview preview,
            CancellationToken cancellationToken)
        {
            var outcome = new ApprovalOutcome { Decision = ToolExecutionDecision.Cancelled };

            if (string.IsNullOrWhiteSpace(context.SessionId))
            {
                outcome.Result = ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    "missing_session",
                    "需要审批的工具必须在会话内执行。");
                return outcome;
            }

            var request = new ToolApprovalRequest
            {
                RequestId = string.IsNullOrWhiteSpace(call.Id)
                    ? Guid.NewGuid().ToString("N")
                    : call.Id,
                SessionId = context.SessionId,
                ToolName = tool.Name,
                ApprovalGroup = (tool as IToolApprovalGroup) == null
                    ? null
                    : ((IToolApprovalGroup)tool).ApprovalGroup,
                Risk = risk,
                Title = preview != null && !string.IsNullOrWhiteSpace(preview.Title)
                    ? preview.Title
                    : "需要审批",
                Target = preview == null ? string.Empty : preview.Target,
                Summary = preview == null ? string.Empty : preview.Summary,
                CanApproveForSession = preview != null && preview.CanApproveForSession,
                CanShowDiff = preview != null && preview.CanShowDiff,
                Diff = preview == null ? null : preview.Diff,
                ScopeKey = preview == null ? null : preview.ScopeKey,
                CreatedAt = _clock.UtcNow
            };

            ToolApprovalResult approval = await _approvals
                .RequestAsync(request, cancellationToken)
                .ConfigureAwait(false);

            if (approval.Status == ToolApprovalStatus.Approved)
            {
                outcome.Decision = approval.ApprovedBySessionGrant
                    || approval.Outcome == ToolApprovalOutcome.ApproveForSession
                    ? ToolExecutionDecision.ApprovedForSession
                    : ToolExecutionDecision.ApprovedOnce;

                return outcome;
            }

            if (approval.Status == ToolApprovalStatus.Denied)
            {
                outcome.Decision = ToolExecutionDecision.Denied;
                string reason = approval.Ticket == null ? null : approval.Ticket.DenyReason;
                string message = string.IsNullOrWhiteSpace(reason)
                    ? "用户拒绝了这次操作。"
                    : "用户拒绝了这次操作： " + reason;

                outcome.Result = ToolResult.Failure(
                    call,
                    ToolResultStatus.Denied,
                    "approval_denied",
                    message);
                return outcome;
            }

            outcome.Decision = ToolExecutionDecision.Cancelled;
            outcome.Result = ToolResult.Failure(
                call,
                ToolResultStatus.Cancelled,
                "approval_cancelled",
                "审批已取消。");
            return outcome;
        }

        private sealed class ApprovalOutcome
        {
            public ToolExecutionDecision Decision { get; set; }

            /// <summary>null 表示审批通过，可以继续执行工具。</summary>
            public ToolResult Result { get; set; }
        }

        private static async Task<ToolResult> RunToolAsync(
            IAgentTool tool,
            ToolCall call,
            ToolContext context,
            CancellationToken cancellationToken)
        {
            var stopwatch = Stopwatch.StartNew();
            ToolResult result;

            try
            {
                result = await tool.ExecuteAsync(call, context, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                result = ToolResult.Failure(
                    call,
                    ToolResultStatus.Cancelled,
                    "cancelled",
                    "操作已取消。");
            }
            catch (Exception exception)
            {
                // 工具内部的 bug 不能把堆栈带到 UI；保留一句可读信息。
                result = ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    "tool_exception",
                    "工具执行失败：" + Shorten(exception.Message, 200));
            }
            finally
            {
                stopwatch.Stop();
            }

            if (result == null)
            {
                result = ToolResult.Failure(
                    call,
                    ToolResultStatus.Failed,
                    "empty_result",
                    "工具没有返回结果。");
            }

            result.DurationMilliseconds = stopwatch.ElapsedMilliseconds;
            if (string.IsNullOrEmpty(result.ToolName))
            {
                result.ToolName = tool.Name;
            }

            if (string.IsNullOrEmpty(result.CallId))
            {
                result.CallId = call.Id;
            }

            if (string.IsNullOrEmpty(result.Summary))
            {
                result.Summary = Shorten(call.ArgumentsJson, 120);
            }

            return result;
        }

        private void RecordAudit(
            ToolExecution execution,
            ToolContext context,
            ToolApprovalPreview preview)
        {
            if (execution == null || execution.Result == null || context == null)
            {
                return;
            }

            string target = preview == null ? null : preview.Target;
            if (string.IsNullOrWhiteSpace(target))
            {
                target = execution.Result.Summary;
            }

            string argumentsSummary = null;
            var redactor = execution.Call == null ? null : FindToolRedactor(execution.Call.Name);
            if (redactor != null)
            {
                try
                {
                    argumentsSummary = redactor.GetAuditArguments(execution.Call, context);
                }
                catch (Exception)
                {
                    argumentsSummary = null;
                }
            }

            if (string.IsNullOrEmpty(argumentsSummary) && execution.Call != null)
            {
                argumentsSummary = execution.Call.ArgumentsJson;
            }

            var entry = new ToolAuditEntry
            {
                Timestamp = _clock.UtcNow,
                SessionId = context.SessionId,
                WorkspaceId = context.WorkspaceId,
                ToolName = execution.Call == null ? null : execution.Call.Name,
                Target = ToolAuditRedaction.RedactOneLine(target, MaxTargetAuditLength),
                ArgumentsSummary = ToolAuditRedaction.RedactOneLine(
                    argumentsSummary,
                    MaxArgumentsAuditLength),
                Risk = execution.Risk,
                Decision = execution.GetAuditDecision(),
                Status = execution.Result.Status,
                DurationMilliseconds = execution.Result.DurationMilliseconds,
                ErrorCode = execution.Result.ErrorCode,
                Truncated = execution.Result.Truncated
            };

            try
            {
                _auditLog.Write(entry);
            }
            catch (Exception)
            {
                // 审计写入失败不能反过来破坏工具执行或会话循环。
            }
        }

        private IToolAuditRedactor FindToolRedactor(string toolName)
        {
            IAgentTool tool;
            if (_registry.TryGet(toolName, out tool))
            {
                return tool as IToolAuditRedactor;
            }

            return null;
        }

        private string DescribeRegisteredTools()
        {
            IReadOnlyList<IAgentTool> tools = _registry.GetAll();
            if (tools == null || tools.Count == 0)
            {
                return "（无）";
            }

            var names = new List<string>(tools.Count);
            for (int i = 0; i < tools.Count; i++)
            {
                names.Add(tools[i].Name);
            }

            return string.Join("、", names);
        }

        private static string Shorten(string text, int maxLength)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            return text.Length <= maxLength ? text : text.Substring(0, maxLength) + "…";
        }
    }
}
