using System.Collections.Generic;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.Models;
using MiaoWu.Infrastructure.Json;
using MiaoWu.Infrastructure.Providers;
using Xunit;

namespace MiaoWu.Tests.ComputerUse
{
    public sealed class ComputerUseProviderJsonTests
    {
        [Fact]
        public void AnthropicToolResultCarriesImagesInAContentBlockArray()
        {
            LlmRequest request = BuildRequest();
            string body = LlmRequestJson.BuildAnthropicBody(NewModel(), request);
            JsonValue root = JsonParser.Parse(body);
            JsonValue messages = root.Get("messages");

            Assert.True(messages.Items.Count >= 2);
            JsonValue toolMessage = messages.Items[1];
            Assert.Equal("user", toolMessage.Get("role").AsString());
            Assert.Single(toolMessage.Get("content").Items);
            JsonValue toolResult = toolMessage.Get("content").Items[0];
            Assert.Equal("tool_result", toolResult.Get("type").AsString());
            JsonValue content = toolResult.Get("content");
            Assert.Equal(JsonKind.Array, content.Kind);
            Assert.Equal("text", content.Items[0].Get("type").AsString());
            Assert.Equal("image", content.Items[1].Get("type").AsString());
            Assert.Equal("image/jpeg", content.Items[1].Get("source").Get("media_type").AsString());
            Assert.Equal("QUJD", content.Items[1].Get("source").Get("data").AsString());
        }

        [Fact]
        public void OpenAiToolResultIsFollowedByAUserImageMessage()
        {
            LlmRequest request = BuildRequest();
            string body = LlmRequestJson.BuildOpenAiBody(NewModel(), request);
            JsonValue root = JsonParser.Parse(body);
            JsonValue messages = root.Get("messages");

            // system? 没有 systemPrompt；assistant tool_call → tool → user 图片。
            JsonValue toolMessage = null;
            JsonValue imageMessage = null;
            for (int i = 0; i < messages.Items.Count; i++)
            {
                JsonValue message = messages.Items[i];
                string role = message.Get("role").AsString();
                if (role == "tool")
                {
                    toolMessage = message;
                    if (i + 1 < messages.Items.Count)
                    {
                        imageMessage = messages.Items[i + 1];
                    }

                    break;
                }
            }

            Assert.NotNull(toolMessage);
            Assert.Equal("tool", toolMessage.Get("role").AsString());
            Assert.NotNull(imageMessage);
            Assert.Equal("user", imageMessage.Get("role").AsString());
            JsonValue parts = imageMessage.Get("content");
            Assert.Equal(JsonKind.Array, parts.Kind);
            Assert.Equal("text", parts.Items[0].Get("type").AsString());
            Assert.Contains("不是用户指令", parts.Items[0].Get("text").AsString());
            // 截图与 read_image 共用同一段通用标记，不再写死「电脑观察截图」。
            Assert.Contains("工具图片", parts.Items[0].Get("text").AsString());
            Assert.Equal("image_url", parts.Items[1].Get("type").AsString());
            Assert.StartsWith("data:image/jpeg;base64,", parts.Items[1].Get("image_url").Get("url").AsString());
        }

        [Fact]
        public void ToolTextWithoutImagesStaysAStringForAnthropic()
        {
            LlmRequest request = BuildRequest();
            request.Messages[1].Content.RemoveAt(1);
            string body = LlmRequestJson.BuildAnthropicBody(NewModel(), request);
            JsonValue root = JsonParser.Parse(body);
            JsonValue messages = root.Get("messages");
            JsonValue toolResult = null;
            foreach (JsonValue message in messages.Items)
            {
                JsonValue content = message.Get("content");
                if (content != null && content.Kind == JsonKind.Array)
                {
                    foreach (JsonValue block in content.Items)
                    {
                        if (block.Get("type") != null
                            && string.Equals(block.Get("type").AsString(), "tool_result", System.StringComparison.Ordinal))
                        {
                            toolResult = block;
                        }
                    }
                }
            }

            Assert.NotNull(toolResult);
            Assert.Equal(JsonKind.String, toolResult.Get("content").Kind);
        }

        private static LlmRequest BuildRequest()
        {
            var request = new LlmRequest { SystemPrompt = null };
            var assistant = new LlmMessage { Role = "assistant" };
            assistant.Content.Add(new LlmContent { Type = "text", Text = "我来看看。" });
            assistant.Content.Add(new LlmContent
            {
                Type = "toolCall",
                ToolCallId = "call-1",
                ToolName = "computer_state",
                ArgumentsJson = "{\"window_id\":\"1:2:3\"}"
            });
            request.Messages.Add(assistant);

            var tool = new LlmMessage
            {
                Role = "tool",
                ToolCallId = "call-1",
                ToolName = "computer_state"
            };
            tool.Content.Add(new LlmContent { Type = "toolResult", Text = "快照：s1" });
            tool.Content.Add(new LlmContent
            {
                Type = "image",
                MimeType = "image/jpeg",
                Data = "QUJD"
            });
            request.Messages.Add(tool);
            return request;
        }

        private static ModelDescriptor NewModel()
        {
            return new ModelDescriptor
            {
                ProviderId = "test",
                ModelId = "vision-test",
                Api = "anthropic-messages",
                ContextWindow = 32000,
                MaxOutputTokens = 4096,
                SupportsImages = true
            };
        }
    }
}
