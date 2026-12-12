using System;
using MiaoWu.Core.Agents.Tools;
using MiaoWu.Core.ComputerUse;
using Xunit;

namespace MiaoWu.Tests.ComputerUse
{
    public sealed class ComputerUsePolicyTests
    {
        [Fact]
        public void WindowIdRoundTripsAndRejectsGarbage()
        {
            var hwnd = new IntPtr(0x1A2B3C);
            string id = ComputerUsePolicy.BuildWindowId(4321, 638000000000000000L, hwnd);
            Assert.Equal("4321:638000000000000000:1a2b3c", id);

            int pid;
            long start;
            long parsed;
            Assert.True(ComputerUsePolicy.TryParseWindowId(id, out pid, out start, out parsed));
            Assert.Equal(4321, pid);
            Assert.Equal(638000000000000000L, start);
            Assert.Equal(hwnd.ToInt64(), parsed);

            Assert.False(ComputerUsePolicy.TryParseWindowId("notepad.exe", out pid, out start, out parsed));
            Assert.False(ComputerUsePolicy.TryParseWindowId("0:1:2", out pid, out start, out parsed));
            Assert.False(ComputerUsePolicy.TryParseWindowId("12:--1:2", out pid, out start, out parsed));
            Assert.False(ComputerUsePolicy.TryParseWindowId(null, out pid, out start, out parsed));
        }

        [Fact]
        public void RelativeScreenshotAndAbsoluteCoordinatesAreConverted()
        {
            Assert.Equal(100, ComputerUsePolicy.RelativeToScreen(0, 100, 800));
            Assert.Equal(899, ComputerUsePolicy.RelativeToScreen(999, 100, 800));
            Assert.Equal(500, ComputerUsePolicy.RelativeToScreen(500, 100, 800));
            Assert.Equal(100, ComputerUsePolicy.RelativeToScreen(-10, 100, 800));
            Assert.Equal(899, ComputerUsePolicy.RelativeToScreen(5000, 100, 800));

            // 1280 宽截图来自 1600 宽的窗口：截图 640px → 屏幕偏移 800px。
            Assert.Equal(800, ComputerUsePolicy.ScreenshotToScreen(640, 0, 1600, 1280));
            Assert.Equal(100, ComputerUsePolicy.ScreenshotToScreen(0, 100, 1600, 1280));

            Assert.Equal(0, ComputerUsePolicy.ScreenToAbsolute(0, 0, 1920));
            Assert.Equal(65535, ComputerUsePolicy.ScreenToAbsolute(1920, 0, 1920));
            Assert.Equal(0, ComputerUsePolicy.ScreenToAbsolute(-50, 0, 1920));
        }

        [Theory]
        [InlineData("ctrl+shift+a", true, false, false, "a")]
        [InlineData("alt+f4", false, true, false, "f4")]
        [InlineData("enter", false, false, false, "enter")]
        [InlineData("Ctrl+Alt+Delete", true, true, false, "delete")]
        [InlineData("win+l", false, false, true, "l")]
        public void ParsesKeyStrokes(
            string text,
            bool ctrl,
            bool alt,
            bool win,
            string key)
        {
            ComputerUseKeyStroke stroke;
            Assert.True(ComputerUseKeyStroke.TryParse(text, out stroke));
            Assert.Equal(ctrl, stroke.Ctrl);
            Assert.Equal(alt, stroke.Alt);
            Assert.Equal(win, stroke.Win);
            Assert.Equal(key, stroke.Key);
        }

        [Fact]
        public void BlocksReservedAndDangerousKeys()
        {
            Assert.True(ComputerUsePolicy.IsDangerousKey("win+l"));
            Assert.True(ComputerUsePolicy.IsDangerousKey("ctrl+alt+delete"));
            Assert.True(ComputerUsePolicy.IsDangerousKey("alt+f4"));
            Assert.True(ComputerUsePolicy.IsDangerousKey("ctrl+w"));
            Assert.True(ComputerUsePolicy.IsDangerousKey("win+e"));
            Assert.False(ComputerUsePolicy.IsDangerousKey("ctrl+s"));
            Assert.False(ComputerUsePolicy.IsDangerousKey("enter"));
        }

        [Fact]
        public void ActionRiskMatchesTheSafetyTable()
        {
            Assert.Equal(ToolRisk.Low, ComputerUsePolicy.EvaluateActionRisk("wait", null, "left", 1, "auto"));
            Assert.Equal(ToolRisk.Low, ComputerUsePolicy.EvaluateActionRisk("move", null, "left", 1, "auto"));
            Assert.Equal(ToolRisk.Low, ComputerUsePolicy.EvaluateActionRisk("scroll", null, "left", 1, "auto"));
            Assert.Equal(ToolRisk.Medium, ComputerUsePolicy.EvaluateActionRisk("click", null, "left", 1, "auto"));
            Assert.Equal(ToolRisk.Medium, ComputerUsePolicy.EvaluateActionRisk("click", null, "left", 2, "auto"));
            Assert.Equal(ToolRisk.Medium, ComputerUsePolicy.EvaluateActionRisk("type", null, "left", 1, "auto"));
            Assert.Equal(ToolRisk.High, ComputerUsePolicy.EvaluateActionRisk("key", "alt+f4", "left", 1, "auto"));
            Assert.Equal(ToolRisk.High, ComputerUsePolicy.EvaluateActionRisk("click", null, "left", 1, "foreground"));
        }

        [Fact]
        public void BlacklistCoversTerminalsAndSecurityWindows()
        {
            Assert.True(ComputerUsePolicy.IsBlockedProcess(@"C:\Windows\System32\cmd.exe", null));
            Assert.True(ComputerUsePolicy.IsBlockedProcess("PowerShell.exe", null));
            Assert.True(ComputerUsePolicy.IsBlockedProcess("MiaoWu.exe", null));
            Assert.True(ComputerUsePolicy.IsBlockedProcess("consent.exe", null));
            Assert.False(ComputerUsePolicy.IsBlockedProcess("notepad.exe", null));

            Assert.True(ComputerUsePolicy.IsBlockedProcess("mytool.exe", new[] { "MyTool.exe" }));
            Assert.False(ComputerUsePolicy.IsBlockedProcess("mytool.exe", new[] { "other.exe" }));
            Assert.Equal("notepad.exe", ComputerUsePolicy.NormalizeProcessName(@"C:\Windows\notepad.exe"));
        }

        [Fact]
        public void SettingsNormalizeKeepsZeroValuesAndRepairsRanges()
        {
            var settings = new ComputerUseSettings
            {
                Enabled = true,
                InputMode = "nonsense",
                ScreenshotLongEdge = 0,
                RetentionHours = -5,
                MaxElements = 5000,
                MaxDepth = 99,
                MaxActionsPerTurn = -1
            };

            ComputerUseSettings normalized = ComputerUseSettings.Normalize(settings);
            Assert.True(normalized.Enabled);
            Assert.Equal(ComputerUseSettings.Background, normalized.InputMode);
            Assert.Equal(1280, normalized.ScreenshotLongEdge);
            Assert.Equal(24, normalized.RetentionHours);
            Assert.Equal(1000, normalized.MaxElements);
            Assert.Equal(15, normalized.MaxDepth);
            Assert.Equal(20, normalized.MaxActionsPerTurn);

            var zero = new ComputerUseSettings { RetentionHours = 0, MaxActionsPerTurn = 0 };
            ComputerUseSettings kept = ComputerUseSettings.Normalize(zero);
            Assert.Equal(0, kept.RetentionHours);
            Assert.Equal(0, kept.MaxActionsPerTurn);
        }
    }
}
