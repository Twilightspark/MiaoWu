using System;
using System.Globalization;
using System.Text;
using MiaoWu.Core.Context;

namespace MiaoWu.Core.Agents.Subagents
{
    /// <summary>
    /// 身份上下文 / 委派声明 / 深度提示 / 返回指导的逐字文案。
    /// 身份与声明走运行时上下文快照（不改系统提示、不打掉稳定前缀），
    /// 返回指导追加在子级初始任务末尾。
    /// </summary>
    public static class SubagentIdentityText
    {
        /// <summary>根 / 子级的身份段（运行时快照，order 118）。</summary>
        public static string BuildIdentity(SubagentIdentity self)
        {
            if (self == null)
            {
                return null;
            }

            var builder = new StringBuilder();
            if (self.Depth <= 0 || string.IsNullOrEmpty(self.ParentName))
            {
                builder.Append("你是本协作树的根智能体。你的名字是 \"")
                    .Append(string.IsNullOrWhiteSpace(self.Name) ? SubagentNames.Root : self.Name)
                    .Append("\"。");
            }
            else
            {
                builder.Append("你是由智能体 \"").Append(self.ParentName).Append("\" 委派的子智能体。")
                    .Append("\n你的名字是 \"").Append(self.Name).Append("\"。");
                string root = string.IsNullOrWhiteSpace(self.RootName)
                    ? SubagentNames.Root
                    : self.RootName;
                builder.Append("\n本协作树的根智能体是 \"").Append(root).Append("\"。");
            }

            builder.Append("\n\n要给其他智能体发消息，用 send_message({ agent: \"<名字>\", message: \"...\" })。");
            builder.Append("\n用 list_agents({}) 查看协作者的名字。");
            return builder.ToString();
        }

        /// <summary>
        /// 委派声明（子级运行时快照，紧随身份段）：权限在启动时冻结，
        /// 需要审批的操作会被自动拒绝，不要在回答里反复重试。
        /// </summary>
        public static string BuildDelegationDeclaration(SubagentIdentity self)
        {
            if (self == null || self.Depth <= 0)
            {
                return null;
            }

            return "你是被委派的子智能体：权限范围在启动时就已固定，无法在本会话内放宽——"
                + "需要审批的操作会被自动拒绝。当任务需要超出该范围的访问时，不要重试被拒绝的操作；"
                + "在回答里说明这个限制，交给委派的智能体处理。";
        }

        /// <summary>达到深度上限时的提示；还能委派时返回 <c>null</c>。</summary>
        public static string BuildDepthHint(SubagentIdentity self, int maxDepth)
        {
            if (self == null)
            {
                return null;
            }

            int depth = self.Depth < 0 ? 0 : self.Depth;
            if (SubagentDepth.CanDelegate(depth, maxDepth))
            {
                return null;
            }

            return "`subagent` 的委派深度：当前 "
                + depth.ToString(CultureInfo.InvariantCulture)
                + "，上限 "
                + SubagentDepth.Normalize(maxDepth).ToString(CultureInfo.InvariantCulture)
                + "，剩余 0 层。在这个深度不要再调用 `subagent`；直接完成工作。";
        }

        /// <summary>追加在子级初始任务末尾的返回指导。</summary>
        public const string ReturnGuidance =
            "如果父智能体还在线，你的最终回答会被自动投递。把结果与相关证据写进那条回答里；"
            + "父智能体不会收到你的完整记录、工具输出或思考。如果你的最后一个动作是给父智能体发消息，"
            + "完成通知会省略你的最终回答——那就把结果与相关证据写进那条消息。";

        /// <summary>
        /// 计划模式下的补充说明：子智能体工具在计划模式里被裁掉，
        /// 模型必须知道这是模式限制，不是工具缺失。
        /// </summary>
        public const string PlanModeUnavailable =
            "子智能体工具在计划模式下不可用（委派会让被委派者绕过只读限制）；这是模式限制，不要尝试调用 subagent。";
    }

    /// <summary>
    /// 身份与委派声明来源（order 118，紧跟审批策略之后）。根与子级都渲染身份；
    /// 只有子级追加「权限已冻结」声明。没有注入身份时不渲染。
    /// </summary>
    public sealed class SubagentIdentityRuntimeContextSource : IRuntimeContextSource
    {
        public string Name
        {
            get { return "subagent:identity"; }
        }

        public int Order
        {
            get { return 118; }
        }

        public string Build(RuntimeContextRequest request)
        {
            SubagentIdentity self = request == null ? null : request.Self;
            if (self == null)
            {
                return null;
            }

            string identity = SubagentIdentityText.BuildIdentity(self);
            string declaration = request.IsDelegatedChild
                ? SubagentIdentityText.BuildDelegationDeclaration(self)
                : null;
            if (string.IsNullOrEmpty(declaration))
            {
                return identity;
            }

            return identity + "\n\n" + declaration;
        }
    }

    /// <summary>
    /// 深度提示来源（order 119）：只剩 0 层时提醒模型不要再委派。
    /// 工具仍然可见（与 DSH 一致），由运行时在启动时拒绝。
    /// </summary>
    public sealed class SubagentDepthRuntimeContextSource : IRuntimeContextSource
    {
        public string Name
        {
            get { return "subagent:depth"; }
        }

        public int Order
        {
            get { return 119; }
        }

        public string Build(RuntimeContextRequest request)
        {
            return request == null ? null : SubagentIdentityText.BuildDepthHint(request.Self, request.MaxDepth);
        }
    }
}
