using System;

namespace MiaoWu.Core.Agents.Tools
{
    /// <summary>
    /// 会话权限档位。只控制“写之前要不要逐次审批”，不改变命令本身的路径沙箱：
    /// <see cref="WorkspaceWrite"/> 是默认档（界面标签“默认权限”），保持与旧版本一致的
    /// 工作区内自动、工作区外逐次审批；<see cref="FullAccess"/> 是“完全权限”，跳过审批提示。
    /// </summary>
    /// <remarks>
    /// 枚举值 0 固定为 <see cref="WorkspaceWrite"/>：<see cref="ToolContext"/>、测试与旧调用方
    /// 不显式赋值时都落到“默认权限”，不能因为新增枚举把默认行为改成完全放行。
    /// 名称沿用 WorkspaceWrite 是因为这一档的语义仍是“工作区内可写”，界面上的名字是“默认权限”。
    /// </remarks>
    public enum PermissionMode
    {
        /// <summary>默认权限（仅工作区）：工具按当前审批策略（Ask / Never）执行。</summary>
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

        /// <summary>系统提示里的一行说明；UI 用自己的短标签与描述。</summary>
        public static string Describe(PermissionMode mode)
        {
            switch (mode)
            {
                case PermissionMode.FullAccess:
                    return "完全权限（跳过审批）";
                default:
                    return "默认权限（写文件与命令按审批策略）";
            }
        }
    }

    /// <summary>调度器对一次工具调用的权限裁决。</summary>
    public enum PermissionAccess
    {
        /// <summary>当前档位允许，无需审批提示。</summary>
        Auto = 0,

        /// <summary>当前档位允许，但需要按审批策略询问用户。</summary>
        Ask = 1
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
        /// <param name="commandConfined">
        /// 这次调用是否会被限制在工作区内的命令沙箱里执行。为 <c>true</c> 时“默认权限”档
        /// 直接自动放行：越界写入由 OS 的 ACL / 完整性级别拒绝，不再逐次弹审批。
        /// 只有命令类工具且沙箱确实可用时才由调度器传 <c>true</c>。
        /// </param>
        public static PermissionAccess Evaluate(
            PermissionMode mode,
            ToolApprovalPolicy policy,
            bool requiresApproval,
            ToolRisk risk,
            bool commandConfined = false)
        {
            PermissionMode normalized = Normalize(mode);

            if (normalized == PermissionMode.FullAccess || policy == ToolApprovalPolicy.Never)
            {
                return PermissionAccess.Auto;
            }

            // 命令被限制在工作区内：写越界会失败在系统调用上，不需要人再点一次“允许”。
            if (commandConfined)
            {
                return PermissionAccess.Auto;
            }

            return requiresApproval || risk >= ToolRisk.High
                ? PermissionAccess.Ask
                : PermissionAccess.Auto;
        }

        /// <summary>把未知枚举值归一到默认档，避免损坏的调用方参数放大权限。</summary>
        public static PermissionMode Normalize(PermissionMode mode)
        {
            return mode == PermissionMode.FullAccess ? mode : PermissionMode.WorkspaceWrite;
        }
    }
}
