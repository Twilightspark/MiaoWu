using System;
using MiaoWu.Core.Agents.Subagents;
using Xunit;

namespace MiaoWu.Tests.Agents
{
    /// <summary>
    /// 委派深度的解析与校验（docs/04 §12.4）：根 0、直接子级 1，上限夹到 0–4，
    /// 超限时抛 <c>subagent_depth_exceeded</c>——工具仍然可见，由运行时拒绝。
    /// </summary>
    public sealed class SubagentDepthTests
    {
        [Theory]
        [InlineData(-10, 0)]
        [InlineData(-1, 0)]
        [InlineData(0, 0)]
        [InlineData(1, 1)]
        [InlineData(2, 2)]
        [InlineData(4, 4)]
        [InlineData(5, 4)]
        [InlineData(int.MaxValue, 4)]
        public void NormalizeClampsToSupportedRange(int configured, int expected)
        {
            Assert.Equal(expected, SubagentDepth.Normalize(configured));
        }

        [Theory]
        [InlineData(0, 1)]
        [InlineData(1, 2)]
        [InlineData(3, 4)]
        [InlineData(-2, 1)]
        public void NextReturnsParentDepthPlusOne(int parentDepth, int expected)
        {
            Assert.Equal(expected, SubagentDepth.Next(parentDepth));
        }

        [Theory]
        [InlineData(0, 0, false)]
        [InlineData(0, 1, true)]
        [InlineData(1, 1, false)]
        [InlineData(1, 2, true)]
        [InlineData(0, 4, true)]
        [InlineData(4, 4, false)]
        [InlineData(0, -1, false)]
        public void CanDelegateComparesNextDepthWithLimit(int depth, int maxDepth, bool expected)
        {
            Assert.True(
                SubagentDepth.CanDelegate(depth, maxDepth) == expected,
                "深度 " + depth + "、上限 " + maxDepth + " 的可委派判定不符。");
        }

        [Theory]
        [InlineData(0, 1, 1)]
        [InlineData(1, 1, 0)]
        [InlineData(0, 4, 4)]
        [InlineData(2, 1, 0)]
        [InlineData(4, 4, 0)]
        [InlineData(-1, 2, 2)]
        public void RemainingCountsLayersLeft(int depth, int maxDepth, int expected)
        {
            Assert.Equal(expected, SubagentDepth.Remaining(depth, maxDepth));
        }

        [Fact]
        public void RequireChildDepthReturnsChildDepthWhenAllowed()
        {
            Assert.Equal(1, SubagentDepth.RequireChildDepth(0, 1));
            Assert.Equal(2, SubagentDepth.RequireChildDepth(1, 4));
        }

        [Fact]
        public void RequireChildDepthRejectsBeyondLimit()
        {
            SubagentException exception = Assert.Throws<SubagentException>(
                () => SubagentDepth.RequireChildDepth(1, 1));

            Assert.Equal(SubagentErrorCodes.DepthExceeded, exception.Code);
            Assert.True(
                exception.Message.Contains("深度") && exception.Message.Contains("上限"),
                "超限诊断应说明当前深度与上限，实际：" + exception.Message);
        }

        [Fact]
        public void RequireChildDepthRejectsEverythingWhenMaxDepthIsZero()
        {
            // maxDepth = 0 表示禁止任何委派，根调用也必须被拒绝。
            SubagentException exception = Assert.Throws<SubagentException>(
                () => SubagentDepth.RequireChildDepth(0, 0));

            Assert.Equal(SubagentErrorCodes.DepthExceeded, exception.Code);
        }

        [Fact]
        public void RequireChildDepthClampsCorruptLimit()
        {
            // 损坏的超大上限按 4 处理：不会因为配置坏了就无限委派。
            Assert.Equal(4, SubagentDepth.RequireChildDepth(3, 999));

            SubagentException exception = Assert.Throws<SubagentException>(
                () => SubagentDepth.RequireChildDepth(4, 999));
            Assert.Equal(SubagentErrorCodes.DepthExceeded, exception.Code);
        }

        [Fact]
        public void DepthExceededCarriesActionableGuidance()
        {
            string guidance = SubagentErrorCodes.Guidance(SubagentErrorCodes.DepthExceeded);

            Assert.True(
                !string.IsNullOrWhiteSpace(guidance) && guidance.Contains("不能"),
                "深度超限的错误码应给出「不要再委派」的下一步建议，实际：" + guidance);
        }
    }
}
