using System;
using System.Collections.Generic;

namespace MiaoWu.Core.Agents.Tools
{
    /// <summary>
    /// 会话权限档位。只控制“能不能改、要不要逐次审批”，不改变命令本身的路径沙箱：
    /// <see cref="WorkspaceWrite"/> 是默认档，保持与旧版本一致的逐次审批；
    /// <see cref="ReadOnly"/> 只暴露只读工具；<see cref="FullAccess"/> 跳过审批提示。
    /// </summary>
    /// <remarks>
    /// 枚举值 0 固定为 <see cref="WorkspaceWrite"/>：<see cref="ToolContext"/>、测试与旧调用方
    /// 不显式赋值时都落到“仅工作区”，不能因为新增枚举把默认行为改成只读或完全放行。
    /// </remarks>
    public enum PermissionMode
    {
        /// <summary>仅工作区（默认）：工具按当前审批策略（Ask / Never）执行。</summary>
        WorkspaceWrite = 0,

        /// <summary>不可编辑：只暴露只读工具，写文件、命令与状态变更类工具被拒绝。</summary>
        ReadOnly = 1,

        /// <summary>完全权限：跳过所有审批提示；Blocked 级风险仍由调度器直接拦截。</summary>
        FullAccess = 2
    }

    /// <summary>权限档位与 config.json / 日志字符串之间的转换；未知值回落到“仅工作区”。</summary>
    public static class PermissionModeText
    {
        public const string WorkspaceWrite = "workspace";
        public const string ReadOnly = "readonly";
        public const string FullAccess = "full";

        public static string ToJson(PermissionMode mode)
        {
            switch (mode)
            {
                case PermissionMode.ReadOnly:
                    return ReadOnly;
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
            if (string.Equals(value, ReadOnly, StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "read-only", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "readonly", StringComparison.OrdinalIgnoreCase))
            {
                return PermissionMode.ReadOnly;
            }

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
                case PermissionMode.ReadOnly:
                    return "不可编辑（只读）";
                case PermissionMode.FullAccess:
                    return "完全权限（跳过审批）";
                default:
                    return "仅工作区（写文件与命令按审批策略）";
            }
        }
    }

    /// <summary>调度器对一次工具调用的权限裁决。</summary>
    public enum PermissionAccess
    {
        /// <summary>当前档位允许，无需审批提示。</summary>
        Auto = 0,

        /// <summary>当前档位允许，但需要按审批策略询问用户。</summary>
        Ask = 1,

        /// <summary>当前档位为“不可编辑”，直接拒绝，不进入审批。</summary>
        DenyReadOnly = 2
    }

    /// <summary>
    /// 权限档位的纯策略：工具清单裁剪与调度器裁决都走这里，UI 不重复实现一套判断。
    /// </summary>
    public static class PermissionPolicy
    {
        /// <summary>
        /// “不可编辑”允许的工具名。直接复用计划模式的只读白名单，保证两个只读入口
        /// （`/plan` 与权限选择器）不会各自漏掉或多出工具。
        /// </summary>
        public static readonly IReadOnlyList<string> ReadOnlyToolNames =
            PlanModeToolFilter.ReadOnlyToolNames;

        private static readonly HashSet<string> ReadOnlyToolSet =
            new HashSet<string>(PlanModeToolFilter.ReadOnlyToolNames, StringComparer.Ordinal);

        /// <summary>工具名是否属于“不可编辑”下仍然可用的只读集合。</summary>
        public static bool IsReadOnlyTool(string name)
        {
            return !string.IsNullOrWhiteSpace(name) && ReadOnlyToolSet.Contains(name.Trim());
        }

        /// <summary>
        /// 按权限档位裁剪模型可见工具清单。仅“不可编辑”会裁剪；
        /// 计划模式的裁剪由 <see cref="PlanModeToolFilter"/> 先做。
        /// </summary>
        public static IReadOnlyList<ToolDefinition> Filter(
            IReadOnlyList<ToolDefinition> definitions,
            PermissionMode mode)
        {
            if (definitions == null)
            {
                return new ToolDefinition[0];
            }

            if (Normalize(mode) != PermissionMode.ReadOnly)
            {
                return definitions;
            }

            var kept = new List<ToolDefinition>(definitions.Count);
            for (int i = 0; i < definitions.Count; i++)
            {
                ToolDefinition definition = definitions[i];
                if (definition != null && IsReadOnlyTool(definition.Name))
                {
                    kept.Add(definition);
                }
            }

            return kept;
        }

        /// <summary>
        /// 裁决一次工具调用。Blocked 级风险由调用方在进入这里之前直接拦截；
        /// 本方法只回答“当前档位允许后，是自动执行、询问，还是直接拒绝”。
        /// </summary>
        /// <param name="commandConfined">
        /// 这次调用是否会被限制在工作区内的命令沙箱里执行。为 <c>true</c> 时“仅工作区”档
        /// 直接自动放行：越界写入由 OS 的 ACL / 完整性级别拒绝，不再逐次弹审批。
        /// 只有命令类工具且沙箱确实可用时才由调度器传 <c>true</c>。
        /// </param>
        public static PermissionAccess Evaluate(
            PermissionMode mode,
            ToolApprovalPolicy policy,
            string toolName,
            bool requiresApproval,
            ToolRisk risk,
            bool commandConfined = false)
        {
            PermissionMode normalized = Normalize(mode);

            // 不可编辑优先于全局审批策略：设置里的“从不询问”不能把只读档变成可写档。
            if (normalized == PermissionMode.ReadOnly)
            {
                return IsReadOnlyTool(toolName)
                    ? PermissionAccess.Auto
                    : PermissionAccess.DenyReadOnly;
            }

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
            return mode == PermissionMode.ReadOnly || mode == PermissionMode.FullAccess
                ? mode
                : PermissionMode.WorkspaceWrite;
        }
    }
}
