using System;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Infrastructure.Tools;
using Xunit;

namespace MiaoWu.Tests.Tools
{
    /// <summary>工具行投影：标题、调用摘要与结果摘要。</summary>
    public sealed class ToolPresentationBuilderTests
    {
        [Theory]
        [InlineData(ToolNames.Read, "读取文件")]
        [InlineData(ToolNames.ReadImage, "查看图片")]
        [InlineData(ToolNames.Pwsh, "执行命令")]
        [InlineData(ToolNames.WebSearch, "搜索网页")]
        [InlineData(ToolNames.ScheduleCreate, "新建定时任务")]
        public void TitlesMatchToolNames(string toolName, string expected)
        {
            Assert.Equal(expected, ToolPresentationBuilder.ProjectCall(toolName, null).Title);
        }

        [Fact]
        public void CallSummaryPrefersTheActionObject()
        {
            Assert.Equal("README.md",
                ToolPresentationBuilder.ProjectCall(ToolNames.Read, "{\"path\":\"README.md\"}").Summary);
            Assert.Equal("docs/shot.png",
                ToolPresentationBuilder.ProjectCall(ToolNames.ReadImage, "{\"path\":\"docs/shot.png\"}").Summary);
            Assert.Equal("miao wu",
                ToolPresentationBuilder.ProjectCall(ToolNames.WebSearch, "{\"query\":\"miao wu\",\"max_results\":3}").Summary);
            Assert.Equal("pattern · src",
                ToolPresentationBuilder.ProjectCall(ToolNames.Grep, "{\"pattern\":\"pattern\",\"path\":\"src\"}").Summary);
            Assert.Equal("日报",
                ToolPresentationBuilder.ProjectCall(ToolNames.ScheduleCreate, "{\"title\":\"日报\",\"prompt\":\"x\"}").Summary);
            Assert.Equal("2 个文件",
                ToolPresentationBuilder.ProjectCall(ToolNames.Present, "{\"files\":[{\"path\":\"a\"},{\"path\":\"b\"}]}").Summary);

            // 参数不是合法 JSON 时仍要有标题，摘要留空。
            ToolPresentation broken = ToolPresentationBuilder.ProjectCall(ToolNames.Read, "{ not json");
            Assert.Equal("读取文件", broken.Title);
            Assert.Equal(string.Empty, broken.Summary);
        }

        [Fact]
        public void PwshSummaryPrefersTheModelDescription()
        {
            // 与 DSH 的 pwsh 工具行一致：摘要用 description（这条命令做什么），
            // 旧调用没有 description 时退回命令原文。
            Assert.Equal("列出当前目录文件", ToolPresentationBuilder.ProjectCall(
                ToolNames.Pwsh,
                "{\"description\":\"列出当前目录文件\",\"command\":\"Get-ChildItem\"}").Summary);
            Assert.Equal("Get-ChildItem", ToolPresentationBuilder.ProjectCall(
                ToolNames.Pwsh,
                "{\"command\":\"Get-ChildItem\"}").Summary);
        }

        [Theory]
        [InlineData(ToolNames.WebFetch, true)]
        [InlineData(ToolNames.WebSearch, true)]
        [InlineData(ToolNames.Read, false)]
        [InlineData(ToolNames.Grep, false)]
        [InlineData(ToolNames.Pwsh, false)]
        [InlineData(ToolNames.Write, false)]
        public void OnlyExternalSourcesAreFlaggedAsUntrusted(string toolName, bool external)
        {
            // 行内「不可信内容」标签只标外部来源：命令与本地读文件逐条标标签只会变成噪声，
            // 模型侧的注入提示（ToolResult.IsUntrusted）不受这里影响。
            Assert.Equal(external, ToolPresentationBuilder.IsExternalContent(toolName));
        }

        [Fact]
        public void ResultSummariesDescribeWhatHappened()
        {
            Assert.Equal("已读取 3 行", ToolPresentationBuilder.ProjectResult(
                ToolNames.Read,
                ToolResult.Success(new ToolCall { Id = "c", Name = ToolNames.Read }, "a\nb\nc", null, true, false)));

            Assert.Equal("已查看图片", ToolPresentationBuilder.ProjectResult(
                ToolNames.ReadImage,
                ToolResult.Success(new ToolCall { Id = "c", Name = ToolNames.ReadImage }, "图片：a.png", null, true, false)));

            Assert.Equal("图片过大", ToolPresentationBuilder.ProjectResult(
                ToolNames.ReadImage,
                ToolResult.Failure(
                    new ToolCall { Id = "c", Name = ToolNames.ReadImage },
                    ToolResultStatus.Failed,
                    "image_too_large",
                    "太大")));

            Assert.Equal("退出码 2", ToolPresentationBuilder.ProjectResult(
                ToolNames.Pwsh,
                ToolResult.Success(new ToolCall { Id = "c", Name = ToolNames.Pwsh }, "boom\n[exit code: 2]", null, true, false)));

            Assert.Equal("已创建", ToolPresentationBuilder.ProjectResult(
                ToolNames.ScheduleCreate,
                ToolResult.Success(new ToolCall { Id = "c", Name = ToolNames.ScheduleCreate }, "已创建定时任务", null, true, false)));

            var call = new ToolCall { Id = "c", Name = ToolNames.Read };
            Assert.Equal("超时", ToolPresentationBuilder.ProjectResult(
                ToolNames.Read,
                ToolResult.Failure(call, ToolResultStatus.Failed, "tool_timeout", "超过 30 秒")));
            Assert.Equal("已取消", ToolPresentationBuilder.ProjectResult(
                ToolNames.Read,
                ToolResult.Failure(call, ToolResultStatus.Cancelled, "cancelled", "取消")));
            Assert.Equal("已拒绝", ToolPresentationBuilder.ProjectResult(
                ToolNames.Read,
                ToolResult.Failure(call, ToolResultStatus.Denied, null, "用户拒绝")));
        }
    }
}
