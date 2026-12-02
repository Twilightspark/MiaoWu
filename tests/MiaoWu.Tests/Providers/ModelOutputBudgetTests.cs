using MiaoWu.Core.Models;
using Xunit;

namespace MiaoWu.Tests.Providers
{
    /// <summary>
    /// 输出预算策略：默认值不再写死 8K，而是按窗口推导（DSH 的默认值是适配器级的大值，
    /// MiaoWu 面向任意兼容端点，取“窗口的一半、最高 32K、给输入留 4K”）。
    /// </summary>
    public sealed class ModelOutputBudgetTests
    {
        [Theory]
        [InlineData(128000, 32768)]
        [InlineData(200000, 32768)]
        [InlineData(1000000, 32768)]
        [InlineData(32000, 16000)]
        // 8K 窗口：输出再大也放不下，让位给输入（窗口 - 4K）。
        [InlineData(8192, 4096)]
        // 未知窗口：按默认 128K 计算，不再落到 8K。
        [InlineData(0, 32768)]
        public void DerivesDefaultFromContextWindow(int contextWindow, int expected)
        {
            Assert.Equal(expected, ModelOutputBudget.ForContext(contextWindow));
        }

        [Theory]
        // 模型自报超过窗口：夹到“窗口 - 输入预留”。
        [InlineData(8192, 8192, 4096)]
        // 合法的自报值原样保留。
        [InlineData(1024, 8192, 1024)]
        // 没填：按窗口推导。
        [InlineData(0, 128000, 32768)]
        // 窗口未知：不猜，原样返回。
        [InlineData(8192, 0, 8192)]
        public void ClampsIntoTheWindow(int requested, int contextWindow, int expected)
        {
            Assert.Equal(expected, ModelOutputBudget.Clamp(requested, contextWindow));
        }
    }
}
