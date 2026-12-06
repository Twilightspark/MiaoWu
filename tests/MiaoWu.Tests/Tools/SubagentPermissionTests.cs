using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Abstractions;
using MiaoWu.Core.Agents.Subagents;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Infrastructure.Tools;
using Xunit;

namespace MiaoWu.Tests.Tools
{
    /// <summary>
    /// 委派子级的权限裁决（docs/07 §6.8、§10.1、§12.1）：
    /// 子级没有人可以审批，所以「本来该问人」的动作直接 <c>Deny</c>（<c>approval_unavailable</c>），
    /// 既不放行也不弹审批；完全权限 / never / 沙箱覆盖这三条放行路径父子一致。
    /// </summary>
    public sealed class SubagentPermissionTests
    {
        [Theory]
        // 唯一的分歧点：本来该问人的动作，子级没有人可问 → 拒绝。
        [InlineData(PermissionMode.WorkspaceWrite, ToolApprovalPolicy.Ask, true, ToolRisk.High, false, true, PermissionAccess.Deny)]
        [InlineData(PermissionMode.WorkspaceWrite, ToolApprovalPolicy.Ask, true, ToolRisk.High, false, false, PermissionAccess.Ask)]
        // 三条放行路径父子完全一致。
        [InlineData(PermissionMode.FullAccess, ToolApprovalPolicy.Ask, true, ToolRisk.High, false, true, PermissionAccess.Auto)]
        [InlineData(PermissionMode.WorkspaceWrite, ToolApprovalPolicy.Never, true, ToolRisk.High, false, true, PermissionAccess.Auto)]
        [InlineData(PermissionMode.WorkspaceWrite, ToolApprovalPolicy.Ask, true, ToolRisk.High, true, true, PermissionAccess.Auto)]
        // 工具自己声明「不需要审批 + 风险不高」也是自动放行，与父级同档。
        [InlineData(PermissionMode.WorkspaceWrite, ToolApprovalPolicy.Ask, false, ToolRisk.Medium, false, true, PermissionAccess.Auto)]
        [InlineData(PermissionMode.WorkspaceWrite, ToolApprovalPolicy.Ask, false, ToolRisk.Low, false, true, PermissionAccess.Auto)]
        // 但声明不需要审批不能绕过 High 风险（否则工具可以自己降级）。
        [InlineData(PermissionMode.WorkspaceWrite, ToolApprovalPolicy.Ask, false, ToolRisk.High, false, true, PermissionAccess.Deny)]
        public void EvaluateDeniesOnlyWhenDelegatedChildWouldNeedApproval(
            PermissionMode mode,
            ToolApprovalPolicy policy,
            bool requiresApproval,
            ToolRisk risk,
            bool confinedToWorkspace,
            bool delegated,
            PermissionAccess expected)
        {
            PermissionAccess actual = PermissionPolicy.Evaluate(
                mode,
                policy,
                requiresApproval,
                risk,
                confinedToWorkspace,
                delegated);

            Assert.True(
                actual == expected,
                "档位 " + mode + "、策略 " + policy + "、需审批 " + requiresApproval
                    + "、风险 " + risk + "、沙箱 " + confinedToWorkspace + "、委派 " + delegated
                    + " 的裁决应为 " + expected + "，实际 " + actual + "。");
        }

        [Fact]
        public void EvaluateKeepsLegacySignatureBehaviour()
        {
            // 不传 delegated 的旧调用点必须完全不变（默认 false → Ask）。
            Assert.Equal(
                PermissionAccess.Ask,
                PermissionPolicy.Evaluate(
                    PermissionMode.WorkspaceWrite,
                    ToolApprovalPolicy.Ask,
                    true,
                    ToolRisk.High));
        }

        [Fact]
        public void DelegatedChildIsDeniedWithoutTouchingApprovalService()
        {
            var tool = new FakeTool("write", ToolRisk.High, true);
            var approvals = new CountingApprovalService();
            var audit = new CapturingAuditLog();
            var dispatcher = new AgentToolDispatcher(
                Registry(tool),
                approvals,
                audit,
                new FakeClock());

            ToolContext context = Context("s_child");
            context.IsDelegatedChild = true;

            ToolExecution execution = dispatcher
                .ExecuteAsync(Call("write"), context, CancellationToken.None)
                .GetAwaiter()
                .GetResult();

            Assert.Equal(ToolExecutionDecision.Denied, execution.Decision);
            Assert.Equal(ToolResultStatus.Denied, execution.Result.Status);
            Assert.Equal(SubagentErrorCodes.ApprovalUnavailable, execution.Result.ErrorCode);
            Assert.Contains("子智能体不能弹审批", execution.Result.Content);
            Assert.Contains("[下一步建议]", execution.Result.Content);

            // 核心断言：子级根本不该问人，审批服务一次都不许被调用，工具也不许执行。
            Assert.Equal(0, approvals.RequestCount);
            Assert.Equal(0, tool.ExecuteCount);

            // 审计记 denied + approval_unavailable，不是 blocked（那是危险命令）。
            ToolAuditEntry entry = Assert.Single(audit.Entries);
            Assert.Equal("denied", entry.Decision);
            Assert.Equal(ToolResultStatus.Denied, entry.Status);
            Assert.Equal(SubagentErrorCodes.ApprovalUnavailable, entry.ErrorCode);
        }

