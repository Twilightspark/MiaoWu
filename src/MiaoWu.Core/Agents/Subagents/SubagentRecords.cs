using System;
using System.Collections.Generic;
using MiaoWu.Core.Agents.Tools;

namespace MiaoWu.Core.Agents.Subagents
{
    /// <summary>
    /// 父会话日志里的一条 <c>subagent.catalog</c>：只记成员关系，不记状态。
    /// 状态永远从子会话本身读，目录不会撒谎。
    /// </summary>
    public sealed class SubagentCatalogEntry
    {
        /// <summary>记录版本；读取器只认 1，未知版本整条忽略。</summary>
        public const int CurrentVersion = 1;

        public int Version { get; set; }

        public string ChildSessionId { get; set; }

        public DateTimeOffset ChildCreatedAt { get; set; }

        public SubagentMode Mode { get; set; }

        /// <summary>单段名字；P0 实际总是有名字（省略时由运行时补 <c>agent-N</c>）。</summary>
        public string Name { get; set; }

        /// <summary>创建时的展示标签（工具参数 description）。</summary>
        public string Label { get; set; }

        public int Depth { get; set; }

        /// <summary>是否带父级前缀（fork 为 true）。</summary>
        public bool Seeded { get; set; }

        public SubagentCatalogEntry Clone()
        {
            return new SubagentCatalogEntry
            {
                Version = CurrentVersion,
                ChildSessionId = ChildSessionId,
                ChildCreatedAt = ChildCreatedAt,
                Mode = Mode,
                Name = Name,
                Label = Label,
                Depth = Depth,
                Seeded = Seeded
            };
        }

        /// <summary>刷新清洗：缺 childId 的条目没有意义，返回 <c>null</c>。</summary>
        public static SubagentCatalogEntry Normalize(SubagentCatalogEntry entry)
        {
            if (entry == null || string.IsNullOrWhiteSpace(entry.ChildSessionId))
            {
                return null;
            }

            entry.Version = CurrentVersion;
            entry.Name = string.IsNullOrWhiteSpace(entry.Name) ? null : entry.Name.Trim();
            entry.Label = string.IsNullOrWhiteSpace(entry.Label)
                ? (entry.Name ?? entry.ChildSessionId)
                : entry.Label.Trim();
            if (entry.Depth < 1)
            {
                entry.Depth = 1;
            }

            return entry;
        }
    }

    /// <summary>
    /// 子会话日志里的一条 <c>subagent.descriptor</c>：身份与可恢复组装，log-only。
    /// 三条纪律：首条权威、只快照显式字段、加字段必须升版本。
    /// </summary>
    public sealed class SubagentDescriptor
    {
        /// <summary>记录版本；读取器只认 1，缺失或版本不认识一律拒绝恢复。</summary>
        public const int CurrentVersion = 1;

        public int Version { get; set; }

        public SubagentMode Mode { get; set; }

        /// <summary>后端名（MiaoWu 只有 <c>spawn</c> / <c>fork</c>，与 <see cref="Mode"/> 同义，留作协议位）。</summary>
        public string Provider { get; set; }

        public string Label { get; set; }

        public string Name { get; set; }

        public string ParentSessionId { get; set; }

        public int Depth { get; set; }

        public bool Seeded { get; set; }

        public string AgentProvider { get; set; }

        public string AgentModel { get; set; }

        public string AgentReasoningEffort { get; set; }

        public SubagentDescriptor Clone()
        {
            return new SubagentDescriptor
            {
                Version = CurrentVersion,
                Mode = Mode,
                Provider = Provider,
                Label = Label,
                Name = Name,
                ParentSessionId = ParentSessionId,
                Depth = Depth,
                Seeded = Seeded,
                AgentProvider = AgentProvider,
                AgentModel = AgentModel,
                AgentReasoningEffort = AgentReasoningEffort
            };
        }

        public static SubagentDescriptor Normalize(SubagentDescriptor descriptor)
        {
            if (descriptor == null || string.IsNullOrWhiteSpace(descriptor.ParentSessionId))
            {
                return null;
            }

            descriptor.Version = CurrentVersion;
            descriptor.Name = string.IsNullOrWhiteSpace(descriptor.Name) ? null : descriptor.Name.Trim();
            descriptor.Label = string.IsNullOrWhiteSpace(descriptor.Label)
                ? (descriptor.Name ?? string.Empty)
                : descriptor.Label.Trim();
            if (string.IsNullOrWhiteSpace(descriptor.Provider))
            {
                descriptor.Provider = SubagentModeText.ToWire(descriptor.Mode);
            }

            if (descriptor.Depth < 1)
            {
                descriptor.Depth = 1;
            }

            return descriptor;
        }
    }

    /// <summary>
    /// 子会话日志里的一条 <c>subagent.policy</c>：委派边界上抓到的权限快照。
    /// 子级的有效策略只从它自己的日志就能重建（与 DSH 的同一条不变式）。
    /// </summary>
    public sealed class SubagentDelegatedScope
    {
        public const int CurrentVersion = 1;

        public int Version { get; set; }

        /// <summary>父级创建时的权限档位；之后父级切档不影响本子级。</summary>
        public PermissionMode PermissionMode { get; set; }

        /// <summary>
        /// 固定 <c>deny</c>：子级没有人可以审批，需要审批的操作直接拒绝。
        /// 注意这不是 <see cref="ToolApprovalPolicy.Never"/>（那是 fail-open，语义相反）。
        /// </summary>
        public string Approval { get; set; }

