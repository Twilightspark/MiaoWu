using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Agents.Subagents;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Infrastructure.Tools;
using Xunit;

namespace MiaoWu.Tests.Tools
{
    /// <summary>
    /// 委派控制面工具的契约（docs/01 §16）：参数校验、成功文案、错误码与「下一步建议」、
    /// 宿主没有注入协调器时的降级，以及审计摘要不含整段任务正文。
    /// </summary>
    public sealed class SubagentToolTests
    {
        [Fact]
        public void SubagentToolIsNamedAndRisksAsDocumented()
        {
            var tool = new SubagentTool();

            Assert.Equal(ToolNames.Subagent, tool.Name);
            Assert.Equal(ToolRisk.Medium, tool.Risk);
            // 工具本身不改文件，所以不需要审批；子级的写操作各自走子级的裁决。
            Assert.False(tool.RequiresApproval, "subagent 不应该自己需要审批。");
        }

        [Fact]
        public void ForkToolUsesItsOwnName()
        {
            var tool = new SubagentTool(SubagentMode.Fork);

            Assert.Equal(ToolNames.SubagentFork, tool.Name);
        }

        [Theory]
        [InlineData("{}", "缺少 prompt 与 description")]
        [InlineData("{\"prompt\":\"做点事\"}", "缺少 description")]
        [InlineData("{\"description\":\"审查 diff\"}", "缺少 prompt")]
        public void MissingRequiredArgumentsReturnInvalidArguments(string arguments, string scenario)
        {
            SubagentTool tool = new SubagentTool();
            var delegation = new FakeDelegation();

            ToolResult result = Execute(tool, arguments, Context(delegation));

            Assert.True(
                result.Status == ToolResultStatus.InvalidArguments,
                scenario + " 应返回 InvalidArguments，实际 " + result.Status + "。");
            Assert.Equal("missing_argument", result.ErrorCode);
            Assert.Equal(0, delegation.StartCount);
        }

        [Fact]
        public void PromptOverLimitIsRejectedWithTheLimitInTheMessage()
        {
            SubagentTool tool = new SubagentTool();
            var delegation = new FakeDelegation { MaxPromptChars = 50 };
            string arguments = "{\"prompt\":\"" + new string('x', 51)
                + "\",\"description\":\"审查 diff\"}";

            ToolResult result = Execute(tool, arguments, Context(delegation));

            Assert.Equal(ToolResultStatus.InvalidArguments, result.Status);
            Assert.Equal("invalid_arguments", result.ErrorCode);
            Assert.Contains("50", result.Content);
            Assert.Equal(0, delegation.StartCount);
        }

        [Fact]
        public void SuccessfulStartReturnsNameAndRecordsRequest()
        {
            SubagentTool tool = new SubagentTool();
            var delegation = new FakeDelegation { NextName = "reviewer" };
            string arguments = "{\"prompt\":\"读 docs/07 并列出缺口\","
                + "\"description\":\"审查文档\",\"name\":\"reviewer\",\"cwd\":\"docs\"}";

            ToolResult result = Execute(tool, arguments, Context(delegation));

            Assert.Equal(ToolResultStatus.Succeeded, result.Status);
            Assert.Equal("started subagent reviewer", result.Content);
            Assert.True(result.IsSuccess);

            SubagentStartRequest request = Assert.Single(delegation.Requests);
            Assert.Equal("reviewer", request.Name);
            Assert.Equal("审查文档", request.Label);
            Assert.Equal("读 docs/07 并列出缺口", request.Prompt);
            Assert.Equal("docs", request.Cwd);
            Assert.Equal("s_parent", request.ParentSessionId);
            Assert.Equal(SubagentMode.Spawn, request.Mode);
        }

        [Fact]
        public void OmittingNameLetsTheDelegationPickTheDefault()
        {
            SubagentTool tool = new SubagentTool();
            var delegation = new FakeDelegation { NextName = "agent-1" };

            ToolResult result = Execute(
                tool,
                "{\"prompt\":\"做点事\",\"description\":\"默认名\"}",
                Context(delegation));

            Assert.Equal("started subagent agent-1", result.Content);
            Assert.Null(Assert.Single(delegation.Requests).Name);
        }