        [Fact]
        public void SameToolStillAsksOnceForNonDelegatedSession()
        {
            var tool = new FakeTool("write", ToolRisk.High, true);
            var approvals = new CountingApprovalService();
            var dispatcher = new AgentToolDispatcher(
                Registry(tool),
                approvals,
                new CapturingAuditLog(),
                new FakeClock());

            ToolContext context = Context("s_parent");
            context.IsDelegatedChild = false;

            ToolExecution execution = dispatcher
                .ExecuteAsync(Call("write"), context, CancellationToken.None)
                .GetAwaiter()
                .GetResult();

            Assert.Equal(1, approvals.RequestCount);
            Assert.Equal(ToolExecutionDecision.ApprovedOnce, execution.Decision);
            Assert.True(execution.Result.IsSuccess, "审批通过后工具应正常执行。");
            Assert.Equal(1, tool.ExecuteCount);
        }

        [Fact]
        public void DelegatedChildInheritsFullAccess()
        {
            var tool = new FakeTool("write", ToolRisk.High, true);
            var approvals = new CountingApprovalService();
            var dispatcher = new AgentToolDispatcher(
                Registry(tool),
                approvals,
                new CapturingAuditLog(),
                new FakeClock());

            ToolContext context = Context("s_child");
            context.IsDelegatedChild = true;
            context.PermissionMode = PermissionMode.FullAccess;

            ToolExecution execution = dispatcher
                .ExecuteAsync(Call("write"), context, CancellationToken.None)
                .GetAwaiter()
                .GetResult();

            Assert.Equal(ToolExecutionDecision.Auto, execution.Decision);
            Assert.True(execution.Result.IsSuccess, "完全权限下的子级应自动放行，不降级成拒绝。");
            Assert.Equal(0, approvals.RequestCount);
            Assert.Equal(1, tool.ExecuteCount);
        }

        [Fact]
        public void DelegatedChildInheritsSandboxConfinement()
        {
            var tool = new FakeTool("pwsh", ToolRisk.High, true) { Confined = true };
            var approvals = new CountingApprovalService();
            var dispatcher = new AgentToolDispatcher(
                Registry(tool),
                approvals,
                new CapturingAuditLog(),
                new FakeClock());

            ToolContext context = Context("s_child");
            context.IsDelegatedChild = true;

            ToolExecution execution = dispatcher
                .ExecuteAsync(Call("pwsh"), context, CancellationToken.None)
                .GetAwaiter()
                .GetResult();

            Assert.Equal(ToolExecutionDecision.Auto, execution.Decision);
            Assert.Equal(0, approvals.RequestCount);
            Assert.Equal(1, tool.ExecuteCount);
        }

        [Fact]
        public void BlockedRiskStillBlocksDelegatedChild()
        {
            var tool = new BlockingTool("pwsh");
            var approvals = new CountingApprovalService();
            var dispatcher = new AgentToolDispatcher(
                Registry(tool),
                approvals,
                new CapturingAuditLog(),
                new FakeClock());

            ToolContext context = Context("s_child");
            context.IsDelegatedChild = true;
            // 即使父级是完全权限，危险命令黑名单也不会因为「是子级」而放行。
            context.PermissionMode = PermissionMode.FullAccess;

            ToolExecution execution = dispatcher
                .ExecuteAsync(Call("pwsh"), context, CancellationToken.None)
                .GetAwaiter()
                .GetResult();

            Assert.Equal(ToolExecutionDecision.Blocked, execution.Decision);
            Assert.Equal(ToolResultStatus.Blocked, execution.Result.Status);
            Assert.Equal("risk_blocked", execution.Result.ErrorCode);
            Assert.Equal(0, approvals.RequestCount);
            Assert.Equal(0, tool.ExecuteCount);
        }

        [Fact]
        public void DelegatedChildRunsMediumToolThatDoesNotNeedApproval()
        {
            // subagent / send_message / list_agents 这类 Medium 但不需要审批的工具，
            // 子级（比如下级再委派被深度拒绝前的 list_agents）仍要能执行。
            var tool = new FakeTool("list_agents", ToolRisk.Medium, false);
            var approvals = new CountingApprovalService();
            var dispatcher = new AgentToolDispatcher(
                Registry(tool),
                approvals,
                new CapturingAuditLog(),
                new FakeClock());

            ToolContext context = Context("s_child");
            context.IsDelegatedChild = true;

            ToolExecution execution = dispatcher
                .ExecuteAsync(Call("list_agents"), context, CancellationToken.None)
                .GetAwaiter()
                .GetResult();

            Assert.Equal(ToolExecutionDecision.Auto, execution.Decision);
            Assert.True(execution.Result.IsSuccess);
            Assert.Equal(0, approvals.RequestCount);
        }

