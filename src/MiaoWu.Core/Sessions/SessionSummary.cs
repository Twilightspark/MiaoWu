using System;
using MiaoWu.Core.Conversations;

namespace MiaoWu.Core.Sessions
{
    /// <summary>
    /// 左栏会话列表需要的最小会话信息。P3 的完整会话索引会实现同一形状，
    /// 因此 P2 的列表、分组与选中状态可以直接复用。
    /// </summary>
    public sealed class SessionSummary
    {
        public string Id { get; set; }

        public string WorkspaceId { get; set; }

        public string Title { get; set; }

        /// <summary>最后更新时间（本地时间），用于分组与时间显示。</summary>
        public DateTime UpdatedAt { get; set; }

        public bool IsPinned { get; set; }

        /// <summary>已归档的会话默认不出现在最近会话里，可在列表底部展开。</summary>
        public bool IsArchived { get; set; }

        public bool IsUnread { get; set; }

        public bool HasPendingApproval { get; set; }

        // ---- 子智能体（docs/02 §20.1）：左栏父行下面的内联子树与中栏面包屑都读这些字段 ----

        /// <summary>会话种类：<see cref="ConversationKind.Root"/> / Fork / Subagent。</summary>
        public ConversationKind Kind { get; set; }

        /// <summary>子智能体的直接创建者会话 id；普通会话为空。</summary>
        public string SubagentParentSessionId { get; set; }

        /// <summary>子智能体的单段名字。</summary>
        public string SubagentName { get; set; }

        /// <summary>子智能体的展示标签（工具参数 description）。</summary>
        public string SubagentLabel { get; set; }

        /// <summary>子智能体的深度（根 0，直接子级 1）。</summary>
        public int SubagentDepth { get; set; }

        /// <summary>这个会话有多少个直接子级（catalog 成员数）。</summary>
        public int SubagentCount { get; set; }

        /// <summary>子会话行显示的标题：优先标签，其次名字，最后会话标题。</summary>
        public string GetSubagentDisplayLabel()
        {
            if (!string.IsNullOrWhiteSpace(SubagentLabel))
            {
                return SubagentLabel;
            }

            if (!string.IsNullOrWhiteSpace(SubagentName))
            {
                return SubagentName;
            }

            return string.IsNullOrWhiteSpace(Title) ? Id : Title;
        }

        public SessionSummary Clone()
        {
            return new SessionSummary
            {
                Id = Id,
                WorkspaceId = WorkspaceId,
                Title = Title,
                UpdatedAt = UpdatedAt,
                IsPinned = IsPinned,
                IsArchived = IsArchived,
                IsUnread = IsUnread,
                HasPendingApproval = HasPendingApproval,
                Kind = Kind,
                SubagentParentSessionId = SubagentParentSessionId,
                SubagentName = SubagentName,
                SubagentLabel = SubagentLabel,
                SubagentDepth = SubagentDepth,
                SubagentCount = SubagentCount
            };
        }
    }
}
