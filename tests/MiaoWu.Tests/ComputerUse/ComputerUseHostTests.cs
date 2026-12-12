using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MiaoWu.Core.Agents;
using MiaoWu.Core.ComputerUse;
using MiaoWu.Infrastructure.ComputerUse;
using MiaoWu.Infrastructure.Conversations;
using Xunit;

namespace MiaoWu.Tests.ComputerUse
{
    public sealed class ComputerUseHostTests : IDisposable
    {
        private readonly string _root;

        public ComputerUseHostTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "miaowu-cu-host-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(_root, true);
            }
            catch (IOException)
            {
            }
        }

        [Fact]
        public void HotkeyRoundTripsAndRejectsReservedOrBareKeys()
        {
            ComputerUseHotkeyGesture gesture;
            string error;
            Assert.True(ComputerUseHotkey.TryParse("ctrl+alt+shift+q", out gesture, out error), error);
            Assert.Equal("Ctrl+Alt+Shift+Q", gesture.Display);
            Assert.Equal(ComputerUseHotkey.ModControl | ComputerUseHotkey.ModAlt | ComputerUseHotkey.ModShift, gesture.Modifiers);
            Assert.Equal(0x51u, gesture.VirtualKey);

            Assert.True(ComputerUseHotkey.TryParse("Alt+F4", out gesture, out error), error);
            Assert.Equal(0x73u, gesture.VirtualKey);

            Assert.False(ComputerUseHotkey.TryParse("Q", out gesture, out error));
            Assert.False(ComputerUseHotkey.TryParse("Ctrl+Alt+Delete", out gesture, out error));
            Assert.False(ComputerUseHotkey.TryParse("Win+L", out gesture, out error));
            Assert.False(ComputerUseHotkey.TryParse("Ctrl+Nope", out gesture, out error));

            Assert.Equal("Ctrl+Alt+Shift+Q", ComputerUseHotkey.NormalizeOrDefault("坏掉的组合"));
        }

        [Fact]
        public void ImageHistoryKeepsOnlyTheTwoNewestPerWindow()
        {
            var history = new List<AgentMessage>();
            for (int i = 0; i < 5; i++)
            {
                history.Add(ToolMessage("window:w1", "a" + i + ".jpg"));
            }

            history.Add(ToolMessage("screen", "s0.jpg"));
            history.Add(ToolMessage("screen", "s1.jpg"));
            history.Add(ToolMessage("screen", "s2.jpg"));

            HashSet<AgentContentBlock> elided = ToolImageHistoryPolicy.SelectElided(history, 2);

            Assert.Equal(4, elided.Count);
            Assert.DoesNotContain(history[3].Blocks[0], elided);
            Assert.DoesNotContain(history[4].Blocks[0], elided);
            Assert.Contains(history[0].Blocks[0], elided);
            Assert.Contains(history[1].Blocks[0], elided);
            Assert.Contains(history[2].Blocks[0], elided);
            // screen 分组独立：只裁剪最旧的一张。
            Assert.Contains(history[5].Blocks[0], elided);
            Assert.DoesNotContain(history[6].Blocks[0], elided);
            Assert.DoesNotContain(history[7].Blocks[0], elided);
        }

        [Fact]
        public void ImageHistoryFallsBackToCaptionForLegacyRows()
        {
            var history = new List<AgentMessage>
            {
                ToolMessage(null, "a.jpg", "旧窗口截图"),
                ToolMessage(null, "b.jpg", "旧窗口截图"),
                ToolMessage(null, "c.jpg", "旧窗口截图")
            };

            HashSet<AgentContentBlock> elided = ToolImageHistoryPolicy.SelectElided(history, 2);
            Assert.Single(elided);
            Assert.Contains(history[0].Blocks[0], elided);
        }

        [Fact]
        public void ConversationJsonRoundTripsImageGroup()
        {
            var block = new AgentContentBlock
            {
                Type = "toolImage",
                ImagePath = "c:\\cache\\a.jpg",
                MimeType = "image/jpeg",
                ImageGroup = "window:1:2:3",
                Caption = "窗口截图"
            };

            MiaoWu.Infrastructure.Json.JsonValue array = MiaoWu.Infrastructure.Json.JsonValue.NewArray();
            array.Add(ConversationJson.WriteBlock(block));
            List<AgentContentBlock> restored = ConversationJson.ReadBlocks(array);
            Assert.Single(restored);
            Assert.Equal("window:1:2:3", restored[0].ImageGroup);
        }

        [Fact]
        public void ConsentPauseAndStopShareOneServiceState()
        {
            var paths = new MiaoWu.Infrastructure.AppPaths(_root);
            var service = new ComputerUseService(
                paths,
                () => new ComputerUseSettings { Enabled = true },
                null);
            try
            {
                service.ConsentChanged += (sender, args) =>
                {
                    if (args.Kind == ComputerUseConsentChangeKind.Requested)
                    {
                        service.ResolveConsent(args.SessionId, true);
                    }
                };

                Assert.True(service.EnsureConsentAsync("s1", CancellationToken.None)
                    .GetAwaiter()
                    .GetResult());
                Assert.True(service.IsConsentGranted("s1"));

                service.PauseAsync("用户接管", CancellationToken.None).GetAwaiter().GetResult();
                Assert.True(service.Activity == null || service.Activity.IsPaused);
                ComputerUseException paused = Assert.Throws<ComputerUseException>(() =>
                    service.ActAsync(
                            new ComputerUseActionRequest { Action = "click", WindowId = "1:2:3" },
                            "s1",
                            CancellationToken.None)
                        .GetAwaiter()
                        .GetResult());
                Assert.Equal(ComputerUseErrorCodes.Paused, paused.Code);

                service.ResumeAsync("s1", CancellationToken.None).GetAwaiter().GetResult();
                Assert.True(service.Activity == null || !service.Activity.IsPaused);
                ComputerUseException stale = Assert.Throws<ComputerUseException>(() =>
                    service.ActAsync(
                            new ComputerUseActionRequest { Action = "click", WindowId = "1:2:3" },
                            "s1",
                            CancellationToken.None)
                        .GetAwaiter()
                        .GetResult());
                Assert.Equal(ComputerUseErrorCodes.StaleSnapshot, stale.Code);

                service.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
                Assert.Null(service.Activity);
            }
            finally
            {
                service.Dispose();
            }
        }

        private static AgentMessage ToolMessage(string group, string path, string caption = null)
        {
            var message = new AgentMessage
            {
                Role = AgentMessageRole.ToolResult,
                ToolName = "computer_state",
                ToolCallId = Guid.NewGuid().ToString("N")
            };
            message.Blocks.Add(new AgentContentBlock
            {
                Type = "toolImage",
                ImagePath = path,
                ImageGroup = group,
                Caption = caption ?? "窗口截图"
            });
            return message;
        }
    }
}