        [Fact]
        public void DuplicateNameBecomesStructuredFailureWithGuidance()
        {
            SubagentTool tool = new SubagentTool();
            var delegation = new FakeDelegation
            {
                StartException = new SubagentException(
                    SubagentErrorCodes.DuplicateName,
                    "名字 reviewer 已被占用。")
            };

            ToolResult result = Execute(
                tool,
                "{\"prompt\":\"做点事\",\"description\":\"重名\",\"name\":\"reviewer\"}",
                Context(delegation));

            Assert.Equal(ToolResultStatus.Failed, result.Status);
            Assert.Equal(SubagentErrorCodes.DuplicateName, result.ErrorCode);
            Assert.Contains("[下一步建议]", result.Content);
            Assert.Contains("换一个名字", result.Content);
            Assert.Contains("名字 reviewer 已被占用", result.Content);
        }

        [Fact]
        public void DepthExceededBecomesStructuredFailure()
        {
            SubagentTool tool = new SubagentTool();
            var delegation = new FakeDelegation
            {
                StartException = new SubagentException(
                    SubagentErrorCodes.DepthExceeded,
                    "委派深度已达上限。")
            };

            ToolResult result = Execute(
                tool,
                "{\"prompt\":\"做点事\",\"description\":\"再委派\"}",
                Context(delegation));

            Assert.Equal(ToolResultStatus.Failed, result.Status);
            Assert.Equal(SubagentErrorCodes.DepthExceeded, result.ErrorCode);
            Assert.Contains("[下一步建议]", result.Content);
        }

        [Fact]
        public void MissingDelegationChannelFailsWithoutThrowing()
        {
            SubagentTool tool = new SubagentTool();

            ToolResult result = Execute(
                tool,
                "{\"prompt\":\"做点事\",\"description\":\"没有协调器\"}",
                new ToolContext { SessionId = "s_parent" });

            Assert.Equal(ToolResultStatus.Failed, result.Status);
            Assert.Equal(SubagentErrorCodes.Disabled, result.ErrorCode);
            Assert.Contains("没有子智能体委派通道", result.Content);
            Assert.Contains("[下一步建议]", result.Content);
        }

        [Fact]
        public void DisabledDelegationFailsWithDisabledCode()
        {
            SubagentTool tool = new SubagentTool();
            var delegation = new FakeDelegation { Enabled = false };

            ToolResult result = Execute(
                tool,
                "{\"prompt\":\"做点事\",\"description\":\"关掉了\"}",
                Context(delegation));

            Assert.Equal(ToolResultStatus.Failed, result.Status);
            Assert.Equal(SubagentErrorCodes.Disabled, result.ErrorCode);
            Assert.Equal(0, delegation.StartCount);
        }

        [Fact]
        public void ActivationWithoutNameIsStartFailed()
        {
            SubagentTool tool = new SubagentTool();
            var delegation = new FakeDelegation { NextName = null };

            ToolResult result = Execute(
                tool,
                "{\"prompt\":\"做点事\",\"description\":\"空激活\"}",
                Context(delegation));

            Assert.Equal(ToolResultStatus.Failed, result.Status);
            Assert.Equal(SubagentErrorCodes.StartFailed, result.ErrorCode);
        }

        [Fact]
        public void AuditArgumentsDoNotContainThePromptBody()
        {
            SubagentTool tool = new SubagentTool();
            string prompt = "SECRET-MARKER " + new string('x', 300);
            string arguments = "{\"prompt\":\"" + prompt + "\","
                + "\"description\":\"审查 diff\",\"name\":\"reviewer\"}";
            var call = new ToolCall { Id = "call-1", Name = tool.Name, ArgumentsJson = arguments };

            string audit = tool.GetAuditArguments(call, new ToolContext { SessionId = "s_parent" });

            Assert.False(
                audit.Contains("SECRET-MARKER"),
                "审计摘要不能包含任务正文，实际：" + audit);
            Assert.Contains("prompt=" + prompt.Length + " 字符", audit);
            Assert.Contains("reviewer", audit);
            Assert.Contains("审查 diff", audit);
        }

