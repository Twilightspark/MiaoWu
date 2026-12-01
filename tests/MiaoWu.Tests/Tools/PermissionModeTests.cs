using MiaoWu.Core.Agents.Tools;
using Xunit;

namespace MiaoWu.Tests.Tools
{
    /// <summary>
    /// 权限档位的纯策略：两档裁决、完全权限跳过审批、字符串回落。
    /// 只读能力只存在于计划模式，权限档位不再裁剪工具清单。
    /// </summary>
    public sealed class PermissionModeTests
    {
        [Theory]
        [InlineData(PermissionMode.WorkspaceWrite, ToolApprovalPolicy.Ask, true, ToolRisk.High, PermissionAccess.Ask)]
        [InlineData(PermissionMode.WorkspaceWrite, ToolApprovalPolicy.Ask, false, ToolRisk.Low, PermissionAccess.Auto)]
        [InlineData(PermissionMode.WorkspaceWrite, ToolApprovalPolicy.Never, true, ToolRisk.High, PermissionAccess.Auto)]
        [InlineData(PermissionMode.FullAccess, ToolApprovalPolicy.Ask, true, ToolRisk.High, PermissionAccess.Auto)]
        [InlineData(PermissionMode.FullAccess, ToolApprovalPolicy.Ask, false, ToolRisk.Low, PermissionAccess.Auto)]
        public void EvaluateFollowsPermissionLadder(
            PermissionMode mode,
            ToolApprovalPolicy policy,
            bool requiresApproval,
            ToolRisk risk,
            PermissionAccess expected)
        {
            Assert.Equal(
                expected,
                PermissionPolicy.Evaluate(mode, policy, requiresApproval, risk));
        }

        [Theory]
        [InlineData("workspace", PermissionMode.WorkspaceWrite)]
        [InlineData("readonly", PermissionMode.WorkspaceWrite)]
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
    }
}
