using System;
using System.Collections.Generic;

namespace MiaoWu.Core.Agents.Tools
{
    /// <summary>
    /// 计划模式下的工具可见性：只保留只读工具，模型拿不到写文件 / 命令类工具。
    /// 进出计划模式只由用户在权限菜单里切换，模型没有“提交计划并退出”的工具。
    /// </summary>
    public static class PlanModeToolFilter
    {
        /// <summary>计划模式允许的工具名；其余（写文件、命令、定时任务、目标类）一律裁掉。</summary>
        public static readonly IReadOnlyList<string> ReadOnlyToolNames = new[]
        {
            ToolNames.Read,
            ToolNames.ReadImage,
            ToolNames.Glob,
            ToolNames.Grep,
            ToolNames.WebFetch,
            ToolNames.WebSearch,
            ToolNames.Skill,
            ToolNames.WorkingDirectory,
            ToolNames.JobList,
            ToolNames.JobOutput,
            ToolNames.GetGoal,
            ToolNames.Present,
            ToolNames.AskUserQuestion,
            ToolNames.RequestCompaction,
            ToolNames.KnowledgeSearch,
            ToolNames.KnowledgeRead,
            ToolNames.KnowledgeList,
            ToolNames.KnowledgeLint,
            ToolNames.SettingsGet,
            ToolNames.ComputerState
        };

        /// <summary>计划模式下过滤工具声明；关闭时原样返回。</summary>
        public static IReadOnlyList<ToolDefinition> Filter(
            IReadOnlyList<ToolDefinition> definitions,
            bool planMode)
        {
            if (definitions == null)
            {
                return new ToolDefinition[0];
            }

            if (!planMode)
            {
                return definitions;
            }

            var kept = new List<ToolDefinition>(definitions.Count);
            for (int i = 0; i < definitions.Count; i++)
            {
                ToolDefinition definition = definitions[i];
                if (definition != null && ContainsName(ReadOnlyToolNames, definition.Name))
                {
                    kept.Add(definition);
                }
            }

            return kept;
        }

        private static bool ContainsName(IReadOnlyList<string> names, string name)
        {
            for (int i = 0; i < names.Count; i++)
            {
                if (string.Equals(names[i], name, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