        [Fact]
        public void AuditArgumentsFallBackToToolNameForMalformedJson()
        {
            var tool = new SubagentTool();
            var call = new ToolCall { Id = "call-1", Name = tool.Name, ArgumentsJson = "not-json" };

            Assert.Equal(
                ToolNames.Subagent,
                tool.GetAuditArguments(call, new ToolContext { SessionId = "s_parent" }));
        }

        [Fact]
        public async Task SendMessageDeliversTargetAndText()
        {
            var tool = new SendMessageTool();
            var delegation = new FakeDelegation();

            ToolResult result = await tool.ExecuteAsync(
                Call(tool.Name, "{\"agent\":\"reviewer\",\"message\":\"先看 §5\"}"),
                Context(delegation),
                CancellationToken.None);

            Assert.Equal(ToolResultStatus.Succeeded, result.Status);
            Assert.Equal("message delivered to agent reviewer", result.Content);
            Assert.Equal("reviewer|先看 §5", delegation.LastMessage);
        }

        [Theory]
        [InlineData("{\"message\":\"只有正文\"}", "缺少 agent")]
        [InlineData("{\"agent\":\"reviewer\"}", "缺少 message")]
        public async Task SendMessageRequiresBothArguments(string arguments, string scenario)
        {
            var tool = new SendMessageTool();
            var delegation = new FakeDelegation();

            ToolResult result = await tool.ExecuteAsync(
                Call(tool.Name, arguments),
                Context(delegation),
                CancellationToken.None);

            Assert.True(
                result.Status == ToolResultStatus.InvalidArguments,
                scenario + " 应返回 InvalidArguments，实际 " + result.Status + "。");
            Assert.Null(delegation.LastMessage);
        }

        [Fact]
        public async Task SendMessageWithoutDelegationIsDisabled()
        {
            var tool = new SendMessageTool();

            ToolResult result = await tool.ExecuteAsync(
                Call(tool.Name, "{\"agent\":\"reviewer\",\"message\":\"hi\"}"),
                new ToolContext { SessionId = "s_parent" },
                CancellationToken.None);

            Assert.Equal(ToolResultStatus.Failed, result.Status);
            Assert.Equal(SubagentErrorCodes.Disabled, result.ErrorCode);
        }

        [Fact]
        public async Task SendMessageUnknownAgentKeepsErrorCodeAndGuidance()
        {
            var tool = new SendMessageTool();
            var delegation = new FakeDelegation
            {
                SendException = new SubagentException(
                    SubagentErrorCodes.NameNotFound,
                    "找不到智能体 checker。")
            };

            ToolResult result = await tool.ExecuteAsync(
                Call(tool.Name, "{\"agent\":\"checker\",\"message\":\"hi\"}"),
                Context(delegation),
                CancellationToken.None);

            Assert.Equal(ToolResultStatus.Failed, result.Status);
            Assert.Equal(SubagentErrorCodes.NameNotFound, result.ErrorCode);
            Assert.Contains("[下一步建议]", result.Content);
            Assert.Contains("list_agents", result.Content);
        }

        [Fact]
        public void SendMessageAuditKeepsOnlyLength()
        {
            var tool = new SendMessageTool();
            string message = "SECRET-MARKER " + new string('y', 40);

            string audit = tool.GetAuditArguments(
                Call(tool.Name, "{\"agent\":\"reviewer\",\"message\":\"" + message + "\"}"),
                new ToolContext { SessionId = "s_parent" });

            Assert.False(audit.Contains("SECRET-MARKER"), "审计摘要不能包含消息正文，实际：" + audit);
            Assert.Contains("agent=reviewer", audit);
            Assert.Contains("message=" + message.Length + " 字符", audit);
        }

        [Fact]
        public async Task InterruptRequestsTargetInterrupt()
        {
            var tool = new InterruptAgentTool();
            var delegation = new FakeDelegation();

            ToolResult result = await tool.ExecuteAsync(
                Call(tool.Name, "{\"agent\":\"reviewer\"}"),
                Context(delegation),
                CancellationToken.None);

            Assert.Equal(ToolResultStatus.Succeeded, result.Status);
            Assert.Equal("interrupt requested for agent reviewer", result.Content);
            Assert.Equal("reviewer", delegation.LastInterrupt);
        }

