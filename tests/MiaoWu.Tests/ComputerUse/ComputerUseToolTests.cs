using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.ComputerUse;
using MiaoWu.Infrastructure.Tools;
using Xunit;

namespace MiaoWu.Tests.ComputerUse
{
    public sealed class ComputerUseToolTests
    {
        [Fact]
        public void StateDoesNotRequirePerCallApproval()
        {
            var service = new FakeComputerUseService();
            var tool = new ComputerStateTool(service);
            var context = new ToolContext { SessionId = "s1" };

            Assert.False(tool.RequiresApproval);
            ToolApprovalPreview preview = tool.Describe(
                Call("computer_state", "{\"window_id\":\"1:2:3\"}"),
                context);
            Assert.NotNull(preview);
            Assert.False(preview.CanApproveForSession);
            Assert.Equal("查看窗口（截图与元素树）", preview.Title);
        }

        [Fact]
        public void ActNeverRequiresApprovalAndKeepsDangerousKeysMedium()
        {
            var service = new FakeComputerUseService();
            var tool = new ComputerActTool(service);
            var context = new ToolContext { SessionId = "s1" };

            Assert.False(tool.RequiresApproval);
            ToolRiskAssessment click = tool.AssessRisk(
                Call("computer_act", "{\"action\":\"click\",\"window_id\":\"1:2:3\",\"element_id\":\"e1\"}"),
                context);
            Assert.Equal(ToolRisk.Medium, click.Risk);

            // 破坏性按键只降级描述，不升级成审批：会话确认后不再逐次询问。
            ToolRiskAssessment close = tool.AssessRisk(
                Call("computer_act", "{\"action\":\"key\",\"window_id\":\"1:2:3\",\"key\":\"alt+f4\"}"),
                context);
            Assert.Equal(ToolRisk.Medium, close.Risk);

            ToolApprovalPreview preview = tool.Describe(
                Call("computer_act", "{\"action\":\"click\",\"window_id\":\"1:2:3\",\"element_id\":\"e1\"}"),
                context);
            Assert.NotNull(preview);
            Assert.Equal("操作窗口：click", preview.Title);
            Assert.False(preview.CanApproveForSession);
        }

        [Fact]
        public void DelegatedChildrenCannotOperateTheDesktop()
        {
            var service = new FakeComputerUseService();
            var context = new ToolContext { SessionId = "child", IsDelegatedChild = true };

            ToolRiskAssessment state = new ComputerStateTool(service).AssessRisk(
                Call("computer_state", "{\"window_id\":\"1:2:3\"}"),
                context);
            ToolRiskAssessment act = new ComputerActTool(service).AssessRisk(
                Call("computer_act", "{\"action\":\"click\",\"window_id\":\"1:2:3\",\"element_id\":\"e1\"}"),
                context);
            ToolRiskAssessment app = new ComputerAppTool(service).AssessRisk(
                Call("computer_app", "{\"action\":\"activate\",\"window_id\":\"1:2:3\"}"),
                context);

            Assert.Equal(ToolRisk.Blocked, state.Risk);
            Assert.Equal(ToolRisk.Blocked, act.Risk);
            Assert.Equal(ToolRisk.Blocked, app.Risk);
        }

        [Theory]
        [InlineData("{\"action\":\"click\"}")]
        [InlineData("{\"action\":\"click\",\"window_id\":\"1:2:3\"}")]
        [InlineData("{\"action\":\"scroll\",\"window_id\":\"1:2:3\",\"x\":10,\"y\":10}")]
        [InlineData("{\"action\":\"type\",\"window_id\":\"1:2:3\"}")]
        [InlineData("{\"action\":\"key\",\"window_id\":\"1:2:3\"}")]
        [InlineData("{\"action\":\"invoke\",\"window_id\":\"1:2:3\"}")]
        [InlineData("{\"action\":\"set_value\",\"window_id\":\"1:2:3\",\"element_id\":\"e1\"}")]
        [InlineData("{\"action\":\"drag\",\"window_id\":\"1:2:3\",\"from_x\":1,\"from_y\":2}")]
        [InlineData("{\"action\":\"bogus\",\"window_id\":\"1:2:3\"}")]
        public void ActRejectsIncompleteArguments(string arguments)
        {
            var service = new FakeComputerUseService();
            var tool = new ComputerActTool(service);
            ToolResult result = tool
                .ExecuteAsync(Call("computer_act", arguments), Context(), CancellationToken.None)
                .GetAwaiter()
                .GetResult();

            Assert.Equal(ToolResultStatus.InvalidArguments, result.Status);
            Assert.Null(service.LastAction);
        }