        private static ToolRegistry Registry(IAgentTool tool)
        {
            var registry = new ToolRegistry();
            registry.Register(tool);
            return registry;
        }

        private static ToolCall Call(string name)
        {
            return new ToolCall { Id = "call-1", Name = name, ArgumentsJson = "{}" };
        }

        private static ToolContext Context(string sessionId)
        {
            return new ToolContext
            {
                SessionId = sessionId,
                WorkspaceId = "w1",
                WorkspaceRoot = @"C:\Work\Project",
                CallId = "call-1",
                Now = new DateTimeOffset(2026, 12, 6, 4, 0, 0, TimeSpan.Zero)
            };
        }

        private sealed class FakeTool : IAgentTool, IToolSandboxAware
        {
            public FakeTool(string name, ToolRisk risk, bool requiresApproval)
            {
                Name = name;
                Risk = risk;
                RequiresApproval = requiresApproval;
            }

            public string Name { get; }

            public string Description
            {
                get { return "fake"; }
            }

            public ToolRisk Risk { get; }

            public bool RequiresApproval { get; }

            /// <summary>模拟「这次调用被沙箱覆盖」（write / edit / pwsh 的自动放行分支）。</summary>
            public bool Confined { get; set; }

            public int ExecuteCount { get; private set; }

            public bool IsConfinedToWorkspace(ToolCall call, ToolContext context)
            {
                return Confined;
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
                ExecuteCount++;
                return Task.FromResult(ToolResult.Success(call, "ok", "fake", false, false));
            }
        }

        private sealed class BlockingTool : IAgentTool, IToolRiskEvaluator
        {
            public BlockingTool(string name)
            {
                Name = name;
            }

            public string Name { get; }

            public string Description
            {
                get { return "blocking"; }
            }

            public ToolRisk Risk
            {
                get { return ToolRisk.Low; }
            }

            public bool RequiresApproval
            {
                get { return false; }
            }

            public int ExecuteCount { get; private set; }

            public ToolApprovalPreview Describe(ToolCall call, ToolContext context)
            {
                return null;
            }

            public ToolRiskAssessment AssessRisk(ToolCall call, ToolContext context)
            {
                return new ToolRiskAssessment(ToolRisk.Blocked, "命中危险命令黑名单：format");
            }

            public Task<ToolResult> ExecuteAsync(
                ToolCall call,
                ToolContext context,
                CancellationToken cancellationToken)
            {
                ExecuteCount++;
                return Task.FromResult(ToolResult.Success(call, "should not run", "x", false, false));
            }
        }

        /// <summary>
        /// 计数审批服务：只关心「被调用了几次」。委派子级的裁决不允许走到这里，
        /// 所以它返回什么不重要，只要每次调用都被记下来。
        /// </summary>
        private sealed class CountingApprovalService : IToolApprovalService
        {
            public event EventHandler<ToolApprovalEventArgs> Changed
            {
                add { }
                remove { }
            }

            public int RequestCount { get; private set; }

            public Task<ToolApprovalResult> RequestAsync(
                ToolApprovalRequest request,
                CancellationToken cancellationToken)
            {
                RequestCount++;
                return Task.FromResult(new ToolApprovalResult(
                    ToolApprovalOutcome.ApproveOnce,
                    ToolApprovalStatus.Approved,
                    false,
                    null));
            }

            public bool TryResolve(string requestId, ToolApprovalOutcome outcome, string denyReason)
            {
                return false;
            }

            public IReadOnlyList<ToolApprovalTicket> GetPending()
            {
                return new List<ToolApprovalTicket>();
            }

            public IReadOnlyList<ToolApprovalTicket> GetPending(string sessionId)
            {
                return new List<ToolApprovalTicket>();
            }

            public int GetPendingCount()
            {
                return 0;
            }

            public bool HasSessionGrant(string sessionId, string toolName, string scopeKey)
            {
                return false;
            }

            public void ClearSession(string sessionId)
            {
            }
        }

        private sealed class CapturingAuditLog : IToolAuditLog
        {
            public List<ToolAuditEntry> Entries { get; } = new List<ToolAuditEntry>();

            public void Write(ToolAuditEntry entry)
            {
                Entries.Add(entry);
            }
        }

        private sealed class FakeClock : IClock
        {
            public DateTimeOffset UtcNow
            {
                get { return new DateTimeOffset(2026, 12, 6, 4, 0, 0, TimeSpan.Zero); }
            }
        }
    }
}