        [Fact]
        public async Task InterruptRequiresAgentArgument()
        {
            var tool = new InterruptAgentTool();
            var delegation = new FakeDelegation();

            ToolResult result = await tool.ExecuteAsync(
                Call(tool.Name, "{}"),
                Context(delegation),
                CancellationToken.None);

            Assert.Equal(ToolResultStatus.InvalidArguments, result.Status);
            Assert.Null(delegation.LastInterrupt);
        }

        [Fact]
        public async Task InterruptWithoutDelegationIsDisabled()
        {
            var tool = new InterruptAgentTool();

            ToolResult result = await tool.ExecuteAsync(
                Call(tool.Name, "{\"agent\":\"reviewer\"}"),
                new ToolContext { SessionId = "s_parent" },
                CancellationToken.None);

            Assert.Equal(ToolResultStatus.Failed, result.Status);
            Assert.Equal(SubagentErrorCodes.Disabled, result.ErrorCode);
        }

        [Fact]
        public async Task InterruptUnauthorizedTargetKeepsErrorCode()
        {
            var tool = new InterruptAgentTool();
            var delegation = new FakeDelegation
            {
                InterruptException = new SubagentException(
                    SubagentErrorCodes.Unauthorized,
                    "只能中断自己的后代。")
            };

            ToolResult result = await tool.ExecuteAsync(
                Call(tool.Name, "{\"agent\":\"sibling\"}"),
                Context(delegation),
                CancellationToken.None);

            Assert.Equal(ToolResultStatus.Failed, result.Status);
            Assert.Equal(SubagentErrorCodes.Unauthorized, result.ErrorCode);
            Assert.Contains("[下一步建议]", result.Content);
        }

        [Fact]
        public async Task ListAgentsFormatsOneLinePerMember()
        {
            var tool = new ListAgentsTool();
            var delegation = new FakeDelegation
            {
                Members = new List<SubagentMember>
                {
                    new SubagentMember
                    {
                        SessionId = "s_parent",
                        Name = "lead",
                        ShortName = "lead",
                        IsRoot = true,
                        Status = SubagentStatus.Running
                    },
                    new SubagentMember
                    {
                        SessionId = "s_child",
                        Name = "reviewer",
                        ShortName = "reviewer",
                        Label = "审查 diff",
                        Status = SubagentStatus.Inactive,
                        Depth = 1
                    }
                }
            };

            ToolResult result = await tool.ExecuteAsync(
                Call(tool.Name, "{}"),
                Context(delegation),
                CancellationToken.None);

            Assert.Equal(ToolResultStatus.Succeeded, result.Status);
            Assert.Equal(
                "lead [running] — 根智能体\nreviewer [inactive] — 审查 diff",
                result.Content);
        }

        [Fact]
        public async Task ListAgentsAppendsDiagnosticAndHandlesMissingName()
        {
            var tool = new ListAgentsTool();
            var delegation = new FakeDelegation
            {
                Members = new List<SubagentMember>
                {
                    new SubagentMember
                    {
                        SessionId = "s_child",
                        Name = "reviewer",
                        Label = "审查 diff",
                        Status = SubagentStatus.Unavailable,
                        Diagnostic = "corrupt"
                    },
                    new SubagentMember
                    {
                        SessionId = "s_broken",
                        Name = null,
                        Status = SubagentStatus.Inactive
                    }
                }
            };

            ToolResult result = await tool.ExecuteAsync(
                Call(tool.Name, "{}"),
                Context(delegation),
                CancellationToken.None);

            Assert.Equal(
                "reviewer [unavailable] — 审查 diff（corrupt）\n? [inactive] — ",
                result.Content);
        }

        [Fact]
        public async Task ListAgentsWithNoMembersSaysSo()
        {
            var tool = new ListAgentsTool();

            ToolResult result = await tool.ExecuteAsync(
                Call(tool.Name, "{}"),
                Context(new FakeDelegation()),
                CancellationToken.None);

            Assert.Equal(ToolResultStatus.Succeeded, result.Status);
            Assert.Equal("当前协作树里没有成员。", result.Content);
        }

        [Fact]
        public async Task ListAgentsWithoutDelegationIsDisabled()
        {
            var tool = new ListAgentsTool();

            ToolResult result = await tool.ExecuteAsync(
                Call(tool.Name, "{}"),
                new ToolContext { SessionId = "s_parent" },
                CancellationToken.None);

            Assert.Equal(ToolResultStatus.Failed, result.Status);
            Assert.Equal(SubagentErrorCodes.Disabled, result.ErrorCode);
        }