        /// <summary><c>workspace-write</c> / <c>danger-full-access</c>；描述命令与文件被限制的范围。</summary>
        public string Sandbox { get; set; }

        public const string ApprovalDeny = "deny";

        public const string SandboxWorkspaceWrite = "workspace-write";

        public const string SandboxDangerFullAccess = "danger-full-access";

        public SubagentDelegatedScope Clone()
        {
            return new SubagentDelegatedScope
            {
                Version = CurrentVersion,
                PermissionMode = PermissionMode,
                Approval = Approval,
                Sandbox = Sandbox
            };
        }

        /// <summary>从父级的权限档位推导子级范围：档位继承，沙箱跟随档位。</summary>
        public static SubagentDelegatedScope FromParent(PermissionMode parentMode)
        {
            PermissionMode normalized = PermissionPolicy.Normalize(parentMode);
            return new SubagentDelegatedScope
            {
                Version = CurrentVersion,
                PermissionMode = normalized,
                Approval = ApprovalDeny,
                Sandbox = normalized == PermissionMode.FullAccess
                    ? SandboxDangerFullAccess
                    : SandboxWorkspaceWrite
            };
        }

        public static SubagentDelegatedScope Normalize(SubagentDelegatedScope scope)
        {
            if (scope == null)
            {
                return null;
            }

            scope.Version = CurrentVersion;
            scope.Approval = ApprovalDeny;
            if (string.IsNullOrWhiteSpace(scope.Sandbox))
            {
                scope.Sandbox = scope.PermissionMode == PermissionMode.FullAccess
                    ? SandboxDangerFullAccess
                    : SandboxWorkspaceWrite;
            }

            return scope;
        }
    }

    /// <summary>枚举与 JSON 文本之间的转换；读写两侧共用同一套拼写。</summary>
    public static class SubagentModeText
    {
        public const string Spawn = "spawn";
        public const string Fork = "fork";

        public static string ToWire(SubagentMode mode)
        {
            return mode == SubagentMode.Fork ? Fork : Spawn;
        }

        public static SubagentMode Parse(string text)
        {
            return string.Equals(text, Fork, StringComparison.OrdinalIgnoreCase)
                ? SubagentMode.Fork
                : SubagentMode.Spawn;
        }
    }

    /// <summary>状态、结算原因与错误码的稳定文本（目录树、工具结果与通知共用）。</summary>
    public static class SubagentStatusText
    {
        public static string ToWire(SubagentStatus status)
        {
            switch (status)
            {
                case SubagentStatus.Starting:
                    return "starting";
                case SubagentStatus.Running:
                    return "running";
                case SubagentStatus.Unavailable:
                    return "unavailable";
                default:
                    return "inactive";
            }
        }

        public static SubagentStatus ParseStatus(string text)
        {
            switch ((text ?? string.Empty).ToLowerInvariant())
            {
                case "starting":
                    return SubagentStatus.Starting;
                case "running":
                    return SubagentStatus.Running;
                case "unavailable":
                    return SubagentStatus.Unavailable;
                default:
                    return SubagentStatus.Inactive;
            }
        }

        public static string ToWire(SubagentStopReason reason)
        {
            switch (reason)
            {
                case SubagentStopReason.Aborted:
                    return "aborted";
                case SubagentStopReason.MaxTokens:
                    return "max_tokens";
                case SubagentStopReason.Refusal:
                    return "refusal";
                case SubagentStopReason.Error:
                    return "error";
                default:
                    return "completed";
            }
        }

        public static SubagentStopReason ParseStopReason(string text)
        {
            switch ((text ?? string.Empty).ToLowerInvariant())
            {
                case "aborted":
                    return SubagentStopReason.Aborted;
                case "max_tokens":
                case "maxtokens":
                    return SubagentStopReason.MaxTokens;
                case "refusal":
                    return SubagentStopReason.Refusal;
                case "error":
                    return SubagentStopReason.Error;
                default:
                    return SubagentStopReason.Completed;
            }
        }

        /// <summary><c>list_agents</c> 行里的状态词。</summary>
        public static string Display(SubagentStatus status)
        {
            switch (status)
            {
                case SubagentStatus.Starting:
                    return "starting";
                case SubagentStatus.Running:
                    return "running";
                case SubagentStatus.Unavailable:
                    return "unavailable";
                default:
                    return "inactive";
            }
        }
    }

    /// <summary>从会话记录恢复一个子级所需的全部事实（descriptor + policy）。</summary>
    public sealed class SubagentResumeInfo
    {
        public bool Found { get; set; }

        public string Diagnostic { get; set; }

        public SubagentDescriptor Descriptor { get; set; }

        public SubagentDelegatedScope Scope { get; set; }
    }

    /// <summary>树的成员关系：一个会话到直接子级的映射（catalog 的内存形态）。</summary>
    public sealed class SubagentChildList
    {
        public SubagentChildList()
        {
            Children = new List<SubagentCatalogEntry>();
        }

        public List<SubagentCatalogEntry> Children { get; private set; }

        public void Add(SubagentCatalogEntry entry)
        {
            SubagentCatalogEntry normalized = SubagentCatalogEntry.Normalize(entry);
            if (normalized == null)
            {
                return;
            }

            foreach (SubagentCatalogEntry existing in Children)
            {
                // 同一 childId 只保留第一条（成员关系只追加一次；重复行不产生第二个成员）。
                if (string.Equals(existing.ChildSessionId, normalized.ChildSessionId, StringComparison.Ordinal))
                {
                    return;
                }
            }

            Children.Add(normalized);
        }
    }
}
