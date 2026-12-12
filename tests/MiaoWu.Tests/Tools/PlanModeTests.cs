using System;
using System.Collections.Generic;
using MiaoWu.Core.Agents.Tools;
using Xunit;

namespace MiaoWu.Tests.Tools
{
    /// <summary>计划模式：工具白名单只留只读工具，没有任何“提交计划并退出”的工具。</summary>
    public sealed class PlanModeTests
    {
        [Fact]
        public void FilterKeepsOnlyReadOnlyTools()
        {
            IReadOnlyList<ToolDefinition> definitions = new[]
            {
                Definition(ToolNames.Read),
                Definition(ToolNames.ReadImage),
                Definition(ToolNames.Grep),
                Definition(ToolNames.WebFetch),
                Definition(ToolNames.Write),
                Definition(ToolNames.Pwsh),
                Definition(ToolNames.CreateGoal),
                // 旧版本的退出工具：即便别处还塞进清单，也必须被裁掉。
                Definition("exit_plan_mode")
            };

            IReadOnlyList<ToolDefinition> filtered = PlanModeToolFilter.Filter(definitions, true);

            var names = new List<string>();
            for (int i = 0; i < filtered.Count; i++)
            {
                names.Add(filtered[i].Name);
            }

            Assert.Equal(4, names.Count);
            Assert.Contains(ToolNames.Read, names);
            Assert.Contains(ToolNames.ReadImage, names);
            Assert.Contains(ToolNames.Grep, names);
            Assert.Contains(ToolNames.WebFetch, names);
            Assert.DoesNotContain(ToolNames.Write, names);
            Assert.DoesNotContain(ToolNames.Pwsh, names);
            Assert.DoesNotContain(ToolNames.CreateGoal, names);
            Assert.DoesNotContain("exit_plan_mode", names);
        }

        [Fact]
        public void ReadOnlyWhitelistExcludesMutatingTools()
        {
            // 白名单是计划模式唯一的“能做什么”来源：写文件、命令、定时任务、
            // 目标与设置写入都不在里面；退出计划模式也只能由用户切菜单。
            foreach (string name in new[]
            {
                ToolNames.Write,
                ToolNames.Edit,
                ToolNames.Pwsh,
                ToolNames.ScheduleCreate,
                ToolNames.ScheduleEdit,
                ToolNames.CreateGoal,
                ToolNames.UpdateGoal,
                ToolNames.SettingsSet,
                "exit_plan_mode"
            })
            {
                Assert.DoesNotContain(name, PlanModeToolFilter.ReadOnlyToolNames);
            }
        }

        [Fact]
        public void FilterIsPassThroughWhenPlanModeIsOff()
        {
            IReadOnlyList<ToolDefinition> definitions = new[]
            {
                Definition(ToolNames.Write),
                Definition(ToolNames.Pwsh)
            };

            Assert.Same(definitions, PlanModeToolFilter.Filter(definitions, false));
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