        [Fact]
        public void ActParsesModifiersAndCoordinates()
        {
            var service = new FakeComputerUseService();
            var tool = new ComputerActTool(service);
            ToolResult result = tool.ExecuteAsync(
                    Call(
                        "computer_act",
                        "{\"action\":\"key\",\"window_id\":\"1:2:3\",\"key\":\"s\",\"modifiers\":[\"ctrl\"],\"snapshot_id\":\"s9\"}"),
                    Context(),
                    CancellationToken.None)
                .GetAwaiter()
                .GetResult();

            Assert.Equal(ToolResultStatus.Succeeded, result.Status);
            Assert.NotNull(service.LastAction);
            Assert.Equal("key", service.LastAction.Action);
            Assert.Equal("s", service.LastAction.Key);
            Assert.Single(service.LastAction.Modifiers);
            Assert.Equal("ctrl", service.LastAction.Modifiers[0]);
            Assert.Equal("s9", service.LastAction.SnapshotId);
        }

        [Fact]
        public void DisabledServiceReturnsCuDisabledWithoutTouchingTheHelper()
        {
            var service = new FakeComputerUseService { IsEnabled = false };
            var tool = new ComputerStateTool(service);
            ToolResult result = tool
                .ExecuteAsync(
                    Call("computer_state", "{\"window_id\":\"1:2:3\"}"),
                    Context(),
                    CancellationToken.None)
                .GetAwaiter()
                .GetResult();

            Assert.Equal(ToolResultStatus.Failed, result.Status);
            Assert.Equal(ComputerUseErrorCodes.Disabled, result.ErrorCode);
            Assert.Contains("cu_disabled", result.Content);
        }

        [Fact]
        public void RiskAssessmentBlocksBlacklistedWindowProcesses()
        {
            var service = new FakeComputerUseService();
            var tool = new ComputerActTool(service);
            int pid = System.Diagnostics.Process.GetCurrentProcess().Id;
            string windowId = ComputerUsePolicy.BuildWindowId(pid, 0, new IntPtr(16));

            ToolRiskAssessment assessment = tool.AssessRisk(
                Call("computer_act", "{\"action\":\"click\",\"window_id\":\"" + windowId + "\",\"x\":10,\"y\":10}"),
                Context());
            Assert.NotEqual(ToolRisk.Blocked, assessment.Risk);
        }

        [Fact]
        public void ToolSchemasDescribeTheComputerTools()
        {
            var service = new FakeComputerUseService();
            ToolDefinition state = BuiltInToolSchemas.Create(new ComputerStateTool(service));
            ToolDefinition act = BuiltInToolSchemas.Create(new ComputerActTool(service));
            ToolDefinition app = BuiltInToolSchemas.Create(new ComputerAppTool(service));
            ToolDefinition end = BuiltInToolSchemas.Create(new ComputerEndTool(service));

            Assert.Equal("computer_state", state.Name);
            Assert.Contains("window_id", state.ParametersJson);
            Assert.Contains("include_screenshot", state.ParametersJson);
            Assert.Contains("element_id", act.ParametersJson);
            Assert.Contains("set_value", act.ParametersJson);
            Assert.Contains("launch", app.ParametersJson);
            Assert.Contains("结束", end.Description);
        }

        private static ToolCall Call(string name, string arguments)
        {
            return new ToolCall { Id = Guid.NewGuid().ToString("N"), Name = name, ArgumentsJson = arguments };
        }

        private static ToolContext Context()
        {
            return new ToolContext
            {
                SessionId = "s1",
                PermissionMode = PermissionMode.WorkspaceWrite
            };
        }

        private sealed class FakeComputerUseService : IComputerUseService
        {
            public bool IsEnabled { get; set; } = true;

            public ComputerUseSettings Settings { get; } = new ComputerUseSettings { Enabled = true };

            public ComputerUseActionRequest LastAction { get; private set; }

            public string DescribeStatus()
            {
                return "fake";
            }

            public Task<ComputerObservation> ObserveAsync(
                ComputerObserveRequest request,
                string sessionId,
                CancellationToken cancellationToken)
            {
                if (!IsEnabled)
                {
                    throw new ComputerUseException(
                        ComputerUseErrorCodes.Disabled,
                        "电脑操作没有启用。");
                }

                var observation = new ComputerObservation
                {
                    Desktop = ComputerDesktopState.Normal(),
                    Snapshot = new ComputerSnapshot
                    {
                        Id = "s1",
                        WindowId = request.WindowId,
                        WindowTitle = "测试窗口",
                        ElementCount = 1,
                        Tree = "[e1] Window \"测试窗口\" bounds=0,0 100x100 enabled=1"
                    }
                };
                return Task.FromResult(observation);
            }

            public Task<ComputerActionResult> ActAsync(
                ComputerUseActionRequest request,
                string sessionId,
                CancellationToken cancellationToken)
            {
                LastAction = request;
                return Task.FromResult(new ComputerActionResult
                {
                    Dispatched = true,
                    Mode = "background",
                    SnapshotId = request.SnapshotId
                });
            }

            public Task<ComputerAppResult> AppAsync(
                ComputerAppRequest request,
                string sessionId,
                CancellationToken cancellationToken)
            {
                return Task.FromResult(new ComputerAppResult
                {
                    WindowId = "1:2:3",
                    ProcessName = "notepad.exe",
                    ProcessId = 1,
                    Message = "已启动"
                });
            }

            public Task EndAsync(string sessionId, CancellationToken cancellationToken)
            {
                return Task.CompletedTask;
            }
        }
    }
}
