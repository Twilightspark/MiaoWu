using MiaoWu.Core.Input;
using Xunit;

namespace MiaoWu.Tests.Input
{
    /// <summary>
    /// `/` 命令目录：只剩压缩一条；计划模式不是命令，入口是输入卡下方的开关。
    /// </summary>
    public class ComposerCommandTests
    {
        [Fact]
        public void MatchListsOnlyCompactWhenThereAreMessages()
        {
            var commands = ComposerCommandCatalog.Match(string.Empty, true);

            Assert.Single(commands);
            Assert.Equal(ComposerCommandKind.Compact, commands[0].Kind);
            Assert.Equal("/compact", commands[0].Alias);
        }

        [Fact]
        public void MatchHidesCompactBeforeTheFirstMessage()
        {
            Assert.Empty(ComposerCommandCatalog.Match(string.Empty, false));
        }

        [Theory]
        [InlineData("plan")]
        [InlineData("work")]
        [InlineData("PLAN")]
        public void PlanAndWorkAreNoLongerCommands(string name)
        {
            Assert.Null(ComposerCommandCatalog.Find(name));

            ComposerCommand command;
            Assert.False(ComposerCommandCatalog.TryParseBareCommand("/" + name, out command));
            Assert.Null(command);
        }

        [Theory]
        [InlineData("/compact", true)]
        [InlineData("/compact 明天", false)]
        [InlineData("compact", false)]
        public void BareCommandParsingKeepsTheCompactOnlyRule(string line, bool expected)
        {
            ComposerCommand command;
            bool parsed = ComposerCommandCatalog.TryParseBareCommand(line, out command);

            Assert.Equal(expected, parsed);
            Assert.Equal(expected, command != null);
        }
    }
}