        [Fact]
        public async Task ListAgentsSurfacesCoordinationFailure()
        {
            var tool = new ListAgentsTool();
            var delegation = new FakeDelegation
            {
                ListException = new SubagentException(
                    SubagentErrorCodes.NotResumable,
                    "会话文件读不出来。")
            };

            ToolResult result = await tool.ExecuteAsync(
                Call(tool.Name, "{}"),
                Context(delegation),
                CancellationToken.None);

            Assert.Equal(ToolResultStatus.Failed, result.Status);
            Assert.Equal(SubagentErrorCodes.NotResumable, result.ErrorCode);
            Assert.Contains("[下一步建议]", result.Content);
        }

        private static ToolCall Call(string name, string arguments)
        {
            return new ToolCall { Id = "call-1", Name = name, ArgumentsJson = arguments };
        }

        private static ToolContext Context(ISubagentDelegation delegation)
        {
            return new ToolContext
            {
                SessionId = "s_parent",
                WorkspaceId = "w1",
                WorkspaceRoot = @"C:\Work\Project",
                CallId = "call-1",
                Subagents = delegation,
                Now = new DateTimeOffset(2026, 12, 6, 4, 0, 0, TimeSpan.Zero)
            };
        }

        private static ToolResult Execute(IAgentTool tool, string arguments, ToolContext context)
        {
            return tool.ExecuteAsync(Call(tool.Name, arguments), context, CancellationToken.None)
                .GetAwaiter()
                .GetResult();
        }

        /// <summary>假的委派通道：记录调用参数，可设定抛 <see cref="SubagentException"/>。</summary>
        private sealed class FakeDelegation : ISubagentDelegation
        {
            public FakeDelegation()
            {
                Enabled = true;
                CallerSessionId = "s_parent";
                CallerName = "lead";
                CallerFullPath = "lead";
                Depth = 0;
                MaxDepth = 1;
                MaxPromptChars = 20000;
                Requests = new List<SubagentStartRequest>();
                Members = new List<SubagentMember>();
            }

            public bool Enabled { get; set; }

            public string CallerSessionId { get; set; }

            public string CallerName { get; set; }

            public string CallerFullPath { get; set; }

            public int Depth { get; set; }

            public int MaxDepth { get; set; }

            public int MaxPromptChars { get; set; }

            public string NextName { get; set; }

            public List<SubagentStartRequest> Requests { get; }

            public List<SubagentMember> Members { get; set; }

            public SubagentException StartException { get; set; }

            public SubagentException SendException { get; set; }

            public SubagentException InterruptException { get; set; }

            public SubagentException ListException { get; set; }

            public int StartCount
            {
                get { return Requests.Count; }
            }

            public string LastMessage { get; private set; }

            public string LastInterrupt { get; private set; }

            public Task<SubagentActivation> StartAsync(
                SubagentStartRequest request,
                CancellationToken cancellationToken)
            {
                if (StartException != null)
                {
                    throw StartException;
                }

                Requests.Add(request);
                string name = request.Name ?? NextName;
                return Task.FromResult(new SubagentActivation
                {
                    ChildSessionId = "s_child_" + Requests.Count,
                    Name = name,
                    FullPath = string.IsNullOrEmpty(name) ? null : "lead/" + name,
                    RunId = "run-1",
                    Depth = 1,
                    Result = null
                });
            }

            public Task<string> SendMessageAsync(
                string target,
                string text,
                CancellationToken cancellationToken)
            {
                if (SendException != null)
                {
                    throw SendException;
                }

                LastMessage = target + "|" + text;
                return Task.FromResult("s_child");
            }

            public void Interrupt(string target)
            {
                if (InterruptException != null)
                {
                    throw InterruptException;
                }

                LastInterrupt = target;
            }

            public Task<IReadOnlyList<SubagentMember>> ListAsync(CancellationToken cancellationToken)
            {
                if (ListException != null)
                {
                    throw ListException;
                }

                return Task.FromResult<IReadOnlyList<SubagentMember>>(Members);
            }
        }
    }
}
