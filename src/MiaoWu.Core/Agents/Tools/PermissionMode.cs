using System;

namespace MiaoWu.Core.Agents.Tools
{
    /// <summary>
    /// 会话权限档位。只控制“写之前要不要逐次审批”，不改变命令与文件的路径沙箱：
    /// <see cref="WorkspaceWrite"/> 是默认档（界面标签“默认权限”），工作区内的写入
    /// （write / edit 的文件路径、pwsh 的命令沙箱）自动放行，越界能力逐次审批；
    /// <see cref="FullAccess"/> 是“完全权限”，跳过审批提示。
    /// </summary>
    /// <remarks>
    /// 枚举值 0 固定为 <see cref="WorkspaceWrite"/>：<see cref="ToolContext"/>、测试与旧调用方
    /// 不显式赋值时都落到“默认权限”，不能因为新增枚举把默认行为改成完全放行。
    /// 名称沿用 WorkspaceWrite 是因为这一档的语义仍是“工作区内可写”，界面上的名字是“默认权限”。
    /// </remarks>
    public enum PermissionMode
    {
        /// <summary>
        /// 默认权限（仅工作区）：工作区内的写入与命令自动放行，越界能力按审批策略（Ask / Never）执行。
        /// </summary>
        WorkspaceWrite = 0,

        /// <summary>完全权限：跳过所有审批提示；Blocked 级风险仍由调度器直接拦截。</summary>
        FullAccess = 1
    }

    /// <summary>权限档位的字符串转换；未知值回落到“默认权限”。</summary>
    public static class PermissionModeText
    {
        public const string WorkspaceWrite = "workspace";
        public const string FullAccess = "full";

        public static string ToJson(PermissionMode mode)
        {
            switch (mode)
            {
                case PermissionMode.FullAccess:
                    return FullAccess;
                default:
                    return WorkspaceWrite;
            }
        }

        public static PermissionMode Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return PermissionMode.WorkspaceWrite;
            }

            string value = text.Trim();
            if (string.Equals(value, FullAccess, StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "full-access", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "danger-full-access", StringComparison.OrdinalIgnoreCase))
            {
                return PermissionMode.FullAccess;
            }

            return PermissionMode.WorkspaceWrite;
        }
    }

    /// <summary>调度器对一次工具调用的权限裁决。</summary>
    public enum PermissionAccess
    {
        /// <summary>当前档位允许，无需审批提示。</summary>
        Auto = 0,

        /// <summary>当前档位允许，但需要按审批策略询问用户。</summary>
        Ask = 1,

        /// <summary>
        /// 不放行也不询问：本会话没有人可以审批，直接拒绝。只能由委派子级触发
        /// （<see cref="ToolContext.IsDelegatedChild"/>），与 <see cref="ToolApprovalPolicy.Never"/>
        /// 正好相反——后者是不询问、直接执行。
        /// </summary>
        Deny = 2
    }

    /// <summary>
    /// 权限档位的纯策略：调度器裁决走这里，UI 不重复实现一套判断。
    /// 工具可见性只由计划模式裁剪（<see cref="PlanModeToolFilter"/>），权限档位不再改工具清单。
    /// </summary>
    public static class PermissionPolicy
    {
        /// <summary>
        /// 裁决一次工具调用。Blocked 级风险由调用方在进入这里之前直接拦截；
        /// 本方法只回答“当前档位允许后，是自动执行还是询问”。
        /// </summary>
        /// <param name="confinedToWorkspace">
        /// 这次调用是否一定被限制在工作区内：命令类工具由命令沙箱（OS ACL + 完整性级别）覆盖，
        /// 文件类工具（write / edit）由路径沙箱覆盖（越界路径直接失败）。为 <c>true</c> 时“默认权限”档
        /// 直接自动放行，不再逐次弹审批；由工具自己通过 <see cref="IToolSandboxAware"/> 声明。
        /// </param>
        /// <param name="delegated">
        /// 这次调用来自委派子级。子级没有人可以审批，所以“本来该问人”的动作直接拒绝
        /// （<see cref="PermissionAccess.Deny"/>），而不是放行——放行等于子级比父级权限更大。
        /// 必须默认 <c>false</c>：旧调用点的行为不能因为新增参数而改变。
        /// </param>
        public static PermissionAccess Evaluate(
            PermissionMode mode,
            ToolApprovalPolicy policy,
            bool requiresApproval,
            ToolRisk risk,
            bool confinedToWorkspace = false,
            bool delegated = false)
        {
            PermissionMode normalized = Normalize(mode);

            // 三条放行路径父子完全一致：完全权限、宿主选了 never、沙箱覆盖。
            if (normalized == PermissionMode.FullAccess || policy == ToolApprovalPolicy.Never)
            {
                return PermissionAccess.Auto;
            }

            // 被限制在工作区内：越界写入会失败在系统调用（命令）或路径沙箱（文件）上，
            // 不需要人再点一次“允许”。
            if (confinedToWorkspace)
            {
                return PermissionAccess.Auto;
            }

            if (!requiresApproval && risk < ToolRisk.High)
            {
                return PermissionAccess.Auto;
            }

            // 唯一的分歧点：本来该问人的动作，子级没有人可问 → 拒绝，而不是放行。
            return delegated ? PermissionAccess.Deny : PermissionAccess.Ask;
        }

        /// <summary>把未知枚举值归一到默认档，避免损坏的调用方参数放大权限。</summary>
        public static PermissionMode Normalize(PermissionMode mode)
        {
            return mode == PermissionMode.FullAccess ? mode : PermissionMode.WorkspaceWrite;
        }
    }
}
