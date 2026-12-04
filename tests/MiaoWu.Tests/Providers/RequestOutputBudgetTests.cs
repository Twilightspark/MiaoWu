using System.Collections.Generic;
using MiaoWu.Core.Models;
using MiaoWu.Infrastructure.Json;
using MiaoWu.Infrastructure.Providers;
using Xunit;

namespace MiaoWu.Tests.Providers
{
    /// <summary>
    /// 请求体的 <c>max_tokens</c> 统一走 <see cref="ModelOutputBudget"/>：
    /// 模型或请求没填时按窗口推导，超过窗口时夹小，不再回落写死的 4096 / 8192。
    /// </summary>
    public sealed class RequestOutputBudgetTests
    {
        [Fact]
        public void AnthropicDerivesMaxTokensFromTheWindowWhenUnset()
        {
            Assert.Equal(32768, AnthropicMaxTokens(Model(128000, 0)));
        }

        [Fact]
        public void AnthropicClampsAnOversizedBudgetIntoTheWindow()
        {
            // 窗口 128K、模型自报 200K：留出 4K 输入后夹到 123904。
            Assert.Equal(123904, AnthropicMaxTokens(Model(128000, 200000)));
        }

        [Fact]
        public void AnthropicStillSendsAPositiveBudgetWhenTheWindowIsUnknown()
        {
            // 窗口未知时 Clamp 原样返回 0；请求体必须再兜一次，否则 max_tokens=0 会被端点拒绝。
            Assert.Equal(
                ModelOutputBudget.ForContext(0),
                AnthropicMaxTokens(Model(0, 0)));
        }

        [Fact]
        public void AnthropicPrefersThePerRequestBudget()
        {
            string body = LlmRequestJson.BuildAnthropicBody(
                Model(128000, 8192),
                new LlmRequest { Messages = new List<LlmMessage>(), MaxOutputTokens = 2048 });

            Assert.Equal(2048, JsonParser.Parse(body).Get("max_tokens").AsInt());
        }

        private static int AnthropicMaxTokens(ModelDescriptor model)
        {
            string body = LlmRequestJson.BuildAnthropicBody(
                model,
                new LlmRequest { Messages = new List<LlmMessage>() });
            return JsonParser.Parse(body).Get("max_tokens").AsInt();
        }

        private static ModelDescriptor Model(int contextWindow, int maxOutputTokens)
        {
            return new ModelDescriptor
            {
                ProviderId = "p",
                ModelId = "m",
                DisplayName = "测试模型",
                Api = "anthropic-messages",
                ContextWindow = contextWindow,
                MaxOutputTokens = maxOutputTokens
            };
        }
    }
}
