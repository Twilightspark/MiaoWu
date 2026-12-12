using System.Collections.Generic;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.Prompt;
using Xunit;

namespace MiaoWu.Tests.Prompt
{
    /// <summary>
    /// 系统提示只放会话内稳定的内容。模式 / 权限 / 工具数量这些会切换的运行时事实
    /// 走 runtime-context 快照，不再改写稳定前缀——这组用例固定这条边界。
    /// </summary>
    public sealed class SystemPromptBuilderTests
    {
        [Fact]
        public void BuildKeepsOnlyStablePrefix()
        {
            string prompt = SystemPromptBuilder.Build(
                "你是测试助手。",
                @"D:\ws",
                Definitions("read", "write"),
                new SystemPromptBlocks
                {
                    HardConstraints = "必须逐字保留验收标准。",
                    SkillCatalog = new[] { "office-wps: 文档处理" }
                });

            Assert.Contains("你是测试助手。", prompt);
            Assert.Contains("<cwd>D:\\ws</cwd>", prompt);
            Assert.Contains("- read:", prompt);
            Assert.Contains("<skills>", prompt);
            Assert.Contains("<hard-constraints>", prompt);

            // 回答里的富内容围栏（图表 / 文件索引 / 图片）是稳定能力说明，必须常驻稳定前缀。
            Assert.Contains("<rich-content>", prompt);
            Assert.Contains("```chart", prompt);
            Assert.Contains("```files", prompt);
            Assert.Contains("```image", prompt);
            // 大数据走数据文件引用，避免把整张表塞进回答。
            Assert.Contains("\"data\":", prompt);
            Assert.Contains("等距抽样", prompt);

            // 会切换的运行时事实一个都不能回到稳定前缀里。
            Assert.DoesNotContain("<state>", prompt);
            Assert.DoesNotContain("<plan-mode>", prompt);
            Assert.DoesNotContain("<permission>", prompt);
            Assert.DoesNotContain("<model-route>", prompt);
            Assert.DoesNotContain("<system-reminder>", prompt);
        }

        [Fact]
        public void BuildWithoutToolsKeepsPreambleAndWorkspaceOnly()
        {
            string prompt = SystemPromptBuilder.Build("你是测试助手。", @"D:\ws", null);

            Assert.Contains("你是测试助手。", prompt);
            Assert.Contains("<cwd>D:\\ws</cwd>", prompt);
            Assert.DoesNotContain("<tools>", prompt);
            Assert.DoesNotContain("<rules>", prompt);
        }

        private static IReadOnlyList<ToolDefinition> Definitions(params string[] names)
        {
            var list = new List<ToolDefinition>();
            foreach (string name in names)
            {
                list.Add(new ToolDefinition
                {
                    Name = name,
                    Description = name + " 工具",
                    PromptSnippet = name + " 工具",
                    ParametersJson = "{\"type\":\"object\"}",
                    Risk = ToolRisk.Low
                });
            }

            return list;
        }
    }
}
