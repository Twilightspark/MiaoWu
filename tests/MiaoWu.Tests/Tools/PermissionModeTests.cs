using System.Collections.Generic;
using MiaoWu.Core.Agents.Tools;
using Xunit;

namespace MiaoWu.Tests.Tools
{
    /// <summary>
    /// 权限档位的纯策略：只读裁剪、三档裁决与字符串回落。
    /// 调度器与 UI 都依赖同一份判断，避免各自实现一套。
    /// </summary>
    public sealed class PermissionModeTests
    {
        [Fact]
        public void ReadOnlyFilterKeepsOnlyAllowlistedTools()
        {
            IReadOnlyList<ToolDefinition> definitions = new[]
            {
                Definition(ToolNames.Read),
                Definition(ToolNames.Grep),
                Definition(ToolNames.WebFetch),
                Definition(ToolNames.Write),
                Definition(ToolNames.Pwsh),
                Definition(ToolNames.ExitPlanMode),
                Definition(ToolNames.ScheduleCreate),
                Definition(ToolNames.JobKill)
            };

            IReadOnlyList<ToolDefinition> filtered =
                PermissionPolicy.Filter(definitions, PermissionMode.ReadOnly);

            var names = new List<string>();
            for (int i = 0; i < filtered.Count; i++)
            {
                names.Add(filtered[i].Name);
            }

            Assert.Equal(3, names.Count);
            Assert.Contains(ToolNames.Read, names);
            Assert.Contains(ToolNames.Grep, names);
            Assert.Contains(ToolNames.WebFetch, names);
            Assert.DoesNotContain(ToolNames.Write, names);
            Assert.DoesNotContain(ToolNames.Pwsh, names);
            Assert.DoesNotContain(ToolNames.ExitPlanMode, names);
            Assert.DoesNotContain(ToolNames.ScheduleCreate, names);
            Assert.DoesNotContain(ToolNames.JobKill, names);
        }

        [Theory]
        [InlineData(PermissionMode.ReadOnly, ToolApprovalPolicy.Never, ToolNames.Write, true, ToolRisk.High, PermissionAccess.DenyReadOnly)]
        [InlineData(PermissionMode.ReadOnly, ToolApprovalPolicy.Never, ToolNames.Pwsh, true, ToolRisk.High, PermissionAccess.DenyReadOnly)]
        [InlineData(PermissionMode.ReadOnly, ToolApprovalPolicy.Ask, ToolNames.Read, false, ToolRisk.Low, PermissionAccess.Auto)]
        [InlineData(PermissionMode.WorkspaceWrite, ToolApprovalPolicy.Ask, ToolNames.Write, true, ToolRisk.High, PermissionAccess.Ask)]
        [InlineData(PermissionMode.WorkspaceWrite, ToolApprovalPolicy.Ask, ToolNames.Read, false, ToolRisk.Low, PermissionAccess.Auto)]
        [InlineData(PermissionMode.WorkspaceWrite, ToolApprovalPolicy.Never, ToolNames.Write, true, ToolRisk.High, PermissionAccess.Auto)]
        [InlineData(PermissionMode.FullAccess, ToolApprovalPolicy.Ask, ToolNames.Write, true, ToolRisk.High, PermissionAccess.Auto)]
        [InlineData(PermissionMode.FullAccess, ToolApprovalPolicy.Ask, ToolNames.Pwsh, true, ToolRisk.High, PermissionAccess.Auto)]
        public void EvaluateFollowsPermissionLadder(
            PermissionMode mode,
            ToolApprovalPolicy policy,
            string tool,
            bool requiresApproval,
            ToolRisk risk,
            PermissionAccess expected)
        {
            Assert.Equal(
                expected,
                PermissionPolicy.Evaluate(mode, policy, tool, requiresApproval, risk));
        }

        [Theory]
        [InlineData("workspace", PermissionMode.WorkspaceWrite)]
        [InlineData("readonly", PermissionMode.ReadOnly)]
        [InlineData("read-only", PermissionMode.ReadOnly)]
        [InlineData("full", PermissionMode.FullAccess)]
        [InlineData("danger-full-access", PermissionMode.FullAccess)]
        [InlineData("bogus", PermissionMode.WorkspaceWrite)]
        [InlineData(null, PermissionMode.WorkspaceWrite)]
        public void ParseFallsBackToWorkspace(string text, PermissionMode expected)
        {
            Assert.Equal(expected, PermissionModeText.Parse(text));
        }

        [Fact]
        public void UnknownEnumValueIsNormalizedToWorkspace()
        {
            Assert.Equal(
                PermissionMode.WorkspaceWrite,
                PermissionPolicy.Normalize((PermissionMode)99));
        }

        private static ToolDefinition Definition(string name)
        {
            return new ToolDefinition
            {
                Name = name,
                Description = name,
                ParametersJson = "{\"type\":\"object\"}",
                Risk = ToolRisk.Low
            };
        }
    }
}
